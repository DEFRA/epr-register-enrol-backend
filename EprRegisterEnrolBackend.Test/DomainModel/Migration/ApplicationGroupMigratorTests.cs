using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

/// <summary>
/// B8b: ensure-migrated over a registration group (design doc §6.1, §6.2), against a real single-node replica set
/// so the transaction and the unique indexes are real.
/// </summary>
public sealed class ApplicationGroupMigratorTests : IDisposable
{
    private const string ReExOrganisationId = "6512a0f0c0ffee0000000001";
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000002";
    private const string RegistrationNumber = "R27EX1234567P";

    private static readonly DateTime Day1 = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Day2 = Day1.AddDays(1);
    private static readonly DateTime Day3 = Day1.AddDays(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly AccreditationApplicationPersistence _applications;
    private readonly ApplicationGroupStores _stores;
    private readonly ApplicationGroupMigrator _migrator;

    public ApplicationGroupMigratorTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("groupmigrate");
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
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    // --- fixtures -------------------------------------------------------------------------------------------------

    private static OverseasSiteModel Site(
        int siteId,
        string? orsId,
        string name,
        bool isNew = false,
        params InterimSiteModel[] interimSites
    ) =>
        new()
        {
            SiteId = siteId,
            OrsId = orsId,
            SiteName = name,
            Country = "France",
            Code1 = "B3011",
            IsNewSite = isNew,
            InterimSites = [.. interimSites],
        };

    private static InterimSiteModel Interim(int siteId, string siteNumber, bool isNew = true) =>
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
            IsNewSite = isNew,
        };

    private static AccreditationApplicationModel NewApplication(
        ApplicationStatus status,
        DateTime updatedAt,
        params OverseasSiteModel[] sites
    ) =>
        new()
        {
            Id = ObjectId.GenerateNewId(),
            OrganisationId = ReExOrganisationId,
            OrganisationName = "Acme Recycling Ltd",
            RegistrationId = ReExRegistrationId,
            RegistrationReference = RegistrationNumber,
            IsExporter = true,
            Nation = Nation.England,
            MaterialType = MaterialType.Plastic,
            Year = 2027,
            ApplicationStatus = status,
            CreatedAt = updatedAt,
            UpdatedAt = updatedAt,
            DateLastEdited = updatedAt,
            OverseasSites = new AccreditationApplicationOverseasSites { Sites = [.. sites] },
        };

    private async Task<AccreditationApplicationModel> ApplicationAsync(
        ApplicationStatus status,
        DateTime updatedAt,
        params OverseasSiteModel[] sites
    ) => (await _applications.CreateAsync(NewApplication(status, updatedAt, sites)))!;

    private async Task<AccreditationApplicationModel> ApplicationForYearAsync(
        int year,
        ApplicationStatus status,
        DateTime updatedAt,
        params OverseasSiteModel[] sites
    )
    {
        var application = NewApplication(status, updatedAt, sites);
        application.Year = year;
        return (await _applications.CreateAsync(application))!;
    }

    private Task<GroupMigrationResult> MigrateAsync(AccreditationApplicationModel application) =>
        MigrateAsync(application.Id!.Value);

    private Task<GroupMigrationResult> MigrateAsync(ObjectId applicationId) =>
        InsertRaceRetry.RunInTransactionAsync(
            _factory,
            (session, token) => _migrator.EnsureMigratedAsync(applicationId, session, token),
            _ => { },
            Ct
        );

    private Task<List<T>> AllAsync<T>(string collection, FilterDefinition<T>? filter = null) =>
        _factory
            .GetCollection<T>(collection)
            .Find(filter ?? FilterDefinition<T>.Empty)
            .ToListAsync(Ct);

    private async Task<List<T>> CurrentAsync<T>(string collection)
        where T : VersionedEntityBase =>
        await AllAsync(collection, Builders<T>.Filter.Eq(x => x.IsCurrent, true));

    private async Task<OverseasSiteEntity> CurrentSiteAsync(string? orsId) =>
        Assert.Single(
            await CurrentAsync<OverseasSiteEntity>(DomainModelCollections.OverseasSiteVersions),
            s => s.OrsId == orsId
        );

    private async Task<ApplicationEntity> CurrentApplicationAsync(
        AccreditationApplicationModel application
    ) =>
        Assert.Single(
            await CurrentAsync<ApplicationEntity>(DomainModelCollections.ApplicationVersions),
            a => a.EntityId == application.Id
        );

    private async Task<List<ApplicationOverseasSiteEntry>> ApplicationSitesAsync(
        AccreditationApplicationModel application
    ) => (await CurrentApplicationAsync(application)).AsAccreditation().ApplicationOverseasSites;

    private Task<AccreditationApplicationModel?> LegacyAsync(
        AccreditationApplicationModel application
    ) => _applications.GetByIdAsync(ReExOrganisationId, application.Id.ToString()!);

    private Task<List<MigrationConflict>> ConflictsAsync() =>
        AllAsync<MigrationConflict>(DomainModelCollections.MigrationConflicts);

    // --- tests ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task FirstTouch_MigratesTheWholeRegistrationGroup()
    {
        var saved = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day2,
            Site(1, "001", "Site One"),
            Site(2, "002", "New Site", isNew: true, Interim(3, "001"))
        );
        var rejected = await ApplicationAsync(
            ApplicationStatus.Rejected,
            Day1,
            Site(1, "001", "Site One")
        );

        var result = await MigrateAsync(rejected);

        Assert.Equal(GroupMigrationOutcome.Migrated, result.Outcome);
        Assert.Equal(2, result.MigratedApplications);

