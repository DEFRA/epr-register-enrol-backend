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
/// RA-869: Application versions written before the model held the per-application interim-site withdrawal cause get
/// it from the legacy document, as a new version. Re-running the migration does not, so a withdrawn interim keeps
/// <see cref="InterimWithdrawalCause.None"/> without this.
/// </summary>
public sealed class WithdrawalCauseBackfillTests : IDisposable
{
    private const string ReExOrganisationId = "6512a0f0c0ffee0000000001";
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000002";

    private static readonly DateTime Day1 = new(2026, 10, 5, 8, 15, 0, DateTimeKind.Utc);
    private static readonly DateTime WithdrawnOn = Day1.AddDays(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly AccreditationApplicationPersistence _legacy;
    private readonly ApplicationVersionPersistence _applications;
    private readonly ApplicationGroupMigrator _migrator;
    private readonly WithdrawalCauseBackfill _backfill;

    public WithdrawalCauseBackfillTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("causebackfill");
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

    private WithdrawalCauseBackfill Backfill(IAccreditationApplicationPersistence legacy) =>
        new(_applications, legacy, _factory, NullLogger<WithdrawalCauseBackfill>.Instance);

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    // A withdrawn ORS: interim 11 was taken by the ORS's own withdrawal (in WithdrawnInterimSiteIds); interim 12 was
    // withdrawn on its own beforehand, so it is not.
    private static OverseasSiteModel Site()
    {
        var takenByOrs = Interim(11, "001");
        takenByOrs.RemovedAt = WithdrawnOn;
        var independent = Interim(12, "002");
        independent.RemovedAt = Day1.AddDays(2);
        var site = new OverseasSiteModel
        {
            SiteId = 1,
            OrsId = "001",
            SiteName = "Plant",
            Country = "Belgium",
            Selected = false,
            InterimSites = [takenByOrs, independent],
            WithdrawnInterimSiteIds = [11],
        };
        InterimSiteSync.SyncMirror(site);
        return site;
    }

    private static InterimSiteModel Interim(int siteId, string siteNumber) =>
        new()
        {
            SiteId = siteId,
            SiteNumber = siteNumber,
            Country = "Belgium",
            SiteName = $"Interim {siteNumber}",
            AddressLine1 = "1 Quai",
            TownOrCity = "Antwerp",
            ContactName = "Contact",
            ContactEmail = "interim@example.com",
            ContactPhone = "000",
            CreatedAt = Day1,
        };

    private async Task<ObjectId> LegacyWithWithdrawalAsync()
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
                OverseasSites = new AccreditationApplicationOverseasSites { Sites = [Site()] },
                CreatedAt = Day1,
                UpdatedAt = Day1,
                DateLastEdited = Day1,
            }
        );
        return id;
    }

    // Migrated into the model, then stripped of the cause as a version written before RA-869 would be.
    private async Task<ObjectId> MigratedWithoutCauseAsync()
    {
        var id = await LegacyWithWithdrawalAsync();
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
                .Update.Unset("details.applicationOverseasSites.0.interimSites.0.withdrawalCause")
                .Unset("details.applicationOverseasSites.0.interimSites.1.withdrawalCause"),
            cancellationToken: Ct
        );
        return id;
    }

    private async Task<ApplicationEntity> CurrentAsync(ObjectId id) =>
        (await _applications.Versions.GetCurrentAsync(id, cancellationToken: Ct))!;

    private static List<ApplicationInterimSiteEntry> Interims(ApplicationEntity application) =>
        ((AccreditationDetails)application.Details).ApplicationOverseasSites[0].InterimSites;

    private static InterimWithdrawalCause CauseOf(ApplicationEntity application, int legacySiteId) =>
        Interims(application).Single(i => i.LegacySiteId == legacySiteId).WithdrawalCause;

    [Fact]
    public async Task Run_VersionWithoutCause_WritesANewVersionClassifyingTheWithdrawnInterimSites()
    {
        var id = await MigratedWithoutCauseAsync();
        var before = await CurrentAsync(id);
        Assert.Equal(InterimWithdrawalCause.None, CauseOf(before, 11));

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new WithdrawalCauseBackfillResult(1, 0, 0), result);
        var after = await CurrentAsync(id);
        Assert.Equal(before.Version + 1, after.Version);
        Assert.Equal(ChangeReason.WithdrawalCauseBackfilled, after.LastChange.Reason);
        // The interim the ORS withdrawal took is WithParentOrs; the one withdrawn on its own is Independent.
        Assert.Equal(InterimWithdrawalCause.WithParentOrs, CauseOf(after, 11));
        Assert.Equal(InterimWithdrawalCause.Independent, CauseOf(after, 12));
    }

    [Fact]
    public async Task Run_VersionAlreadyHoldingTheCause_IsLeftAlone()
    {
        var id = await MigratedWithoutCauseAsync();
        await _backfill.RunAsync(Ct);
        var filled = await CurrentAsync(id);

        var again = await _backfill.RunAsync(Ct);

        Assert.Equal(0, again.Filled);
        Assert.Equal(filled.Version, (await CurrentAsync(id)).Version);
    }

    [Fact]
    public async Task Run_ApplicationNotInTheModel_IsLeftToTheMigration()
    {
        var id = await LegacyWithWithdrawalAsync();

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new WithdrawalCauseBackfillResult(0, 0, 0), result);
        Assert.Null(await _applications.Versions.GetCurrentAsync(id, cancellationToken: Ct));
    }

    // A legacy store whose first <paramref name="writes"/> reads each write the version first, landing between the
    // backfill reading it and updating it, so the update conflicts.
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
        var id = await MigratedWithoutCauseAsync();

        var result = await Backfill(WrittenMeanwhile(id, writes: 1)).RunAsync(Ct);

        Assert.Equal(new WithdrawalCauseBackfillResult(1, 0, 0), result);
        Assert.Equal(InterimWithdrawalCause.WithParentOrs, CauseOf(await CurrentAsync(id), 11));
    }

    [Fact]
    public async Task Run_ApplicationWrittenOnEveryAttempt_IsCountedAsAConflict()
    {
        var id = await MigratedWithoutCauseAsync();

        var result = await Backfill(WrittenMeanwhile(id, writes: 3)).RunAsync(Ct);

        Assert.Equal(new WithdrawalCauseBackfillResult(0, 1, 0), result);
    }

    [Fact]
    public async Task Run_ApplicationThatCannotBeRead_IsCountedAsFailedAndTheRunCompletes()
    {
        var id = await MigratedWithoutCauseAsync();
        var legacy = Substitute.For<IAccreditationApplicationPersistence>();
        legacy
            .GetByIdAsync(ReExOrganisationId, id.ToString())
            .Returns<Task<AccreditationApplicationModel?>>(_ => throw new InvalidOperationException());

        var result = await Backfill(legacy).RunAsync(Ct);

        Assert.Equal(new WithdrawalCauseBackfillResult(0, 0, 1), result);
    }

    [Fact]
    public async Task Service_RunThatFails_DoesNotStopTheBackend()
    {
        using var service = new WithdrawalCauseBackfillService(
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<WithdrawalCauseBackfillService>.Instance
        );

        await service.StartAsync(Ct);
        await service.ExecuteTask!;

        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);
    }
}
