using System.Globalization;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.DevSeed;

/// <summary>
/// A dedicated dev and e2e exporter: an org in the stub ReEx registry
/// (<see cref="Organisation.Services.FakeOrganisationPersistence"/>) that
/// <see cref="AccreditationApplication.Startup.DevExporterAccreditationSeedService"/> gives an Approved current-year
/// registration and its plastic <see cref="Applications"/>, plus an Approved current-year registration and
/// accreditation for its <see cref="Reprocessor"/> if it has one. Both use these values, so the two agree.
/// </summary>
/// <remarks>
/// The frontend mirrors these ids and names in src/server/common/constants/test-orgs.js, and the numbers in its
/// stub (stub-manage-accreditations.js), as do the fe-tests fixtures (test/fixtures/manage-exporter-org.js,
/// in-year-change-org.js, RA-765's reapply-orgs.js and RA-932's resume-pay-scotland-org.js); keep all three in step.
/// </remarks>
internal sealed class DevExporterOrg
{
    /// <summary>
    /// RA-425: the material dashboard pages (/manage) and their ra-425 e2e journey. RA-697: also a glass
    /// reprocessor, and both accreditations have seeded change requests (AccreditationChanges.DevChangeRequestSeedService).
    /// </summary>
    internal static readonly DevExporterOrg Manage = new()
    {
        OrgId = 50018,
        Name = "Manage Accreditation Test Ltd",
        TradingName = "Manage Accreditation Test",
        Email = "info@manageaccreditationtest.co.uk",
        CompaniesHouseNumber = "12345018",
        AddressLine1 = "18 Harbour Road",
        Town = "Felixstowe",
        Postcode = "IP11 3AB",
        // RA-497 AC18: where the granted upgrade DevChangeRequestSeedService gives both accreditations left them.
        TonnageBand = PlannedTonnageBand.UpTo5000,
        Reprocessor = new DevReprocessorRegistration
        {
            OrgId = 50018,
            Material = MaterialType.Glass,
            GlassRecyclingProcess = GlassRecyclingProcess.Remelt,
            Sequence = 2,
            AddressLine1 = "Unit 18, Furnace Lane",
            Town = "Doncaster",
            Postcode = "DN4 5HT",
        },
    };

    /// <summary>
    /// RA-492: the in-year "add a registered ORS to your accreditation" journey and its e2e spec. Its own org, so
    /// that journey's change requests never alter what RA-425's spec sees.
    /// </summary>
    internal static readonly DevExporterOrg InYearChange = new()
    {
        OrgId = 50019,
        Name = "In-Year Change Exports Ltd",
        TradingName = "In-Year Change Exports",
        Email = "info@inyearchangeexports.co.uk",
        CompaniesHouseNumber = "12345019",
        AddressLine1 = "Change House",
        Town = "Hull",
        Postcode = "HU1 1AA",
    };

    /// <summary>RA-697: an Approved exporter with no change requests, for the in-year change pages' empty states.</summary>
    internal static readonly DevExporterOrg NoChangeRequests = new()
    {
        OrgId = 50020,
        Name = "No Change Requests Ltd",
        TradingName = "No Change Requests",
        Email = "info@nochangerequests.co.uk",
        CompaniesHouseNumber = "12345020",
        AddressLine1 = "20 Dock Street",
        Town = "Grimsby",
        Postcode = "DN31 3AA",
        // RA-497: the lowest band, which mgmt-tests' tonnage upgrade specs reset it to.
        TonnageBand = PlannedTonnageBand.UpTo500,
    };

    /// <summary>
    /// RA-697: an Approved exporter registration with no accreditation in any year, for the registration-only
    /// manage pages.
    /// </summary>
    internal static readonly DevExporterOrg RegistrationOnly = new()
    {
        OrgId = 50021,
        Name = "Registration Only Exports Ltd",
        TradingName = "Registration Only Exports",
        Email = "info@registrationonlyexports.co.uk",
        CompaniesHouseNumber = "12345021",
        AddressLine1 = "21 Quay Road",
        Town = "Southampton",
        Postcode = "SO14 3AA",
        Applications = [],
    };

