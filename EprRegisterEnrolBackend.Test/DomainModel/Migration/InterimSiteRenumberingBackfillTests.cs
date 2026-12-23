using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Test.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

/// <summary>
/// RA-872: interim sites the migration renumbered before it recorded them for Case Management (25 on test) are
/// recorded from their <c>InterimSiteRenumbered</c> conflicts, once, against a real single-node replica set.
/// </summary>
public sealed class InterimSiteRenumberingBackfillTests : IDisposable
{
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000002";
    private static readonly DateTime Now = new(2027, 2, 1, 9, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly AccreditationApplicationPersistence _applications;
    private readonly ApplicationGroupStores _stores;
    private readonly ApplicationGroupMigrator _migrator;
    private readonly InterimSiteRenumberingBackfill _backfill;

    public InterimSiteRenumberingBackfillTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("renumberbackfill");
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
        _backfill = new InterimSiteRenumberingBackfill(
            _stores,
            new TestClock(Now),
            NullLogger<InterimSiteRenumberingBackfill>.Instance
        );
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static InterimSiteModel Interim(int siteId, string siteNumber) =>
        new()
        {
            SiteId = siteId,
            SiteNumber = siteNumber,
            Country = "Belgium",
            SiteName = "Interim",
            AddressLine1 = "1 Quai",
            TownOrCity = "Antwerp",
            ContactName = "Contact",
            ContactEmail = "contact@example.com",
            ContactPhone = "000",
        };

    private static OverseasSiteModel Site(int siteId, string? orsId, params InterimSiteModel[] interims) =>
        new()
        {
            SiteId = siteId,
            OrsId = orsId,
            SiteName = $"Site {siteId}",
            Country = "France",
            Code1 = "B3011",
            InterimSites = [.. interims],
        };

    /// <summary>
    /// Migrates an application whose ORS 001 holds interim site SN-0101 (renumbered to 001) and ORS 002 holds
    /// SN-0101 too (renumbered to 002), then forgets the renumberings, as the migration did before RA-872.
    /// </summary>
    private async Task<AccreditationApplicationModel> MigratedBeforeRenumberingsWereRecordedAsync(
        string? secondOrsId = "002"
    )
    {
        var application = (
            await _applications.CreateAsync(
                new AccreditationApplicationModel
                {
                    Id = ObjectId.GenerateNewId(),
                    OrganisationId = "6512a0f0c0ffee0000000001",
                    OrganisationName = "Acme Recycling Ltd",
                    RegistrationId = ReExRegistrationId,
                    RegistrationReference = "R27EX1234567P",
                    IsExporter = true,
                    Nation = Nation.England,
                    MaterialType = MaterialType.Plastic,
                    Year = 2027,
                    ApplicationStatus = ApplicationStatus.Saved,
                    CreatedAt = Now,
                    UpdatedAt = Now,
                    DateLastEdited = Now,
                    OverseasSites = new AccreditationApplicationOverseasSites
                    {
                        Sites = [Site(1, "001", Interim(2, "SN-0101")), Site(3, secondOrsId, Interim(4, "SN-0101"))],
                    },
                }
            )
        )!;
        await InsertRaceRetry.RunInTransactionAsync(
            _factory,
            (session, token) => _migrator.EnsureMigratedAsync(application.Id!.Value, session, token),
            _ => { },
            Ct
        );
        await Renumberings().DeleteManyAsync(FilterDefinition<InterimSiteRenumbering>.Empty, Ct);
        return application;
    }

    private IMongoCollection<InterimSiteRenumbering> Renumberings() =>
        _factory.GetCollection<InterimSiteRenumbering>(DomainModelCollections.InterimSiteRenumberings);

    private Task<List<InterimSiteRenumbering>> AllRenumberingsAsync() =>
        Renumberings().Find(FilterDefinition<InterimSiteRenumbering>.Empty).SortBy(r => r.OrsId).ToListAsync(Ct);

    private async Task<OverseasSiteEntity> SiteAsync(string? orsId) =>
        Assert.Single(
            await _stores.OverseasSites.Versions.FindAllCurrentAsync(
                Builders<OverseasSiteEntity>.Filter.Eq(s => s.OrsId, orsId),
                cancellationToken: Ct
            )
        );

    [Fact]
    public async Task Backfill_RecordsEachRenumberingItsConflictDescribes()
    {
        var application = await MigratedBeforeRenumberingsWereRecordedAsync();

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new InterimSiteRenumberingBackfillResult(2, 0, 0), result);
        var renumberings = await AllRenumberingsAsync();
        Assert.Equal(2, renumberings.Count);
        var first = renumberings[0];
        Assert.Equal((await SiteAsync("001")).EntityId, first.OverseasSiteId);
        Assert.Equal("001", first.OrsId);
        Assert.Equal("SN-0101", first.OldSiteNumber);
        Assert.Equal((await SiteAsync("001")).InterimSites.Single().SiteNumber, first.NewSiteNumber);
        Assert.Equal(ReExRegistrationId, first.ReExRegistrationId);
        Assert.Equal([application.Id!.Value], first.ApplicationIds);
        Assert.Equal(InterimSiteRenumberingStatus.Pending, first.Status);
        Assert.Equal(Now, first.RecordedAt);
        var second = renumberings[1];
        Assert.Equal((await SiteAsync("002")).EntityId, second.OverseasSiteId);
        Assert.Equal((await SiteAsync("002")).InterimSites.Single().SiteNumber, second.NewSiteNumber);
        Assert.NotEqual(first.NewSiteNumber, second.NewSiteNumber);
    }

