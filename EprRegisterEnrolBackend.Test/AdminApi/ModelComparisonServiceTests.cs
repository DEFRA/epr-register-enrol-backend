using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AdminApi.ModelComparison;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.ReadModel;
using EprRegisterEnrolBackend.DomainModel.Reconciliation;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.DomainModel.Reconciliation;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using static EprRegisterEnrolBackend.Test.DomainModel.Reconciliation.ApplicationReconcilerTests;

namespace EprRegisterEnrolBackend.Test.AdminApi;

/// <summary>
/// RA-931: the model comparison for one lookup, over a real Mongo with applications migrated for real, as the
/// reconciler tests build them. It must find every value only the model holds, label it as the reconciler does, and
/// show the evidence a person needs to judge the label, without returning a personal value.
/// </summary>
public sealed class ModelComparisonServiceTests : IDisposable
{
    private const string LegacyCollection = "accreditationApplications";
    private static readonly DateTime Day1 = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly AccreditationApplicationPersistence _applications;
    private readonly ApplicationGroupStores _stores;
    private readonly ApplicationGroupMigrator _migrator;
    private readonly ModelComparisonService _service;

    public ModelComparisonServiceTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("modelcompare");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        var clock = new TestClock(new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc));
        var logs = NullLoggerFactory.Instance;
        _applications = new AccreditationApplicationPersistence(_factory, logs);
        _stores = new ApplicationGroupStores(
            new OrganisationPersistence(_factory, logs),
            new RegistrationPersistence(_factory, logs, clock),
            new OverseasSitePersistence(_factory, logs, clock),
            new ApplicationVersionPersistence(_factory, logs, clock),
            new AccreditationPersistence(_factory, logs, clock),
            new MigrationConflictPersistence(_factory, logs),
            new InterimSiteRenumberingPersistence(_factory, logs)
        );
        _migrator = new ApplicationGroupMigrator(_applications, _stores, clock);
        _service = Service();
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private readonly CapturingLogger _logs = new();

    private ModelComparisonService Service(
        int maxApplications = 50,
        DomainModelConfig? domainModel = null,
        TimeSpan? deadline = null
    ) =>
        new(
            _factory,
            new ApplicationComparer(_factory, _applications, new ApplicationReadModel(_stores), _stores.Conflicts),
            _stores,
            Options.Create(new ServiceClientsConfig()),
            Options.Create(domainModel ?? new DomainModelConfig { DualWrite = true }),
            TimeProvider.System,
            _logs
        )
        {
            MaxApplications = maxApplications,
            Deadline = deadline ?? TimeSpan.FromMinutes(5),
        };

    // What the service logged, exception included, so a test can check nothing from the document reaches the log.
    private sealed class CapturingLogger : ILogger<ModelComparisonService>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private async Task<ObjectId> CreateAsync(AccreditationApplicationModel application) =>
        (await _applications.CreateAsync(application))!.Id!.Value;

    private async Task MigrateAsync(ObjectId id) =>
        await InsertRaceRetry.RunInTransactionAsync(
            _factory,
            (session, token) => _migrator.EnsureMigratedAsync(id, session, token),
            _ => { },
            Ct
        );

    private Task<UpdateResult> EditLegacyAsync(ObjectId id, BsonDocument set) =>
        _factory
            .GetCollection<BsonDocument>(LegacyCollection)
            .UpdateOneAsync(new BsonDocument("_id", id), new BsonDocument("$set", set), cancellationToken: Ct);

    private Task<ModelComparisonDto> ByApplication(ObjectId id) =>
        _service.CompareAsync(new ModelComparisonLookup(ModelComparisonLookupBy.ApplicationId, id.ToString()), Ct);

    private static ApplicationModelComparisonDto Only(ModelComparisonDto result, ObjectId id) =>
        result.Groups.SelectMany(g => g.Applications).Single(a => a.ApplicationId == id.ToString());

    private static ModelOnlyFieldDto Field(ApplicationModelComparisonDto application, string path) =>
        application.ModelOnly.Should().ContainSingle(f => f.Path == path).Subject;

    private static string Json(ModelComparisonDto result) => JsonSerializer.Serialize(result, JsonSerializerOptions.Web);

    // An older application whose own copy is blank, and a newer one in the same registration that holds it.
    private async Task<(ObjectId Older, ObjectId Newer)> OlderWithBlankCopyAsync(
        Action<AccreditationApplicationModel> blankOlder
    )
    {
        var older = Application(ApplicationStatus.Started, Day1, 2026);
        blankOlder(older);
        var newer = Application(ApplicationStatus.Started, Day1.AddDays(1), 2027);
        await CreateAsync(older);
        var newerId = await CreateAsync(newer);
        await MigrateAsync(newerId);
        return (older.Id!.Value, newerId);
    }

    // ---- Finding and labelling ----

    [Fact]
    public async Task Compare_AValueNoApplicationHolds_IsSurfacedAsAnUnexplainedNoSource()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        // Legacy loses the value after the model took it: nothing in legacy can account for it any more.
        await EditLegacyAsync(id, new BsonDocument("permitNumbers", new BsonArray()));

        var application = Only(await ByApplication(id), id);

        application.Outcome.Should().Be("withDifferences");
        var field = Field(application, "permitNumbers");
        field.Reason.Should().Be("NoSource");
        field.Explained.Should().BeFalse();
        field.Level.Should().Be("registration");
        application.Differences.Should().ContainSingle(d => d.Path == "permitNumbers" && d.Kind == "modelOnly");
    }

    [Fact]
    public async Task Compare_AValueANewerSiblingHolds_IsLabelledSiblingHoldsValueWithThatSiblingAsSame()
    {
        var (older, newer) = await OlderWithBlankCopyAsync(o => o.PermitNumbers = []);

        var field = Field(Only(await ByApplication(older), older), "permitNumbers");

        field.Reason.Should().Be("SiblingHoldsValue");
        field.Explained.Should().BeTrue();
        field.Siblings.Should().Equal(new SiblingValueDto(newer.ToString(), "same"));
        field.Personal.Should().BeFalse();
        field.ModelValue.Should().Contain("EPR/AB1234");
    }

    [Fact]
    public async Task Compare_AMaskedFieldASiblingHoldsDifferently_SaysDiffersAndReturnsNeitherValue()
    {
        var oldest = Application(ApplicationStatus.Started, Day1, 2025);
        oldest.SubmitterContactDetails = null;
        var middle = Application(ApplicationStatus.Started, Day1.AddDays(1), 2026);
        middle.SubmitterContactDetails = new SubmitterContactDetailsModel
        {
            FullName = "Other Person",
            Email = "other.person@example.com",
            Phone = "999",
            JobTitle = "Clerk",
        };
        var newest = Application(ApplicationStatus.Started, Day1.AddDays(2), 2027);
        await CreateAsync(oldest);
        await CreateAsync(middle);
        var newestId = await CreateAsync(newest);
        await MigrateAsync(newestId);

        var result = await ByApplication(oldest.Id!.Value);
        var field = Field(Only(result, oldest.Id!.Value), "submitterContactDetails");

        field.Personal.Should().BeTrue();
        field.ModelValue.Should().BeNull();
        field.Level.Should().Be("organisation");
        field
            .Siblings.Should()
            .BeEquivalentTo([
                new SiblingValueDto(middle.Id!.Value.ToString(), "differs"),
                new SiblingValueDto(newestId.ToString(), "same"),
            ]);
        var json = Json(result);
        foreach (var personal in new[] { "Other Person", "other.person@example.com", "Org Submitter", "org@example.com" })
        {
            json.Should().NotContain(personal);
        }
    }

    [Fact]
    public async Task Compare_NoPersonalValue_IsReturnedAnywhereInTheResult()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        // Legacy drops every personal field the model keeps, and changes the site address: model-only and differs.
        await EditLegacyAsync(
            id,
            new BsonDocument
            {
                { "submitterContactDetails", BsonNull.Value },
                { "siteAddress", "9 Other Rd, York, YO1 1AA" },
            }
        );

        var result = await ByApplication(id);

        var application = Only(result, id);
        application.ModelOnly.Should().Contain(f => f.Path == "submitterContactDetails");
        application
            .Differences.Should()
            .ContainSingle(d => d.Path == "siteAddress")
            .Which.Should()
            .Match<ModelComparisonDifferenceDto>(d => d.LegacyValue == null && d.ModelValue == null);
        var json = Json(result);
        foreach (var personal in new[] { "Org Submitter", "org@example.com", "2 Mill Rd", "9 Other Rd", "Submitter" })
        {
            json.Should().NotContain(personal);
        }
    }

    [Fact]
    public async Task Compare_ADifferenceInAFieldThatIsNotPersonal_ShowsBothValues()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        await EditLegacyAsync(id, new BsonDocument("nation", "Wales"));

        var difference = Only(await ByApplication(id), id)
            .Differences.Should()
            .ContainSingle(d => d.Path == "nation")
            .Subject;

        difference.Kind.Should().Be("differs");
        difference.LegacyValue.Should().Be("Wales");
        difference.ModelValue.Should().Be("England");
    }

    [Fact]
    public async Task Compare_AValueOnlyTheLegacyDocumentHolds_IsLegacyOnlyWithItsValue()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        var registration = (await _stores.Registrations.Versions.FindCurrentAsync(
            Builders<RegistrationEntity>.Filter.Empty,
            cancellationToken: Ct
        ))!;
        registration.PermitNumbers = [];
        await _stores.Registrations.Versions.UpdateAsync(
            registration,
            registration.Version,
            ChangeInfo.Of(ChangeReason.ApplicationEdited),
            cancellationToken: Ct
        );

        var difference = Only(await ByApplication(id), id)
            .Differences.Should()
            .ContainSingle(d => d.Path == "permitNumbers")
            .Subject;

        difference.Kind.Should().Be("legacyOnly");
        difference.LegacyValue.Should().Contain("EPR/AB1234");
        difference.ModelValue.Should().BeNull();
    }

    [Fact]
    public async Task Compare_AnApplicationWithNoOrganisationId_IsGroupedWithNoOrganisation()
    {
        var orphan = ObjectId.GenerateNewId();
        await _factory
            .GetCollection<BsonDocument>(LegacyCollection)
            .InsertOneAsync(
                new BsonDocument { { "_id", orphan }, { "applicationStatus", "Started" } },
                cancellationToken: Ct
            );

        var group = (await ByApplication(orphan)).Groups.Should().ContainSingle().Subject;

        group.OrganisationId.Should().BeNull();
        group.Applications.Select(a => a.ApplicationId).Should().Equal(orphan.ToString());
    }

    // ---- Evidence: where the value came from ----

    [Fact]
    public async Task Compare_ASeededFromReExLabel_ShowsTheVersionThatReallyFirstSetTheField()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        await EditLegacyAsync(id, new BsonDocument("permitNumbers", new BsonArray()));
        // A ReEx refresh is the last write to the Registration, but the migration set the permit numbers.
        var registration = (await _stores.Registrations.Versions.FindCurrentAsync(
            Builders<RegistrationEntity>.Filter.Empty,
            cancellationToken: Ct
        ))!;
        registration.Source.System = SourceSystem.ReEx;
        await _stores.Registrations.Versions.UpdateAsync(
            registration,
            registration.Version,
            ChangeInfo.Of(ChangeReason.ReExRefresh),
            cancellationToken: Ct
        );

        var field = Field(Only(await ByApplication(id), id), "permitNumbers");

        field.Reason.Should().Be("SeededFromReEx");
        field.RegistrationHistory.Should().NotBeNull();
        field.RegistrationHistory!.RegistrationId.Should().Be(registration.EntityId.ToString());
        field.RegistrationHistory.FirstSet.Should().NotBeNull();
        field.RegistrationHistory.FirstSet!.Version.Should().Be(1);
        field.RegistrationHistory.FirstSet.Reason.Should().Be(nameof(ChangeReason.Migration));
        field.RegistrationHistory.FirstSet.Change.Should().Be("set");
        field.RegistrationHistory.LaterChanges.Should().BeEmpty();
        field.OrganisationSource.Should().BeNull();
    }

    [Fact]
    public async Task Compare_ARegistrationFieldChangedByALaterVersion_ListsThatChange()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        await EditLegacyAsync(id, new BsonDocument("permitNumbers", new BsonArray()));
        var registration = (await _stores.Registrations.Versions.FindCurrentAsync(
            Builders<RegistrationEntity>.Filter.Empty,
            cancellationToken: Ct
        ))!;
        registration.PermitNumbers = ["EPR/ZZ9999"];
        await _stores.Registrations.Versions.UpdateAsync(
            registration,
            registration.Version,
            ChangeInfo.Of(ChangeReason.ApplicationEdited),
            cancellationToken: Ct
        );

        var history = Field(Only(await ByApplication(id), id), "permitNumbers").RegistrationHistory!;

        history.FirstSet!.Version.Should().Be(1);
        history
            .LaterChanges.Should()
            .ContainSingle()
            .Which.Should()
            .Match<RegistrationVersionChangeDto>(c =>
                c.Version == 2 && c.Reason == nameof(ChangeReason.ApplicationEdited) && c.Change == "changed"
            );
    }

    [Fact]
    public async Task Compare_AnOrganisationField_ShowsTheOrganisationSourceAndNoHistory()
    {
        var (older, _) = await OlderWithBlankCopyAsync(o => o.CompaniesHouseNumber = null);

        var field = Field(Only(await ByApplication(older), older), "companiesHouseNumber");

        field.Level.Should().Be("organisation");
        field.RegistrationHistory.Should().BeNull();
        field.OrganisationSource.Should().NotBeNull();
        field.OrganisationSource!.Versioned.Should().BeFalse();
        field.OrganisationSource.System.Should().Be(nameof(SourceSystem.Application));
        field.ModelValue.Should().Be("01234567");
    }

    [Fact]
    public async Task Compare_AConflictThatAcceptsADifference_IsNamedAndTheOutcomeIsAccepted()
    {
        var older = Application(ApplicationStatus.Started, Day1, 2026);
        older.CompanyRegisteredAddress = "Older address";
        var newer = Application(ApplicationStatus.Started, Day1.AddDays(1), 2027);
        await CreateAsync(older);
        var newerId = await CreateAsync(newer);
        await MigrateAsync(newerId);

        var application = Only(await ByApplication(older.Id!.Value), older.Id!.Value);

        application.Outcome.Should().Be("acceptedConflicts");
        application.Conflicts.Should().NotBeEmpty();
        application
            .Differences.Should()
            .ContainSingle(d => d.Path == "companyRegisteredAddress")
            .Which.AcceptedByConflict.Should()
            .BeTrue();
    }

    // ---- Outcomes ----

    [Fact]
    public async Task Compare_AMatchingApplication_HasNoDifferences()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);

        var application = Only(await ByApplication(id), id);

        application.Outcome.Should().Be("matching");
        application.Differences.Should().BeEmpty();
        application.ModelOnly.Should().BeEmpty();
    }

    [Fact]
    public async Task Compare_AnApplicationNotYetMigrated_SaysSo()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));

        Only(await ByApplication(id), id).Outcome.Should().Be("notMigrated");
    }

    // ---- Lookup and groups ----

    [Fact]
    public async Task Compare_ByRegistrationNumber_GivesThatRegistrationsGroupNewestFirst()
    {
        var older = Application(ApplicationStatus.Started, Day1, 2026);
        var newer = Application(ApplicationStatus.Started, Day1.AddDays(1), 2027);
        var otherRegistration = Application(ApplicationStatus.Started, Day1, 2025);
        otherRegistration.RegistrationId = "6512a0f0c0ffee00000000aa";
        otherRegistration.RegistrationReference = "R27EX7654321P";
        await CreateAsync(older);
        await CreateAsync(newer);
        await CreateAsync(otherRegistration);

        var result = await _service.CompareAsync(
            new ModelComparisonLookup(ModelComparisonLookupBy.RegistrationNumber, "R27EX1234567P"),
            Ct
        );

        result.LookupBy.Should().Be("registrationNumber");
        var group = result.Groups.Should().ContainSingle().Subject;
        group
            .Applications.Select(a => a.ApplicationId)
            .Should()
            .Equal(newer.Id!.Value.ToString(), older.Id!.Value.ToString());
    }

    [Fact]
    public async Task Compare_AnApprovedApplication_RanksAsNewestOverALaterOne()
    {
        var approved = Application(ApplicationStatus.Approved, Day1, 2026);
        var later = Application(ApplicationStatus.Started, Day1.AddDays(1), 2027);
        await CreateAsync(approved);
        await CreateAsync(later);

        var result = await ByApplication(later.Id!.Value);

        result
            .Groups.Single()
            .Applications.Select(a => a.ApplicationId)
            .Should()
            .Equal(approved.Id!.Value.ToString(), later.Id!.Value.ToString());
    }

    [Fact]
    public async Task Compare_ByOrganisationNumber_GivesEveryRegistrationGroup()
    {
        var first = Application(ApplicationStatus.Started, Day1, 2027);
        var second = Application(ApplicationStatus.Started, Day1, 2026);
        second.RegistrationId = "6512a0f0c0ffee00000000aa";
        await CreateAsync(first);
        await CreateAsync(second);

        var result = await _service.CompareAsync(
            new ModelComparisonLookup(ModelComparisonLookupBy.OrganisationNumber, "500500"),
            Ct
        );

        result.Groups.Should().HaveCount(2);
        result.Groups.Select(g => g.RegistrationId).Should().BeEquivalentTo(
            [first.RegistrationId, second.RegistrationId]
        );
    }

    [Fact]
    public async Task Compare_ByAccreditationNumber_FindsTheApplicationsGroup()
    {
        var older = Application(ApplicationStatus.Started, Day1, 2026);
        var newer = Application(ApplicationStatus.Started, Day1.AddDays(1), 2027);
        await CreateAsync(older);
        await CreateAsync(newer);

        var result = await _service.CompareAsync(
            new ModelComparisonLookup(ModelComparisonLookupBy.AccreditationNumber, newer.AccreditationReference!),
            Ct
        );

        result.Groups.Single().Applications.Should().HaveCount(2);
    }

    [Fact]
    public async Task Compare_AnApplicationWithNoRegistrationId_IsAGroupOfOne()
    {
        var alone = Application(ApplicationStatus.Started, Day1, 2027);
        alone.RegistrationId = null;
        var sibling = Application(ApplicationStatus.Started, Day1, 2026);
        await CreateAsync(alone);
        await CreateAsync(sibling);

        var group = (await ByApplication(alone.Id!.Value)).Groups.Should().ContainSingle().Subject;

        group.RegistrationId.Should().BeNull();
        group.Applications.Select(a => a.ApplicationId).Should().Equal(alone.Id!.Value.ToString());
    }

    [Fact]
    public async Task Compare_MoreApplicationsThanTheLimit_ComparesUpToItAndCountsTheRest()
    {
        await CreateAsync(Application(ApplicationStatus.Started, Day1, 2026));
        await CreateAsync(Application(ApplicationStatus.Started, Day1.AddDays(1), 2027));

        var result = await Service(maxApplications: 1)
            .CompareAsync(new ModelComparisonLookup(ModelComparisonLookupBy.OrganisationNumber, "500500"), Ct);

        result.Groups.SelectMany(g => g.Applications).Should().ContainSingle();
        result.ApplicationsLeftOut.Should().Be(1);
    }

    [Fact]
    public async Task Compare_TheLimitReachedInAnEarlierGroup_LeavesLaterGroupsOutAndCountsThem()
    {
        var first = Application(ApplicationStatus.Started, Day1.AddDays(1), 2027);
        var second = Application(ApplicationStatus.Started, Day1, 2026);
        second.RegistrationId = "6512a0f0c0ffee00000000aa";
        await CreateAsync(first);
        await CreateAsync(second);

        var result = await Service(maxApplications: 1)
            .CompareAsync(new ModelComparisonLookup(ModelComparisonLookupBy.OrganisationNumber, "500500"), Ct);

        result
            .Groups.Should()
            .ContainSingle()
            .Which.Applications.Select(a => a.ApplicationId)
            .Should()
            .Equal(first.Id!.Value.ToString());
        result.ApplicationsLeftOut.Should().Be(1);
    }

    [Theory]
    [InlineData(ModelComparisonLookupBy.ApplicationId, "not-an-id")]
    [InlineData(ModelComparisonLookupBy.OrganisationNumber, "five")]
    public async Task Compare_AnIdentifierThatCannotBeOne_HasNoGroups(ModelComparisonLookupBy by, string value)
    {
        await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));

        var result = await _service.CompareAsync(new ModelComparisonLookup(by, value), Ct);

        result.Groups.Should().BeEmpty();
    }

    [Fact]
    public async Task Compare_AnApplicationThatCannotBeRead_IsShownAsUnreadableWithWhy()
    {
        var unreadable = ObjectId.GenerateNewId();
        await _factory
            .GetCollection<BsonDocument>(LegacyCollection)
            .InsertOneAsync(
                new BsonDocument
                {
                    { "_id", unreadable },
                    { "organisationId", "6512a0f0c0ffee0000000001" },
                    { "applicationStatus", new BsonDocument("not", "a status") },
                },
                cancellationToken: Ct
            );

        var application = Only(await ByApplication(unreadable), unreadable);

        application.Outcome.Should().Be("unreadable");
        application.UnreadableKind.Should().NotBeNullOrWhiteSpace();
        application.Differences.Should().BeEmpty();
    }

    [Fact]
    public async Task Compare_ARegistrationFieldClearedThenSetAgain_ListsBothChanges()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        await EditLegacyAsync(id, new BsonDocument("permitNumbers", new BsonArray()));
        var registration = (await _stores.Registrations.Versions.FindCurrentAsync(
            Builders<RegistrationEntity>.Filter.Empty,
            cancellationToken: Ct
        ))!;
        var held = registration.PermitNumbers;
        registration.PermitNumbers = [];
        await _stores.Registrations.Versions.UpdateAsync(
            registration,
            registration.Version,
            ChangeInfo.Of(ChangeReason.ApplicationEdited),
            cancellationToken: Ct
        );
        var current = (await _stores.Registrations.Versions.GetCurrentAsync(registration.EntityId, cancellationToken: Ct))!;
        current.PermitNumbers = held;
        await _stores.Registrations.Versions.UpdateAsync(
            current,
            current.Version,
            ChangeInfo.Of(ChangeReason.ReExRefresh),
            cancellationToken: Ct
        );

        var history = Field(Only(await ByApplication(id), id), "permitNumbers").RegistrationHistory!;

        history.FirstSet!.Version.Should().Be(1);
        history
            .LaterChanges.Select(c => (c.Version, c.Change, c.Reason))
            .Should()
            .Equal((2L, "cleared", nameof(ChangeReason.ApplicationEdited)), (3L, "set", nameof(ChangeReason.ReExRefresh)));
    }

    // ---- masante's review (RA-931) ----

    private const string ReExOrganisationId = "6512a0f0c0ffee0000000001";

    private Task InsertConflictAsync(ObjectId conflictId, BsonArray applicationIds, ObjectId? winner = null)
    {
        var conflict = new BsonDocument
        {
            { "_id", conflictId },
            { "kind", "SeededDetailsDiffer" },
            { "reExRegistrationId", "R25ER5009999998PL" },
            { "applicationIds", applicationIds },
            { "recordedAt", Day1 },
        };
        if (winner is { } kept)
        {
            conflict["winnerApplicationId"] = kept;
        }

        return _factory
            .GetCollection<BsonDocument>(DomainModelCollections.MigrationConflicts)
            .InsertOneAsync(conflict, cancellationToken: Ct);
    }

    [Fact]
    public async Task Compare_AMatchingApplicationAConflictNames_StillListsTheConflict()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        var conflictId = ObjectId.GenerateNewId();
        await InsertConflictAsync(conflictId, [id]);

        var application = Only(await ByApplication(id), id);

        application.Outcome.Should().Be("matching");
        application.Conflicts.Should().Equal(new ModelComparisonConflictDto(conflictId.ToString(), "SeededDetailsDiffer"));
    }

    [Fact]
    public async Task Compare_AnApplicationNotMigrated_StillListsTheConflictsNamingIt()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        var conflictId = ObjectId.GenerateNewId();
        await InsertConflictAsync(conflictId, [id]);

        var application = Only(await ByApplication(id), id);

        application.Outcome.Should().Be("notMigrated");
        application.Conflicts.Select(c => c.Id).Should().Equal(conflictId.ToString());
    }

    [Fact]
    public async Task Compare_TheApplicationAConflictKept_IsNamedByThatConflict()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        var conflictId = ObjectId.GenerateNewId();
        await InsertConflictAsync(conflictId, [ObjectId.GenerateNewId()], winner: id);

        Only(await ByApplication(id), id).Conflicts.Select(c => c.Id).Should().Equal(conflictId.ToString());
    }

    [Fact]
    public async Task Compare_ConflictsThatCannotBeRead_StillComparesTheApplicationAndSaysTheConflictsAreUnknown()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        var conflictId = ObjectId.GenerateNewId();
        await InsertConflictAsync(conflictId, [id]);
        await _factory
            .GetCollection<BsonDocument>(DomainModelCollections.MigrationConflicts)
            .UpdateOneAsync(
                new BsonDocument("_id", conflictId),
                new BsonDocument("$set", new BsonDocument("kind", "NotAKind")),
                cancellationToken: Ct
            );

        var application = Only(await ByApplication(id), id);

        application.Outcome.Should().Be("matching");
        application.Conflicts.Should().BeEmpty();
        application.ConflictsUnreadableKind.Should().NotBeNullOrWhiteSpace();
        var entry = _logs.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Subject;
        entry.Exception.Should().BeNull();
        entry.Message.Should().Contain(id.ToString()).And.NotContain("NotAKind");
    }

    [Fact]
    public async Task Compare_ConflictsThatCanBeRead_SayNothingAboutBeingUnknown()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));

        Only(await ByApplication(id), id).ConflictsUnreadableKind.Should().BeNull();
    }

    [Fact]
    public async Task Compare_AnApplicationThatCannotBeRead_LogsOnlyTheErrorsKindAndNoException()
    {
        var unreadable = ObjectId.GenerateNewId();
        await _factory
            .GetCollection<BsonDocument>(LegacyCollection)
            .InsertOneAsync(
                new BsonDocument
                {
                    { "_id", unreadable },
                    { "organisationId", ReExOrganisationId },
                    { "applicationStatus", new BsonDocument("not", "a status") },
                },
                cancellationToken: Ct
            );

        await ByApplication(unreadable);

        var entry = _logs.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Subject;
        entry.Exception.Should().BeNull();
        entry.Message.Should().Contain(unreadable.ToString()).And.NotContain("a status");
    }

    [Fact]
    public async Task Compare_EvidenceThatCannotBeRead_LosesOnlyThatApplication()
    {
        var (older, newer) = await OlderWithBlankCopyAsync(o => o.PermitNumbers = []);
        // An old Registration version the history cannot read: only the older application's evidence needs it.
        var registration = (await _stores.Registrations.Versions.FindCurrentAsync(
            Builders<RegistrationEntity>.Filter.Empty,
            cancellationToken: Ct
        ))!;
        await _factory
            .GetCollection<BsonDocument>(DomainModelCollections.RegistrationVersions)
            .InsertOneAsync(
                new BsonDocument
                {
                    { "_id", ObjectId.GenerateNewId() },
                    { "entityId", registration.EntityId },
                    { "version", 0L },
                    { "isCurrent", false },
                    { "permitNumbers", 5 },
                },
                cancellationToken: Ct
            );

        var group = (await ByApplication(older)).Groups.Single();

        group.Applications.Single(a => a.ApplicationId == older.ToString()).Outcome.Should().Be("unreadable");
        group.Applications.Single(a => a.ApplicationId == newer.ToString()).Outcome.Should().Be("matching");
    }

    [Fact]
    public async Task Compare_AnOrganisationNumberOnlyTheModelHolds_StillFindsTheApplications()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        await _factory
            .GetCollection<BsonDocument>(LegacyCollection)
            .UpdateOneAsync(
                new BsonDocument("_id", id),
                new BsonDocument("$unset", new BsonDocument("orgId", "")),
                cancellationToken: Ct
            );

        var result = await _service.CompareAsync(
            new ModelComparisonLookup(ModelComparisonLookupBy.OrganisationNumber, "500500"),
            Ct
        );

        result.Groups.SelectMany(g => g.Applications).Select(a => a.ApplicationId).Should().Equal(id.ToString());
    }

    [Fact]
    public async Task Compare_ARegistrationNumberOnlyTheModelHolds_StillFindsTheApplications()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        await EditLegacyAsync(id, new BsonDocument("registrationReference", BsonNull.Value));

        var result = await _service.CompareAsync(
            new ModelComparisonLookup(ModelComparisonLookupBy.RegistrationNumber, "R27EX1234567P"),
            Ct
        );

        result.Groups.SelectMany(g => g.Applications).Select(a => a.ApplicationId).Should().Equal(id.ToString());
    }

    [Fact]
    public async Task Compare_ByOrganisationId_GivesEveryRegistrationGroupOfTheOrganisation()
    {
        var first = Application(ApplicationStatus.Started, Day1, 2027);
        var second = Application(ApplicationStatus.Started, Day1, 2026);
        second.RegistrationId = "6512a0f0c0ffee00000000aa";
        await CreateAsync(first);
        await CreateAsync(second);

        var result = await _service.CompareAsync(
            new ModelComparisonLookup(ModelComparisonLookupBy.OrganisationId, ReExOrganisationId),
            Ct
        );

        result.LookupBy.Should().Be("organisationId");
        result.Groups.Should().HaveCount(2);
    }

    [Fact]
    public async Task Compare_AFieldFromTheApplication_IsApplicationLevelWithNoOrganisationSource()
    {
        var id = await CreateAsync(Application(ApplicationStatus.Started, Day1, 2027));
        await MigrateAsync(id);
        await EditLegacyAsync(id, new BsonDocument("paymentReference", BsonNull.Value));

        var field = Field(Only(await ByApplication(id), id), "paymentReference");

        field.Level.Should().Be("application");
        field.OrganisationSource.Should().BeNull();
        field.RegistrationHistory.Should().BeNull();
    }

    [Fact]
    public async Task Compare_APreviousNumberThatIsASiblingsOwnReference_ShowsThatSiblingAsHoldingIt()
    {
        var older = Application(ApplicationStatus.Started, Day1, 2026);
        older.RegistrationReference = "R26EX1234567P";
        var newer = Application(ApplicationStatus.Started, Day1.AddDays(1), 2027);
        await CreateAsync(older);
        var newerId = await CreateAsync(newer);
        await MigrateAsync(newerId);
        // The model holds the older application's own number as a previous number; neither Legacy document lists it.
        var registration = (await _stores.Registrations.Versions.FindCurrentAsync(
            Builders<RegistrationEntity>.Filter.Empty,
            cancellationToken: Ct
        ))!;
        registration.PreviousRegistrationNumbers = ["R26EX1234567P"];
        await _stores.Registrations.Versions.UpdateAsync(
            registration,
            registration.Version,
            ChangeInfo.Of(ChangeReason.NumberRegenerated),
            cancellationToken: Ct
        );

        var field = Field(Only(await ByApplication(newerId), newerId), "previousRegistrationNumbers");

        field.Reason.Should().Be("PreviousNumberOfSibling");
        field.Siblings.Should().Equal(new SiblingValueDto(older.Id!.Value.ToString(), "same"));
    }

    [Theory]
    [InlineData(true, true, "current")]
    [InlineData(false, true, "frozen")]
    [InlineData(true, false, "notDualWritten")]
    public async Task Compare_SaysWhetherLegacyIsKeptInStepWithTheModel(bool legacyWrites, bool dualWrite, string state)
    {
        var result = await Service(domainModel: new DomainModelConfig { LegacyWrites = legacyWrites, DualWrite = dualWrite })
            .CompareAsync(new ModelComparisonLookup(ModelComparisonLookupBy.RegistrationNumber, "R27EX0000000P"), Ct);

        result.LegacyState.Should().Be(state);
    }

    [Fact]
    public async Task Compare_PastTheDeadline_ComparesNothingMoreAndCountsTheRest()
    {
        await CreateAsync(Application(ApplicationStatus.Started, Day1, 2026));
        await CreateAsync(Application(ApplicationStatus.Started, Day1.AddDays(1), 2027));

        var result = await Service(deadline: TimeSpan.Zero)
            .CompareAsync(new ModelComparisonLookup(ModelComparisonLookupBy.OrganisationNumber, "500500"), Ct);

        result.Groups.Should().BeEmpty();
        result.ApplicationsLeftOut.Should().Be(2);
    }

    [Fact]
    public async Task Compare_AnIdentifierThatFindsNothing_HasNoGroups()
    {
        var result = await _service.CompareAsync(
            new ModelComparisonLookup(ModelComparisonLookupBy.RegistrationNumber, "R27EX0000000P"),
            Ct
        );

        result.Groups.Should().BeEmpty();
        result.ApplicationsLeftOut.Should().Be(0);
    }
}