    /// <summary>
    /// RA-697: an Approved exporter registration with no accreditation and no registered ORSs, for the
    /// overseas-sites page's empty Accredited and Registered tabs.
    /// </summary>
    internal static readonly DevExporterOrg NoOverseasSites = new()
    {
        OrgId = 50022,
        Name = "No Overseas Sites Exports Ltd",
        TradingName = "No Overseas Sites Exports",
        Email = "info@nooverseassitesexports.co.uk",
        CompaniesHouseNumber = "12345022",
        AddressLine1 = "22 Wharf Street",
        Town = "Liverpool",
        Postcode = "L3 4AA",
        Applications = [],
    };

    /// <summary>
    /// RA-812: an Approved exporter whose ORS withdrawals Case Management has decided: one granted, which took its
    /// ORS and interim site off the accreditation, and one refused. Its own org, so no other spec's seeded data
    /// changes.
    /// </summary>
    internal static readonly DevExporterOrg WithdrawnOrs = new()
    {
        OrgId = 50050,
        Name = "Withdrawn Sites Exports Ltd",
        TradingName = "Withdrawn Sites Exports",
        Email = "info@withdrawnsitesexports.example.com",
        CompaniesHouseNumber = "XX050050",
        AddressLine1 = "50 Harbour Road",
        Town = "Plymouth",
        Postcode = "PL1 3AA",
    };

    /// <summary>
    /// RA-932: a Scotland (SEPA) exporter for fe-tests' resume-to-pay spec, which submits a charged in-year change
    /// and comes back to pay it: SEPA takes no card payments, so the operator goes straight to bank transfer. Its own
    /// org, kept out of <see cref="PaymentScenarios"/> so the manual payment test data script never resets it.
    /// </summary>
    internal static readonly DevExporterOrg ResumePayScotland = new()
    {
        OrgId = 50051,
        Nation = Nation.Scotland,
        Name = "Resume Pay Scotland Ltd",
        TradingName = "Resume Pay Scotland",
        Email = "info@resumepayscotland.example.com",
        CompaniesHouseNumber = "XX050051",
        AddressLine1 = "51 Leith Walk",
        Town = "Edinburgh",
        Postcode = "EH6 5AA",
    };

    /// <summary>
    /// RA-935: a steel exporter, the only one not plastic, whose approved ORSs lack answers an update of them must add,
    /// as a Re/Ex import leaves them: ORS 001 the conditions of export (asked only of steel and aluminium), ORS 002 its
    /// recycling operations and Basel codes too.
    /// </summary>
    internal static readonly DevExporterOrg SteelMissingAnswers = new()
    {
        OrgId = 50052,
        Material = MaterialType.Steel,
        Name = "Steel Missing Answers Exports Ltd",
        TradingName = "Steel Missing Answers Exports",
        Email = "info@steelmissinganswers.example.com",
        CompaniesHouseNumber = "XX050052",
        AddressLine1 = "52 Foundry Lane",
        Town = "Sheffield",
        Postcode = "S1 2AA",
    };

    /// <summary>
    /// RA-682: an Approved exporter for the in-year ORS update journey, kept apart from RA-492's org 50019 so the
    /// update spec's changes, grants and adds never alter what RA-492's specs see. Three accredited ORSs (one with
    /// two interim sites) to change, and two registered ones to add in the same request.
    /// </summary>
    internal static readonly DevExporterOrg InYearUpdate = new()
    {
        OrgId = 50025,
        Name = "In-Year Update Exports Ltd",
        TradingName = "In-Year Update Exports",
        Email = "info@inyearupdateexports.co.uk",
        CompaniesHouseNumber = "12345025",
        AddressLine1 = "25 Harbour Road",
        Town = "Bristol",
        Postcode = "BS1 5AA",
    };

    /// <summary>
    /// RA-600: an Approved exporter for a mixed in-year change, many paid adds alongside free updates in one
    /// request. Two accredited ORSs to change and five registered ones to add.
    /// </summary>
    internal static readonly DevExporterOrg InYearMixed = new()
    {
        OrgId = 50042,
        Name = "In-Year Mixed Exports Ltd",
        TradingName = "In-Year Mixed Exports",
        Email = "info@inyearmixedexports.example.com",
        CompaniesHouseNumber = "XX050042",
        AddressLine1 = "42 Quayside",
        Town = "Newcastle",
        Postcode = "NE1 3AA",
    };

    /// <summary>
    /// RA-934: the fewest registered ORSs whose £328-each charge is over GOV.UK Pay's £50,000 card limit
    /// (152 x £328 = £49,856; 153 x £328 = £50,184). The over-limit seed orgs (50035, 50043, 50044) use it.
    /// </summary>
    internal const int OverCardLimitSites = 153;

