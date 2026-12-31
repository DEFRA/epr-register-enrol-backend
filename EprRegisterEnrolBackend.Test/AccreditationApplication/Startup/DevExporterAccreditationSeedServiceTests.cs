using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Organisation.Services;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.AccreditationApplication.Endpoints;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Startup;

// RA-425: the local stack's dedicated exporter (stub org 50018) has an Approved current-year
// accreditation with ORSs and interim sites, and an Approved registration version, so its material
// dashboard pages show content.
public sealed class DevExporterAccreditationSeedServiceTests : IDisposable
{
    private const string ExporterOrg = "50018";
    private static readonly string ExporterRegistration =
        DevExporterOrg.Manage.RegistrationId.ToString();

    private static readonly TestClock Clock2026 = new(
        new DateTime(2026, 11, 3, 9, 0, 0, DateTimeKind.Utc)
    );

    private readonly TestMongoDbClientFactory _mongo;
    private readonly string _databaseName;
    private readonly RegistrationVersionStore _registrations;
    private readonly OverseasSiteVersionStore _overseasSites;

    public DevExporterAccreditationSeedServiceTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("dev_exporter_seed");
        _mongo = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _registrations = new RegistrationVersionStore(() => null, _mongo, Clock2026);
        _overseasSites = new OverseasSiteVersionStore(() => null, _mongo, Clock2026);
    }

    public void Dispose() => _mongo.GetClient().DropDatabase(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DevExporterAccreditationSeedService CreateSut(
        IAccreditationApplicationPersistence persistence,
        TimeProvider? clock = null
    ) =>
        new(
            persistence,
            _registrations,
            _overseasSites,
            clock ?? Clock2026,
            new ConfigurationBuilder().Build(),
            NullLogger<DevExporterAccreditationSeedService>.Instance,
            new OrganisationPersistence(_mongo, NullLoggerFactory.Instance)
        );

    // RA-968: the Admin UI's registration search fails on a link to an organisation that does not exist.
    [Fact]
    public async Task SeedAsync_WritesEveryOrganisationItsRegistrationsLinkTo()
    {
        await SeedApplications();

        var database = _mongo.GetClient().GetDatabase(_databaseName);
        var organisations = await database
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .Find(Builders<OrganisationEntity>.Filter.Empty)
            .ToListAsync(Ct);
        var registrations = await _registrations.Versions.FindAllCurrentAsync(
            Builders<RegistrationEntity>.Filter.Empty,
            cancellationToken: Ct
        );
        registrations.Should().NotBeEmpty();
        organisations
            .Select(o => o.Id)
            .Should()
            .BeEquivalentTo(registrations.Select(r => r.OrganisationId).Distinct());
        var manage = organisations.Should().ContainSingle(o => o.ReExOrganisationId == ExporterOrg).Subject;
        manage.OrganisationNumber.Should().Be(50018);
        manage.Name.Should().Be("Manage Accreditation Test Ltd");
        manage.TradingName.Should().Be(DevExporterOrg.Manage.TradingName);
        manage.FormattedRegisteredAddress.Should().Be(DevExporterOrg.Manage.RegisteredAddress);
    }

    private static async Task<List<AccreditationApplicationModel>> ExporterApplications(
        FakeAccreditationApplicationPersistence persistence,
        string organisationId = ExporterOrg
    ) => (await persistence.GetByOrganisationAsync(organisationId)).ToList();

    private Task<RegistrationEntity?> ExporterRegistrationVersion() =>
        _registrations.FindCurrentByReExRegistrationIdAsync(ExporterRegistration, Ct);

    private async Task<List<AccreditationApplicationModel>> SeedApplications(
        TimeProvider? clock = null,
        string organisationId = ExporterOrg
    )
    {
        var persistence = new FakeAccreditationApplicationPersistence();
        await CreateSut(persistence, clock).SeedAsync(Ct);
        return await ExporterApplications(persistence, organisationId);
    }

    private async Task<AccreditationApplicationModel> SeedOnce(
        TimeProvider? clock = null,
        string organisationId = ExporterOrg
    ) =>
        (await SeedApplications(clock, organisationId))
            .Should()
            .ContainSingle(a => a.IsExporter)
            .Subject;

    private async Task<AccreditationApplicationModel> SeedReprocessor(TimeProvider? clock = null) =>
        (await SeedApplications(clock)).Should().ContainSingle(a => !a.IsExporter).Subject;

    private static OverseasSiteModel Ors(AccreditationApplicationModel application, string orsId) =>
        application.OverseasSites!.Sites.Single(s => s.OrsId == orsId);

    [Fact]
    public async Task SeedAsync_AddsAnApprovedPlasticExporterAccreditationForTheClocksYear()
    {
        var seeded = await SeedOnce();

        seeded.Id.Should().Be(ObjectId.Parse("a20260000000000000050018"));
        seeded.Year.Should().Be(2026);
        seeded.ApplicationStatus.Should().Be(ApplicationStatus.Approved);
        seeded.RegistrationId.Should().Be("aaa000000000000000050018");
        seeded.MaterialType.Should().Be(MaterialType.Plastic);
        seeded.IsExporter.Should().BeTrue();
        seeded.WasteProcessingType.Should().Be("exporter");
        seeded.OrganisationName.Should().Be("Manage Accreditation Test Ltd");
        seeded.AccreditationReference.Should().Be("A26EX0500180001PL");
        seeded.RegistrationReference.Should().Be("R26EX0500180001PL");
    }

    [Fact]
    public async Task SeedAsync_InALaterYear_SeedsThatYear()
    {
        var seeded = await SeedOnce(
            new TestClock(new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        );

        seeded.Year.Should().Be(2031);
        seeded.AccreditationReference.Should().Be("A31EX0500180001PL");
        seeded.RegistrationReference.Should().Be("R31EX0500180001PL");
    }

    [Fact]
    public async Task SeedAsync_SeedsThreeAccreditedSitesAndOneRegisteredOnly()
    {
        var seeded = await SeedOnce();

        var sites = seeded.OverseasSites!.Sites;
        sites.Where(s => s.Selected).Select(s => s.OrsId).Should().Equal("001", "002", "003");
        sites.Where(s => !s.Selected).Select(s => s.OrsId).Should().Equal("004");
        sites.Should().OnlyContain(s => !s.IsNewSite);
        sites.Should().OnlyContain(s => s.Country != null && s.AddressLine1 != null);
    }

    // RA-697: org 50018's glass reprocessor, the frontend stub's, so its manage dashboard and tonnage
    // change requests load against the real backend.
    [Fact]
    public async Task SeedAsync_AddsTheManageOrgsApprovedGlassReprocessorAccreditation()
    {
        var seeded = await SeedReprocessor();

        seeded.Id.Should().Be(ObjectId.Parse("b20260000000000000050018"));
        seeded.Year.Should().Be(2026);
        seeded.ApplicationStatus.Should().Be(ApplicationStatus.Approved);
        seeded.RegistrationId.Should().Be("bbb000000000000000050018");
        seeded.MaterialType.Should().Be(MaterialType.Glass);
        seeded.GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Remelt);
        seeded.IsExporter.Should().BeFalse();
        seeded.WasteProcessingType.Should().Be("reprocessor");
        seeded.OrganisationName.Should().Be("Manage Accreditation Test Ltd");
        seeded.SiteAddress.Should().Be("Unit 18, Furnace Lane, Doncaster, DN4 5HT");
        seeded.AccreditationReference.Should().Be("A26ER0500180002GR");
        seeded.RegistrationReference.Should().Be("R26ER0500180002GR");
        seeded.OverseasSites.Should().BeNull();

        var registration = await _registrations.FindCurrentByReExRegistrationIdAsync(
            "bbb000000000000000050018",
            Ct
        );
        registration!.Status.Should().Be(RegistrationStatus.Approved);
        registration.WasteProcessingType.Should().Be(WasteProcessingKind.Reprocessor);
        registration.Material.Should().Be(MaterialType.Glass);
        registration.GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Remelt);
        registration.RegistrationNumber.Should().Be("R26ER0500180002GR");
        registration.EntityId.Should().NotBe((await ExporterRegistrationVersion())!.EntityId);
    }

    [Fact]
    public async Task SeedAsync_InALaterYear_SeedsTheReprocessorForThatYear()
    {
        var seeded = await SeedReprocessor(
            new TestClock(new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        );

        seeded.Id.Should().Be(ObjectId.Parse("b20310000000000000050018"));
        seeded.AccreditationReference.Should().Be("A31ER0500180002GR");
    }

    // RA-697: org 50020, an Approved exporter with no change requests, for the empty states.
    [Fact]
    public async Task SeedAsync_SeedsTheNoChangeRequestsExporterForTheClocksYear()
    {
        var seeded = await SeedOnce(organisationId: "50020");

        seeded.Id.Should().Be(ObjectId.Parse("a20260000000000000050020"));
        seeded.ApplicationStatus.Should().Be(ApplicationStatus.Approved);
        seeded.RegistrationId.Should().Be("aaa000000000000000050020");
        seeded.MaterialType.Should().Be(MaterialType.Plastic);
        seeded.OrganisationName.Should().Be("No Change Requests Ltd");
        seeded.AccreditationReference.Should().Be("A26EX0500200001PL");
        seeded.OverseasSites!.Sites.Select(s => (s.OrsId, s.Selected))
            .Should()
            .Equal(("001", true), ("002", false));
        var registration = await _registrations.FindCurrentByReExRegistrationIdAsync(
            "aaa000000000000000050020",
            Ct
        );
        registration!.Status.Should().Be(RegistrationStatus.Approved);
    }

    // RA-497 AC18: every seeded Approved current-year accreditation has a band, so a fresh stack can upgrade any of
    // them with no Mongo edit, and they are mixed across orgs. Org 50047 is on the lowest band and 50048 on the top
    // band (no e2e spec uses either); mgmt-tests' org 50020 and fe-tests' 50045 start on the lowest band and fe-tests'
    // 50046 on "Up to 5,000 tonnes". Org 50018's exporter and reprocessor are on "Up to 5,000 tonnes", where their
    // seeded granted upgrades (DevChangeRequestSeedService) left them.
    [Theory]
    [InlineData("50018", PlannedTonnageBand.UpTo5000)]
    [InlineData("50019", PlannedTonnageBand.UpTo500)]
    [InlineData("50020", PlannedTonnageBand.UpTo500)]
    [InlineData("50045", PlannedTonnageBand.UpTo500)]
    [InlineData("50046", PlannedTonnageBand.UpTo5000)]
    [InlineData("50047", PlannedTonnageBand.UpTo500)]
    [InlineData("50048", PlannedTonnageBand.Over10000)]
    public async Task SeedAsync_GivesTheTonnageUpgradeOrgsApprovedAccreditationItsBand(
        string organisationId,
        PlannedTonnageBand band
    )
    {
        var seeded = await SeedOnce(organisationId: organisationId);

        seeded.Year.Should().Be(2026);
        seeded.ApplicationStatus.Should().Be(ApplicationStatus.Approved);
        seeded.Prns.PlannedTonnageBand.Should().Be(band);
        // The domain model's Accreditation takes it from here when the application is migrated.
        TonnageBandConversion.FromLegacy(seeded.Prns.PlannedTonnageBand).Should().NotBeNull();
    }

    [Fact]
    public async Task SeedAsync_GivesTheManageOrgsReprocessorTheBandItsGrantedUpgradeLeft()
    {
        var seeded = await SeedReprocessor();

        seeded.Prns.PlannedTonnageBand.Should().Be(PlannedTonnageBand.UpTo5000);
    }

    [Fact]
    public async Task SeedAsync_GivesEveryApprovedCurrentYearAccreditationAMixOfBandsAndOnly50048TheTopBand()
    {
        var persistence = new FakeAccreditationApplicationPersistence();
        await CreateSut(persistence).SeedAsync(Ct);

        var current = new List<AccreditationApplicationModel>();
        foreach (var org in DevExporterOrg.All)
            current.AddRange(
                (await ExporterApplications(persistence, org.OrganisationId)).Where(a =>
                    a.Year == 2026 && a.ApplicationStatus == ApplicationStatus.Approved
                )
            );

        current.Should().NotBeEmpty();
        current.Should().Contain(a => !a.IsExporter);
        current.Should().OnlyContain(a => a.Prns != null && a.Prns.PlannedTonnageBand != null);
        current.Where(a => a.Prns.PlannedTonnageBand == PlannedTonnageBand.Over10000)
            .Select(a => a.OrganisationId)
            .Should()
            .Equal("50048");
        current.Select(a => a.Prns.PlannedTonnageBand)
            .Distinct()
            .Should()
            .BeEquivalentTo(
                [
                    PlannedTonnageBand.UpTo500,
                    PlannedTonnageBand.UpTo5000,
                    PlannedTonnageBand.UpTo10000,
                    PlannedTonnageBand.Over10000,
                ]
            );
    }

    // RA-812: org 50050, whose ORS 001 is seeded as its granted withdrawal left it and whose ORS 002's withdrawal
    // was refused.
    [Fact]
    public async Task SeedAsync_SeedsTheWithdrawnOrsExporterWithOneOrsWithdrawnAndOneAccredited()
    {
        var seeded = await SeedOnce(organisationId: "50050");

        seeded.ApplicationStatus.Should().Be(ApplicationStatus.Approved);
        seeded.RegistrationId.Should().Be("aaa000000000000000050050");
        seeded.OrganisationName.Should().Be("Withdrawn Sites Exports Ltd");
        var withdrawn = Ors(seeded, "001");
        withdrawn.Selected.Should().BeFalse();
        withdrawn.ValidFrom.Should().NotBeNull();
        withdrawn.ValidTo.Should().Be(SiteApprovalDate.Format(new DateTime(2026, 9, 30, 0, 0, 0, DateTimeKind.Utc)));
        withdrawn.BesEvidence.Should().BeNull();
        withdrawn.InterimSites.Should().ContainSingle().Which.RemovedAt.Should().BeNull();
        var accredited = Ors(seeded, "002");
        accredited.Selected.Should().BeTrue();
        accredited.ValidTo.Should().BeNull();
    }

    // RA-932: org 50051, a Scotland (SEPA) exporter for fe-tests' resume-to-pay spec: one accredited ORS and three
    // registered ones, each of which costs a charge to add.
    [Fact]
    public async Task SeedAsync_SeedsTheResumePayScotlandExporterInScotlandWithOneAccreditedAndThreeRegisteredOrss()
    {
        var seeded = await SeedOnce(organisationId: "50051");

        seeded.Id.Should().Be(ObjectId.Parse("a20260000000000000050051"));
        seeded.ApplicationStatus.Should().Be(ApplicationStatus.Approved);
        seeded.OrganisationName.Should().Be("Resume Pay Scotland Ltd");
        seeded.Nation.Should().Be(Nation.Scotland);
        seeded.MaterialType.Should().Be(MaterialType.Plastic);
        seeded.RegistrationId.Should().Be("aaa000000000000000050051");
        seeded.RegistrationReference.Should().Be("R26SX0500510001PL");
        seeded.AccreditationReference.Should().Be("A26SX0500510001PL");
        seeded.OverseasSites!.Sites.Select(s => (s.SiteId, s.OrsId, s.SiteName, s.Selected))
            .Should()
            .Equal(
                (905101, "001", "Resume Site 01 (France)", true),
                (905102, "002", "Resume Site 02 (Germany)", false),
                (905103, "003", "Resume Site 03 (Spain)", false),
                (905104, "004", "Resume Site 04 (Italy)", false)
            );
        seeded.OverseasSites.Sites.Should().OnlyContain(s => s.IsEu == true && s.IsOecd == true);
    }

    // RA-935: org 50018's ORS 003 is as a Re/Ex import leaves an approved ORS: no recycling operations or Basel codes,
    // which an update of it must add.
    [Fact]
    public async Task SeedAsync_LeavesTheManageOrgsOrs003WithoutRecyclingOperationsOrBaselCodes()
    {
        var seeded = await SeedOnce();

        var berlin = Ors(seeded, "003");
        berlin.Selected.Should().BeTrue();
        berlin.OperationCodes.Should().BeEmpty();
        ChangeRequestRules.HeldBaselCodes(berlin).Should().BeEmpty();
    }

    // RA-935: org 50052, a steel exporter whose approved ORSs lack answers an update must add: ORS 001 only the
    // conditions of export, ORS 002 its recycling operations and Basel codes as well.
    [Fact]
    public async Task SeedAsync_SeedsTheSteelExporterWithApprovedOrssLackingAnswers()
    {
        var seeded = await SeedOnce(organisationId: "50052");

        seeded.ApplicationStatus.Should().Be(ApplicationStatus.Approved);
        seeded.MaterialType.Should().Be(MaterialType.Steel);
        seeded.RegistrationReference.Should().Be("R26EX0500520001ST");
        seeded.AccreditationReference.Should().Be("A26EX0500520001ST");
        seeded.OverseasSites!.Sites.Should().OnlyContain(s => s.Selected && s.IsEu == true && s.IsOecd == true);
        UpdateOverseasSiteRules.AddableFields(Ors(seeded, "001"), MaterialType.Steel)
            .Should()
            .Equal(ChangeRequestRules.ConditionsOfExport);
        UpdateOverseasSiteRules.AddableFields(Ors(seeded, "002"), MaterialType.Steel)
            .Should()
            .Equal(ChangeRequestRules.OperationCodes, ChangeRequestRules.BaselCodes, ChangeRequestRules.ConditionsOfExport);
    }

    // RA-495: the registered ORS already holds Clean BES evidence, which the add-ORS journey lists read-only.
    [Fact]
    public async Task SeedAsync_GivesTheNoChangeRequestsExportersRegisteredOrsBesEvidence()
    {
        var seeded = await SeedOnce(organisationId: "50020");

        var ghent = seeded.OverseasSites!.Sites.Single(s => s.OrsId == "002");
        ghent.IsEu.Should().BeFalse();
        ghent.BesEvidence!.BesEvidenceUploads.Select(f => (f.Filename, f.ScanStatus))
            .Should()
            .Equal(("ghent-bes-certificate.pdf", "Clean"), ("ghent-bes-audit-report.pdf", "Clean"));
        seeded.OverseasSites.Sites.Single(s => s.OrsId == "001").BesEvidence.Should().BeNull();
    }

    // RA-697: org 50021, an Approved exporter registration with no accreditation in any year, for the
    // registration-only manage pages.
    [Fact]
    public async Task SeedAsync_GivesTheRegistrationOnlyExporterAnApprovedRegistrationAndNoAccreditation()
    {
        (await SeedApplications(organisationId: "50021")).Should().BeEmpty();

        var registration = await _registrations.FindCurrentByReExRegistrationIdAsync(
            "aaa000000000000000050021",
            Ct
        );
        registration!.Status.Should().Be(RegistrationStatus.Approved);
        registration.WasteProcessingType.Should().Be(WasteProcessingKind.Exporter);
        registration.Material.Should().Be(MaterialType.Plastic);
        registration.RegistrationNumber.Should().Be("R26EX0500210001PL");
        registration.EntityId.Should().Be(ObjectId.Parse("0e0000000000000000050021"));
    }

    // RA-697 task 011: org 50021's registered ORSs, which its registration-only change requests view lists.
    [Fact]
    public async Task SeedAsync_GivesTheRegistrationOnlyExporterFourActiveOrsRecordsWithInterimSites()
    {
        await SeedApplications(organisationId: "50021");
        var registration = await _registrations.FindCurrentByReExRegistrationIdAsync(
            "aaa000000000000000050021",
            Ct
        );

        var sites = await _overseasSites.FindActiveByRegistrationAsync(registration!.EntityId, Ct);

        sites.OrderBy(s => s.OrsId)
            .Select(s => (s.OrsId, s.SiteName, s.Country, s.InterimSites.Count))
            .Should()
            .Equal(
                ("001", "Porto Plasticos Lda", "Portugal", 2),
                ("002", "Milano Riciclo SpA", "Italy", 1),
                ("003", "Penang Polymers Sdn Bhd", "Malaysia", 0),
                ("004", "Jakarta Daur Ulang PT", "Indonesia", 0)
            );
        sites.Should().OnlyContain(s => s.Status == OverseasSiteStatus.Active);
        sites.SelectMany(s => s.InterimSites).Should().OnlyContain(i => i.Status == InterimSiteStatus.Active);
        sites.SelectMany(s => s.InterimSites).Select(i => i.SiteNumber).Should().OnlyHaveUniqueItems();
        sites.Should().OnlyContain(s => s.Contact != null && s.Coordinates != null && s.OperationCodes.Count > 0);
    }

    [Fact]
    public async Task SeedAsync_RunTwice_SeedsTheRegistrationOnlyExportersOrsRecordsOnce()
    {
        await SeedApplications(organisationId: "50021");
        await SeedApplications(organisationId: "50021");
        var registration = await _registrations.FindCurrentByReExRegistrationIdAsync(
            "aaa000000000000000050021",
            Ct
        );

        (await _overseasSites.FindActiveByRegistrationAsync(registration!.EntityId, Ct))
            .Should()
            .HaveCount(4);
    }

    // RA-697: org 50022, registered with no accreditation and no ORSs, for the overseas-sites page's empty tabs.
    [Fact]
    public async Task SeedAsync_GivesTheNoOverseasSitesExporterAnApprovedRegistrationWithNoAccreditationOrOrsRecords()
    {
        (await SeedApplications(organisationId: "50022")).Should().BeEmpty();

        var registration = await _registrations.FindCurrentByReExRegistrationIdAsync(
            "aaa000000000000000050022",
            Ct
        );
        registration!.Status.Should().Be(RegistrationStatus.Approved);
        registration.WasteProcessingType.Should().Be(WasteProcessingKind.Exporter);
        (await _overseasSites.FindActiveByRegistrationAsync(registration.EntityId, Ct)).Should().BeEmpty();

        var org = await new FakeOrganisationPersistence(Clock2026, includeDevExporters: true).GetByOrgIdAsync(50022);
        org!.CompanyDetails!.Name.Should().Be("No Overseas Sites Exports Ltd");
        org.Registrations!.Should().ContainSingle().Which.Id.ToString().Should().Be(registration.ReExRegistrationId);
    }

    private async Task<List<OverseasSiteEntity>> ActiveOrsRecords(DevExporterOrg org)
    {
        var registration = await _registrations.FindCurrentByReExRegistrationIdAsync(
            org.RegistrationId.ToString(),
            Ct
        );
        return [.. (await _overseasSites.FindActiveByRegistrationAsync(registration!.EntityId, Ct)).OrderBy(s => s.OrsId)];
    }

    // RA-000: the manage page gives every registered ORS a Change link, and the update page finds the ORS among the
    // registration's records, so each accredited org's registration holds a record for each of them, as a ReEx import
    // leaves them; and none for an accredited ORS or one never registered.
    [Fact]
    public async Task SeedAsync_GivesEveryAccreditedExportersRegisteredOrssActiveOrsRecords()
    {
        var persistence = new FakeAccreditationApplicationPersistence();
        await CreateSut(persistence).SeedAsync(Ct);

        foreach (var org in DevExporterOrg.All)
        {
            var current = (await persistence.GetByOrganisationAsync(org.OrganisationId))
                .SingleOrDefault(a => a.IsExporter && a.Year == 2026 && a.ApplicationStatus == ApplicationStatus.Approved);
            if (current is null)
                continue;
            var registered = current.OverseasSites!.Sites
                .Where(s => !s.Selected && !s.IsNewSite)
                .Select(s => s.OrsId)
                .Order();

            (await ActiveOrsRecords(org))
                .Select(s => s.OrsId)
                .Should()
                .Equal(registered, $"org {org.OrgId}'s registered ORSs each need a registration record");
        }
    }

    // RA-000: org 50019's registered ORSs as its accreditation lists them, the fields Delhi and Izmir lack included,
    // so the RA-492 add journey and the RA-683 update page see the same ORS.
    [Fact]
    public async Task SeedAsync_GivesTheInYearChangeExportersRegisteredOrssRecordsMatchingItsAccreditation()
    {
        await SeedApplications(organisationId: "50019");

        var records = await ActiveOrsRecords(DevExporterOrg.InYearChange);

        records.Select(s => (s.OrsId, s.SiteName, s.Country, s.Coordinates, string.Join(",", s.OperationCodes), s.ConditionsOfExport))
            .Should()
            .Equal(
                ("005", "Lyon Plastiques SA", "France", "45.7640, 4.8357", "R3", true),
                ("006", "Delhi Polymers Pvt", "India", null, "", null),
                ("007", "Izmir Recycling AS", "Turkey", "38.4237, 27.1428", "", null),
                ("009", "Rotterdam Recycling BV", "Netherlands", "51.9244, 4.4777", "R3", true)
            );
        records.Should().OnlyContain(s => s.Origin == SiteOrigin.ReEx && s.Contact != null);
        records.Select(s => s.EntityId.ToString())
            .Should()
            .Equal(
                "0f0000000000000050019005",
                "0f0000000000000050019006",
                "0f0000000000000050019007",
                "0f0000000000000050019009"
            );
        records.Single(s => s.OrsId == "009").InterimSites.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { SiteNumber = "001", SiteName = "Antwerp Transfer Hub", Status = InterimSiteStatus.Active });
    }

    // RA-683: org 50025 keeps its own two records, with no interim sites, as before.
    [Fact]
    public async Task SeedAsync_GivesTheInYearUpdateExporterItsTwoRegisteredOrsRecords()
    {
        await SeedApplications(organisationId: "50025");

        var records = await ActiveOrsRecords(DevExporterOrg.InYearUpdate);

        records.Select(s => (s.OrsId, s.SiteName, s.InterimSites.Count))
            .Should()
            .Equal(("004", "Ghent Recycling NV", 0), ("005", "Vienna Recycling GmbH", 0));
    }

    [Fact]
    public async Task SeedAsync_RunTwice_SeedsTheAccreditedExportersOrsRecordsOnce()
    {
        await SeedApplications(organisationId: "50019");
        await SeedApplications(organisationId: "50019");

        (await ActiveOrsRecords(DevExporterOrg.InYearChange)).Should().HaveCount(4);
    }

    // Guards drift: the stub ReEx registry's org 50021 is the registration the seed writes.
    [Fact]
    public async Task StubOrganisationStore_MatchesTheSeededRegistrationOnlyExporter()
    {
        await SeedApplications(organisationId: "50021");
        var seeded = await _registrations.FindCurrentByReExRegistrationIdAsync(
            "aaa000000000000000050021",
            Ct
        );
        var org = await new FakeOrganisationPersistence(
            Clock2026,
            includeDevExporters: true
        ).GetByOrgIdAsync(50021);

        org!.CompanyDetails!.Name.Should().Be("Registration Only Exports Ltd");
        org.CompanyDetails.TradingName.Should().Be("Registration Only Exports");
        org.CompanyDetails.RegistrationNumber.Should().Be(seeded!.RegistrationNumber);
        org.WasteProcessingTypes.Should().Equal("exporter");
        var registration = org.Registrations!.Should().ContainSingle().Subject;
        registration.Id.ToString().Should().Be(seeded.ReExRegistrationId);
        registration.Material.Should().Be("plastic");
        registration.WasteProcessingType.Should().Be("exporter");
    }

    // RA-492: org 50019, for the in-year "add a registered ORS to your accreditation" journey.
    [Fact]
    public async Task SeedAsync_SeedsTheInYearChangeExporterForTheClocksYear()
    {
        var seeded = await SeedOnce(organisationId: "50019");

        seeded.Id.Should().Be(ObjectId.Parse("a20260000000000000050019"));
        seeded.Year.Should().Be(2026);
        seeded.ApplicationStatus.Should().Be(ApplicationStatus.Approved);
        seeded.RegistrationId.Should().Be("aaa000000000000000050019");
        seeded.MaterialType.Should().Be(MaterialType.Plastic);
        seeded.IsExporter.Should().BeTrue();
        seeded.OrganisationName.Should().Be("In-Year Change Exports Ltd");
        seeded.AccreditationReference.Should().Be("A26EX0500190001PL");
        seeded.RegistrationReference.Should().Be("R26EX0500190001PL");
        var registration = await _registrations.FindCurrentByReExRegistrationIdAsync(
            "aaa000000000000000050019",
            Ct
        );
        registration!.Status.Should().Be(RegistrationStatus.Approved);
        registration.RegistrationNumber.Should().Be("R26EX0500190001PL");
    }

    [Fact]
    public async Task SeedAsync_InYearChangeExporterHasOneAccreditedFourRegisteredOnlyAndOneNeverRegisteredOrs()
    {
        var seeded = await SeedOnce(organisationId: "50019");
        var sites = seeded.OverseasSites!.Sites;

        // The Registered tab lists them in this order: the two complete ones first.
        sites.Select(s => (s.SiteId, s.OrsId, s.SiteName, s.Country, s.Selected))
            .Should()
            .Equal(
                (901901, "001", "Hamburg Kunststoff GmbH", "Germany", true),
                (901910, "005", "Lyon Plastiques SA", "France", false),
                (901914, "009", "Rotterdam Recycling BV", "Netherlands", false),
                (901911, "006", "Delhi Polymers Pvt", "India", false),
                (901912, "007", "Izmir Recycling AS", "Turkey", false),
                (901913, "008", "Valencia Reciclaje SL", "Spain", false)
            );
        sites.Select(s => (s.Coordinates, string.Join(",", s.OperationCodes), s.ConditionsOfExport, s.IsEu, s.IsOecd))
            .Should()
            .Equal(
                ("53.5511, 9.9937", "R3", true, true, true),
                ("45.7640, 4.8357", "R3", true, true, true),
                ("51.9244, 4.4777", "R3", true, true, true),
                (null, "", null, false, false),
                ("38.4237, 27.1428", "", null, false, true),
                ("39.4699, -0.3763", "R3", true, true, true)
            );
        // Added by the operator and deselected: never registered, so on neither tab.
        sites.Where(s => s.IsNewSite).Select(s => s.SiteId).Should().Equal(901913);
        sites[0].ValidFrom.Should().Be("2026-01-01T00:00:00Z");
        sites.Should().OnlyContain(s => s.ContactName != null);
        // RA-667: India has no Basel/OECD code or rejected-loads arrangements, which RA-492 asks for.
        sites.Where(s => s.Code1 is null && s.RepatriatedLoads is null).Select(s => s.SiteId).Should().Equal(901911);
        // RA-739: Rotterdam has one interim site, so Case Management's Application summary shows the section.
        sites.Where(s => s.InterimSites.Count > 0).Select(s => s.SiteId).Should().Equal(901914);
        var rotterdam = sites.Single(s => s.SiteId == 901914);
        rotterdam.InterimSites.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { SiteId = 901915, SiteNumber = "001", SiteName = "Antwerp Transfer Hub", Country = "Belgium", RemovedAt = (DateTime?)null });
        rotterdam.InterimSite!.SiteId.Should().Be(901915);
    }

    private static List<(int SiteId, string? OrsId)> Accredited(AccreditationApplicationModel application) =>
        [.. application.OverseasSites!.Sites.Where(s => s.Selected).Select(s => (s.SiteId, s.OrsId))];

    private static List<(int SiteId, string? OrsId)> Registered(AccreditationApplicationModel application) =>
        [.. application.OverseasSites!.Sites.Where(s => !s.Selected && !s.IsNewSite).Select(s => (s.SiteId, s.OrsId))];

    // <paramref name="count"/> sites, ids and ORS ids counting up together.
    private static IEnumerable<(int SiteId, string? OrsId)> Block(int firstSiteId, int firstOrs, int count) =>
        Enumerable
            .Range(0, count)
            .Select(i =>
                (firstSiteId + i, (string?)(firstOrs + i).ToString("D3", System.Globalization.CultureInfo.InvariantCulture))
            );

    // RA-934: org 50044 keeps the ORSs fe-tests' payment journeys use (accredited 904401, registered 904402 to 904421,
    // ORS 001 to 021) and gains a block of 153 registered ones (910001 to 910153, ORS 022 to 174) to go over the limit.
    [Fact]
    public async Task SeedAsync_PaymentJourneysExporterKeepsItsSitesAndHasA153SiteOverLimitBlock()
    {
        var seeded = await SeedOnce(organisationId: "50044");

        Accredited(seeded).Should().Equal((904401, "001"));
        Registered(seeded)
            .Should()
            .Equal([.. Block(904402, 2, 20), .. Block(910001, 22, DevExporterOrg.OverCardLimitSites)]);
    }

    // RA-934: org 50043 keeps its sixteen registered ORSs (904302 to 904317, ORS 002 to 017) and gains 137 more
    // (911001 to 911137, ORS 018 to 154), so adding all 153 is over the card limit.
    [Fact]
    public async Task SeedAsync_OverCardLimitExporterHas153RegisteredOrss()
    {
        var seeded = await SeedOnce(organisationId: "50043");

        Accredited(seeded).Should().Equal((904301, "001"));
        Registered(seeded)
            .Should()
            .HaveCount(DevExporterOrg.OverCardLimitSites)
            .And.Equal([.. Block(904302, 2, 16), .. Block(911001, 18, DevExporterOrg.OverCardLimitExtraSites)]);
    }

    // RA-934: scenario org 50035 ("Pay Test F Over Limit") has one accredited ORS (912001) and 153 registered ones
    // (912002 to 912154, ORS 002 to 154), which the umbrella repo's payment-test-data.sh submits.
    [Fact]
    public async Task SeedAsync_OverLimitPaymentScenarioHas153RegisteredOrss()
    {
        var seeded = await SeedOnce(organisationId: "50035");

        Accredited(seeded).Should().Equal((912001, "001"));
        Registered(seeded).Should().Equal(Block(912002, 2, DevExporterOrg.OverCardLimitSites));
    }

    // RA-934: the over-limit blocks sit outside the orgs' own blocks of 100, so no two orgs share a site id.
    [Fact]
    public async Task SeedAsync_GivesNoTwoExportersTheSameSiteId()
    {
        var persistence = new FakeAccreditationApplicationPersistence();
        await CreateSut(persistence).SeedAsync(Ct);

        var siteIds = new List<int>();
        foreach (var org in DevExporterOrg.All)
            siteIds.AddRange(
                (await persistence.GetByOrganisationAsync(org.OrganisationId))
                    .Where(a => a.IsExporter && a.Year == 2026)
                    .SelectMany(a => a.OverseasSites?.Sites ?? [])
                    .Select(s => s.SiteId)
                    .Distinct()
            );

        siteIds.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task SeedAsync_InterimSitesIncludeARemovedOneAndOneSiteServingTwoOrss()
    {
        var seeded = await SeedOnce();

        var ors001 = Ors(seeded, "001").InterimSites;
        ors001.Select(i => i.SiteName)
            .Should()
            .Equal("Calais Storage SARL", "Antwerp Transfer Hub", "Old Depot GmbH");
        ors001.Single(i => i.SiteName == "Old Depot GmbH").RemovedAt.Should().NotBeNull();
        ors001.Where(i => i.SiteName != "Old Depot GmbH")
            .Should()
            .OnlyContain(i => i.RemovedAt == null);

        var antwerp = ors001.Single(i => i.SiteName == "Antwerp Transfer Hub");
        var ors002 = Ors(seeded, "002").InterimSites.Should().ContainSingle().Subject;
        ors002.SiteName.Should().Be(antwerp.SiteName);
        ors002.RemovedAt.Should().BeNull();

        Ors(seeded, "003").InterimSites.Should().BeEmpty();
    }

    // RA-667 po9.16: org 50025's registered ORS 005 (Vienna) has an interim site, so adding a registered ORS with one
    // (RA-492) can be tried locally. Its id and number follow the org's others.
    [Fact]
    public async Task SeedAsync_InYearUpdateExportersRegisteredViennaHasAnInterimSite()
    {
        var seeded = await SeedOnce(organisationId: "50025");
        var sites = seeded.OverseasSites!.Sites;

        sites.Where(s => !s.Selected && s.InterimSites.Count > 0).Select(s => s.SiteId).Should().Equal(902505);
        var vienna = sites.Single(s => s.SiteId == 902505);
        vienna.InterimSites.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { SiteId = 902514, SiteNumber = "003", SiteName = "Graz Transfer Hub", Country = "Austria", RemovedAt = (DateTime?)null });
        vienna.InterimSite!.SiteId.Should().Be(902514);
        sites.SelectMany(s => s.InterimSites).Select(i => i.SiteNumber).Should().OnlyHaveUniqueItems();
    }

    // The overseas-sites page must hide a registered-only ORS's interim sites, so the seed gives it one.
    [Fact]
    public async Task SeedAsync_RegisteredOnlyOrsHasAnInterimSite()
    {
        var seeded = await SeedOnce();

        var ors004 = Ors(seeded, "004");
        ors004.Selected.Should().BeFalse();
        ors004.InterimSites.Should().ContainSingle().Which.RemovedAt.Should().BeNull();
    }

    // Interim site ids key the edit routes and test ids, and numbers are unique within an application.
    [Fact]
    public async Task SeedAsync_InterimSiteIdsAndNumbersAreUnique()
    {
        var seeded = await SeedOnce();

        var interimSites = seeded.OverseasSites!.Sites.SelectMany(s => s.InterimSites).ToList();
        interimSites.Select(i => i.SiteId).Should().OnlyHaveUniqueItems();
        interimSites.Select(i => i.SiteNumber).Should().OnlyHaveUniqueItems();
    }

    // The legacy single-interim-site mirror must never point at a withdrawn site.
    [Fact]
    public async Task SeedAsync_InterimSiteMirrorIsTheFirstActiveSite()
    {
        var seeded = await SeedOnce();

        Ors(seeded, "001").InterimSite!.SiteName.Should().Be("Calais Storage SARL");
        Ors(seeded, "003").InterimSite.Should().BeNull();
    }

    [Fact]
    public async Task SeedAsync_RunTwice_SeedsOnlyOnce()
    {
        var persistence = new FakeAccreditationApplicationPersistence();
        var sut = CreateSut(persistence);

        await sut.SeedAsync(CancellationToken.None);
        await sut.SeedAsync(CancellationToken.None);

        // The exporter and the reprocessor, once each.
        (await ExporterApplications(persistence)).Should().HaveCount(2);
        foreach (var reExRegistrationId in new[] { ExporterRegistration, "bbb000000000000000050018" })
        {
            var registration = await _registrations.FindCurrentByReExRegistrationIdAsync(reExRegistrationId, Ct);
            (await _registrations.Versions.GetVersionsAsync(registration!.EntityId, cancellationToken: Ct))
                .Should()
                .ContainSingle();
        }
    }

    [Fact]
    public async Task SeedAsync_WritesAnApprovedCurrentVersionForTheExportersRegistration()
    {
        await SeedOnce();

        var seeded = (await ExporterRegistrationVersion())!;
        seeded.Status.Should().Be(RegistrationStatus.Approved);
        seeded.Version.Should().Be(1);
        seeded.Material.Should().Be(MaterialType.Plastic);
        seeded.WasteProcessingType.Should().Be(WasteProcessingKind.Exporter);
        seeded.RegistrationNumber.Should().Be("R26EX0500180001PL");
        seeded.EntityId.Should().Be(ObjectId.Parse("0e0000000000000000050018"));
        seeded.OrganisationId.Should().Be(ObjectId.Parse("0d0000000000000000050018"));
    }

    [Fact]
    public async Task SeedAsync_InALaterYear_NumbersTheRegistrationForThatYear()
    {
        await SeedOnce(new TestClock(new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

        (await ExporterRegistrationVersion())!.RegistrationNumber.Should().Be("R31EX0500180001PL");
    }

    // The fe-tests stack seeds only this organisation: the Delta Green data is DevSeedData:Enabled's.
    [Fact]
    public async Task SeedAsync_SeedsNoOtherRegistration()
    {
        await SeedOnce();

        (
            await _registrations.FindCurrentByReExRegistrationIdAsync(
                FakeOrganisationPersistence.Reg50003.ToString(),
                Ct
            )
        )
            .Should()
            .BeNull();
    }

    [Fact]
    public async Task SeedAsync_RegistrationAlreadyHasACurrentVersion_LeavesItAlone()
    {
        var existing = await _registrations.Versions.InsertAsync(
            new RegistrationEntity
            {
                ReExRegistrationId = ExporterRegistration,
                Status = RegistrationStatus.Cancelled,
                Material = MaterialType.Plastic,
            },
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );

        await SeedOnce();

        var only = (await ExporterRegistrationVersion())!;
        only.Id.Should().Be(existing.Id);
        only.Status.Should().Be(RegistrationStatus.Cancelled);
    }

    [Fact]
    public async Task SeedAsync_ExistingRecordChangedByATester_IsLeftAlone()
    {
        var persistence = new FakeAccreditationApplicationPersistence();
        var edited = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.Manage, 2026);
        edited.AccreditationReference = "A26EX0500189999PL";
        persistence.Seed(edited);

        await CreateSut(persistence).SeedAsync(CancellationToken.None);

        var only = (await ExporterApplications(persistence)).Should().ContainSingle(a => a.IsExporter).Subject;
        only.AccreditationReference.Should().Be("A26EX0500189999PL");
    }

    [Fact]
    public async Task SeedAsync_CreateReturnsNull_DoesNotThrow()
    {
        var persistence = Substitute.For<IAccreditationApplicationPersistence>();
        persistence
            .GetByIdAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns((AccreditationApplicationModel?)null);
        persistence
            .CreateAsync(Arg.Any<AccreditationApplicationModel>())
            .Returns((AccreditationApplicationModel?)null);

        var act = () => CreateSut(persistence).SeedAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
        await persistence.Received(1).CreateAsync(Arg.Is<AccreditationApplicationModel>(a => a.OrgId == 50018 && a.IsExporter));
        await persistence.Received(1).CreateAsync(Arg.Is<AccreditationApplicationModel>(a => a.OrgId == 50018 && !a.IsExporter));
        await persistence.Received(1).CreateAsync(Arg.Is<AccreditationApplicationModel>(a => a.OrgId == 50019));
        await persistence.Received(1).CreateAsync(Arg.Is<AccreditationApplicationModel>(a => a.OrgId == 50020));
        await persistence.DidNotReceive().CreateAsync(Arg.Is<AccreditationApplicationModel>(a => a.OrgId == 50021));
        await persistence.Received(2).CreateAsync(Arg.Is<AccreditationApplicationModel>(a => a.OrgId == 50028));
        (await ExporterRegistrationVersion()).Should().NotBeNull();
    }

    [Fact]
    public async Task SeedAsync_Cancelled_DoesNotSeedOrThrow()
    {
        var persistence = Substitute.For<IAccreditationApplicationPersistence>();
        persistence
            .GetByIdAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new TaskCompletionSource<AccreditationApplicationModel?>().Task);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => CreateSut(persistence).SeedAsync(cts.Token);

        await act.Should().NotThrowAsync();
        await persistence.DidNotReceive().CreateAsync(Arg.Any<AccreditationApplicationModel>());
    }

    [Fact]
    public async Task SeedAsync_PersistenceThrows_LogsAndDoesNotThrow()
    {
        var persistence = Substitute.For<IAccreditationApplicationPersistence>();
        persistence
            .GetByIdAsync(Arg.Any<string>(), Arg.Any<string>())
            .ThrowsAsync(new InvalidOperationException("mongo down"));

        var act = () => CreateSut(persistence).SeedAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task StartAsync_SeedsInTheBackground()
    {
        var persistence = new FakeAccreditationApplicationPersistence();
        var sut = CreateSut(persistence);

        await sut.StartAsync(CancellationToken.None);
        await sut.ExecuteTask!;
        await sut.StopAsync(CancellationToken.None);

        (await ExporterApplications(persistence)).Should().HaveCount(2);
        (await ExporterRegistrationVersion()).Should().NotBeNull();
    }

    // Guards drift: the stub ReEx registry's orgs 50018, 50019, 50020, 50035, 50043, 50044, 50051 and 50052 are the organisations,
    // registrations and ORSs the seed writes.
    [Theory]
    [InlineData(50018)]
    [InlineData(50019)]
    [InlineData(50020)]
    // RA-934: the over card limit orgs, with their extra blocks.
    [InlineData(50043)]
    [InlineData(50044)]
    [InlineData(50035)]
    [InlineData(50051)]
    [InlineData(50052)]
    public async Task StubOrganisationStore_MatchesTheSeededExporter(int orgId)
    {
        var seeded = await SeedOnce(organisationId: orgId.ToString());
        var org = await new FakeOrganisationPersistence(
            Clock2026,
            includeDevExporters: true
        ).GetByOrgIdAsync(orgId);

        org!.CompanyDetails!.Name.Should().Be(seeded.OrganisationName);
        org.CompanyDetails.RegistrationNumber.Should().Be(seeded.RegistrationReference);
        org.CompanyDetails.CompaniesHouseNumber.Should().Be(seeded.CompaniesHouseNumber);
        org.WasteProcessingTypes.Should().Contain("exporter");
        var registration = org.Registrations!.Single(r => r.WasteProcessingType == "exporter");
        registration.Id.ToString().Should().Be(seeded.RegistrationId);
        registration.Material.Should().Be(seeded.MaterialType.ToString().ToLowerInvariant());
        registration.WasteProcessingType.Should().Be("exporter");
        // The registration lists every seeded ORS but a never-registered one (org 50019's 901913).
        registration.OverseasSites.Should()
            .Equal(seeded.OverseasSites!.Sites.Where(s => !s.IsNewSite).Select(s => s.SiteId.ToString()));
        registration.WasteManagementPermits!.Select(p => p.PermitNumber)
            .Should()
            .Equal(seeded.PermitNumbers);
    }

    // RA-765: the reapply orgs, each with applications in the years around the clock's (2026) that set which
    // year the manage page offers: 50026 Approved last year (offers this year), 50027 Approved this year and
    // Submitted next year (offers none), 50028 Approved this year and Rejected next year (offers next year),
    // 50029 Approved two years ago (lapsed: offers this year).
    public static TheoryData<int, string, string[]> ReapplyOrgApplications =>
        new()
        {
            { 50026, "Reapply Current Year Ltd", ["a20250000000000000050026 Approved A25EX0500260001PL R25EX0500260001PL"] },
            {
                50027,
                "Applied Next Year Ltd",
                [
                    "a20260000000000000050027 Approved A26EX0500270001PL R26EX0500270001PL",
                    "a20270000000000000050027 Submitted - R27EX0500270001PL",
                ]
            },
            {
                50028,
                "Refused Next Year Ltd",
                [
                    "a20260000000000000050028 Approved A26EX0500280001PL R26EX0500280001PL",
                    "a20270000000000000050028 Rejected - R27EX0500280001PL",
                ]
            },
            { 50029, "Lapsed Accreditation Ltd", ["a20240000000000000050029 Approved A24EX0500290001PL R24EX0500290001PL"] },
        };

    [Theory]
    [MemberData(nameof(ReapplyOrgApplications))]
    public async Task SeedAsync_GivesEachReapplyExporterItsApplicationsByYear(
        int orgId,
        string organisationName,
        string[] expected
    )
    {
        var seeded = await SeedApplications(organisationId: orgId.ToString());

        seeded.OrderBy(a => a.Year)
            .Select(a => $"{a.Id} {a.ApplicationStatus} {a.AccreditationReference ?? "-"} {a.RegistrationReference}")
            .Should()
            .Equal(expected);
        seeded.Should().OnlyContain(a =>
            a.IsExporter
            && a.MaterialType == MaterialType.Plastic
            && a.RegistrationId == $"aaa{orgId:D21}"
            && a.OrganisationName == organisationName
            && a.SourceYear == a.Year - 1
        );
        var registration = await _registrations.FindCurrentByReExRegistrationIdAsync($"aaa{orgId:D21}", Ct);
        registration!.Status.Should().Be(RegistrationStatus.Approved);
        registration.RegistrationNumber.Should().Be($"R26EX0{orgId}0001PL");
    }

    [Fact]
    public async Task SeedAsync_RunTwice_SeedsTheReapplyExportersApplicationsOnce()
    {
        var persistence = new FakeAccreditationApplicationPersistence();
        var sut = CreateSut(persistence);

        async Task<List<(ObjectId?, ApplicationStatus)>> ReapplyApplications()
        {
            var applications = new List<(ObjectId?, ApplicationStatus)>();
            foreach (var orgId in new[] { "50026", "50027", "50028", "50029" })
                applications.AddRange(
                    (await ExporterApplications(persistence, orgId)).Select(a => (a.Id, a.ApplicationStatus))
                );
            return applications;
        }

        await sut.SeedAsync(CancellationToken.None);
        var first = await ReapplyApplications();
        await sut.SeedAsync(CancellationToken.None);

        (await ReapplyApplications()).Should().BeEquivalentTo(first).And.HaveCount(6);
    }

    // Guards drift: the stub ReEx registry's reapply orgs are the organisations and registrations the seed writes.
    [Theory]
    [InlineData(50026)]
    [InlineData(50027)]
    [InlineData(50028)]
    [InlineData(50029)]
    public async Task StubOrganisationStore_MatchesTheSeededReapplyExporter(int orgId)
    {
        var seeded = (await SeedApplications(organisationId: orgId.ToString())).First();
        var registrationVersion = await _registrations.FindCurrentByReExRegistrationIdAsync(seeded.RegistrationId!, Ct);
        var org = await new FakeOrganisationPersistence(
            Clock2026,
            includeDevExporters: true
        ).GetByOrgIdAsync(orgId);

        org!.CompanyDetails!.Name.Should().Be(seeded.OrganisationName);
        org.CompanyDetails.RegistrationNumber.Should().Be(registrationVersion!.RegistrationNumber);
        org.WasteProcessingTypes.Should().Equal("exporter");
        var registration = org.Registrations!.Should().ContainSingle().Subject;
        registration.Id.ToString().Should().Be(seeded.RegistrationId);
        registration.Material.Should().Be("plastic");
        registration.Status.Should().Be("approved");
        registration.WasteManagementPermits!.Select(p => p.PermitNumber).Should().Equal(seeded.PermitNumbers);
    }

    // Guards drift: org 50018's reprocessor registration in the stub ReEx registry is the one seeded.
    [Fact]
    public async Task StubOrganisationStore_MatchesTheSeededReprocessor()
    {
        var seeded = await SeedReprocessor();
        var org = await new FakeOrganisationPersistence(
            Clock2026,
            includeDevExporters: true
        ).GetByOrgIdAsync(50018);

        org!.WasteProcessingTypes.Should().Equal("exporter", "reprocessor");
        var registration = org.Registrations!.Single(r => r.WasteProcessingType == "reprocessor");
        registration.Id.ToString().Should().Be(seeded.RegistrationId);
        registration.Material.Should().Be("glass");
        registration.GlassRecyclingProcess.Should().Be("glass_re_melt");
        registration.OverseasSites.Should().BeNullOrEmpty();
        registration.WasteManagementPermits!.Select(p => p.PermitNumber)
            .Should()
            .Equal(seeded.PermitNumbers);
    }
}