        var organisation = Assert.Single(
            await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations)
        );
        Assert.Equal(ReExOrganisationId, organisation.ReExOrganisationId);
        Assert.Equal("Acme Recycling Ltd", organisation.Name);

        var registration = Assert.Single(
            await AllAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal(ReExRegistrationId, registration.ReExRegistrationId);
        Assert.Equal(organisation.Id, registration.OrganisationId);
        Assert.Equal(RegistrationNumber, registration.RegistrationNumber);
        Assert.Equal(WasteProcessingKind.Exporter, registration.WasteProcessingType);
        Assert.Equal(SourceSystem.Application, registration.Source.System);
        Assert.True(registration.Source.EnrichmentPending);
        Assert.Equal(ChangeReason.Migration, registration.LastChange.Reason);

        var reExSite = await CurrentSiteAsync("001");
        Assert.Equal(OverseasSiteStatus.Active, reExSite.Status);
        Assert.Equal(SiteOrigin.ReEx, reExSite.Origin);
        Assert.Equal(registration.EntityId, reExSite.RegistrationId);
        Assert.Equal(["B3011"], reExSite.BaselOecdCodes);

        var newSite = await CurrentSiteAsync("002");
        Assert.Equal(OverseasSiteStatus.Proposed, newSite.Status);
        Assert.Equal(SiteOrigin.Operator, newSite.Origin);
        Assert.Equal(saved.Id, newSite.ProposedByApplicationId);
        var interim = Assert.Single(newSite.InterimSites);
        Assert.Equal("001", interim.SiteNumber);
        Assert.Equal(InterimSiteStatus.Proposed, interim.Status);
        Assert.Null(interim.CreatedAt);

        var savedVersion = await CurrentApplicationAsync(saved);
        Assert.Equal(1, savedVersion.Version);
        Assert.Equal(registration.EntityId, savedVersion.RegistrationId);
        Assert.Equal(ApplicationStatus.Saved, savedVersion.Status);
        var savedNewSite = Assert.Single(
            savedVersion.AsAccreditation().ApplicationOverseasSites,
            e => e.SiteId == 2
        );
        Assert.Equal(newSite.EntityId, savedNewSite.OverseasSiteId);
        Assert.True(savedNewSite.IsNewSite);
        var interimEntry = Assert.Single(savedNewSite.InterimSites);
        Assert.Equal("001", interimEntry.SiteNumber);
        Assert.Equal(3, interimEntry.LegacySiteId);
        Assert.Equal(ApplicationStatus.Rejected, (await CurrentApplicationAsync(rejected)).Status);

        var legacy = (await LegacyAsync(saved))!;
        Assert.Equal(registration.EntityId, legacy.RegistrationEntityId);
        Assert.Equal(reExSite.EntityId, legacy.OverseasSites!.Sites[0].OverseasSiteEntityId);
        Assert.Equal(newSite.EntityId, legacy.OverseasSites.Sites[1].OverseasSiteEntityId);
        Assert.Equal(0, legacy.Version);
        Assert.Equal(registration.EntityId, (await LegacyAsync(rejected))!.RegistrationEntityId);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public async Task SecondTouch_DoesNothing()
    {
        var application = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day1,
            Site(1, "001", "Site One")
        );
        await MigrateAsync(application);

        var again = await MigrateAsync(application);

        Assert.Equal(GroupMigrationOutcome.AlreadyMigrated, again.Outcome);
        Assert.Equal(0, again.MigratedApplications);
        Assert.Single(
            await AllAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Single(
            await AllAsync<OverseasSiteEntity>(DomainModelCollections.OverseasSiteVersions)
        );
        Assert.Single(
            await AllAsync<ApplicationEntity>(DomainModelCollections.ApplicationVersions)
        );
    }

    [Fact]
    public async Task NewApplicationInAMigratedGroup_IsMigratedOntoTheExistingSites()
    {
        // A withdrawn application is not live, so the operator can start again for the same year.
        var first = await ApplicationAsync(
            ApplicationStatus.Withdrawn,
            Day1,
            Site(1, "001", "Site One")
        );
        await MigrateAsync(first);
        var second = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day2,
            Site(1, "001", "Site One"),
            Site(2, "002", "Second Site", isNew: true)
        );

        var result = await MigrateAsync(second);

        Assert.Equal(GroupMigrationOutcome.Migrated, result.Outcome);
        Assert.Equal(1, result.MigratedApplications);
        Assert.Single(
            await AllAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal(1, (await CurrentSiteAsync("001")).Version);
        var added = await CurrentSiteAsync("002");
        Assert.Equal(second.Id, added.ProposedByApplicationId);
        Assert.Equal(
            added.EntityId,
            Assert.Single((await ApplicationSitesAsync(second)), e => e.SiteId == 2).OverseasSiteId
        );
    }

    [Fact]
    public async Task ConflictingSiteDetails_TheNewestApprovedApplicationWins()
    {
        var approved = await ApplicationForYearAsync(
            2026,
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Approved Name")
        );
        var saved = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day2,
            Site(1, "001", "Proposed Name")
        );

        var result = await MigrateAsync(saved);

        var site = await CurrentSiteAsync("001");
        Assert.Equal("Approved Name", site.SiteName);
        Assert.Equal(OverseasSiteStatus.Active, site.Status);

        var conflict = Assert.Single(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.OrsDetailsDiffer
        );
        Assert.Equal("001", conflict.OrsId);
        Assert.Equal(approved.Id, conflict.WinnerApplicationId);
        Assert.Equal([saved.Id!.Value], conflict.ApplicationIds);
        Assert.Contains(
            await ConflictsAsync(),
            c => c.Kind == MigrationConflictKind.OrsDetailsDiffer && c.OrsId == "001"
        );

        var proposal = Assert.Single((await ApplicationSitesAsync(saved))).ProposedChanges;
        Assert.NotNull(proposal);
        Assert.Equal("Proposed Name", proposal["siteName"].AsString);
        Assert.Null(Assert.Single((await ApplicationSitesAsync(approved))).ProposedChanges);
    }

    [Fact]
    public async Task OperatorSiteOnlyOnRejectedApplications_IsDiscarded()
    {
        var rejected = await ApplicationAsync(
            ApplicationStatus.Withdrawn,
            Day1,
            Site(2, "002", "Gone", isNew: true, Interim(3, "001"))
        );

        await MigrateAsync(rejected);

        var site = await CurrentSiteAsync("002");
        Assert.Equal(OverseasSiteStatus.Discarded, site.Status);
        Assert.Equal(InterimSiteStatus.Discarded, Assert.Single(site.InterimSites).Status);
    }

    [Fact]
    public async Task SiteWithoutAnOrsId_BecomesAProposedSiteWithNoIdAndIsListed()
    {
        var application = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day1,
            Site(1, null, "No Id", isNew: true)
        );

        var result = await MigrateAsync(application);

        var site = await CurrentSiteAsync(null);
        Assert.Equal(OverseasSiteStatus.Proposed, site.Status);
        Assert.Equal(
            site.EntityId,
            Assert.Single((await ApplicationSitesAsync(application))).OverseasSiteId
        );
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(MigrationConflictKind.OrsIdMissing, conflict.Kind);
        Assert.Equal([application.Id!.Value], conflict.ApplicationIds);
    }

    [Fact]
    public async Task LegacySingularInterimSiteWithAnOldNumber_IsRenumberedIntoTheRegistrationsPool()
    {
        var legacySite = Site(1, "001", "Site One");
        legacySite.InterimSite = Interim(2, "SN-0001", isNew: false);
        var application = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day1,
            legacySite,
            Site(3, "002", "Site Two", isNew: false, Interim(4, "001", isNew: false))
        );

        var result = await MigrateAsync(application);

        var site = await CurrentSiteAsync("001");
        var interim = Assert.Single(site.InterimSites);
        Assert.Equal("002", interim.SiteNumber);
        Assert.Equal(["SN-0001"], interim.PreviousSiteNumbers);
        Assert.Equal(InterimSiteStatus.Active, interim.Status);
        Assert.Equal(ChangeReason.LegacySiteNumberRenumbered, site.LastChange.Reason);
        Assert.Equal("001", Assert.Single((await CurrentSiteAsync("002")).InterimSites).SiteNumber);

        var entry = Assert.Single((await ApplicationSitesAsync(application)), e => e.SiteId == 1);
        var interimEntry = Assert.Single(entry.InterimSites);
        Assert.Equal("002", interimEntry.SiteNumber);
        Assert.Equal(2, interimEntry.LegacySiteId);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(MigrationConflictKind.InterimSiteRenumbered, conflict.Kind);
        Assert.Equal("SN-0001", conflict.SiteNumber);
    }

    // --- RA-872: a renumbering is recorded for Case Management in the same transaction -----------------------------

    private Task<List<InterimSiteRenumbering>> RenumberingsAsync() =>
        AllAsync<InterimSiteRenumbering>(DomainModelCollections.InterimSiteRenumberings);

    private async Task<AccreditationApplicationModel> ApplicationWithARenumberedInterimAsync()
    {
        var legacySite = Site(1, "001", "Site One");
        legacySite.InterimSite = Interim(2, "SN-0001", isNew: false);
        return await ApplicationAsync(
            ApplicationStatus.Saved,
            Day1,
            legacySite,
            Site(3, "002", "Site Two", isNew: false, Interim(4, "001", isNew: false))
        );
    }

    [Fact]
    public async Task RenumberedInterimSite_IsRecordedAsPendingForCaseManagement()
    {
        var application = await ApplicationWithARenumberedInterimAsync();

        await MigrateAsync(application);

        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        var site = await CurrentSiteAsync("001");
        var renumbering = Assert.Single(await RenumberingsAsync());
        Assert.Equal(InterimSiteRenumberingStatus.Pending, renumbering.Status);
        Assert.Equal(ReExRegistrationId, renumbering.ReExRegistrationId);
        Assert.Equal(registration.EntityId, renumbering.RegistrationId);
        Assert.Equal(site.EntityId, renumbering.OverseasSiteId);
        Assert.Equal("001", renumbering.OrsId);
        Assert.Equal("SN-0001", renumbering.OldSiteNumber);
        Assert.Equal("002", renumbering.NewSiteNumber);
        Assert.Equal([application.Id!.Value], renumbering.ApplicationIds);
        Assert.Equal(0, renumbering.Attempts);
        Assert.Equal(new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc), renumbering.RecordedAt);
    }

    [Fact]
    public async Task InterimSiteKeepingItsNumber_RecordsNoRenumbering()
    {
        var application = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day1,
            Site(3, "002", "Site Two", isNew: false, Interim(4, "001", isNew: false))
        );

        await MigrateAsync(application);

        Assert.Empty(await RenumberingsAsync());
    }

    [Fact]
    public async Task RenumberingInAGroupThatRollsBack_IsNotRecorded()
    {
        var application = await ApplicationWithARenumberedInterimAsync();

        using (var session = await _factory.GetClient().StartSessionAsync(cancellationToken: Ct))
        {
            session.StartTransaction();
            await _migrator.EnsureMigratedAsync(application.Id!.Value, session, Ct);
            await session.AbortTransactionAsync(Ct);
        }

        Assert.Empty(await RenumberingsAsync());
    }

    [Fact]
    public async Task LaterApplicationHoldingAnAlreadyRenumberedSite_RecordsNoSecondRenumbering()
    {
        await MigrateAsync(await ApplicationWithARenumberedInterimAsync());
        var later = NewApplication(ApplicationStatus.Saved, Day2, Site(1, "001", "Site One"));
        later.OverseasSites!.Sites[0].InterimSite = Interim(2, "SN-0001", isNew: false);
        later = (await _applications.CreateAsync(later))!;

        await MigrateAsync(later);

        Assert.Single(await RenumberingsAsync());
    }

    [Fact]
    public async Task RegistrationAndSitesTheSeedAlreadyCreated_AreKept()
    {
        var registration = await _stores.Registrations.Versions.InsertAsync(
            new RegistrationEntity
            {
                ReExRegistrationId = ReExRegistrationId,
                RegistrationNumber = "R27FROMREEX",
                Source = new EntitySource { System = SourceSystem.ReEx },
            },
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );
        await _stores.OverseasSites.Versions.InsertAsync(
            new OverseasSiteEntity
            {
                RegistrationId = registration.EntityId,
                OrsId = "001",
                SiteName = "ReEx Name",
                Status = OverseasSiteStatus.Active,
                Origin = SiteOrigin.ReEx,
            },
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );
        var application = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day1,
            Site(1, "001", "Edited Name")
        );

        var result = await MigrateAsync(application);

        var stored = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal("R27FROMREEX", stored.RegistrationNumber);
        Assert.Equal([RegistrationNumber], stored.PreviousRegistrationNumbers);
        var site = Assert.Single(
            await AllAsync<OverseasSiteEntity>(DomainModelCollections.OverseasSiteVersions)
        );
        Assert.Equal("ReEx Name", site.SiteName);

        var entry = Assert.Single((await ApplicationSitesAsync(application)));
        Assert.Equal(site.EntityId, entry.OverseasSiteId);
        Assert.Equal("Edited Name", entry.ProposedChanges!["siteName"].AsString);
        Assert.DoesNotContain(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.OrsDetailsDiffer
        );
    }

    [Fact]
    public async Task Migrate_CarriesTheSeededDetailsOntoTheModel()
    {
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.CompanyRegisteredAddress = "1 High St, Leeds, LS1 1AA";
        application.CompanyRegisterAddressPostcode = "LS1 1AA";
        application.IsUkRegisteredAddress = true;
        application.SubmitterContactDetails = new SubmitterContactDetailsModel
        {
            FullName = "Org Submitter",
            Email = "org@example.com",
        };
        application.SiteAddress = "2 Mill Rd, Leeds";
        application.PermitNumbers = ["EPR/AB1234"];
        application.SourceReExAccreditationId = "reex-accreditation";
        application.SourceYear = 2026;
        application.LastYearsAccreditationNumber = new AccreditationNumberForYearModel
        {
            Year = 2026,
            AccreditationNumber = "A26ER5000270063WO",
        };
        application.PreviousAccreditationNumbers = ["A26OLD"];
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        var organisation = Assert.Single(
            await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations)
        );
        Assert.Equal("1 High St, Leeds, LS1 1AA", organisation.FormattedRegisteredAddress);
        Assert.Equal("LS1 1AA", organisation.RegisteredAddress?.Postcode);
        Assert.True(organisation.IsUkRegisteredAddress);
        Assert.Equal("org@example.com", organisation.SubmitterContactDetails?.Email);
        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal("2 Mill Rd, Leeds", registration.Site?.FormattedAddress);
        Assert.Equal(["EPR/AB1234"], registration.PermitNumbers);
        var details = Assert.IsType<AccreditationDetails>(
            (await CurrentApplicationAsync(application)).Details
        );
        Assert.Equal("reex-accreditation", details.SourceReExAccreditationId);
        Assert.Equal(2026, details.SeedDataSourceYear);
        Assert.Equal(2026, details.LastYearsAccreditationNumber?.Year);
        Assert.Equal(
            "A26ER5000270063WO",
            details.LastYearsAccreditationNumber?.AccreditationNumber
        );
        Assert.Equal(["A26OLD"], details.PreviousReservedAccreditationNumbers);
    }

    [Fact]
    public async Task Migrate_AnOlderSeededRegistrationAndOrganisation_AreFilledInNotReplaced()
    {
        await SeededRegistrationAsync();
        await _stores.Organisations.GetOrCreateAsync(
            ReExOrganisationId,
            () =>
                new OrganisationEntity
                {
                    ReExOrganisationId = ReExOrganisationId,
                    Name = "From the seed",
                },
            await _factory.GetClient().StartSessionAsync(cancellationToken: Ct),
            Ct
        );
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.CompanyRegisteredAddress = "1 High St";
        application.PermitNumbers = ["EPR/AB1234"];
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        var organisation = Assert.Single(
            await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations)
        );
        Assert.Equal("From the seed", organisation.Name);
        Assert.Equal("1 High St", organisation.FormattedRegisteredAddress);
        Assert.Equal(
            ["EPR/AB1234"],
            Assert
                .Single(
                    await CurrentAsync<RegistrationEntity>(
                        DomainModelCollections.RegistrationVersions
                    )
                )
                .PermitNumbers
        );
    }

    [Fact]
    public async Task Migrate_APostcodeWithNoAddress_IsStillFilledIn()
    {
        await _stores.Organisations.GetOrCreateAsync(
            ReExOrganisationId,
            () => new OrganisationEntity { ReExOrganisationId = ReExOrganisationId },
            await _factory.GetClient().StartSessionAsync(cancellationToken: Ct),
            Ct
        );
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.CompanyRegisterAddressPostcode = "LS1 1AA";
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        Assert.Equal(
            "LS1 1AA",
            Assert
                .Single(await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations))
                .RegisteredAddress?.Postcode
        );
    }

    [Fact]
    public async Task Migrate_ApplicationsHoldingDifferentCompanyDetails_RecordsTheOlderOne()
    {
        var older = NewApplication(ApplicationStatus.Started, Day1);
        older.Year = 2026;
        older.CompanyRegisteredAddress = "Old address";
        older.PermitNumbers = ["OLD"];
        var newer = NewApplication(ApplicationStatus.Started, Day2);
        newer.CompanyRegisteredAddress = "New address";
        newer.PermitNumbers = ["NEW"];
        await _applications.CreateAsync(older);
        await _applications.CreateAsync(newer);

        var result = await MigrateAsync(newer);

        var conflict = Assert.Single(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.SeededDetailsDiffer
        );
        Assert.Equal([older.Id!.Value], conflict.ApplicationIds);
        Assert.Equal(
            "New address",
            Assert
                .Single(await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations))
                .FormattedRegisteredAddress
        );
    }

    [Fact]
    public async Task Migrate_AnApprovedApplication_CopiesItsSourceOntoTheAccreditation()
    {
        var application = NewApplication(ApplicationStatus.Approved, Day1);
        application.AccreditationReference = "A27EX1";
        application.SourceReExAccreditationId = "reex-accreditation";
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        Assert.Equal(
            "reex-accreditation",
            Assert
                .Single(
                    await CurrentAsync<AccreditationEntity>(
                        DomainModelCollections.AccreditationVersions
                    )
                )
                .SourceReExAccreditationId
        );
    }

    private static OverseasSiteModel ApprovedSite(string validFrom)
    {
        var site = Site(1, "001", "Plant");
        site.ValidFrom = validFrom;
        return site;
    }

    [Fact]
    public async Task Migrate_FirstApprovedAt_IsTheEarliestDateAnyApplicationHolds()
    {
        var older = NewApplication(
            ApplicationStatus.Started,
            Day1,
            ApprovedSite("2019-03-01T00:00:00Z")
        );
        older.Year = 2026;
        var newer = NewApplication(
            ApplicationStatus.Started,
            Day2,
            ApprovedSite("2024-06-01T00:00:00Z")
        );
        await _applications.CreateAsync(older);
        await _applications.CreateAsync(newer);

        await MigrateAsync(newer);

        Assert.Equal(
            new DateTime(2019, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            (await CurrentSiteAsync("001")).FirstApprovedAt
        );
        Assert.Equal(FirstApprovalSource.ReEx, (await CurrentSiteAsync("001")).FirstApprovalSource);
    }

    [Fact]
    public async Task Migrate_CopiesOfASiteWithDifferentReExDates_RecordsTheLaterOnesAsAConflict()
    {
        var older = NewApplication(
            ApplicationStatus.Started,
            Day1,
            ApprovedSite("2019-03-01T00:00:00Z")
        );
        older.Year = 2026;
        var newer = NewApplication(
            ApplicationStatus.Started,
            Day2,
            ApprovedSite("2024-06-01T00:00:00Z")
        );
        await _applications.CreateAsync(older);
        await _applications.CreateAsync(newer);

        var result = await MigrateAsync(newer);

        var conflict = Assert.Single(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.SiteApprovalDatesDiffer
        );
        Assert.Equal([newer.Id!.Value], conflict.ApplicationIds);
        Assert.Equal("001", conflict.OrsId);
    }

    [Fact]
    public async Task Migrate_CopiesOfASiteWithTheSameReExDate_RecordNoDateConflict()
    {
        var older = NewApplication(
            ApplicationStatus.Started,
            Day1,
            ApprovedSite("2019-03-01T00:00:00Z")
        );
        older.Year = 2026;
        var newer = NewApplication(ApplicationStatus.Started, Day2, ApprovedSite("2019-03-01"));
        await _applications.CreateAsync(older);
        await _applications.CreateAsync(newer);

        var result = await MigrateAsync(newer);

        Assert.DoesNotContain(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.SiteApprovalDatesDiffer
        );
    }

    [Theory]
    [InlineData("Acme Recycling (Old Name) Ltd", null)]
    [InlineData(null, "07654321")]
    public async Task Migrate_AnOlderApplicationFromBeforeACompanyRename_RecordsSeededDetailsDiffer(
        string? oldName,
        string? oldNumber
    )
    {
        var older = NewApplication(ApplicationStatus.Approved, Day1);
        older.Year = 2026;
        older.CompaniesHouseNumber = oldNumber ?? "01234567";
        older.OrganisationName = oldName ?? "Acme Recycling Ltd";
        var newer = NewApplication(ApplicationStatus.Started, Day2);
        newer.CompaniesHouseNumber = "01234567";
        await _applications.CreateAsync(older);
        await _applications.CreateAsync(newer);

        var result = await MigrateAsync(newer);

        var conflict = Assert.Single(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.SeededDetailsDiffer
        );
        Assert.Equal([older.Id!.Value], conflict.ApplicationIds);
        var organisation = Assert.Single(
            await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations)
        );
        Assert.Equal("Acme Recycling Ltd", organisation.Name);
        Assert.Equal("01234567", organisation.CompaniesHouseNumber);
    }

    [Fact]
    public async Task Migrate_AnExistingSiteWithoutADate_IsFilled()
    {
        var registration = await SeededRegistrationAsync();
        var seeded = await SeededSiteAsync(registration);
        var application = await ApplicationAsync(
            ApplicationStatus.Started,
            Day1,
            ApprovedSite("2021-01-01T00:00:00Z")
        );

        await MigrateAsync(application);

        var site = await CurrentSiteAsync(seeded.OrsId);
        Assert.Equal(new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc), site.FirstApprovedAt);
        Assert.Equal(seeded.EntityId, site.EntityId);
    }

    [Theory]
    [InlineData(ApplicationStatus.Started)]
    [InlineData(ApplicationStatus.Approved)] // The application's details replace the ORS's, but not this date.
    public async Task Migrate_AnExistingSiteWithADate_KeepsIt(ApplicationStatus status)
    {
        var earliest = new DateTime(2018, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var registration = await SeededRegistrationAsync();
        await SeededSiteAsync(registration, earliest);
        var application = await ApplicationAsync(
            status,
            Day1,
            ApprovedSite("2015-06-01T00:00:00Z")
        );

        await MigrateAsync(application);

        var site = await CurrentSiteAsync("001");
        Assert.Equal(earliest, site.FirstApprovedAt);
        Assert.Equal(FirstApprovalSource.ReEx, site.FirstApprovalSource);
    }

    [Fact]
    public async Task Migrate_ReExDate_IsPreferredOverAnEarlierApprovalHere()
    {
        var approvedHere = NewApplication(
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Plant")
        );
        approvedHere.Year = 2026;
        approvedHere.AccreditationReference = "A26EX1";
        approvedHere.CaseManagementStatusUpdatedAt = new DateTime(
            2020,
            1,
            1,
            0,
            0,
            0,
            DateTimeKind.Utc
        );
        var withReExDate = NewApplication(
            ApplicationStatus.Started,
            Day2,
            ApprovedSite("2024-06-01T00:00:00Z")
        );
        await _applications.CreateAsync(approvedHere);
        await _applications.CreateAsync(withReExDate);

        await MigrateAsync(withReExDate);

        var site = await CurrentSiteAsync("001");
        Assert.Equal(new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc), site.FirstApprovedAt);
        Assert.Equal(FirstApprovalSource.ReEx, site.FirstApprovalSource);
    }

    [Fact]
    public async Task Migrate_TwoRegistrationsOfOneOrganisation_TheNewestDetailsWinWhicheverIsMigratedFirst()
    {
        var older = NewApplication(ApplicationStatus.Started, Day1);
        older.CompanyRegisteredAddress = "Old address";
        var newer = NewApplication(ApplicationStatus.Started, Day2);
        newer.RegistrationId = "6512a0f0c0ffee0000000003";
        newer.RegistrationReference = "R27EX7654321P";
        newer.CompanyRegisteredAddress = "New address";
        await _applications.CreateAsync(older);
        await _applications.CreateAsync(newer);

        var first = await MigrateAsync(older);
        await MigrateAsync(newer);

        Assert.Equal(
            "New address",
            Assert
                .Single(await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations))
                .FormattedRegisteredAddress
        );
        Assert.Contains(first.Conflicts, c => c.Kind == MigrationConflictKind.SeededDetailsDiffer);
    }

    // The newer registration first: it creates the Organisation from the newest details, and the older one, migrated
    // second, only fills blanks and records that its own copy differs.
    [Fact]
    public async Task Migrate_TwoRegistrationsOfOneOrganisation_NewerFirst_KeepsTheNewestAndFillsBlanks()
    {
        var older = NewApplication(ApplicationStatus.Started, Day1);
        older.CompanyRegisteredAddress = "Old address";
        older.CompanyRegisterAddressPostcode = "LS1 1AA";
        var newer = NewApplication(ApplicationStatus.Started, Day2);
        newer.RegistrationId = "6512a0f0c0ffee0000000003";
        newer.RegistrationReference = "R27EX7654321P";
        newer.CompanyRegisteredAddress = "New address";
        await _applications.CreateAsync(older);
        await _applications.CreateAsync(newer);

        await MigrateAsync(newer);
        var second = await MigrateAsync(older);

        var organisation = Assert.Single(
            await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations)
        );
        Assert.Equal("New address", organisation.FormattedRegisteredAddress);
        Assert.Equal("LS1 1AA", organisation.RegisteredAddress?.Postcode);
        var conflict = Assert.Single(
            second.Conflicts,
            c => c.Kind == MigrationConflictKind.SeededDetailsDiffer
        );
        Assert.Equal([older.Id!.Value], conflict.ApplicationIds);
    }

    [Fact]
    public void WithDetailsOf_NeverOverwritesFirstApprovedAt()
    {
        var earliest = new DateTime(2018, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var current = new OverseasSiteEntity { FirstApprovedAt = earliest };

        var next = LegacySiteMapper.WithDetailsOf(current, ApprovedSite("2025-01-01T00:00:00Z"));

        Assert.Equal(earliest, next.FirstApprovedAt);
    }

    // The sync rebuilds the ORS from the application's copy of the site; ReEx's validFrom string goes with its date.
    [Fact]
    public void WithDetailsOf_KeepsReExsValidFromAsReceived()
    {
        var current = new OverseasSiteEntity();
        current.RecordFirstApproval(
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            FirstApprovalSource.ReEx,
            "2026-01-01"
        );

        var next = LegacySiteMapper.WithDetailsOf(current, ApprovedSite("2025-01-01T00:00:00Z"));

        Assert.Equal("2026-01-01", next.ReExValidFrom);
    }

    // A date approved here has no ReEx string.
    [Fact]
    public void RecordFirstApproval_ApprovedHere_HasNoReExValidFrom()
    {
        var site = new OverseasSiteEntity();

        site.RecordFirstApproval(
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            FirstApprovalSource.ThisService
        );

        Assert.Null(site.ReExValidFrom);
    }

    [Fact]
    public async Task Migrate_AnOperatorAddedSiteApprovedHere_UsesTheApprovalTime()
    {
        var application = NewApplication(
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Plant", isNew: true)
        );
        application.AccreditationReference = "A27EX2";
        application.CaseManagementStatusUpdatedAt = Day2;
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        var site = await CurrentSiteAsync("001");
        Assert.Equal(Day2, site.FirstApprovedAt);
        Assert.Equal(FirstApprovalSource.ThisService, site.FirstApprovalSource);
    }

    // A later seed can bring a site approved here back with a ReEx date. The ORS keeps its first date, from here, so it
    // serves no validFrom and the later copy's date is a difference to record.
    [Fact]
    public async Task Migrate_ASiteApprovedHereThatALaterCopyGivesAReExDate_RecordsADateConflict()
    {
        var approved = NewApplication(
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Plant", isNew: true)
        );
        approved.AccreditationReference = "A27EX2";
        approved.CaseManagementStatusUpdatedAt = Day2;
        await _applications.CreateAsync(approved);
        await MigrateAsync(approved);
        var later = NewApplication(
            ApplicationStatus.Started,
            Day2,
            ApprovedSite("2026-01-01T00:00:00Z")
        );
        later.Year = 2028;
        await _applications.CreateAsync(later);

        var result = await MigrateAsync(later);

        var conflict = Assert.Single(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.SiteApprovalDatesDiffer
        );
        Assert.Equal([later.Id!.Value], conflict.ApplicationIds);
        var site = await CurrentSiteAsync("001");
        Assert.Equal(Day2, site.FirstApprovedAt);
        Assert.Equal(FirstApprovalSource.ThisService, site.FirstApprovalSource);
    }

    // 3bb.44: a granted change request's date is served from its own Accreditation's entry, never from the ORS, so an
    // application migrated later is served no validFrom for the site, and a copy holding that date is a difference.
    [Fact]
    public async Task Migrate_ACopyHoldingTheDateAChangeRequestGrantGaveTheSite_RecordsADateConflict()
    {
        var granted = new DateTime(2026, 4, 30, 9, 15, 0, DateTimeKind.Utc);
        var ors = await SeededSiteAsync(await SeededRegistrationAsync());
        ors.RecordFirstApproval(granted, FirstApprovalSource.ChangeRequest);
        await _stores.OverseasSites.Versions.UpdateAsync(
            ors,
            ors.Version,
            new ChangeInfo { Reason = ChangeReason.ChangeRequestGranted },
            cancellationToken: Ct
        );
        var application = await ApplicationAsync(
            ApplicationStatus.Started,
            Day1,
            ApprovedSite(SiteApprovalDate.Format(granted)!)
        );

        var result = await MigrateAsync(application);

        var conflict = Assert.Single(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.SiteApprovalDatesDiffer
        );
        Assert.Equal([application.Id!.Value], conflict.ApplicationIds);
    }

    [Fact]
    public async Task Migrate_ASiteNeverApproved_HasNoFirstApprovedDate()
    {
        var application = await ApplicationAsync(
            ApplicationStatus.Started,
            Day1,
            Site(1, "001", "Plant", isNew: true)
        );

        await MigrateAsync(application);

        Assert.Null((await CurrentSiteAsync("001")).FirstApprovedAt);
    }

    private async Task<int?> OrganisationNumberAsync() =>
        Assert
            .Single(await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations))
            .OrganisationNumber;

    // What a seed writes: the Organisation, with no organisation number unless ReEx gave one.
    private Task SeededOrganisationAsync(int? organisationNumber) =>
        _factory
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .InsertOneAsync(
                new OrganisationEntity
                {
                    Id = ObjectId.GenerateNewId(),
                    ReExOrganisationId = ReExOrganisationId,
                    Name = "Acme Recycling Ltd",
                    OrganisationNumber = organisationNumber,
                },
                cancellationToken: Ct
            );

    [Fact]
    public async Task Migrate_NewOrganisation_TakesTheApplicationsOrganisationNumber()
    {
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.OrgId = 520458;
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        Assert.Equal(520458, await OrganisationNumberAsync());
    }

    [Fact]
    public async Task Migrate_SeededOrganisationWithoutANumber_IsFilledFromTheApplication()
    {
        await SeededOrganisationAsync(null);
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.OrgId = 520458;
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        Assert.Equal(520458, await OrganisationNumberAsync());
    }

    [Fact]
    public async Task Migrate_SeededOrganisationWithANumber_KeepsIt()
    {
        await SeededOrganisationAsync(520458);
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.OrgId = 999999;
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        Assert.Equal(520458, await OrganisationNumberAsync());
    }

    private async Task<RegistrationEntity> SeededRegistrationAsync(
        string number = "R27FROMREEX",
        params string[] previousNumbers
    ) =>
        await _stores.Registrations.Versions.InsertAsync(
            new RegistrationEntity
            {
                ReExRegistrationId = ReExRegistrationId,
                RegistrationNumber = number,
                PreviousRegistrationNumbers = [.. previousNumbers],
                Source = new EntitySource { System = SourceSystem.ReEx },
            },
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );

    private async Task<OverseasSiteEntity> SeededSiteAsync(
        RegistrationEntity registration,
        DateTime? firstApprovedAt = null
    ) =>
        await _stores.OverseasSites.Versions.InsertAsync(
            new OverseasSiteEntity
            {
                RegistrationId = registration.EntityId,
                OrsId = "001",
                FirstApprovedAt = firstApprovedAt,
                FirstApprovalSource = firstApprovedAt is null ? null : FirstApprovalSource.ReEx,
                SiteName = "ReEx Name",
                Status = OverseasSiteStatus.Active,
                Origin = SiteOrigin.ReEx,
            },
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );

    private static OverseasSiteModel Unselected(OverseasSiteModel site)
    {
        site.Selected = false;
        return site;
    }

    [Fact]
    public async Task ApprovedApplication_OnASiteTheSeedCreated_ItsDetailsWin()
    {
        var seeded = await SeededSiteAsync(await SeededRegistrationAsync());
        var application = await ApplicationAsync(
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Approved Name")
        );

        var result = await MigrateAsync(application);

        var site = await CurrentSiteAsync("001");
        Assert.Equal(seeded.EntityId, site.EntityId);
        Assert.Equal(2, site.Version);
        Assert.Equal("Approved Name", site.SiteName);
        Assert.Equal(OverseasSiteStatus.Active, site.Status);
        Assert.Equal(SiteOrigin.ReEx, site.Origin);
        Assert.Equal(ChangeReason.Migration, site.LastChange.Reason);
        Assert.Null(Assert.Single((await ApplicationSitesAsync(application))).ProposedChanges);
        Assert.DoesNotContain(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.OrsDetailsDiffer
        );
    }

    [Fact]
    public async Task TwoApprovedApplications_OnASiteTheSeedCreated_TheNewestWinsAndTheOtherLoses()
    {
        await SeededSiteAsync(await SeededRegistrationAsync());
        var older = await ApplicationForYearAsync(
            2026,
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Older Name")
        );
        var newer = await ApplicationForYearAsync(
            2027,
            ApplicationStatus.Approved,
            Day2,
            Site(1, "001", "Newer Name")
        );

        var result = await MigrateAsync(older);

        Assert.Equal("Newer Name", (await CurrentSiteAsync("001")).SiteName);
        var conflict = Assert.Single(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.OrsDetailsDiffer
        );
        Assert.Equal(newer.Id, conflict.WinnerApplicationId);
        Assert.Equal(older.Id, Assert.Single(conflict.ApplicationIds));
    }

    [Theory]
    [InlineData(ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Withdrawn)]
    [InlineData(ApplicationStatus.Submitted)]
    public async Task ApplicationThatDidNotAccredit_OnASiteTheSeedCreated_LeavesItsDetails(
        ApplicationStatus status
    )
    {
        await SeededSiteAsync(await SeededRegistrationAsync());
        var application = await ApplicationAsync(status, Day1, Site(1, "001", "Other Name"));

        await MigrateAsync(application);

        var site = await CurrentSiteAsync("001");
        Assert.Equal(1, site.Version);
        Assert.Equal("ReEx Name", site.SiteName);
    }

    [Fact]
    public async Task ApprovedApplicationThatDidNotSelect_ASiteTheSeedCreated_LeavesItsDetails()
    {
        await SeededSiteAsync(await SeededRegistrationAsync());
        var application = await ApplicationAsync(
            ApplicationStatus.Approved,
            Day1,
            Unselected(Site(1, "001", "Unselected Name"))
        );

        await MigrateAsync(application);

        var site = await CurrentSiteAsync("001");
        Assert.Equal(1, site.Version);
        Assert.Equal("ReEx Name", site.SiteName);
    }

    [Fact]
    public async Task InFlightApplication_NextToAnApprovedOne_ProposesAgainstTheApprovedDetails()
    {
        await SeededSiteAsync(await SeededRegistrationAsync());
        var approved = await ApplicationForYearAsync(
            2026,
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Approved Name")
        );
        var inFlight = await ApplicationForYearAsync(
            2027,
            ApplicationStatus.Started,
            Day2,
            Site(1, "001", "Edited Name")
        );

        await MigrateAsync(approved);

        Assert.Equal("Approved Name", (await CurrentSiteAsync("001")).SiteName);
        Assert.Equal(
            "Edited Name",
            Assert
                .Single((await ApplicationSitesAsync(inFlight)))
                .ProposedChanges!["siteName"]
                .AsString
        );
    }

    [Fact]
    public async Task OlderApprovedApplicationMigratedLater_DoesNotOverwriteANewerApproval()
    {
        await SeededSiteAsync(await SeededRegistrationAsync());
        var newer = await ApplicationForYearAsync(
            2027,
            ApplicationStatus.Approved,
            Day2,
            Site(1, "001", "Newer Name")
        );
        await MigrateAsync(newer);
        var versionAfterNewer = (await CurrentSiteAsync("001")).Version;
        var older = await ApplicationForYearAsync(
            2026,
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Older Name")
        );

        await MigrateAsync(older);

        var site = await CurrentSiteAsync("001");
        Assert.Equal(versionAfterNewer, site.Version);
        Assert.Equal("Newer Name", site.SiteName);
    }

    [Fact]
    public async Task ApprovedApplicationMigratedTwice_WritesTheSiteOnce()
    {
        await SeededSiteAsync(await SeededRegistrationAsync());
        var application = await ApplicationAsync(
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Approved Name")
        );
        await MigrateAsync(application);

        var second = await MigrateAsync(application);

        Assert.Equal(GroupMigrationOutcome.AlreadyMigrated, second.Outcome);
        Assert.Equal(2, (await CurrentSiteAsync("001")).Version);
    }

    [Fact]
    public async Task RegistrationTheSeedCreated_GainsTheApplicationsOlderNumbers()
    {
        var seeded = await SeededRegistrationAsync("R27FROMREEX", "R25KEPT");
        var older = NewApplication(ApplicationStatus.Approved, Day1);
        older.Year = 2026;
        older.RegistrationReference = "R26OTHER";
        older.PreviousRegistrationNumbers = ["R25KEPT", "R25REGENERATED"];
        await _applications.CreateAsync(older);
        var newer = NewApplication(ApplicationStatus.Started, Day2);
        newer.RegistrationReference = "R27FROMREEX";
        newer.PreviousRegistrationNumbers = ["R27FROMREEX"];
        await _applications.CreateAsync(newer);

        var result = await MigrateAsync(newer);

        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal(seeded.EntityId, registration.EntityId);
        Assert.Equal(2, registration.Version);
        Assert.Equal(ChangeReason.Migration, registration.LastChange.Reason);
        Assert.Equal("R27FROMREEX", registration.RegistrationNumber);
        Assert.Equal(3, registration.PreviousRegistrationNumbers.Count);
        Assert.Contains("R25KEPT", registration.PreviousRegistrationNumbers);
        Assert.Contains("R25REGENERATED", registration.PreviousRegistrationNumbers);
        Assert.Contains("R26OTHER", registration.PreviousRegistrationNumbers);
        Assert.Contains(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.RegistrationNumberDiffers
        );
    }

    // RA-763: an application backfilled before the domain model existed holds last year's accreditation number;
    // migrating it puts that number on the Registration, as the seed would have.
    [Fact]
    public async Task NewRegistration_TakesLastYearsAccreditationNumberFromTheApplications()
    {
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.LastYearsAccreditationNumber = LastYears("A26ER5000270063WO");
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        var held = Assert.Single(registration.AccreditationNumbers);
        Assert.Equal(2026, held.Year);
        Assert.Equal("A26ER5000270063WO", held.AccreditationNumber);
    }

    [Fact]
    public async Task RegistrationTheSeedCreated_WithoutLastYearsAccreditationNumber_GainsIt()
    {
        await SeededRegistrationAsync(RegistrationNumber);
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.LastYearsAccreditationNumber = LastYears("A26ER5000270063WO");
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal(2, registration.Version);
        Assert.Equal(ChangeReason.Migration, registration.LastChange.Reason);
        Assert.Equal(
            "A26ER5000270063WO",
            Assert.Single(registration.AccreditationNumbers).AccreditationNumber
        );
    }

    [Fact]
    public async Task RegistrationTheSeedCreated_KeepsTheAccreditationNumberItHoldsForTheYear()
    {
        var seeded = await SeededRegistrationAsync(RegistrationNumber);
        seeded.AccreditationNumbers = [new() { Year = 2026, AccreditationNumber = "A26FROMREEX" }];
        await _stores.Registrations.Versions.UpdateAsync(
            seeded,
            seeded.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.LastYearsAccreditationNumber = LastYears("A26FROMREGISTER");
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal(2, registration.Version);
        Assert.Equal(
            "A26FROMREEX",
            Assert.Single(registration.AccreditationNumbers).AccreditationNumber
        );
        var conflict = Assert.Single(
            await ConflictsAsync(),
            c => c.Kind == MigrationConflictKind.AccreditationNumberDiffers
        );
        Assert.Equal([application.Id!.Value], conflict.ApplicationIds);
        Assert.Null(conflict.WinnerApplicationId);
    }

    [Fact]
    public async Task ApplicationHoldingTheNumberTheRegistrationHolds_IsNotAConflict()
    {
        var seeded = await SeededRegistrationAsync(RegistrationNumber);
        seeded.AccreditationNumbers = [new() { Year = 2026, AccreditationNumber = "A26FROMREEX" }];
        await _stores.Registrations.Versions.UpdateAsync(
            seeded,
            seeded.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.LastYearsAccreditationNumber = LastYears("A26FROMREEX");
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        Assert.DoesNotContain(
            await ConflictsAsync(),
            c => c.Kind == MigrationConflictKind.AccreditationNumberDiffers
        );
    }

    // A new Registration takes the newest application's number; an older one holding another is the conflict.
    [Fact]
    public async Task NewRegistration_ApplicationsDisagreeingOnLastYearsAccreditationNumber_NewestWins()
    {
        var older = NewApplication(ApplicationStatus.Withdrawn, Day1);
        older.LastYearsAccreditationNumber = LastYears("A26OLDER");
        await _applications.CreateAsync(older);
        var newer = NewApplication(ApplicationStatus.Started, Day1.AddDays(1));
        newer.LastYearsAccreditationNumber = LastYears("A26NEWER");
        await _applications.CreateAsync(newer);

        await MigrateAsync(newer);

        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal(
            "A26NEWER",
            Assert.Single(registration.AccreditationNumbers).AccreditationNumber
        );
        var conflict = Assert.Single(
            await ConflictsAsync(),
            c => c.Kind == MigrationConflictKind.AccreditationNumberDiffers
        );
        Assert.Equal([older.Id!.Value], conflict.ApplicationIds);
        Assert.Equal(newer.Id, conflict.WinnerApplicationId);
    }

    [Fact]
    public async Task ApplicationsHoldingNoLastYearsAccreditationNumber_LeaveTheRegistrationsListEmpty()
    {
        var application = await ApplicationAsync(ApplicationStatus.Started, Day1);

        await MigrateAsync(application);

        Assert.Empty(
            Assert
                .Single(
                    await CurrentAsync<RegistrationEntity>(
                        DomainModelCollections.RegistrationVersions
                    )
                )
                .AccreditationNumbers
        );
    }

    private static AccreditationNumberForYearModel LastYears(string number) =>
        new() { Year = 2026, AccreditationNumber = number };

    [Fact]
    public async Task ApplicationHoldingANumberTheRegistrationAlreadyReplaced_IsNotAConflict()
    {
        await SeededRegistrationAsync("R27FROMREEX", "R26REPLACED", "R25REPLACED");
        var application = NewApplication(ApplicationStatus.Started, Day1);
        application.RegistrationReference = "R25REPLACED";
        application.PreviousRegistrationNumbers = ["R26REPLACED"];
        await _applications.CreateAsync(application);

        var result = await MigrateAsync(application);

        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal("R27FROMREEX", registration.RegistrationNumber);
        // Same numbers in the stored order, whatever order the application holds them in, so no new version.
        Assert.Equal(["R26REPLACED", "R25REPLACED"], registration.PreviousRegistrationNumbers);
        Assert.Equal(1, registration.Version);
        Assert.DoesNotContain(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.RegistrationNumberDiffers
        );
    }

    [Fact]
    public async Task ApplicationHoldingAnUnknownNumber_IsAConflictNamingNoWinner()
    {
        await SeededRegistrationAsync("R27FROMREEX", "R26REPLACED");
        var application = NewApplication(ApplicationStatus.Approved, Day1);
        application.RegistrationReference = "R26UNKNOWN";
        await _applications.CreateAsync(application);

        var result = await MigrateAsync(application);

        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal("R27FROMREEX", registration.RegistrationNumber);
        Assert.Contains("R26UNKNOWN", registration.PreviousRegistrationNumbers);
        var conflict = Assert.Single(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.RegistrationNumberDiffers
        );
        Assert.Equal(application.Id, Assert.Single(conflict.ApplicationIds));
        Assert.Null(conflict.WinnerApplicationId);
    }

    [Fact]
    public async Task RegistrationTheSeedCreated_WithNoOlderNumbers_GetsNoNewVersion()
    {
        await SeededRegistrationAsync(RegistrationNumber);
        var application = await ApplicationAsync(ApplicationStatus.Started, Day1);

        await MigrateAsync(application);

        var registration = Assert.Single(
            await AllAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal(1, registration.Version);
        Assert.Empty(registration.PreviousRegistrationNumbers);
    }

    [Fact]
    public async Task NewRegistration_TakesTheLosingCurrentNumbersAsPrevious()
    {
        var older = NewApplication(ApplicationStatus.Started, Day1);
        older.Year = 2026;
        older.RegistrationReference = "R26LOSER";
        older.PreviousRegistrationNumbers = ["R25REGENERATED"];
        await _applications.CreateAsync(older);
        var newer = NewApplication(ApplicationStatus.Started, Day2);
        newer.RegistrationReference = "R27WINNER";
        await _applications.CreateAsync(newer);

        await MigrateAsync(newer);

        var registration = Assert.Single(
            await CurrentAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal("R27WINNER", registration.RegistrationNumber);
        Assert.Equal(2, registration.PreviousRegistrationNumbers.Count);
        Assert.Contains("R26LOSER", registration.PreviousRegistrationNumbers);
        Assert.Contains("R25REGENERATED", registration.PreviousRegistrationNumbers);
    }

    // One live application per organisation, registration and year is the rule, but Seed only enforces it
    // best-effort (a read-then-create), so legacy data can break it. Such data is linked, never merged, and
    // listed as a defect (§6.3).
    [Fact]
    public async Task DuplicateLiveApplications_AreBothLinkedAndListedAsADefect()
    {
        var first = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day1,
            Site(1, "001", "Site One")
        );
        var second = await ApplicationAsync(
            ApplicationStatus.Submitted,
            Day2,
            Site(1, "001", "Site One")
        );

        var result = await MigrateAsync(first);

        var registration = Assert.Single(
            await AllAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal(registration.EntityId, (await CurrentApplicationAsync(first)).RegistrationId);
        Assert.Equal(registration.EntityId, (await CurrentApplicationAsync(second)).RegistrationId);
        var conflict = Assert.Single(
            result.Conflicts,
            c => c.Kind == MigrationConflictKind.DuplicateLiveApplications
        );
        Assert.Equal(
            new[] { first.Id!.Value, second.Id!.Value }.Order(),
            conflict.ApplicationIds.Order()
        );
    }

    [Fact]
    public async Task ApprovedApplication_OnlyItsSelectedSitesAreActivated()
    {
        // As live approval does: a site the approved application did not select is not accredited. One it added is
        // Discarded, and a registered one does not take its details over a newer application that holds it too.
        var approved = NewApplication(
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Approved Edit"),
            Site(2, "002", "Unselected Added", isNew: true),
            Site(3, "003", "Selected Added", isNew: true)
        );
        approved.OverseasSites!.Sites[0].Selected = false;
        approved.OverseasSites.Sites[1].Selected = false;
        approved.AccreditationReference = "A27EX1234567P";
        await _applications.CreateAsync(approved);
        await ApplicationForYearAsync(
            2028,
            ApplicationStatus.Started,
            Day2,
            Site(1, "001", "Newer Name")
        );

        await MigrateAsync(approved);

        Assert.Equal(OverseasSiteStatus.Discarded, (await CurrentSiteAsync("002")).Status);
        Assert.Equal(OverseasSiteStatus.Active, (await CurrentSiteAsync("003")).Status);
        var reEx = await CurrentSiteAsync("001");
        Assert.Equal(OverseasSiteStatus.Active, reEx.Status);
        Assert.Equal("Newer Name", reEx.SiteName);
    }

    [Fact]
    public async Task ApprovedApplication_GetsItsAccreditation()
    {
        var application = NewApplication(
            ApplicationStatus.Approved,
            Day1,
            Site(1, "001", "Site One")
        );
        application.AccreditationReference = "A27EX1234567P";
        application.Prns.PlannedTonnageBand = PlannedTonnageBand.UpTo5000;
        application.CaseManagementStatusUpdatedAt = Day2;
        await _applications.CreateAsync(application);

        await MigrateAsync(application);

        var accreditation = Assert.Single(
            await CurrentAsync<AccreditationEntity>(DomainModelCollections.AccreditationVersions)
        );
        Assert.Equal("A27EX1234567P", accreditation.AccreditationNumber);
        Assert.Equal(application.Id, accreditation.ApplicationId);
        Assert.Equal(2027, accreditation.Year);
        Assert.Equal(AccreditationStatus.Approved, accreditation.Status);
        Assert.Equal(TonnageBand.UpTo5000, accreditation.TonnageBand);
        Assert.Equal(Day2, accreditation.ApprovedAt);
        var site = await CurrentSiteAsync("001");
        Assert.Equal(
            site.EntityId,
            Assert.Single(accreditation.AccreditationOverseasSites).OverseasSiteId
        );
        Assert.Equal(
            accreditation.EntityId,
            (await CurrentApplicationAsync(application)).AsAccreditation().AccreditationId
        );
        Assert.Equal(
            accreditation.EntityId,
            (await LegacyAsync(application))!.AccreditationEntityId
        );
    }

    [Fact]
    public async Task LegacyDocumentWithInt32Enums_IsRead()
    {
        var application = NewApplication(
            ApplicationStatus.Started,
            Day1,
            Site(1, "001", "Site One")
        );
        var document = application.ToBsonDocument();
        document["applicationStatus"] = (int)ApplicationStatus.Started;
        document["prns"]["plannedTonnageBand"] = (int)PlannedTonnageBand.UpTo10000;
        await _factory
            .GetCollection<BsonDocument>("accreditationApplications")
            .InsertOneAsync(document, cancellationToken: Ct);

        await MigrateAsync(application);

        var version = await CurrentApplicationAsync(application);
        Assert.Equal(ApplicationStatus.Started, version.Status);
        Assert.Equal(TonnageBand.UpTo10000, version.AsAccreditation().Prns.PlannedTonnageBand);
    }

    [Fact]
    public async Task GroupOverTheTransactionLimit_FailsWithoutWriting()
    {
        var applications = Enumerable
            .Range(0, ApplicationGroupMigrator.MaxGroupSize + 1)
            .Select(_ => NewApplication(ApplicationStatus.Withdrawn, Day1))
            .ToList();
        await _factory
            .GetCollection<AccreditationApplicationModel>("accreditationApplications")
            .InsertManyAsync(applications, cancellationToken: Ct);

        var ex = await Assert.ThrowsAsync<ApplicationGroupTooLargeException>(() =>
            MigrateAsync(applications[0])
        );

        Assert.Equal(ReExRegistrationId, ex.ReExRegistrationId);
        Assert.Empty(
            await AllAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Empty(await AllAsync<ApplicationEntity>(DomainModelCollections.ApplicationVersions));
    }

    [Fact]
    public async Task TwoConcurrentFirstTouches_ProduceOneModel()
    {
        var first = await ApplicationAsync(
            ApplicationStatus.Withdrawn,
            Day1,
            Site(1, "001", "Site One"),
            Site(2, "002", "New Site", isNew: true, Interim(3, "001"))
        );
        var second = await ApplicationAsync(
            ApplicationStatus.Saved,
            Day3,
            Site(1, "001", "Site One")
        );

        var results = await Task.WhenAll(MigrateAsync(first), MigrateAsync(second));

        Assert.Single(results, r => r.Outcome == GroupMigrationOutcome.Migrated);
        Assert.Single(await AllAsync<OrganisationEntity>(DomainModelCollections.Organisations));
        Assert.Single(
            await AllAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
        Assert.Equal(
            2,
            (await AllAsync<OverseasSiteEntity>(DomainModelCollections.OverseasSiteVersions)).Count
        );
        Assert.Equal(
            2,
            (await AllAsync<ApplicationEntity>(DomainModelCollections.ApplicationVersions)).Count
        );
    }

    [Fact]
    public async Task UnknownApplication_IsNotFound()
    {
        var result = await MigrateAsync(ObjectId.GenerateNewId());

        Assert.Equal(GroupMigrationOutcome.ApplicationNotFound, result.Outcome);
        Assert.Empty(
            await AllAsync<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
        );
    }
}