    /// <summary>
    /// RA-600: the registered ORSs <see cref="OverCardLimit"/> first had (904302 to 904317), kept as they were.
    /// </summary>
    internal const int OverCardLimitOriginalRegisteredSites = 16;

    /// <summary>
    /// RA-934: the registered ORSs <see cref="OverCardLimit"/> gains to reach <see cref="OverCardLimitSites"/>.
    /// </summary>
    internal const int OverCardLimitExtraSites = OverCardLimitSites - OverCardLimitOriginalRegisteredSites;

    /// <summary>
    /// RA-600: an Approved exporter with enough registered ORSs (RA-934: 153, £50,184) that adding them all costs
    /// more than GOV.UK Pay's £50,000 card limit, so the request must be paid by bank transfer.
    /// </summary>
    internal static readonly DevExporterOrg OverCardLimit = new()
    {
        OrgId = 50043,
        Name = "Over Limit Exports Ltd",
        TradingName = "Over Limit Exports",
        Email = "info@overlimitexports.example.com",
        CompaniesHouseNumber = "XX050043",
        AddressLine1 = "43 Dock Road",
        Town = "Tilbury",
        Postcode = "RM18 7AA",
    };

    /// <summary>
    /// RA-600: an Approved exporter with twenty registered ORSs, so card and bank transfer journeys (declined,
    /// cancelled, failed, paid) can be run again and again without freeing sites in Case Management.
    /// RA-934: and 153 more, to add all at once for a charge over the £50,000 card limit.
    /// </summary>
    internal static readonly DevExporterOrg PaymentJourneys = new()
    {
        OrgId = 50044,
        Name = "Payment Journeys Exports Ltd",
        TradingName = "Payment Journeys Exports",
        Email = "info@paymentjourneysexports.example.com",
        CompaniesHouseNumber = "XX050044",
        AddressLine1 = "44 Wharf Road",
        Town = "Ipswich",
        Postcode = "IP3 0AA",
    };

    /// <summary>
    /// RA-600: manual test orgs, one per payment scenario, each named for its scenario. <c>Accredited</c> ORSs can be
    /// updated (no charge); <c>Registered</c> ones can be added (charged). Site ids 9030xx to 9049xx, and 9120xx to
    /// 9121xx for 50035 (RA-934).
    /// </summary>
    internal static readonly IReadOnlyList<PaymentScenario> PaymentScenarios =
    [
        new(Scenario(50030, "Pay Test A One Paid Card Ltd"), Accredited: 1, Registered: 1),
        new(Scenario(50031, "Pay Test B One Paid Bank Ltd"), Accredited: 1, Registered: 1),
        new(Scenario(50032, "Pay Test C One Free Ltd"), Accredited: 1, Registered: 0),
        new(Scenario(50033, "Pay Test D Mixed Card Ltd"), Accredited: 3, Registered: 5),
        new(Scenario(50034, "Pay Test E Mixed Bank Ltd"), Accredited: 3, Registered: 5),
        // RA-934: 153 registered (153 x £328 = £50,184), over the £50,000 card limit: too many for 9035xx, so
        // 912001 (accredited) and 912002 to 912154 (registered).
        new(
            Scenario(50035, "Pay Test F Over Limit Ltd"),
            Accredited: 1,
            Registered: OverCardLimitSites,
            SiteIdBlock: 912000
        ),
        // Nothing raised yet: the operator adds sites, submits and pays straight after the declaration.
        new(Scenario(50036, "Pay Test G Direct Card Ltd"), Accredited: 5, Registered: 5),
        new(Scenario(50037, "Pay Test H Direct Bank Ltd"), Accredited: 5, Registered: 5),
        // One per regulator, to check each agency's routing: GOV.UK Pay takes cards for the EA and NRW only, so SEPA
        // and NIEA are bank transfer only, and each shows its own bank details and payment reference.
        new(Scenario(50038, "Pay Test I England Ltd"), Accredited: 1, Registered: 3),
        new(Scenario(50039, "Pay Test J Wales Ltd", Nation.Wales, "Cardiff", "CF10 1AA"), Accredited: 1, Registered: 3),
        new(Scenario(50040, "Pay Test K Scotland Ltd", Nation.Scotland, "Edinburgh", "EH1 1AA"), Accredited: 1, Registered: 3),
        new(
            Scenario(50041, "Pay Test L Northern Ireland Ltd", Nation.NorthernIreland, "Belfast", "BT1 1AA"),
            Accredited: 1,
            Registered: 3
        ),
        // Nothing raised: for general exploratory testing, across all four regulators.
        // RA-497: fe-tests' tonnage band upgrade spec upgrades 50045 from the lowest band; 50046 is on the middle one.
        new(
            Scenario(50045, "Explore Test M England Ltd", tonnageBand: PlannedTonnageBand.UpTo500),
            Accredited: 5,
            Registered: 5
        ),
        new(
            Scenario(50046, "Explore Test N England Ltd", tonnageBand: PlannedTonnageBand.UpTo5000),
            Accredited: 5,
            Registered: 5
        ),
        // RA-497 (review BE F11): 50047 on the lowest tonnage band, to upgrade, and 50048 on the top band, which has
        // none to offer; no other seeded accreditation is on the top band. fe-tests' tonnage band upgrade spec reads
        // 50048's top band page and takes 50047's band away for a while, to see the lowest band assumed.
        new(
            Scenario(50047, "Explore Test O Wales Ltd", Nation.Wales, "Swansea", "SA1 1AA", PlannedTonnageBand.UpTo500),
            Accredited: 5,
            Registered: 5
        ),
        new(
            Scenario(
                50048,
                "Explore Test P Scotland Ltd",
                Nation.Scotland,
                "Glasgow",
                "G1 1AA",
                PlannedTonnageBand.Over10000
            ),
            Accredited: 5,
            Registered: 5
        ),
        new(
            Scenario(50049, "Explore Test Q Northern Ireland Ltd", Nation.NorthernIreland, "Derry", "BT48 6AA"),
            Accredited: 5,
            Registered: 5
        ),
    ];