    [Fact]
    public async Task Backfill_RunAgain_RecordsNothingNew()
    {
        await MigratedBeforeRenumberingsWereRecordedAsync();
        await _backfill.RunAsync(Ct);

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new InterimSiteRenumberingBackfillResult(0, 2, 0), result);
        Assert.Equal(2, (await AllRenumberingsAsync()).Count);
    }

    [Fact]
    public async Task Backfill_KeepsARenumberingTheMigrationAlreadyRecorded()
    {
        await MigratedBeforeRenumberingsWereRecordedAsync();
        await _backfill.RunAsync(Ct);
        await Renumberings()
            .UpdateManyAsync(
                FilterDefinition<InterimSiteRenumbering>.Empty,
                Builders<InterimSiteRenumbering>.Update.Set(r => r.Status, InterimSiteRenumberingStatus.Done),
                cancellationToken: Ct
            );

        await _backfill.RunAsync(Ct);

        Assert.All(await AllRenumberingsAsync(), r => Assert.Equal(InterimSiteRenumberingStatus.Done, r.Status));
    }

    [Fact]
    public async Task Backfill_AnInterimSiteOnAnOrsWithNoOrsId_IsFoundByTheNumberItWasRenumberedFrom()
    {
        await MigratedBeforeRenumberingsWereRecordedAsync(secondOrsId: null);

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new InterimSiteRenumberingBackfillResult(2, 0, 0), result);
        var withoutOrsId = await SiteAsync(null);
        Assert.Contains(await AllRenumberingsAsync(), r => r.OrsId is null && r.OverseasSiteId == withoutOrsId.EntityId);
    }

    [Theory]
    [InlineData(false, "SN-0101")]
    [InlineData(true, null)]
    public async Task Backfill_AConflictMissingItsRegistrationOrNumber_IsCountedNotRecorded(
        bool hasRegistration,
        string? siteNumber
    )
    {
        using var session = await _factory.GetClient().StartSessionAsync(cancellationToken: Ct);
        await _stores.Conflicts.InsertManyAsync(
            [
                new MigrationConflict
                {
                    Id = ObjectId.GenerateNewId(),
                    Kind = MigrationConflictKind.InterimSiteRenumbered,
                    ReExRegistrationId = ReExRegistrationId,
                    RegistrationId = hasRegistration ? ObjectId.GenerateNewId() : null,
                    OrsId = "001",
                    SiteNumber = siteNumber,
                    RecordedAt = Now,
                },
            ],
            session,
            Ct
        );

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new InterimSiteRenumberingBackfillResult(0, 0, 1), result);
        Assert.Empty(await AllRenumberingsAsync());
    }

    [Fact]
    public async Task Backfill_AConflictWhoseSiteTheModelNoLongerHolds_IsCountedNotRecorded()
    {
        await MigratedBeforeRenumberingsWereRecordedAsync();
        using var session = await _factory.GetClient().StartSessionAsync(cancellationToken: Ct);
        await _stores.Conflicts.InsertManyAsync(
            [
                new MigrationConflict
                {
                    Id = ObjectId.GenerateNewId(),
                    Kind = MigrationConflictKind.InterimSiteRenumbered,
                    ReExRegistrationId = ReExRegistrationId,
                    RegistrationId = (await SiteAsync("001")).RegistrationId,
                    OrsId = "009",
                    SiteNumber = "SN-0999",
                    RecordedAt = Now,
                },
            ],
            session,
            Ct
        );

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new InterimSiteRenumberingBackfillResult(2, 0, 1), result);
        Assert.DoesNotContain(await AllRenumberingsAsync(), r => r.OldSiteNumber == "SN-0999");
    }
}
