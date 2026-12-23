using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

/// <summary>
/// RA-868: Application versions written before the model held interim sites' status history get it from the legacy
/// document, as a new version.
/// </summary>
public sealed class InterimSiteStatusHistoryBackfillTests : IDisposable
{
    private const string ReExOrganisationId = "6512a0f0c0ffee0000000001";
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000002";

    private static readonly DateTime Day1 = new(2026, 10, 5, 8, 15, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly AccreditationApplicationPersistence _legacy;
    private readonly ApplicationVersionPersistence _applications;
    private readonly ApplicationGroupMigrator _migrator;
    private readonly InterimSiteStatusHistoryBackfill _backfill;

    public InterimSiteStatusHistoryBackfillTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("historybackfill");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        var clock = new TestClock(new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc));
        var logs = NullLoggerFactory.Instance;
        _legacy = new AccreditationApplicationPersistence(_factory, logs);
        _applications = new ApplicationVersionPersistence(_factory, logs, clock);
        _migrator = new ApplicationGroupMigrator(
            _legacy,
            new ApplicationGroupStores(
                new OrganisationPersistence(_factory, logs),
                new RegistrationPersistence(_factory, logs, clock),
                new OverseasSitePersistence(_factory, logs, clock),
                _applications,
                new AccreditationPersistence(_factory, logs, clock),
                new MigrationConflictPersistence(_factory, logs),
                new InterimSiteRenumberingPersistence(_factory, logs)
            ),
            clock
        );
        _backfill = Backfill(_legacy);
    }

    private InterimSiteStatusHistoryBackfill Backfill(IAccreditationApplicationPersistence legacy) =>
        new(_applications, legacy, _factory, NullLogger<InterimSiteStatusHistoryBackfill>.Instance);

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static OverseasSiteModel Site()
    {
        var interim = new InterimSiteModel
        {
            SiteId = 11,
            SiteNumber = "001",
            Country = "Belgium",
            SiteName = "Interim",
            AddressLine1 = "1 Quai",
            TownOrCity = "Antwerp",
            ContactName = "Contact",
            ContactEmail = "interim@example.com",
            ContactPhone = "000",
            CreatedAt = Day1,
            StatusHistory =
            [
                new() { Status = "approved", RecordedAt = Day1 },
                new() { Status = "withdrawn", RecordedAt = Day1.AddDays(5) },
                new() { Status = "approved", RecordedAt = Day1.AddDays(9) },
            ],
        };
        var site = new OverseasSiteModel
        {
            SiteId = 1,
            OrsId = "001",
            SiteName = "Plant",
            Country = "Belgium",
            // The second interim site has never changed status, so legacy holds no history for it.
            InterimSites =
            [
                interim,
                new()
                {
                    SiteId = 12,
                    SiteNumber = "002",
                    Country = "Belgium",
                    SiteName = "Second interim",
                    AddressLine1 = "2 Quai",
                    TownOrCity = "Antwerp",
                    ContactName = "Contact",
                    ContactEmail = "second@example.com",
                    ContactPhone = "000",
                    CreatedAt = Day1,
                },
            ],
        };
        InterimSiteSync.SyncMirror(site);
        return site;
    }

    // A legacy application migrated into the model, then stripped of the history as a version written before RA-868.
    private async Task<ObjectId> LegacyWithHistoryAsync()
    {
        var id = ObjectId.GenerateNewId();
        await _legacy.CreateAsync(
            new AccreditationApplicationModel
            {
                Id = id,
                OrganisationId = ReExOrganisationId,
                OrganisationName = "Acme Recycling Ltd",
                RegistrationId = ReExRegistrationId,
                RegistrationReference = "R27EX1234567P",
                IsExporter = true,
                Nation = Nation.England,
                MaterialType = MaterialType.Plastic,
                Year = 2027,
                ApplicationStatus = ApplicationStatus.Started,
                OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [Site()],
                    Versions = [new() { Sites = [Site()], VersionedAt = Day1 }],
                },
                CreatedAt = Day1,
                UpdatedAt = Day1,
                DateLastEdited = Day1,
            }
        );
        return id;
    }

    private async Task<ObjectId> MigratedWithoutHistoryAsync()
    {
        var id = await LegacyWithHistoryAsync();
        await InsertRaceRetry.RunInTransactionAsync(
            _factory,
            (session, token) => _migrator.EnsureMigratedAsync(id, session, token),
            _ => { },
            Ct
        );
        var versions = _factory
            .GetClient()
            .GetDatabase(_databaseName)
            .GetCollection<BsonDocument>(DomainModelCollections.ApplicationVersions);
        await versions.UpdateManyAsync(
            Builders<BsonDocument>.Filter.Eq("entityId", id),
            Builders<BsonDocument>
                .Update.Unset("details.applicationOverseasSites.0.interimSites.0.statusHistory")
                .Unset("details.overseasSitesSection.versions.0.sites.0.interimSites.0.statusHistory")
                .Unset("details.overseasSitesSection.versions.0.sites.0.interimSite.statusHistory"),
            cancellationToken: Ct
        );
        return id;
    }

    private async Task<ApplicationEntity> CurrentAsync(ObjectId id) =>
        (await _applications.Versions.GetCurrentAsync(id, cancellationToken: Ct))!;

    private static AccreditationDetails Details(ApplicationEntity application) =>
        (AccreditationDetails)application.Details;

    [Fact]
    public async Task Run_VersionWithoutHistory_WritesANewVersionWithTheLegacyHistory()
    {
        var id = await MigratedWithoutHistoryAsync();
        var before = await CurrentAsync(id);
        Assert.Empty(Details(before).ApplicationOverseasSites[0].InterimSites[0].StatusHistory);

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new StatusHistoryBackfillResult(1, 0, 0), result);
        var after = await CurrentAsync(id);
        Assert.Equal(before.Version + 1, after.Version);
        Assert.Equal(ChangeReason.InterimSiteStatusHistoryBackfilled, after.LastChange.Reason);
        string[] expected = ["approved", "withdrawn", "approved"];
        Assert.Equal(
            expected,
            Details(after).ApplicationOverseasSites[0].InterimSites[0].StatusHistory.Select(c => c.Status)
        );
        var saved = Details(after).OverseasSitesSection!.Versions[0].Sites[0];
        Assert.Equal(expected, saved.InterimSites[0].StatusHistory.Select(c => c.Status));
        Assert.Equal(expected, saved.InterimSite!.StatusHistory.Select(c => c.Status));
        Assert.Empty(Details(after).ApplicationOverseasSites[0].InterimSites[1].StatusHistory);
    }

    [Fact]
    public async Task Run_VersionAlreadyHoldingTheHistory_IsLeftAlone()
    {
        var id = await MigratedWithoutHistoryAsync();
        await _backfill.RunAsync(Ct);
        var filled = await CurrentAsync(id);

        var again = await _backfill.RunAsync(Ct);

        Assert.Equal(0, again.Filled);
        Assert.Equal(filled.Version, (await CurrentAsync(id)).Version);
    }

    [Fact]
    public async Task Run_ApplicationNotInTheModel_IsLeftToTheMigration()
    {
        var id = await LegacyWithHistoryAsync();

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new StatusHistoryBackfillResult(0, 0, 0), result);
        Assert.Null(await _applications.Versions.GetCurrentAsync(id, cancellationToken: Ct));
    }

    // A legacy store whose first <paramref name="writes"/> reads are each followed by another write of the version,
    // landing between the backfill reading it and updating it.
    private IAccreditationApplicationPersistence WrittenMeanwhile(ObjectId id, int writes)
    {
        var legacy = Substitute.For<IAccreditationApplicationPersistence>();
        legacy
            .GetByIdAsync(ReExOrganisationId, id.ToString())
            .Returns(async _ =>
            {
                if (writes-- > 0)
                {
                    var current = await CurrentAsync(id);
                    current.PaymentReference = $"written meanwhile {writes}";
                    await _applications.UpdateAsync<AccreditationDetails>(
                        current,
                        current.Version,
                        new ChangeInfo { Reason = ChangeReason.CreatedAtBackfilled },
                        cancellationToken: Ct
                    );
                }

                return await _legacy.GetByIdAsync(ReExOrganisationId, id.ToString());
            });
        return legacy;
    }

    [Fact]
    public async Task Run_ApplicationWrittenMeanwhile_IsReadAgainAndFilled()
    {
        var id = await MigratedWithoutHistoryAsync();

        var result = await Backfill(WrittenMeanwhile(id, writes: 1)).RunAsync(Ct);

        Assert.Equal(new StatusHistoryBackfillResult(1, 0, 0), result);
        Assert.NotEmpty(Details(await CurrentAsync(id)).ApplicationOverseasSites[0].InterimSites[0].StatusHistory);
    }

    [Fact]
    public async Task Run_ApplicationWrittenOnEveryAttempt_IsCountedAsAConflict()
    {
        var id = await MigratedWithoutHistoryAsync();

        var result = await Backfill(WrittenMeanwhile(id, writes: 3)).RunAsync(Ct);

        Assert.Equal(new StatusHistoryBackfillResult(0, 1, 0), result);
    }

    [Fact]
    public async Task Run_ApplicationThatCannotBeRead_IsCountedAsFailedAndTheRunCompletes()
    {
        var id = await MigratedWithoutHistoryAsync();
        var legacy = Substitute.For<IAccreditationApplicationPersistence>();
        legacy
            .GetByIdAsync(ReExOrganisationId, id.ToString())
            .Returns<Task<AccreditationApplicationModel?>>(_ => throw new InvalidOperationException());

        var result = await Backfill(legacy).RunAsync(Ct);

        Assert.Equal(new StatusHistoryBackfillResult(0, 0, 1), result);
    }

    [Fact]
    public async Task Service_RunThatFails_DoesNotStopTheBackend()
    {
        using var service = new InterimSiteStatusHistoryBackfillService(
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<InterimSiteStatusHistoryBackfillService>.Instance
        );

        await service.StartAsync(Ct);
        await service.ExecuteTask!;

        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);
    }
}