    /// <summary>
    /// Site ids follow <see cref="FirstSiteId"/>: by default the org's own block of 100 (9030xx for 50030), or
    /// <paramref name="SiteIdBlock"/> for an org with too many sites to fit one.
    /// </summary>
    internal sealed record PaymentScenario(DevExporterOrg Org, int Accredited, int Registered, int? SiteIdBlock = null)
    {
        internal int FirstSiteId => SiteIdBlock ?? 900000 + ((Org.OrgId - 50000) * 100);
        internal IEnumerable<int> SiteIds => Enumerable.Range(FirstSiteId + 1, Accredited + Registered);
    }

    private static DevExporterOrg Scenario(
        int orgId,
        string name,
        Nation nation = Nation.England,
        string town = "Reading",
        string postcode = "RG1 1AA",
        PlannedTonnageBand? tonnageBand = null
    ) =>
        new()
        {
            OrgId = orgId,
            TonnageBand = tonnageBand ?? DefaultTonnageBand(orgId),
            Nation = nation,
            Name = name,
            TradingName = name.Replace(" Ltd", "", StringComparison.Ordinal),
            Email = $"info@paytest{orgId}.example.com",
            CompaniesHouseNumber = $"XX0{orgId}",
            AddressLine1 = $"{orgId - 50000} Test Street",
            Town = town,
            Postcode = postcode,
        };


    // RA-765: four exporters whose applications, by year relative to the clock's (Y), set which accreditation year
    // the manage page's apply banner offers. Their own orgs, so no other spec's data changes what the banner offers.

    /// <summary>RA-765: Approved Y-1 only, so the banner offers the current year.</summary>
    internal static readonly DevExporterOrg ReapplyCurrentYear = new()
    {
        OrgId = 50026,
        Name = "Reapply Current Year Ltd",
        TradingName = "Reapply Current Year",
        Email = "info@reapplycurrentyear.co.uk",
        CompaniesHouseNumber = "12345026",
        AddressLine1 = "26 Quay Street",
        Town = "Ipswich",
        Postcode = "IP3 0AA",
        Applications = [new(-1, ApplicationStatus.Approved)],
    };

    /// <summary>RA-765: Approved Y and Submitted Y+1, so the banner is hidden.</summary>
    internal static readonly DevExporterOrg AppliedNextYear = new()
    {
        OrgId = 50027,
        Name = "Applied Next Year Ltd",
        TradingName = "Applied Next Year",
        Email = "info@appliednextyear.co.uk",
        CompaniesHouseNumber = "12345027",
        AddressLine1 = "27 Quay Street",
        Town = "Ipswich",
        Postcode = "IP3 0AB",
        Applications = [new(0, ApplicationStatus.Approved), new(1, ApplicationStatus.Submitted)],
    };

