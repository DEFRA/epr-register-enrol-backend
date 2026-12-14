using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-492: the Mongo store against a real (ephemeral) server - the one-draft-per-accreditation
// partial unique index and the optimistic Version check are server behaviour a fake can't prove.
public sealed class ChangeRequestPersistenceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly ChangeRequestPersistence _persistence;

    public ChangeRequestPersistenceTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("changerequests");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new ChangeRequestPersistence(_factory, NullLoggerFactory.Instance);
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static AccreditationChangeRequest NewRequest(
        string? applicationId = "app-1",
        string? registrationId = "reg-1",
        MaterialType material = MaterialType.Plastic
    ) =>
        new()
        {
            OrganisationId = "org-1",
            ApplicationId = applicationId,
            RegistrationId = registrationId,
            MaterialType = material,
            Year = 2026,
            Sites = [new ChangeRequestSite { SiteId = 1, OrsId = "001", SiteName = "Site 1" }],
        };

    private IMongoIndexManager<MongoDB.Bson.BsonDocument> Indexes =>
        _factory.GetCollection<MongoDB.Bson.BsonDocument>(ChangeRequestPersistence.CollectionName).Indexes;

    private async Task<List<string>> IndexNames() =>
        (await (await Indexes.ListAsync(Ct)).ToListAsync(Ct)).Select(index => index["name"].AsString).ToList();

    // RA-659: one draft per organisation, registration and material, whichever accreditation (if any) it holds, so
    // registration-only and accreditation items share it.
    [Fact]
    public async Task InsertAsync_SecondDraftForTheSameRegistrationAndMaterial_IsRefused()
    {
        (await _persistence.InsertAsync(NewRequest(), Ct)).Should().BeTrue();

        (await _persistence.InsertAsync(NewRequest(), Ct)).Should().BeFalse();
        (await _persistence.InsertAsync(NewRequest("app-2"), Ct)).Should().BeFalse();
        (await _persistence.InsertAsync(NewRequest(applicationId: null), Ct)).Should().BeFalse();
        (await _persistence.InsertAsync(NewRequest(registrationId: "reg-2"), Ct)).Should().BeTrue();
        (await _persistence.InsertAsync(NewRequest(material: MaterialType.Glass), Ct)).Should().BeTrue();
    }

    // RA-659: two registration-only drafts for one registration collide too: they are the same registration's draft.
    [Fact]
    public async Task InsertAsync_SecondRegistrationOnlyDraft_IsRefused()
    {
        (await _persistence.InsertAsync(NewRequest(applicationId: null), Ct)).Should().BeTrue();

        (await _persistence.InsertAsync(NewRequest(applicationId: null), Ct)).Should().BeFalse();
    }

    // A legacy draft without a registration id is outside the partial index: it can only select a present value.
    [Fact]
    public async Task InsertAsync_LegacyDraftsWithoutARegistrationId_AreOutsideTheIndex()
    {
        (await _persistence.InsertAsync(NewRequest(registrationId: null), Ct)).Should().BeTrue();

        (await _persistence.InsertAsync(NewRequest(registrationId: null), Ct)).Should().BeTrue();
    }

    // RA-659: a database deployed before RA-659 holds the one-draft index on the accreditation. Starting up drops it
    // and builds the registration's, keeping the drafts already stored: each has stored its registration id since
    // RA-492.
    [Fact]
    public async Task Startup_ReplacesThePreRa659OneDraftIndexAndKeepsTheDrafts()
    {
        await Indexes.DropOneAsync(ChangeRequestPersistence.OneDraftIndexName, Ct);
        await Indexes.CreateOneAsync(
            new CreateIndexModel<MongoDB.Bson.BsonDocument>(
                Builders<MongoDB.Bson.BsonDocument>.IndexKeys.Ascending("organisationId").Ascending("applicationId"),
                new CreateIndexOptions<MongoDB.Bson.BsonDocument>
                {
                    Name = ChangeRequestPersistence.ObsoleteOneDraftIndexName,
                    Unique = true,
                    PartialFilterExpression = new MongoDB.Bson.BsonDocument
                    {
                        ["status"] = "InProgress",
                        ["applicationId"] = new MongoDB.Bson.BsonDocument("$type", "string"),
                    },
                }
            ),
            cancellationToken: Ct
        );
        var existing = NewRequest();
        (await _persistence.InsertAsync(existing, Ct)).Should().BeTrue();

        var persistence = new ChangeRequestPersistence(_factory, NullLoggerFactory.Instance);

        var names = await IndexNames();
        names.Should().Contain(ChangeRequestPersistence.OneDraftIndexName);
        names.Should().NotContain(ChangeRequestPersistence.ObsoleteOneDraftIndexName);
        (await persistence.GetDraftForRegistrationAsync("org-1", "reg-1", MaterialType.Plastic, Ct))!
            .RequestId.Should()
            .Be(existing.RequestId);
        (await persistence.InsertAsync(NewRequest(applicationId: null), Ct)).Should().BeFalse();
    }

    // An environment that already holds two drafts for one registration (registration-only and accreditation drafts
    // could coexist before RA-659) must still start: the reconcile logs the clash rather than crash-looping.
    [Fact]
    public async Task Startup_WithTwoDraftsForOneRegistrationAlready_StillStarts()
    {
        await Indexes.DropOneAsync(ChangeRequestPersistence.OneDraftIndexName, Ct);
        (await _persistence.InsertAsync(NewRequest(), Ct)).Should().BeTrue();
        (await _persistence.InsertAsync(NewRequest(applicationId: null), Ct)).Should().BeTrue();

        var start = () => new ChangeRequestPersistence(_factory, NullLoggerFactory.Instance);

        start.Should().NotThrow();
    }

    // RA-659: every request of the organisation, registration and material, whatever its accreditation or year.
    [Fact]
    public async Task ListForRegistrationAsync_ListsEveryRequestOfThatRegistrationAndMaterial_NewestFirst()
    {
        AccreditationChangeRequest Request(
            string? applicationId = null,
            string organisationId = "org-1",
            string registrationId = "reg-1",
            MaterialType material = MaterialType.Plastic,
            int year = 2026,
            int day = 1
        )
        {
            var request = NewRequest(applicationId, registrationId, material);
            request.OrganisationId = organisationId;
            request.Year = year;
            request.Status = ChangeRequestStatus.Submitted;
            request.CreatedAt = new DateTime(2026, 3, day, 9, 0, 0, DateTimeKind.Utc);
            return request;
        }
        var registrationOnly = Request(day: 1);
        var accreditations = Request(applicationId: "app-1", day: 3);
        var lastYears = Request(applicationId: "app-0", year: 2025, day: 7);
        AccreditationChangeRequest[] others =
        [
            Request(organisationId: "org-2", day: 4),
            Request(registrationId: "reg-2", day: 5),
            Request(material: MaterialType.Glass, day: 6),
        ];
        foreach (var request in others.Append(registrationOnly).Append(accreditations).Append(lastYears))
            (await _persistence.InsertAsync(request, Ct)).Should().BeTrue();

        var listed = await _persistence.ListForRegistrationAsync("org-1", "reg-1", MaterialType.Plastic, Ct);

        listed
            .Select(r => r.RequestId)
            .Should()
            .Equal(lastYears.RequestId, accreditations.RequestId, registrationOnly.RequestId);
    }

    // RA-659: the registration's draft, whichever accreditation (if any) it holds.
    [Theory]
    [InlineData("app-1")]
    [InlineData(null)]
    public async Task GetDraftForRegistrationAsync_FindsTheRegistrationsDraft(string? applicationId)
    {
        var submitted = NewRequest();
        submitted.Status = ChangeRequestStatus.Submitted;
        var draft = NewRequest(applicationId);
        foreach (var request in new[] { submitted, draft, NewRequest(registrationId: "reg-2") })
            (await _persistence.InsertAsync(request, Ct)).Should().BeTrue();

        var found = await _persistence.GetDraftForRegistrationAsync("org-1", "reg-1", MaterialType.Plastic, Ct);

        found!.RequestId.Should().Be(draft.RequestId);
        (await _persistence.GetDraftForRegistrationAsync("org-1", "reg-1", MaterialType.Glass, Ct)).Should().BeNull();
        (await _persistence.GetDraftForRegistrationAsync("org-2", "reg-1", MaterialType.Plastic, Ct)).Should().BeNull();
    }

    // RA-659: each item's accreditation application id round-trips. An accreditation item stored without one reads
    // the request's.
    [Fact]
    public async Task ItemsAccreditationApplicationId_RoundTrips()
    {
        var request = NewRequest();
        request.Sites[0].AccreditationApplicationId = "app-1";
        request.Sites.Add(new ChangeRequestSite { SiteId = 2, OrsId = "002", SiteName = "Site 2" });
        await _persistence.InsertAsync(request, Ct);

        var stored = (await _persistence.GetDraftForRegistrationAsync("org-1", "reg-1", MaterialType.Plastic, Ct))!;

        stored.Sites[0].AccreditationApplicationId.Should().Be("app-1");
        stored.Sites[1].AccreditationApplicationId.Should().BeNull();
        stored.AccreditationApplicationIdOf(stored.Sites[1]).Should().Be("app-1");
    }

    // What Submit's reopen meets if another draft was started while the request was Submitted.
    [Fact]
    public async Task UpdateAsync_ReopeningWhileAnotherDraftExists_IsRefusedAndKeepsTheVersion()
    {
        var first = NewRequest();
        await _persistence.InsertAsync(first, Ct);
        first.Status = ChangeRequestStatus.Submitted;
        await _persistence.UpdateAsync(first, Ct);
        await _persistence.InsertAsync(NewRequest(), Ct);
        var version = first.Version;

        first.Status = ChangeRequestStatus.InProgress;
        (await _persistence.UpdateAsync(first, Ct)).Should().BeFalse();

        first.Version.Should().Be(version);
        (await _persistence.ListAsync("org-1", "app-1", Ct))
            .Single(r => r.RequestId == first.RequestId)
            .Status.Should()
            .Be(ChangeRequestStatus.Submitted);
    }

    [Fact]
    public async Task InsertAsync_AfterTheDraftIsSubmitted_AllowsANewDraft()
    {
        var first = NewRequest();
        await _persistence.InsertAsync(first, Ct);
        first.Status = ChangeRequestStatus.Submitted;
        (await _persistence.UpdateAsync(first, Ct)).Should().BeTrue();

        (await _persistence.InsertAsync(NewRequest(), Ct)).Should().BeTrue();

        var all = await _persistence.ListAsync("org-1", "app-1", Ct);
        all.Should().HaveCount(2);
        all.Select(r => r.Status).Should().BeEquivalentTo([ChangeRequestStatus.InProgress, ChangeRequestStatus.Submitted]);
        (await _persistence.GetDraftAsync("org-1", "app-1", Ct))!.RequestId.Should().NotBe(first.RequestId);
    }

    [Fact]
    public async Task UpdateAsync_StaleVersion_IsRefusedAndLeavesTheStoredCopy()
    {
        var request = NewRequest();
        await _persistence.InsertAsync(request, Ct);
        var stale = (await _persistence.GetDraftAsync("org-1", "app-1", Ct))!;
        request.Sites[0].Answers.Coordinates = "51.5034, -0.1275";
        (await _persistence.UpdateAsync(request, Ct)).Should().BeTrue();

        stale.Sites[0].Answers.Country = "France";
        (await _persistence.UpdateAsync(stale, Ct)).Should().BeFalse();
        stale.Version.Should().Be(0);

        var stored = (await _persistence.GetDraftAsync("org-1", "app-1", Ct))!;
        stored.Version.Should().Be(1);
        stored.Sites[0].Answers.Coordinates.Should().Be("51.5034, -0.1275");
        stored.Sites[0].Answers.Country.Should().BeNull();
    }

    [Fact]
    public async Task DeleteDraftAsync_OnlyDeletesAnInProgressRequestAtTheVersionRead()
    {
        var request = NewRequest();
        await _persistence.InsertAsync(request, Ct);
        var stale = (await _persistence.GetDraftAsync("org-1", "app-1", Ct))!;
        await _persistence.UpdateAsync(request, Ct);

        (await _persistence.DeleteDraftAsync(stale, Ct)).Should().BeFalse();
        (await _persistence.DeleteDraftAsync(request, Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task StatusIsStoredByName()
    {
        await _persistence.InsertAsync(NewRequest(), Ct);

        var raw = await _factory
            .GetCollection<MongoDB.Bson.BsonDocument>(ChangeRequestPersistence.CollectionName)
            .Find(FilterDefinition<MongoDB.Bson.BsonDocument>.Empty)
            .SingleAsync(Ct);

        raw["status"].AsString.Should().Be("InProgress");
    }

    // RA-697: the items round-trip, with their statuses and the requested band stored by name.
    [Fact]
    public async Task ItemsRoundTripWithStatusesAndBandStoredByName()
    {
        var validFrom = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var sites = NewRequest();
        sites.Sites[0].Status = ChangeItemStatus.Approved;
        sites.Sites[0].ValidFrom = validFrom;
        var tonnage = NewRequest("app-2", registrationId: "reg-2");
        tonnage.Sites = [];
        tonnage.TonnageBandUpgrade = new TonnageBandUpgradeItem
        {
            Status = ChangeItemStatus.DulyMade,
            RequestedBand = PlannedTonnageBand.Over10000,
        };
        await _persistence.InsertAsync(sites, Ct);
        await _persistence.InsertAsync(tonnage, Ct);

        var storedSite = (await _persistence.GetDraftAsync("org-1", "app-1", Ct))!.Sites.Single();
        storedSite.ItemId.Should().Be(sites.Sites[0].ItemId);
        storedSite.ChangeType.Should().Be(AccreditationChangeRequest.AddOverseasSiteChangeType);
        storedSite.Status.Should().Be(ChangeItemStatus.Approved);
        storedSite.ValidFrom.Should().Be(validFrom);
        storedSite.WithdrawnAt.Should().BeNull();
        var storedTonnage = (await _persistence.GetDraftAsync("org-1", "app-2", Ct))!;
        storedTonnage.Sites.Should().BeEmpty();
        storedTonnage.TonnageBandUpgrade.Should().BeEquivalentTo(tonnage.TonnageBandUpgrade);

        var raw = await _factory
            .GetCollection<MongoDB.Bson.BsonDocument>(ChangeRequestPersistence.CollectionName)
            .Find(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("applicationId", "app-2"))
            .SingleAsync(Ct);
        raw["tonnageBandUpgrade"]["status"].AsString.Should().Be("DulyMade");
        raw["tonnageBandUpgrade"]["requestedBand"].AsString.Should().Be("Over10000");
        raw["tonnageBandUpgrade"]["changeType"].AsString.Should().Be("upgrade-tonnage-band");
    }

    // RA-495: Case Management's status pushes name an item by its own work item id, so the request that holds
    // the item is found by it, through an index rather than a collection scan.
    [Fact]
    public async Task GetByCaseManagementWorkItemIdAsync_FindsTheRequestHoldingTheItem()
    {
        var workItemId = Guid.NewGuid();
        var watermark = new DateTime(2026, 5, 1, 9, 30, 0, DateTimeKind.Utc);
        var request = NewRequest();
        request.Status = ChangeRequestStatus.Submitted;
        request.Sites.Add(
            new ChangeRequestSite
            {
                SiteId = 2,
                OrsId = "002",
                SiteName = "Site 2",
                CaseManagementWorkItemId = workItemId,
                CaseManagementStatusUpdatedAt = watermark,
            }
        );
        await _persistence.InsertAsync(request, Ct);
        await _persistence.InsertAsync(NewRequest("app-2"), Ct);

        var found = await _persistence.GetByCaseManagementWorkItemIdAsync(workItemId, Ct);

        found!.RequestId.Should().Be(request.RequestId);
        found
            .Sites.Single(s => s.CaseManagementWorkItemId == workItemId)
            .CaseManagementStatusUpdatedAt.Should()
            .Be(watermark);
        (await _persistence.GetByCaseManagementWorkItemIdAsync(Guid.NewGuid(), Ct)).Should().BeNull();

        var indexes = await (
            await _factory
                .GetCollection<MongoDB.Bson.BsonDocument>(ChangeRequestPersistence.CollectionName)
                .Indexes.ListAsync(Ct)
        ).ToListAsync(Ct);
        indexes
            .Select(index => index["key"].AsBsonDocument)
            .Should()
            .ContainEquivalentOf(new MongoDB.Bson.BsonDocument("sites.caseManagementWorkItemId", 1));
    }

    // ---------------------------------------------------------------- RA-497: tonnage band upgrade drafts

    private static AccreditationChangeRequest NewTonnageRequest(string? applicationId = "app-1", string? registrationId = "reg-1")
    {
        var request = NewRequest(applicationId, registrationId);
        request.Sites = [];
        request.TonnageBandUpgrade = new TonnageBandUpgradeItem
        {
            FromBand = PlannedTonnageBand.UpTo500,
            RequestedBand = PlannedTonnageBand.UpTo5000,
        };
        return request;
    }

    // RA-497 AC7: the one-draft rule is per change kind, so a registration has at most one ORS draft and one tonnage
    // band upgrade draft, never sharing a request.
    [Fact]
    public async Task InsertAsync_OneOrsDraftAndOneTonnageDraftPerRegistration()
    {
        (await _persistence.InsertAsync(NewRequest(), Ct)).Should().BeTrue();

        (await _persistence.InsertAsync(NewTonnageRequest(), Ct)).Should().BeTrue();
        (await _persistence.InsertAsync(NewTonnageRequest(), Ct)).Should().BeFalse();
        (await _persistence.InsertAsync(NewRequest(), Ct)).Should().BeFalse();
        (await _persistence.InsertAsync(NewTonnageRequest(registrationId: "reg-2"), Ct)).Should().BeTrue();
    }

    // RA-497: the ORS steps' draft is never the tonnage band upgrade's. (A tonnage draft always has a registration id, so
    // the legacy per-accreditation lookup never meets one.)
    [Fact]
    public async Task GetDraftForRegistrationAsync_FindsTheOrsDraftNotTheTonnageDraft()
    {
        var tonnage = NewTonnageRequest();
        (await _persistence.InsertAsync(tonnage, Ct)).Should().BeTrue();

        (await _persistence.GetDraftForRegistrationAsync("org-1", "reg-1", MaterialType.Plastic, Ct)).Should().BeNull();

        var ors = NewRequest();
        (await _persistence.InsertAsync(ors, Ct)).Should().BeTrue();
        (await _persistence.GetDraftForRegistrationAsync("org-1", "reg-1", MaterialType.Plastic, Ct))!
            .RequestId.Should().Be(ors.RequestId);
    }

    // RA-497: a database deployed before RA-497 holds the one-draft index without the change kind. Starting up drops
    // it by name and builds the kind-keyed one, keeping the drafts already stored.
    [Fact]
    public async Task Startup_ReplacesThePreRa497OneDraftIndexAndKeepsTheDrafts()
    {
        await Indexes.DropOneAsync(ChangeRequestPersistence.OneDraftIndexName, Ct);
        await Indexes.CreateOneAsync(
            new CreateIndexModel<MongoDB.Bson.BsonDocument>(
                Builders<MongoDB.Bson.BsonDocument>
                    .IndexKeys.Ascending("organisationId")
                    .Ascending("registrationId")
                    .Ascending("materialType"),
                new CreateIndexOptions<MongoDB.Bson.BsonDocument>
                {
                    Name = ChangeRequestPersistence.PreRa497OneDraftIndexName,
                    Unique = true,
                    PartialFilterExpression = new MongoDB.Bson.BsonDocument
                    {
                        ["status"] = "InProgress",
                        ["registrationId"] = new MongoDB.Bson.BsonDocument("$type", "string"),
                    },
                }
            ),
            cancellationToken: Ct
        );
        var existing = NewRequest();
        (await _persistence.InsertAsync(existing, Ct)).Should().BeTrue();
        (await _persistence.InsertAsync(NewTonnageRequest(), Ct)).Should().BeFalse();

        var persistence = new ChangeRequestPersistence(_factory, NullLoggerFactory.Instance);

        var names = await IndexNames();
        names.Should().Contain(ChangeRequestPersistence.OneDraftIndexName);
        names.Should().NotContain(ChangeRequestPersistence.PreRa497OneDraftIndexName);
        (await persistence.GetDraftForRegistrationAsync("org-1", "reg-1", MaterialType.Plastic, Ct))!
            .RequestId.Should().Be(existing.RequestId);
        (await persistence.InsertAsync(NewTonnageRequest(), Ct)).Should().BeTrue();
        (await persistence.InsertAsync(NewRequest(), Ct)).Should().BeFalse();
    }

    // RA-497: the tonnage item's current and requested bands and its admin fee round-trip.
    [Fact]
    public async Task TonnageItemRoundTripsWithItsBandsAndAdminFee()
    {
        var request = NewTonnageRequest();
        request.TonnageBandUpgrade!.AdminFeePence = 10000;
        await _persistence.InsertAsync(request, Ct);

        var stored = (await _persistence.ListAsync("org-1", "app-1", Ct)).Single();

        stored.TonnageBandUpgrade.Should().BeEquivalentTo(request.TonnageBandUpgrade);
        var raw = await _factory
            .GetCollection<MongoDB.Bson.BsonDocument>(ChangeRequestPersistence.CollectionName)
            .Find(FilterDefinition<MongoDB.Bson.BsonDocument>.Empty)
            .SingleAsync(Ct);
        raw["tonnageBandUpgrade"]["fromBand"].AsString.Should().Be("UpTo500");
    }

    // RA-497 T6: Case Management's status pushes name a tonnage band upgrade's work item too, so the request holding
    // it is found by it, through an index of its own.
    [Fact]
    public async Task GetByCaseManagementWorkItemIdAsync_FindsTheRequestHoldingTheTonnageItem()
    {
        var workItemId = Guid.NewGuid();
        var request = NewTonnageRequest();
        request.Status = ChangeRequestStatus.Submitted;
        request.TonnageBandUpgrade!.CaseManagementWorkItemId = workItemId;
        await _persistence.InsertAsync(request, Ct);
        await _persistence.InsertAsync(NewRequest("app-2", "reg-2"), Ct);

        var found = await _persistence.GetByCaseManagementWorkItemIdAsync(workItemId, Ct);

        found!.RequestId.Should().Be(request.RequestId);
        (await _persistence.GetByCaseManagementWorkItemIdAsync(Guid.NewGuid(), Ct)).Should().BeNull();
        var indexes = await (
            await _factory
                .GetCollection<MongoDB.Bson.BsonDocument>(ChangeRequestPersistence.CollectionName)
                .Indexes.ListAsync(Ct)
        ).ToListAsync(Ct);
        indexes
            .Select(index => index["key"].AsBsonDocument)
            .Should()
            .ContainEquivalentOf(new MongoDB.Bson.BsonDocument("tonnageBandUpgrade.caseManagementWorkItemId", 1));
    }
}
