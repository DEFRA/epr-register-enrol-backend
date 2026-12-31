using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Utils;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationApplication.Startup;

// RA-425: local manual testing and the fe-tests stack only. Gives each dedicated exporter
// (DevExporterOrg: stub orgs 50018, 50019 for RA-492, 50020 to 50022 for RA-697, 50025 for RA-682 and
// 50026 to 50029 for RA-765, Plastic) its DevExporterOrg.Applications (by default one Approved for the
// current year), and its registration an Approved current version in the domain model,
// so the frontend's material dashboard, manage page and overseas-sites page show content. Development-only, registered with DevSeedData:Enabled
// (the local compose stack, alongside the RA-690 Delta Green seeds) or with ConfigKey alone (the
// fe-tests stack, whose other specs must not see the Delta Green data).
//
// Org 50018's data matches the frontend stub's exporter (stub-manage-accreditations.js): three
// accredited ORSs and one registered only. ORS 001 has a withdrawn interim site, and ORSs 001 and 002 both use
// the same physical site, so the overseas-sites page's per-ORS filtering shows locally. The
// registered-only ORS 004 has an interim site too, which the page must not show. Each copy
// has its own id and number: interim site ids key the edit routes and test ids application-wide,
// and the number allocator keeps numbers unique within an application. Org 50019 (RA-492) has one
// accredited ORS and four registered only: two complete, and two each lacking a different set of
// the fields the in-year "add a registered ORS to your accreditation" journey asks for.
//
// RA-697: org 50018 also has a glass reprocessor registration and accreditation (its Reprocessor),
// matching the frontend stub's, and org 50020 is an exporter that DevChangeRequestSeedService gives no
// change requests. That seed writes only change requests: it never changes these accreditations. Org 50021
// (DevExporterOrg.RegistrationOnly) gets only its Approved registration and four Active domain-model ORS records
// (RegisteredOverseasSites), for the registration-only manage pages; the frontend stub mirrors them. Org 50022
// (DevExporterOrg.NoOverseasSites) gets only its Approved registration, with no ORS records, for the empty tabs.
//
// RA-000: every accredited exporter's registration also holds an Active domain-model ORS record for each ORS its
// accreditation lists as registered only, as a ReEx import leaves them, since the manage page's Change on a registered
// ORS opens an update page that finds the ORS among those records.
//
// RA-812: org 50050 (DevExporterOrg.WithdrawnOrs) has two accredited ORSs, each with a decided withdrawal in
// DevChangeRequestSeedService: ORS 001's was granted, so it is seeded as that grant leaves it, and ORS 002's was
// refused, so it stays accredited.
//
// RA-932: org 50051 (DevExporterOrg.ResumePayScotland), a Scotland (SEPA) exporter with one accredited ORS and three
// registered ones, for fe-tests' resume-to-pay spec. Not a payment scenario, so payment-test-data.sh never resets it.
//
// RA-935: org 50052 (DevExporterOrg.SteelMissingAnswers), the one steel exporter, has two accredited ORSs lacking
// answers an update must add (the conditions of export; recycling operations and Basel codes too). Org 50018's ORS 003
// has no recycling operations, and none of its ORSs has Basel codes, as a Re/Ex import leaves them.
//
// RA-765: each exporter's applications are its DevExporterOrg.Applications, by year offset from the clock's and
// status. Orgs 50026 to 50029 (DevExporterOrg.Reapply) use them to set which year the manage page's apply banner
// offers: Approved Y-1; Approved Y and Submitted Y+1; Approved Y and Rejected Y+1; Approved Y-2. They have no ORSs.
//
// RA-497 AC18: every accreditation has its org's planned tonnage band (DevExporterOrg.TonnageBand), mixed across
// orgs, so a fresh stack can upgrade any of them. Org 50048's is the only one on the top band (Over10000).
//
// The year is the current year (CurrentYear, so a test override counts) at startup. Idempotent: each application's id is fixed for its
// year, so it is inserted once and left alone after that, including any changes a tester
// makes to it; a registration that already has a current version is left alone.
public class DevExporterAccreditationSeedService(
    IAccreditationApplicationPersistence persistence,
    RegistrationVersionStore registrations,
    OverseasSiteVersionStore overseasSites,
    TimeProvider clock,
    IConfiguration configuration,
    ILogger<DevExporterAccreditationSeedService> logger,
    // Null without DomainModel:ExpandEnabled, which leaves no organisations collection to write to.
    OrganisationPersistence? organisations = null
) : DevSeedService(logger)
{
    public const string ConfigKey = "DevSeedData:ManageExporterEnabled";

    /// <summary>
    /// Whether this seed runs, which is also whether the stub ReEx registry has the dedicated exporters at all:
    /// anywhere else they would be exporters with no accreditation.
    /// </summary>
    public static bool IsEnabled(IConfiguration configuration, IHostEnvironment environment) =>
        environment.IsDevelopment()
        && (
            configuration.GetValue<bool>(DevAccreditationHistorySeedService.ConfigKey)
            || configuration.GetValue<bool>(ConfigKey)
        );

    // Each dedicated exporter's ORSs, by the year they are accredited from.
    private static readonly Dictionary<DevExporterOrg, Func<int, List<OverseasSiteModel>>> SitesFor =
        new Dictionary<DevExporterOrg, Func<int, List<OverseasSiteModel>>>
        {
            [DevExporterOrg.Manage] = OverseasSites,
            [DevExporterOrg.InYearChange] = InYearChangeOverseasSites,
            [DevExporterOrg.NoChangeRequests] = NoChangeRequestsOverseasSites,
            [DevExporterOrg.WithdrawnOrs] = WithdrawnOrsOverseasSites,
            [DevExporterOrg.ResumePayScotland] = ResumePayScotlandOverseasSites,
            [DevExporterOrg.SteelMissingAnswers] = SteelMissingAnswersOverseasSites,
            [DevExporterOrg.InYearUpdate] = InYearUpdateOverseasSites,
            [DevExporterOrg.InYearMixed] = InYearMixedOverseasSites,
            [DevExporterOrg.OverCardLimit] = OverCardLimitOverseasSites,
            [DevExporterOrg.PaymentJourneys] = PaymentJourneysOverseasSites,
        }
            .Concat(
                DevExporterOrg.PaymentScenarios.Select(scenario =>
                    KeyValuePair.Create<DevExporterOrg, Func<int, List<OverseasSiteModel>>>(
                        scenario.Org,
                        year =>
                            ManyRegisteredSites(
                                year,
                                scenario.FirstSiteId,
                                scenario.Accredited + scenario.Registered,
                                "Test Site",
                                "Test Estate",
                                scenario.Accredited
                            )
                    )
                )
            )
            .ToDictionary();

    protected override async Task SeedCoreAsync(CancellationToken cancellationToken)
    {
        var year = CurrentYear.Now(clock, configuration);
        foreach (var org in DevExporterOrg.All)
        {
            foreach (var application in org.Applications)
                await SeedAccreditationAsync(
                    ExporterAccreditation(org, year + application.YearOffset, application.Status),
                    cancellationToken
                );
            var exporterRegistration = ExporterRegistration(org, year);
            if (organisations is not null)
                await organisations.SeedOrganisationAsync(
                    exporterRegistration,
                    org.OrgId,
                    org.Name,
                    cancellationToken,
                    org.TradingName,
                    org.RegisteredAddress
                );
            await SeedRegistrationAsync(exporterRegistration, cancellationToken);
            await SeedOverseasSitesAsync(org, year, cancellationToken);
            if (org.Reprocessor is null)
                continue;
            await SeedAccreditationAsync(ReprocessorAccreditation(org, year), cancellationToken);
            await SeedRegistrationAsync(ReprocessorRegistration(org, year), cancellationToken);
        }
    }

    private async Task SeedAccreditationAsync(
        AccreditationApplicationModel accreditation,
        CancellationToken cancellationToken
    )
    {
        var existing = await persistence
            .GetByIdAsync(accreditation.OrganisationId, accreditation.ApplicationId!)
            .WaitAsync(cancellationToken);
        if (existing is not null)
        {
            Logger.LogInformation(
                "DevExporterAccreditationSeedService: {Year} {WasteProcessingType} accreditation for org {OrgId} already present",
                accreditation.Year,
                accreditation.WasteProcessingType,
                accreditation.OrgId
            );
            return;
        }

        var created = await persistence.CreateAsync(accreditation).WaitAsync(cancellationToken);
        if (created is null)
        {
            Logger.LogWarning(
                "DevExporterAccreditationSeedService: failed to seed the {Year} {WasteProcessingType} accreditation for org {OrgId}",
                accreditation.Year,
                accreditation.WasteProcessingType,
                accreditation.OrgId
            );
            return;
        }

        Logger.LogInformation(
            "DevExporterAccreditationSeedService: seeded {Year} {WasteProcessingType} accreditation {AccreditationReference}",
            created.Year,
            created.WasteProcessingType,
            created.AccreditationReference
        );
    }

    private async Task SeedRegistrationAsync(
        RegistrationEntity registration,
        CancellationToken cancellationToken
    )
    {
        var seeded = await registrations.SeedIfAbsentAsync(registration, cancellationToken);
        if (seeded)
            Logger.LogInformation(
                "DevExporterAccreditationSeedService: seeded registration {ReExRegistrationId}'s Approved version",
                registration.ReExRegistrationId
            );
        else
            Logger.LogInformation(
                "DevExporterAccreditationSeedService: registration {ReExRegistrationId}'s version already present",
                registration.ReExRegistrationId
            );
    }

    private const string Belgium = "Belgium";

    // RA-697: by ORS id, each left alone once it has a current version. Under the registration's current version,
    // which may not be the seeded one's entity.
    private async Task SeedOverseasSitesAsync(DevExporterOrg org, int year, CancellationToken cancellationToken)
    {
        if (!RegisteredOverseasSitesFor.ContainsKey(org) && !SitesFor.ContainsKey(org))
            return;
        var registration = await registrations.FindCurrentByReExRegistrationIdAsync(
            org.RegistrationId.ToString(),
            cancellationToken
        );
        if (registration is null)
            return;
        // RA-934: read once rather than per ORS, as the over card limit orgs have 150 or more each.
        var existing = (await overseasSites.FindOrsIdsByRegistrationAsync(registration.EntityId, cancellationToken))
            .ToHashSet();
        var seeded = 0;
        foreach (var site in RegisteredOverseasSites(org, registration.EntityId, year))
        {
            if (existing.Contains(site.OrsId))
                continue;
            await overseasSites.Versions.InsertAsync(
                site,
                new ChangeInfo { Reason = ChangeReason.ReExImport, ChangedBy = "dev-seed" },
                cancellationToken: cancellationToken
            );
            seeded++;
        }
        Logger.LogInformation(
            "DevExporterAccreditationSeedService: seeded {Seeded} ORS records for registration {ReExRegistrationId}",
            seeded,
            registration.ReExRegistrationId
        );
    }

    // RA-697: the registered ORSs of an org with no accreditation, which are domain-model records rather than an
    // accreditation's sites; and RA-683's, for an org whose records differ from its accreditation's copies. Every other
    // accredited org's are derived from its accreditation (RegisteredOverseasSites).
    private static readonly Dictionary<DevExporterOrg, Func<ObjectId, List<OverseasSiteEntity>>> RegisteredOverseasSitesFor =
        new()
        {
            [DevExporterOrg.RegistrationOnly] = RegistrationOnlyOverseasSites,
            [DevExporterOrg.InYearUpdate] = InYearUpdateRegisteredOverseasSites,
        };

    /// <summary>
    /// RA-697: the org's Active domain-model ORSs under <paramref name="registrationEntityId"/>. RA-000: an accredited
    /// org without its own list gets one for each ORS its <paramref name="year"/> accreditation lists as registered
    /// only, as a ReEx import leaves them: the manage page gives each of those a Change link, and the update page finds
    /// the ORS among these records.
    /// </summary>
    internal static List<OverseasSiteEntity> RegisteredOverseasSites(
        DevExporterOrg org,
        ObjectId registrationEntityId,
        int year
    )
    {
        if (RegisteredOverseasSitesFor.TryGetValue(org, out var sites))
            return sites(registrationEntityId);
        return SitesFor.TryGetValue(org, out var accreditationSites)
            ?
            [
                .. accreditationSites(year)
                    .Where(site => !site.Selected && !site.IsNewSite)
                    .Select(site => RegisteredOverseasSite(org, registrationEntityId, site)),
            ]
            : [];
    }

    // A seeded Active ORS under the registration, on a fixed entity id: 0f + org id + ORS id.
    private sealed record SeededOrs(
        string OrsId,
        string SiteName,
        string Line1,
        string Town,
        string Country,
        string Coordinates
    );

    // A seeded registered ORS's fixed entity id: 0f + org id + ORS id.
    private static ObjectId SeededOrsEntityId(DevExporterOrg org, string? orsId) =>
        ObjectId.Parse($"0f{org.OrgId:D19}{orsId}");

    // RA-000: an accreditation's registered ORS as its registration holds it, mapped as the migration maps a legacy
    // site, so its details match the accreditation's copy. Fixed entity id: 0f + org id + ORS id.
    private static OverseasSiteEntity RegisteredOverseasSite(
        DevExporterOrg org,
        ObjectId registrationEntityId,
        OverseasSiteModel site
    )
    {
        var ors = LegacySiteMapper.NewOverseasSite(registrationEntityId, site);
        ors.EntityId = SeededOrsEntityId(org, site.OrsId);
        ors.Status = OverseasSiteStatus.Active;
        ors.Origin = SiteOrigin.ReEx;
        ors.InterimSites =
        [
            .. site.InterimSites.Select(interim =>
            {
                var entry = LegacySiteMapper.ToInterimSite(interim, interim.SiteNumber);
                entry.Status = LegacySiteMapper.InterimStatus(interim, InterimSiteStatus.Active);
                return entry;
            }),
        ];
        return ors;
    }

    private static OverseasSiteEntity RegisteredOverseasSite(
        DevExporterOrg org,
        ObjectId registrationEntityId,
        SeededOrs ors,
        InterimSiteEntry[] interimSites
    ) =>
        new()
        {
            EntityId = SeededOrsEntityId(org, ors.OrsId),
            RegistrationId = registrationEntityId,
            OrsId = ors.OrsId,
            SiteName = ors.SiteName,
            Address = new PostalAddress { Line1 = ors.Line1, TownOrCity = ors.Town, Country = ors.Country },
            FormattedAddress = $"{ors.Line1}, {ors.Town}, {ors.Country}",
            Country = ors.Country,
            IsEu = CountryClassifications.IsEu(ors.Country),
            IsOecd = CountryClassifications.IsOecd(ors.Country),
            Coordinates = ors.Coordinates,
            Contact = new ContactPerson
            {
                FullName = "Site Manager",
                Email = org == DevExporterOrg.RegistrationOnly
                    ? $"ors{ors.OrsId}@registrationonlyexports.example.com"
                    : $"site{ors.OrsId}@example.com",
                Phone = org == DevExporterOrg.RegistrationOnly ? "+44 1234 567021" : "+44 1234 567890",
            },
            OperationCodes = ["R3"],
            BaselOecdCodes = ["B3011"],
            RepatriatedLoads = "Rejected loads are returned to the UK exporter.",
            ConditionsOfExport = true,
            Status = OverseasSiteStatus.Active,
            Origin = SiteOrigin.ReEx,
            InterimSites = [.. interimSites],
        };

    // RA-683 (org 50025): the registered-only ORSs C and D, which the accreditation lists unselected, held by the
    // registration too, as a ReEx import leaves them, so their details can be changed.
    private static List<OverseasSiteEntity> InYearUpdateRegisteredOverseasSites(ObjectId registrationEntityId) =>
        [
            RegisteredOverseasSite(
                DevExporterOrg.InYearUpdate,
                registrationEntityId,
                new SeededOrs("004", "Ghent Recycling NV", "902504 Harbour Estate", "Ghent", Belgium, "51.0543, 3.7174"),
                []
            ),
            RegisteredOverseasSite(
                DevExporterOrg.InYearUpdate,
                registrationEntityId,
                new SeededOrs("005", "Vienna Recycling GmbH", "902505 Harbour Estate", "Vienna", "Austria", "48.2082, 16.3738"),
                []
            ),
        ];

    // Org 50021: four ORSs, two with interim sites and one of those with two. Fixed entity ids: 0f + org id + ORS id.
    private static List<OverseasSiteEntity> RegistrationOnlyOverseasSites(ObjectId registrationEntityId)
    {
        OverseasSiteEntity Site(string orsId, string siteName, string line1, string town, string country, string coordinates, params InterimSiteEntry[] interimSites) =>
            RegisteredOverseasSite(
                DevExporterOrg.RegistrationOnly,
                registrationEntityId,
                new SeededOrs(orsId, siteName, line1, town, country, coordinates),
                interimSites
            );
        InterimSiteEntry Interim(string siteNumber, string siteName, string line1, string town, string country) =>
            new()
            {
                SiteNumber = siteNumber,
                SiteName = siteName,
                Address = new PostalAddress { Line1 = line1, TownOrCity = town, Country = country },
                Contact = new ContactPerson
                {
                    FullName = "Alex Morgan",
                    Email = "alex.morgan@example.com",
                    Phone = "0123456789",
                },
                OperationCodes = ["R13"],
                Status = InterimSiteStatus.Active,
            };
        return
        [
            Site(
                "001",
                "Porto Plasticos Lda",
                "Rua do Porto 21",
                "Porto",
                "Portugal",
                "41.1579, -8.6291",
                Interim("001", "Leixoes Port Storage", "Doca 4", "Matosinhos", "Portugal"),
                Interim("002", "Aveiro Transfer Hub", "Cais 9", "Aveiro", "Portugal")
            ),
            Site(
                "002",
                "Milano Riciclo SpA",
                "Via Industriale 7",
                "Milan",
                "Italy",
                "45.4642, 9.1900",
                Interim("003", "Genoa Dock Store", "Molo 2", "Genoa", "Italy")
            ),
            Site("003", "Penang Polymers Sdn Bhd", "Jalan Pelabuhan 3", "George Town", "Malaysia", "5.4141, 100.3288"),
            Site("004", "Jakarta Daur Ulang PT", "Jalan Pelabuhan 12", "Jakarta", "Indonesia", "-6.2088, 106.8456"),
        ];
    }

    internal static RegistrationEntity ExporterRegistration(DevExporterOrg org, int year) =>
        RegistrationVersionDevSeed.ApprovedRegistration(
            org.OrgId,
            org.RegistrationId,
            org.RegistrationNumberFor(year),
            WasteProcessingKind.Exporter,
            org.Material,
            org.Nation
        );

    // RA-697: its own entity id, as the exporter registration's (0e + org id) is one per org.
    internal static RegistrationEntity ReprocessorRegistration(DevExporterOrg org, int year)
    {
        var reprocessor = RequireReprocessor(org);
        var registration = RegistrationVersionDevSeed.ApprovedRegistration(
            org.OrgId,
            reprocessor.RegistrationId,
            reprocessor.RegistrationNumberFor(year),
            WasteProcessingKind.Reprocessor,
            reprocessor.Material
        );
        registration.EntityId = ObjectId.Parse($"0eb{org.OrgId:D21}");
        // RA-765: the apply page 404s unless the registration has the glass process its URL names.
        registration.GlassRecyclingProcess = reprocessor.GlassRecyclingProcess;
        return registration;
    }

    // "a" + year + padding + org id, e.g. a20260000000000000050018.
    internal static ObjectId ApplicationIdFor(DevExporterOrg org, int year) =>
        ObjectId.Parse($"a{year:D4}{org.OrgId:D19}");

    // RA-697: "b" for the reprocessor, e.g. b20260000000000000050018, so it never collides with the exporter's.
    internal static ObjectId ReprocessorApplicationIdFor(DevExporterOrg org, int year) =>
        ObjectId.Parse($"b{year:D4}{org.OrgId:D19}");

    private static DevReprocessorRegistration RequireReprocessor(DevExporterOrg org) =>
        org.Reprocessor
        ?? throw new ArgumentException($"Org {org.OrgId} has no reprocessor registration.", nameof(org));

    // RA-697: matches the frontend stub's reprocessor on the same org (stub-manage-accreditations.js).
    internal static AccreditationApplicationModel ReprocessorAccreditation(DevExporterOrg org, int year)
    {
        var reprocessor = RequireReprocessor(org);
        var createdAt = new DateTime(year - 1, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        return new AccreditationApplicationModel
        {
            Id = ReprocessorApplicationIdFor(org, year),
            OrganisationId = org.OrganisationId,
            OrgId = org.OrgId,
            OrganisationName = org.Name,
            Year = year,
            RegistrationId = reprocessor.RegistrationId.ToString(),
            IsExporter = false,
            Nation = Nation.England,
            SiteAddress = reprocessor.SiteAddress,
            CompanyRegisterAddressPostcode = org.Postcode,
            CompanyRegisteredAddress = org.RegisteredAddress,
            CompaniesHouseNumber = org.CompaniesHouseNumber,
            PermitNumbers = [org.PermitNumber],
            WasteProcessingType = "reprocessor",
            RegistrationReference = reprocessor.RegistrationNumberFor(year),
            AccreditationReference = reprocessor.AccreditationNumberFor(year),
            MaterialType = reprocessor.Material,
            GlassRecyclingProcess = reprocessor.GlassRecyclingProcess,
            ApplicationStatus = ApplicationStatus.Approved,
            SourceYear = year - 1,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            DateLastEdited = createdAt,
            // RA-497 AC18: as the exporter accreditation's.
            Prns = new AccreditationApplicationPrns { PlannedTonnageBand = org.TonnageBand },
        };
    }

    // RA-765: only an Approved application has an accreditation number, and an org missing from SitesFor (the
    // reapply orgs) has no ORSs.
    internal static AccreditationApplicationModel ExporterAccreditation(
        DevExporterOrg org,
        int year,
        ApplicationStatus status = ApplicationStatus.Approved
    )
    {
        var createdAt = new DateTime(year - 1, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        return new AccreditationApplicationModel
        {
            Id = ApplicationIdFor(org, year),
            OrganisationId = org.OrganisationId,
            OrgId = org.OrgId,
            OrganisationName = org.Name,
            Year = year,
            RegistrationId = org.RegistrationId.ToString(),
            IsExporter = true,
            Nation = org.Nation,
            CompanyRegisterAddressPostcode = org.Postcode,
            CompanyRegisteredAddress = org.RegisteredAddress,
            CompaniesHouseNumber = org.CompaniesHouseNumber,
            PermitNumbers = [org.PermitNumber],
            WasteProcessingType = "exporter",
            RegistrationReference = org.RegistrationNumberFor(year),
            AccreditationReference =
                status == ApplicationStatus.Approved ? org.AccreditationNumberFor(year) : null,
            MaterialType = org.Material,
            ApplicationStatus = status,
            SourceYear = year - 1,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            DateLastEdited = createdAt,
            // RA-497: the domain model's Accreditation takes the band from here when the application is migrated.
            Prns = new AccreditationApplicationPrns { PlannedTonnageBand = org.TonnageBand },
            OverseasSites = new AccreditationApplicationOverseasSites
            {
                SectionStatus = SectionStatus.Completed,
                Sites = SitesFor.TryGetValue(org, out var sites) ? sites(year) : [],
            },
        };
    }

    private static List<OverseasSiteModel> OverseasSites(int year)
    {
        var accreditedFrom = $"{year}-01-01T00:00:00Z";
        var removed = InterimSite(901804, "003", "Old Depot GmbH", "Germany");
        removed.RemovedAt = new DateTime(year, 2, 1, 9, 0, 0, DateTimeKind.Utc);
        List<OverseasSiteModel> sites =
        [
            Ors(
                901801,
                "001",
                "Rotterdam Recycling BV",
                "Industrieweg 44",
                "Netherlands",
                accreditedFrom,
                [
                    InterimSite(901802, "001", "Calais Storage SARL", "France", ["R13"]),
                    AntwerpInterimSite(901803, "002"),
                    removed,
                ]
            ),
            Ors(
                901805,
                "002",
                "Bharat Recycling",
                "12 Ring Road",
                "India",
                accreditedFrom,
                [AntwerpInterimSite(901808, "004")]
            ),
            // RA-935: no recycling operations either (and, like every ORS here, no Basel codes), as a Re/Ex import
            // leaves an approved ORS, so an update of it must add them.
            WithoutOperationCodes(
                Ors(
                    901806,
                    "003",
                    "Berlin Steel GmbH",
                    "Hafenstrasse 9",
                    "Germany",
                    accreditedFrom,
                    []
                )
            ),
            // Registered only, but its registration lists an interim site: the overseas-sites page
            // must still show no interim sites for it, as they belong to the accreditation.
            Ors(
                901807,
                "004",
                "Dragon Recyclers",
                "8 Harbour Avenue",
                "Vietnam",
                null,
                [InterimSite(901809, "005", "Saigon Port Storage", "Vietnam")]
            ),
        ];
        sites.ForEach(InterimSiteSync.SyncMirror);
        return sites;
    }

    // RA-812 (org 50050): ORS 001 is seeded as its granted withdrawal left it (ChangeRequestWithdrawGrant): not
    // selected, valid to the withdrawal's date, its interim site left as it was (RA-667). ORS 002's withdrawal was
    // refused.
    private static List<OverseasSiteModel> WithdrawnOrsOverseasSites(int year)
    {
        var accreditedFrom = $"{year}-01-01T00:00:00Z";
        var withdrawn = Ors(
            905001,
            "001",
            "Cork Recycling Ltd",
            "Quay Road 3",
            "Ireland",
            accreditedFrom,
            [InterimSite(905003, "001", "Dublin Port Storage", "Ireland", ["R13"])]
        );
        AccreditationChanges.ChangeRequestWithdrawGrant.WithdrawSite(
            withdrawn,
            AccreditationChanges.DevChangeRequestSeedService.WithdrawnOrsValidToDate(year)
        );
        return
        [
            withdrawn,
            Ors(905002, "002", "Bilbao Reciclaje SL", "Muelle 8", "Spain", accreditedFrom, []),
        ];
    }

    // RA-697 (org 50020): one accredited ORS and one registered only, for the change request pages' empty states.
    // RA-495: the registered one already holds BES evidence on the accreditation, so adding it to the accreditation
    // shows those files read-only beside the request's. No spec relies on it having none (org 50019's Delhi does).
    // The files are records only: nothing is in S3 under their keys.
    private static List<OverseasSiteModel> NoChangeRequestsOverseasSites(int year) =>
        [
            Ors(902001, "001", "Gdansk Recykling Sp. z o.o.", "ul. Portowa 20", "Poland", $"{year}-01-01T00:00:00Z", []),
            WithBesEvidence(
                Ors(902002, "002", "Ghent Recycling NV", "Havenlaan 5", Belgium, null, []),
                year,
                ("0e000000-0000-4000-8000-000000902002", "ghent-bes-certificate.pdf"),
                ("0e000000-0000-4000-8000-000000902003", "ghent-bes-audit-report.pdf")
            ),
        ];

    private static OverseasSiteModel WithBesEvidence(
        OverseasSiteModel site,
        int year,
        params (string FileId, string Filename)[] files
    )
    {
        site.BesEvidence = new BesEvidenceModel
        {
            BesEvidenceUploads =
            [
                .. files.Select(file => new BesEvidenceFileModel
                {
                    FileId = file.FileId,
                    Filename = file.Filename,
                    ContentType = "application/pdf",
                    ScanStatus = "Clean",
                    BesEvidenceValidFromDate = $"{year}-01-01T00:00:00.000Z",
                    BesEvidenceExpiryDate = $"{year + 2}-12-31T00:00:00.000Z",
                    UploadedAt = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    UploadedBy = "dev-seed",
                    S3Key = $"bes-evidence/accreditation/dev-seed/{site.SiteId}/{file.FileId}",
                }),
            ],
            DoYouWantToUploadMoreEvidence = false,
        };
        return site;
    }

    private static OverseasSiteModel WithoutOperationCodes(OverseasSiteModel site)
    {
        site.OperationCodes = [];
        return site;
    }

    // validFrom null means registered on the registration but not accredited.
    private static OverseasSiteModel Ors(
        int siteId,
        string orsId,
        string siteName,
        string addressLine1,
        string country,
        string? validFrom,
        List<InterimSiteModel> interimSites
    ) =>
        new()
        {
            SiteId = siteId,
            OrsId = orsId,
            SiteName = siteName,
            AddressLine1 = addressLine1,
            TownOrCity = "Port",
            Country = country,
            SiteAddress = $"{addressLine1}, {country}",
            OperationCodes = ["R3"],
            ValidFrom = validFrom,
            Selected = validFrom is not null,
            IsNewSite = false,
            InterimSites = interimSites,
        };

    // RA-492 (org 50019): one accredited ORS with every field the in-year add journey asks for,
    // and four registered only: two complete (France and, RA-739, the Netherlands with an interim
    // site: EU and OECD, so no BES evidence), listed first so both can be added and submitted
    // together; country only (India: outside the EU and OECD, so BES evidence unless the conditions
    // of export are met; RA-667: and no Basel/OECD code or rejected-loads arrangements); and coordinates only (Turkey: OECD, so no BES evidence). Plus one never
    // registered (see NeverRegisteredOrs), which neither tab lists and which cannot be added to a
    // change request. The Registered tab lists them in this order.
    private static List<OverseasSiteModel> InYearChangeOverseasSites(int year)
    {
        List<OverseasSiteModel> sites =
        [
            InYearChangeOrs(
                Ors(901901, "001", "Hamburg Kunststoff GmbH", "901901 Industrial Estate", "Germany", $"{year}-01-01T00:00:00Z", []),
                isEu: true,
                isOecd: true,
                coordinates: "53.5511, 9.9937",
                operationCodes: ["R3"],
                conditionsOfExport: true
            ),
            InYearChangeOrs(
                Ors(901910, "005", "Lyon Plastiques SA", "901910 Industrial Estate", "France", null, []),
                isEu: true,
                isOecd: true,
                coordinates: "45.7640, 4.8357",
                operationCodes: ["R3"],
                conditionsOfExport: true
            ),
            InYearChangeOrs(
                Ors(
                    901914,
                    "009",
                    "Rotterdam Recycling BV",
                    "901914 Industrial Estate",
                    "Netherlands",
                    null,
                    [AntwerpInterimSite(901915, "001")]
                ),
                isEu: true,
                isOecd: true,
                coordinates: "51.9244, 4.4777",
                operationCodes: ["R3"],
                conditionsOfExport: true
            ),
            InYearChangeOrs(
                Ors(901911, "006", "Delhi Polymers Pvt", "901911 Industrial Estate", "India", null, []),
                isEu: false,
                isOecd: false,
                wasteDetails: false
            ),
            InYearChangeOrs(
                Ors(901912, "007", "Izmir Recycling AS", "901912 Industrial Estate", "Turkey", null, []),
                isEu: false,
                isOecd: true,
                coordinates: "38.4237, 27.1428"
            ),
            NeverRegisteredOrs(),
        ];
        sites.ForEach(InterimSiteSync.SyncMirror);
        return sites;
    }

    // An ORS the operator added on the accreditation application and then deselected before it was
    // granted: built as AddOverseasSite builds one (IsNewSite set, EU/OECD from the country) and
    // stored unselected, as the overseas-sites PATCH leaves a deselected site. So it was never on
    // the registration, which is why the stub registry's registration does not list it.
    private static OverseasSiteModel NeverRegisteredOrs() =>
        new()
        {
            SiteId = 901913,
            OrsId = "008",
            SiteName = "Valencia Reciclaje SL",
            AddressLine1 = "901913 Industrial Estate",
            TownOrCity = "Valencia",
            Country = "Spain",
            SiteAddress = "901913 Industrial Estate, Valencia, Spain",
            Coordinates = "39.4699, -0.3763",
            ContactName = "Site Manager",
            ContactEmail = "site901913@example.com",
            ContactPhone = "+44 1234 567890",
            OperationCodes = ["R3"],
            Code1 = "B3011",
            RepatriatedLoads = "Rejected loads are returned to the UK exporter.",
            ConditionsOfExport = true,
            IsEu = CountryClassifications.IsEu("Spain"),
            IsOecd = CountryClassifications.IsOecd("Spain"),
            IsNewSite = true,
            Selected = false,
        };

    // Org 50025: three accredited ORSs with every field, whose details an operator changes in year (902501 has
    // two interim sites to change, remove and add to), and two registered ones, complete, to add in the same request
    // (RA-667: 902505 with an interim site, whose add manages it as RA-492 does). All EU and OECD, so adding one needs
    // no BES evidence. Site ids 9025xx, interim sites 90251x; 902513 is left to the specs that give 902504 one.
    internal static List<OverseasSiteModel> InYearUpdateOverseasSites(int year)
    {
        var accreditedFrom = $"{year}-01-01T00:00:00Z";
        List<OverseasSiteModel> sites =
        [
            InYearChangeOrs(
                Ors(
                    902501,
                    "001",
                    "Gdansk Recykling Sp. z o.o.",
                    "902501 Harbour Estate",
                    "Poland",
                    accreditedFrom,
                    [
                        InterimSite(902511, "001", "Gdynia Transfer Hub", "Poland"),
                        InterimSite(902512, "002", "Szczecin Sorting Centre", "Poland"),
                    ]
                ),
                isEu: true,
                isOecd: true,
                coordinates: "54.3520, 18.6466",
                operationCodes: ["R3"],
                conditionsOfExport: true
            ),
            InYearChangeOrs(
                Ors(902502, "002", "Porto Reciclagem Lda", "902502 Harbour Estate", "Portugal", accreditedFrom, []),
                isEu: true,
                isOecd: true,
                coordinates: "41.1579, -8.6291",
                operationCodes: ["R3"],
                conditionsOfExport: true
            ),
            InYearChangeOrs(
                Ors(902503, "003", "Milano Riciclo SpA", "902503 Harbour Estate", "Italy", accreditedFrom, []),
                isEu: true,
                isOecd: true,
                coordinates: "45.4642, 9.1900",
                operationCodes: ["R3"],
                conditionsOfExport: true
            ),
            InYearChangeOrs(
                Ors(902504, "004", "Ghent Recycling NV", "902504 Harbour Estate", Belgium, null, []),
                isEu: true,
                isOecd: true,
                coordinates: "51.0543, 3.7174",
                operationCodes: ["R3"],
                conditionsOfExport: true
            ),
            InYearChangeOrs(
                Ors(
                    902505,
                    "005",
                    "Vienna Recycling GmbH",
                    "902505 Harbour Estate",
                    "Austria",
                    null,
                    [InterimSite(902514, "003", "Graz Transfer Hub", "Austria")]
                ),
                isEu: true,
                isOecd: true,
                coordinates: "48.2082, 16.3738",
                operationCodes: ["R3"],
                conditionsOfExport: true
            ),
        ];
        sites.ForEach(InterimSiteSync.SyncMirror);
        return sites;
    }

    // RA-600 (org 50043): one accredited ORS and registered ones, all complete, EU and OECD, so adding them all is
    // over GOV.UK Pay's card limit. Site ids 9043xx. RA-934: the limit is now £50,000, so
    // DevExporterOrg.OverCardLimitExtraSites more registered ones (ORS 018 on, site ids 911001 on) make
    // DevExporterOrg.OverCardLimitSites; the first 17 are left as they were.
    internal static List<OverseasSiteModel> OverCardLimitOverseasSites(int year) =>
    [
        .. ManyRegisteredSites(
            year,
            904300,
            1 + DevExporterOrg.OverCardLimitOriginalRegisteredSites,
            "Over Limit Site",
            "Dock Estate"
        ),
        .. ManyRegisteredSites(
            year,
            911000,
            DevExporterOrg.OverCardLimitExtraSites,
            "Over Limit Site",
            "Dock Estate",
            accredited: 0,
            firstOrs: 18
        ),
    ];

    // RA-600 (org 50044): one accredited ORS and twenty registered ones, all complete, EU and OECD. Site ids 9044xx.
    // RA-934: and DevExporterOrg.OverCardLimitSites more registered ones (ORS 022 on, site ids 910001 on), so
    // adding them all is over GOV.UK Pay's £50,000 card limit; the first 21 are left as they were.
    internal static List<OverseasSiteModel> PaymentJourneysOverseasSites(int year) =>
    [
        .. ManyRegisteredSites(year, 904400, 21, "Journey Site", "Wharf Estate"),
        .. ManyRegisteredSites(
            year,
            910000,
            DevExporterOrg.OverCardLimitSites,
            "Journey Site",
            "Wharf Estate",
            accredited: 0,
            firstOrs: 22
        ),
    ];

    // RA-932 (org 50051, Scotland): one accredited ORS and three registered ones, all complete, EU and OECD, so each
    // can be added (a charge) with nothing to answer and no BES evidence. Site ids 9051xx.
    internal static List<OverseasSiteModel> ResumePayScotlandOverseasSites(int year) =>
        ManyRegisteredSites(year, 905100, 4, "Resume Site", "Firth Estate");

    // RA-935 (org 50052, steel): two accredited ORSs, EU and OECD so no BES evidence is needed, lacking answers an
    // update must add: ORS 001 the conditions of export, ORS 002 its recycling operations and Basel codes as well, as a
    // Re/Ex import leaves an ORS. Site ids 9052xx.
    internal static List<OverseasSiteModel> SteelMissingAnswersOverseasSites(int year)
    {
        var accreditedFrom = $"{year}-01-01T00:00:00Z";
        List<OverseasSiteModel> sites =
        [
            InYearChangeOrs(
                Ors(905201, "001", "Duisburg Stahl GmbH", "905201 Steel Quay", "Germany", accreditedFrom, []),
                isEu: true,
                isOecd: true,
                coordinates: "51.4344, 6.7623",
                operationCodes: ["R4"]
            ),
            InYearChangeOrs(
                Ors(905202, "002", "Bilbao Acero SA", "905202 Steel Quay", "Spain", accreditedFrom, []),
                isEu: true,
                isOecd: true,
                coordinates: "43.2630, -2.9350",
                wasteDetails: false
            ),
        ];
        // ORS 002 keeps its rejected-loads arrangements: only the answers an update may add are missing.
        sites[1].RepatriatedLoads = "Rejected loads are returned to the UK exporter.";
        sites.ForEach(InterimSiteSync.SyncMirror);
        return sites;
    }

    // The first <paramref name="accredited"/> sites accredited from the start of the year, the rest registered only.
    // Site ids follow <paramref name="firstSiteId"/> and ORS ids count up from <paramref name="firstOrs"/>, so a second
    // block for the same org carries on from the first's ORS ids.
    private static List<OverseasSiteModel> ManyRegisteredSites(
        int year,
        int firstSiteId,
        int count,
        string namePrefix,
        string estate,
        int accredited = 1,
        int firstOrs = 1
    )
    {
        var accreditedFrom = $"{year}-01-01T00:00:00Z";
        string[] countries = ["France", "Germany", "Spain", "Italy", "Netherlands", Belgium, "Poland", "Portugal"];
        var models = Enumerable
            .Range(1, count)
            .Select(i =>
            {
                var ors = firstOrs + i - 1;
                var country = countries[(ors - 1) % countries.Length];
                var siteId = firstSiteId + i;
                return InYearChangeOrs(
                    Ors(
                        siteId,
                        ors.ToString("D3", System.Globalization.CultureInfo.InvariantCulture),
                        $"{namePrefix} {ors:D2} ({country})",
                        $"{siteId} {estate}",
                        country,
                        i <= accredited ? accreditedFrom : null,
                        []
                    ),
                    isEu: true,
                    isOecd: true,
                    coordinates: "50.0000, 5.0000",
                    operationCodes: ["R3"],
                    conditionsOfExport: true
                );
            })
            .ToList();
        models.ForEach(InterimSiteSync.SyncMirror);
        return models;
    }

    // RA-600 (org 50042): two accredited ORSs to change and five registered ones to add, all complete, EU
    // and OECD (so adding one needs no BES evidence), for one request with paid adds and free updates. Site ids
    // 9042xx.
    internal static List<OverseasSiteModel> InYearMixedOverseasSites(int year)
    {
        var accreditedFrom = $"{year}-01-01T00:00:00Z";
        (int Id, string Name, string Country, string Coordinates, bool Accredited)[] sites =
        [
            (904201, "Antwerp Kunststof NV", Belgium, "51.2194, 4.4025", true),
            (904202, "Bremen Recycling GmbH", "Germany", "53.0793, 8.8017", true),
            (904203, "Marseille Plastiques SAS", "France", "43.2965, 5.3698", false),
            (904204, "Valencia Reciclaje SL", "Spain", "39.4699, -0.3763", false),
            (904205, "Genova Riciclo Srl", "Italy", "44.4056, 8.9463", false),
            (904206, "Aarhus Genbrug ApS", "Denmark", "56.1629, 10.2039", false),
            (904207, "Dublin Polymer Recovery Ltd", "Ireland", "53.3498, -6.2603", false),
        ];
        var models = sites
            .Select(
                (s, i) =>
                    InYearChangeOrs(
                        Ors(
                            s.Id,
                            (i + 1).ToString("D3", System.Globalization.CultureInfo.InvariantCulture),
                            s.Name,
                            $"{s.Id} Quayside Estate",
                            s.Country,
                            s.Accredited ? accreditedFrom : null,
                            []
                        ),
                        isEu: true,
                        isOecd: true,
                        coordinates: s.Coordinates,
                        operationCodes: ["R3"],
                        conditionsOfExport: true
                    )
            )
            .ToList();
        models.ForEach(InterimSiteSync.SyncMirror);
        return models;
    }

    // The contact and waste details a registration holds, and only the given coordinates, R codes
    // and conditions of export. RA-667: without wasteDetails, no Basel/OECD code or rejected-loads
    // arrangements either, which RA-492 then asks for.
    private static OverseasSiteModel InYearChangeOrs(
        OverseasSiteModel site,
        bool isEu,
        bool isOecd,
        string? coordinates = null,
        List<string>? operationCodes = null,
        bool? conditionsOfExport = null,
        bool wasteDetails = true
    )
    {
        site.IsEu = isEu;
        site.IsOecd = isOecd;
        site.Coordinates = coordinates;
        site.OperationCodes = operationCodes ?? [];
        site.ConditionsOfExport = conditionsOfExport;
        site.ContactName = "Site Manager";
        site.ContactEmail = $"site{site.SiteId}@example.com";
        site.ContactPhone = "+44 1234 567890";
        if (wasteDetails)
        {
            site.Code1 = "B3011";
            site.RepatriatedLoads = "Rejected loads are returned to the UK exporter.";
        }
        return site;
    }

    // One physical site serving two ORSs: a separate copy under each, so withdrawing it from one ORS
    // leaves the other untouched.
    private static InterimSiteModel AntwerpInterimSite(int siteId, string siteNumber) =>
        InterimSite(siteId, siteNumber, "Antwerp Transfer Hub", Belgium);

    private static InterimSiteModel InterimSite(
        int siteId,
        string siteNumber,
        string siteName,
        string country,
        List<string>? operationCodes = null
    ) =>
        new()
        {
            SiteId = siteId,
            SiteNumber = siteNumber,
            SiteName = siteName,
            Country = country,
            AddressLine1 = "1 Quay Street",
            TownOrCity = "Port",
            ContactName = "Alex Morgan",
            ContactEmail = "alex.morgan@example.com",
            ContactPhone = "0123456789",
            OperationCodes = operationCodes ?? ["R3", "R13"],
        };
}