    /// <summary>
    /// RA-765: Approved Y and Rejected (shown as Refused) Y+1, so the banner offers next year and the apply page
    /// shows the refused application with "start new".
    /// </summary>
    internal static readonly DevExporterOrg RefusedNextYear = new()
    {
        OrgId = 50028,
        Name = "Refused Next Year Ltd",
        TradingName = "Refused Next Year",
        Email = "info@refusednextyear.co.uk",
        CompaniesHouseNumber = "12345028",
        AddressLine1 = "28 Quay Street",
        Town = "Ipswich",
        Postcode = "IP3 0AD",
        Applications = [new(0, ApplicationStatus.Approved), new(1, ApplicationStatus.Rejected)],
    };

    /// <summary>RA-765: Approved Y-2 only (lapsed), so the banner offers the current year, seeded from Y-2.</summary>
    internal static readonly DevExporterOrg LapsedAccreditation = new()
    {
        OrgId = 50029,
        Name = "Lapsed Accreditation Ltd",
        TradingName = "Lapsed Accreditation",
        Email = "info@lapsedaccreditation.co.uk",
        CompaniesHouseNumber = "12345029",
        AddressLine1 = "29 Quay Street",
        Town = "Ipswich",
        Postcode = "IP3 0AE",
        Applications = [new(-2, ApplicationStatus.Approved)],
    };

    // Before All, which reads it: static fields initialise in order.
    /// <summary>RA-765: the dedicated exporters for the manage page's apply banner.</summary>
    internal static readonly IReadOnlyList<DevExporterOrg> Reapply =
    [
        ReapplyCurrentYear,
        AppliedNextYear,
        RefusedNextYear,
        LapsedAccreditation,
    ];

    internal static readonly IReadOnlyList<DevExporterOrg> All =
    [
        Manage,
        InYearChange,
        NoChangeRequests,
        RegistrationOnly,
        NoOverseasSites,
        WithdrawnOrs,
        ResumePayScotland,
        SteelMissingAnswers,
        InYearUpdate,
        InYearMixed,
        OverCardLimit,
        PaymentJourneys,
        .. PaymentScenarios.Select(s => s.Org),
        .. Reapply,
    ];

    private DevExporterOrg() { }

    internal required int OrgId { get; init; }
    internal string OrganisationId => OrgId.ToString(CultureInfo.InvariantCulture);

    // The ReEx registration id, shaped like the stub registry's others, e.g. aaa000000000000000050018.
    internal ObjectId RegistrationId => ObjectId.Parse($"aaa{OrgId:D21}");
    internal required string Name { get; init; }
    internal required string TradingName { get; init; }
    internal required string Email { get; init; }
    internal required string CompaniesHouseNumber { get; init; }
    /// <summary>The exporter registration's material: plastic, but for RA-935's <see cref="SteelMissingAnswers"/>.</summary>
    internal MaterialType Material { get; init; } = MaterialType.Plastic;
    internal string PermitNumber => $"WML{OrgId}";
    internal required string AddressLine1 { get; init; }
    internal required string Town { get; init; }
    internal required string Postcode { get; init; }
    internal string RegisteredAddress => $"{AddressLine1}, {Town}, {Postcode}";

    /// <summary>
    /// RA-600: the regulator's nation. England unless a payment scenario, or RA-932's
    /// <see cref="ResumePayScotland"/>, says otherwise.
    /// </summary>
    internal Nation Nation { get; init; } = Nation.England;

    /// <summary>The stub ReEx registry's nation and regulator code for <see cref="Nation"/>.</summary>
    internal string NationName =>
        Nation switch
        {
            Nation.Wales => "wales",
            Nation.Scotland => "scotland",
            Nation.NorthernIreland => "northern_ireland",
            _ => "england",
        };

    internal string RegulatorCode =>
        Nation switch
        {
            Nation.Wales => "nrw",
            Nation.Scotland => "sepa",
            Nation.NorthernIreland => "niea",
            _ => "ea",
        };

    /// <summary>
    /// The exporter registration's plastic accreditation applications: by default one Approved for the current year,
    /// and none for an org the seed gives a registration but no accreditation (RA-697).
    /// </summary>
    internal IReadOnlyList<DevExporterApplication> Applications { get; init; } =
        [new(0, ApplicationStatus.Approved)];

    /// <summary>
    /// RA-497 AC18: the planned tonnage band of its accreditations (exporter and reprocessor), so a fresh stack can
    /// upgrade any of them with no Mongo edit. Every real accreditation has one: the application cannot be submitted
    /// without it. Unless set, one of the three bands below the top, by org id, so the bands are mixed across orgs.
    /// </summary>
    internal PlannedTonnageBand TonnageBand
    {
        get => _tonnageBand ?? DefaultTonnageBand(OrgId);
        init => _tonnageBand = value;
    }

    private readonly PlannedTonnageBand? _tonnageBand;

    // A method, not a table: the orgs above are built during static initialisation, before a later field would be.
    private static PlannedTonnageBand DefaultTonnageBand(int orgId) =>
        (orgId % 3) switch
        {
            0 => PlannedTonnageBand.UpTo500,
            1 => PlannedTonnageBand.UpTo5000,
            _ => PlannedTonnageBand.UpTo10000,
        };

    /// <summary>The org's reprocessor registration, if it has one besides its exporter registration.</summary>
    internal DevReprocessorRegistration? Reprocessor { get; init; }

    internal static DevExporterOrg? Find(int orgId) => All.FirstOrDefault(o => o.OrgId == orgId);

    // Both numbers follow the clock, so the stub registry, the registration version and the
    // accreditation agree in any year, e.g. R26EX0500180001PL.
    internal string RegistrationNumberFor(int year) =>
        RegulatoryNumberFormat
            .For(
                new RegulatoryNumberSpec
                {
                    Nation = Nation,
                    IsExporter = true,
                    OrgId = OrgId,
                    Material = Material,
                    Year = year,
                }
            )
            .RegistrationNumber(sequence: 1);

    // As ReEx issued the 2026 numbers, the registration's sequence, e.g. A26EX0500180001PL. Every
    // year keeps it, as a continuous renewal would.
    internal string AccreditationNumberFor(int year) =>
        DevAccreditationNumber.For(year, RegistrationNumberFor(year));
}

/// <summary>
/// RA-765: an accreditation application the dev seed gives a dedicated exporter's registration, for the year
/// <paramref name="YearOffset"/> years from the clock's, with <paramref name="Status"/>.
/// </summary>
internal sealed record DevExporterApplication(int YearOffset, ApplicationStatus Status);

/// <summary>
/// RA-697: a dedicated org's reprocessor registration, which the seed accredits alongside its exporter one. Its own
/// ReEx registration id (bbb + org id), registration sequence and application id, so the two never collide.
/// </summary>
internal sealed class DevReprocessorRegistration
{
    internal required int OrgId { get; init; }

    // e.g. bbb000000000000000050018.
    internal ObjectId RegistrationId => ObjectId.Parse($"bbb{OrgId:D21}");
    internal required MaterialType Material { get; init; }
    internal GlassRecyclingProcess? GlassRecyclingProcess { get; init; }

    // The exporter registration is sequence 1.
    internal required int Sequence { get; init; }
    internal required string AddressLine1 { get; init; }
    internal required string Town { get; init; }
    internal required string Postcode { get; init; }
    internal string SiteAddress => $"{AddressLine1}, {Town}, {Postcode}";

    // e.g. R26ER0500180002GR.
    internal string RegistrationNumberFor(int year) =>
        RegulatoryNumberFormat
            .For(
                new RegulatoryNumberSpec
                {
                    Nation = Nation.England,
                    IsExporter = false,
                    OrgId = OrgId,
                    Material = Material,
                    GlassRecyclingProcess = GlassRecyclingProcess,
                    Year = year,
                }
            )
            .RegistrationNumber(Sequence);

    // e.g. A26ER0500180002GR, built as the exporter registration's is.
    internal string AccreditationNumberFor(int year) =>
        DevAccreditationNumber.For(year, RegistrationNumberFor(year));
}

/// <summary>
/// A dev seed's accreditation number: <c>A</c>, the year, then the registration number from its
/// fourth character, so the sequence is the registration's. That is how many 2026 numbers ReEx
/// issued looked, and the operator E2E tests expect these exact numbers. It stands for an
/// accreditation that already exists, not one this service issues: approval issues a new number
/// with <see cref="AccreditationNumberRules"/>, which never reuses the registration's sequence.
/// </summary>
internal static class DevAccreditationNumber
{
    internal static string For(int year, string registrationNumber) =>
        $"A{year % 100:D2}{registrationNumber[3..]}";
}
