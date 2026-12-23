using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Organisation.Models;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Organisation.Services;

// In-memory ReEx organisation fixtures for StubReExApiAdapter's dev-mode responses.
public class FakeOrganisationPersistence
{
    private const string BusinessTypeUnincorporated = "unincorporated";
    private const string WasteProcessingTypeExporter = "exporter";
    private const string WasteProcessingTypeReprocessor = "reprocessor";
    private const string NationEngland = "england";
    private const string RoleDirector = "Director";

    // RA-806: ReEx's registration statuses, which StubReExApiAdapter carries to the seed. Every fixture registration is
    // approved, as one holding or applying for an accreditation is in ReEx; 50024 is created, for the refusal case.
    private const string RegistrationStatusApproved = "approved";
    private const string RegistrationStatusCreated = "created";

    public static readonly ObjectId Reg50001 = ObjectId.Parse("aaa000000000000000050001");
    public static readonly ObjectId Reg50002 = ObjectId.Parse("aaa000000000000000050002");
    public static readonly ObjectId Reg50003 = ObjectId.Parse("aaa000000000000000050003");
    public static readonly ObjectId Reg50005 = ObjectId.Parse("aaa000000000000000050005");
    public static readonly ObjectId Reg50006 = ObjectId.Parse("aaa000000000000000050006");
    public static readonly ObjectId Reg50011 = ObjectId.Parse("aaa000000000000000050011");
    public static readonly ObjectId Reg50013 = ObjectId.Parse("aaa000000000000000050013");
    public static readonly ObjectId Reg50014 = ObjectId.Parse("aaa000000000000000050014");
    public static readonly ObjectId Reg50015 = ObjectId.Parse("aaa000000000000000050015");
    public static readonly ObjectId Reg50016 = ObjectId.Parse("aaa000000000000000050016");
    public static readonly ObjectId Reg50017 = ObjectId.Parse("aaa000000000000000050017");
    public static readonly ObjectId Reg50023 = ObjectId.Parse("aaa000000000000000050023");
    public static readonly ObjectId Reg50024 = ObjectId.Parse("aaa000000000000000050024");

    // RA-690: each material's registration reference code. Perftest glass registrations have no
    // GlassRecyclingProcess, so they take "other" (GO), as StubReExApiAdapter does.
    private static readonly (string Material, string Code)[] PerfTestMaterials =
    [
        ("plastic", "PL"),
        ("glass", "GO"),
        ("steel", "ST"),
        ("aluminium", "AL"),
        ("paper", "PA"),
        ("wood", "WO"),
        ("fibre", "FB"),
    ];

    // RA-553: cycles the 100 perftest reprocessors/exporters evenly across all four
    // regulator nations, each with a real address in that nation, so the Case
    // Management service's nation filter (which reads Nation from SubmittedToRegulator,
    // not the address) sees more than just England for perftest data.
    private static readonly (
        string RegulatorCode,
        string Nation,
        char AgencyLetter,
        string Town,
        string Postcode
    )[] PerfTestRegulatorAreas =
    [
        ("ea", "england", 'E', "London", "SW1A 1AA"),
        ("sepa", "scotland", 'S', "Edinburgh", "EH1 1AA"),
        ("nrw", "wales", 'W', "Cardiff", "CF10 1AA"),
        ("niea", "northern_ireland", 'N', "Belfast", "BT1 1AA"),
    ];

    private readonly List<OrganisationModel> _store = new();
    private readonly object _lock = new();

    // The clock only dates the dedicated exporters' registration numbers, so they match the RA-425 dev seeds. It
    // is dated as each read returns it, not at construction, so a process running across 1 January
    // reports the new year's number.
    private readonly TimeProvider _clock;
    private readonly IConfiguration? _configuration;
    private readonly bool _includeDevExporters;

    public FakeOrganisationPersistence()
        : this(TimeProvider.System, includeDevExporters: false) { }

    /// <param name="includeDevExporters">
    /// Whether to include the dedicated exporters (<see cref="DevExporterOrg"/>: orgs 50018 to 50022, 50025 for RA-682, and 50026 to 50029 for RA-765), which only
    /// DevExporterAccreditationSeedService accredits.
    /// </param>
    /// <param name="configuration">For the current year override (<see cref="CurrentYear"/>), as the dev seeds use it.</param>
    public FakeOrganisationPersistence(
        TimeProvider clock,
        bool includeDevExporters,
        IConfiguration? configuration = null
    )
    {
        _clock = clock;
        _configuration = configuration;
        _includeDevExporters = includeDevExporters;

        _store.Add(
            new OrganisationModel
            {
                OrgId = 1,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes =
                [
                    WasteProcessingTypeReprocessor,
                    WasteProcessingTypeExporter,
                ],
                ReprocessingNations = [NationEngland, "wales"],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Operator Export Company",
                    TradingName = "Op Export Co",
                    RegistrationNumber = "R26ER0000010001PL",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "29 Acacia Road",
                        Town = "London",
                        Postcode = "SW1A 1AA",
                        Country = "England",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "General Blight",
                    Email = "general.blight@opexport.co.uk",
                    Phone = "01234567890",
                    Role = "Manager",
                },
                Users =
                [
                    new PersonModel { FullName = "Eric Twinge", Role = RoleDirector },
                    new PersonModel { FullName = "Crow", Role = RoleDirector },
                    new PersonModel { FullName = "Doctor Gloom", Role = RoleDirector },
                ],
            }
        );

        _store.Add(
            new OrganisationModel
            {
                OrgId = 2,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = "partnership",
                WasteProcessingTypes = [WasteProcessingTypeReprocessor],
                ReprocessingNations = ["scotland"],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Another Company",
                    RegistrationNumber = "R26SR0000020001PL",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "1 Example Street",
                        Town = "Edinburgh",
                        Postcode = "EH1 1AA",
                        Country = "Scotland",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Jane Example",
                    Email = "jane@anothercompany.co.uk",
                },
                Users = [new PersonModel { FullName = "Alice", Role = RoleDirector }],
            }
        );

        _store.Add(
            new OrganisationModel
            {
                OrgId = 3,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = "individual",
                WasteProcessingTypes = [WasteProcessingTypeExporter],
                ReprocessingNations = ["northern_ireland"],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Third Company",
                    RegistrationNumber = "R26NX0000030001PL",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "1 Example Street",
                        Town = "Belfast",
                        Postcode = "BT1 1AA",
                        Country = "Northern Ireland",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Aysha Shaikh",
                    Email = "aysha@thirdcompany.co.uk",
                },
                Users = [new PersonModel { FullName = "Aysha", Role = RoleDirector }],
            }
        );

        _store.Add(
            new OrganisationModel
            {
                OrgId = 50001,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeReprocessor],
                ReprocessingNations = [NationEngland],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "NEWDEV RECYCLING LIMITED",
                    TradingName = "NEWDEV RECYCLING LIMITED",
                    RegistrationNumber = "R26ER0500010001PL",
                    CompaniesHouseNumber = "12345001",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "UNIT 5",
                        Town = "Bolton",
                        Postcode = "BL4 7AQ",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Site Manager",
                    Email = "info@newdevrecycling.co.uk",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = Reg50001,
                        SiteId = "REG001",
                        Status = RegistrationStatusApproved,
                        Material = "plastic",
                        WasteProcessingType = WasteProcessingTypeReprocessor,
                        SiteAddress = new SiteAddressModel
                        {
                            Line1 = "UNIT 5",
                            Town = "Bolton",
                            Postcode = "BL4 7AQ",
                        },
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = "WML50001" },
                        ],
                    },
                ],
            }
        );

        _store.Add(
            new OrganisationModel
            {
                OrgId = 50002,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeReprocessor],
                ReprocessingNations = [NationEngland],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Beta Recycling Co",
                    TradingName = "Beta Recycling Co",
                    RegistrationNumber = "R26ER0500020001GR",
                    CompaniesHouseNumber = "12345002",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "Site Lane 002",
                        Town = "Siteville",
                        Postcode = "SIT3 OO2",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Site Manager",
                    Email = "info@betarecycling.co.uk",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = Reg50002,
                        SiteId = "REG002",
                        Status = RegistrationStatusApproved,
                        Material = "glass",
                        // RA-307: local-dev/e2e coverage for the "Glass - Remelt"
                        // display suffix, mapped to the enum by StubReExApiAdapter.
                        GlassRecyclingProcess = "glass_re_melt",
                        WasteProcessingType = WasteProcessingTypeReprocessor,
                        SiteAddress = new SiteAddressModel
                        {
                            Line1 = "Site Lane 002",
                            Town = "Siteville",
                            Postcode = "SIT3 OO2",
                        },
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = "WML50002" },
                        ],
                    },
                ],
            }
        );

        _store.Add(
            new OrganisationModel
            {
                OrgId = 50005,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeExporter],
                ReprocessingNations = [NationEngland],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Export Plastics Ltd",
                    TradingName = "Export Plastics",
                    RegistrationNumber = "R26EX0500050001PL",
                    CompaniesHouseNumber = "12345005",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "Export House",
                        Town = "Southampton",
                        Postcode = "SO14 2AQ",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Export Manager",
                    Email = "info@exportplastics.co.uk",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = Reg50005,
                        SiteId = "REG005",
                        Status = RegistrationStatusApproved,
                        Material = "plastic",
                        WasteProcessingType = WasteProcessingTypeExporter,
                        OverseasSites = ["900010", "900011"],
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = "WML50005" },
                        ],
                    },
                ],
            }
        );

        _store.Add(
            new OrganisationModel
            {
                OrgId = 50006,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeExporter],
                ReprocessingNations = ["scotland"],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Global Glass Exports",
                    TradingName = "Global Glass",
                    RegistrationNumber = "R26EX0500060001GO",
                    CompaniesHouseNumber = "12345006",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "Harbour View",
                        Town = "Wick",
                        Postcode = "KW2 7LZ",
                        Country = "Scotland",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Glass Export Manager",
                    Email = "info@globalglassexports.co.uk",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = Reg50006,
                        SiteId = "REG006",
                        Status = RegistrationStatusApproved,
                        Material = "glass",
                        WasteProcessingType = WasteProcessingTypeExporter,
                        OverseasSites = ["900001", "900002", "900003", "900004"],
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = "WML50006A" },
                            new WasteManagementPermitModel { PermitNumber = "WML50006B" },
                        ],
                    },
                ],
            }
        );

        // RA-297 regression-guard org: exists only so interim-site.e2e.js has a Plastic
        // exporter fixture it doesn't share with exporter-accreditation.e2e.js. Both specs
        // used to target org 50005's "Exporter accreditation — Plastic" journey; when run
        // concurrently under wdio, both could hit AccreditationApplicationEndpoints.Seed's
        // read-then-create check before either had written its result, each pass the "no
        // existing application" check, and both create a live application for the same
        // (org, registrationId, materialType, year) — Seed has no transaction and no unique
        // index (AccreditationApplicationPersistence.DefineIndexes does not declare one for that
        // key tuple). Whichever duplicate a later
        // resolveLandingApplication() list-and-pick call landed on then depended on Mongo's
        // ObjectId tiebreak, not on which one the test had actually progressed — causing
        // exporter-accreditation.e2e.js's later tests to read back a fresh, untouched
        // duplicate instead of the one it had submitted. Giving interim-site.e2e.js its own
        // org removes the only other caller of that Seed path for 50005, without touching
        // Seed's own concurrency behaviour.
        _store.Add(
            new OrganisationModel
            {
                OrgId = 50013,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeExporter],
                ReprocessingNations = [NationEngland],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Interim Site Test Exports Ltd",
                    TradingName = "Interim Site Test Exports",
                    RegistrationNumber = "R26EX0500130001PL",
                    CompaniesHouseNumber = "12345013",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "Export House",
                        Town = "Southampton",
                        Postcode = "SO14 2AQ",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Export Manager",
                    Email = "info@interimsitetestexports.co.uk",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = Reg50013,
                        SiteId = "REG013",
                        Status = RegistrationStatusApproved,
                        Material = "plastic",
                        WasteProcessingType = WasteProcessingTypeExporter,
                        OverseasSites = ["900010", "900011"],
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = "WML50013" },
                        ],
                    },
                ],
            }
        );

        // RA-477 regression-guard org: exists for the same reason as org 50013 above —
        // ors-fee-calculation.e2e.js needs to add ORS/interim sites to a Plastic exporter
        // application and assert an exact site count on the payment page, which is exactly
        // the shape of assertion the org-50005 Seed race (documented above) corrupts under
        // concurrent wdio workers. Giving it its own org sidesteps that race entirely rather
        // than relying on timing.
        //
        // Deliberately NOT copying org 50013's OverseasSites = ["900010", "900011"] pattern:
        // StubReExApiAdapter.cs converts each RegistrationModel.OverseasSites entry into a
        // pre-seeded, pre-selected OverseasSiteModel at accreditation-creation time. Org 50013
        // never noticed because its own test never asserts an absolute site count — but this
        // org's whole purpose IS an absolute count assertion, so it must start with zero
        // pre-seeded sites or "2 added via the wizard" silently becomes 4.
        _store.Add(
            new OrganisationModel
            {
                OrgId = 50014,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeExporter],
                ReprocessingNations = [NationEngland],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "ORS Fee Test Exports Ltd",
                    TradingName = "ORS Fee Test Exports",
                    RegistrationNumber = "R26EX0500140001PL",
                    CompaniesHouseNumber = "12345014",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "Export House",
                        Town = "Southampton",
                        Postcode = "SO14 2AQ",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Export Manager",
                    Email = "info@orsfeetestexports.co.uk",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = Reg50014,
                        SiteId = "REG014",
                        Status = RegistrationStatusApproved,
                        Material = "plastic",
                        WasteProcessingType = WasteProcessingTypeExporter,
                        OverseasSites = [],
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = "WML50014" },
                        ],
                    },
                ],
            }
        );

        // RA-481 regression-guard org: exists for the same reason as orgs 50013 and 50014
        // above — exporter-accreditation.e2e.js's "Exporter Accreditation - Full Journey
        // (Plastic 2027)" describe block used to run its entire suite of tests (adding ORS/
        // interim sites, submitting the application, navigating back and forth) against
        // shared org 50005, which is exactly the shape of repeated, cross-test reuse the
        // org-50005 Seed race (documented above) corrupts under concurrent wdio workers.
        // RA-481 made this newly observable: locking a Submitted application read-only means
        // a test landing on the "wrong" duplicate (an untouched, isExporter-derived-correctly
        // but otherwise-fresh copy) now visibly diverges from the one earlier tests actually
        // progressed, instead of just silently tolerating two equally-editable copies as
        // before. Giving the whole spec its own org sidesteps the race entirely rather than
        // relying on test ordering within a shared one.
        //
        // Mirrors org 50005's OverseasSites = ["900010", "900011"] (Germany/France) rather
        // than org 50014's empty-list pattern: this spec's pre-RA-481 tests already assumed a
        // couple of pre-seeded, pre-accredited sites exist (e.g. continuing past the overseas-
        // sites task without having added one yet), so starting empty would change behaviour
        // this fix is not meant to touch.
        _store.Add(
            new OrganisationModel
            {
                OrgId = 50015,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeExporter],
                ReprocessingNations = [NationEngland],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Exporter Accreditation Test Exports Ltd",
                    TradingName = "Exporter Accreditation Test Exports",
                    RegistrationNumber = "R26EX0500150001PL",
                    CompaniesHouseNumber = "12345015",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "Export House",
                        Town = "Southampton",
                        Postcode = "SO14 2AQ",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Export Manager",
                    Email = "info@exporteraccreditationtestexports.co.uk",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = Reg50015,
                        SiteId = "REG015",
                        Status = RegistrationStatusApproved,
                        Material = "plastic",
                        WasteProcessingType = WasteProcessingTypeExporter,
                        OverseasSites = ["900010", "900011"],
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = "WML50015" },
                        ],
                    },
                ],
            }
        );

        // RA-481 new-coverage org: dedicated to ra-481-section-lock.e2e.js, which asserts
        // the actual RA-481 behaviour (locked-but-not-queried sections render read-only and
        // reject direct writes; a queried section stays fully editable) rather than reusing
        // any other spec's org. It's a plain reprocessor (not an exporter, unlike orgs 50013-
        // 50015) so the fastest path to Submitted is just PRN tonnage + business plan +
        // sampling plan — no overseas sites/BES steps to drive through before the read-only
        // assertions below can run. Kept off every other spec's org for the same reason orgs
        // 50013-50015 are dedicated above: this spec submits the application and then keeps
        // re-visiting its sections directly by URL across two `it()` blocks in one file, which
        // is exactly the shape of repeated, cross-test reuse the org-50005 Seed race documented
        // above would corrupt under concurrent wdio workers.
        _store.Add(
            new OrganisationModel
            {
                OrgId = 50016,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeReprocessor],
                ReprocessingNations = [NationEngland],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Section Lock Test Recycling Ltd",
                    TradingName = "Section Lock Test Recycling",
                    RegistrationNumber = "R26ER0500160001PL",
                    CompaniesHouseNumber = "12345016",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "Site Lane 016",
                        Town = "Siteville",
                        Postcode = "SIT3 OO6",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Site Manager",
                    Email = "info@sectionlocktestrecycling.co.uk",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = Reg50016,
                        SiteId = "REG016",
                        Status = RegistrationStatusApproved,
                        Material = "plastic",
                        WasteProcessingType = WasteProcessingTypeReprocessor,
                        SiteAddress = new SiteAddressModel
                        {
                            Line1 = "Site Lane 016",
                            Town = "Siteville",
                            Postcode = "SIT3 OO6",
                        },
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = "WML50016" },
                        ],
                    },
                ],
            }
        );

        // RA-580-2 regression-guard org: dedicated to coordinate-precision.e2e.js, for the
        // same reason orgs 50013-50016 above are each dedicated to their own spec — that spec
        // adds an ORS site via the wizard on every `it()` block, which is exactly the shape of
        // repeated, cross-test reuse the org-50005 Seed race (documented above) corrupts under
        // concurrent wdio workers. Mirrors org 50014's shape (exporter, empty OverseasSites)
        // rather than org 50015's pre-seeded-sites pattern: this spec doesn't assert against
        // any pre-existing site, only the one it adds itself each run.
        _store.Add(
            new OrganisationModel
            {
                OrgId = 50017,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeExporter],
                ReprocessingNations = [NationEngland],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = "Coordinate Precision Test Exports Ltd",
                    TradingName = "Coordinate Precision Test Exports",
                    RegistrationNumber = "R26EX0500170001PL",
                    CompaniesHouseNumber = "12345017",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = "Export House",
                        Town = "Southampton",
                        Postcode = "SO14 2AQ",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Export Manager",
                    Email = "info@coordinateprecisiontestexports.co.uk",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = Reg50017,
                        SiteId = "REG017",
                        Status = RegistrationStatusApproved,
                        Material = "plastic",
                        WasteProcessingType = WasteProcessingTypeExporter,
                        OverseasSites = [],
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = "WML50017" },
                        ],
                    },
                ],
            }
        );

        if (includeDevExporters)
        {
            _store.Add(
                DevExporterOrganisation(
                    DevExporterOrg.Manage,
                    ["901801", "901805", "901806", "901807"]
                )
            );
            _store.Add(
                DevExporterOrganisation(
                    DevExporterOrg.InYearChange,
                    ["901901", "901910", "901914", "901911", "901912"]
                )
            );
            _store.Add(DevExporterOrganisation(DevExporterOrg.NoChangeRequests, ["902001", "902002"]));
            _store.Add(DevExporterOrganisation(DevExporterOrg.RegistrationOnly, []));
            _store.Add(DevExporterOrganisation(DevExporterOrg.NoOverseasSites, []));
            // RA-812: decided ORS withdrawals, one granted and one refused.
            _store.Add(DevExporterOrganisation(DevExporterOrg.WithdrawnOrs, ["905001", "905002"]));
            // RA-932: fe-tests' resume-to-pay spec's Scotland (SEPA) org.
            _store.Add(
                DevExporterOrganisation(
                    DevExporterOrg.ResumePayScotland,
                    [.. Enumerable.Range(905101, 4).Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))]
                )
            );
            // RA-935: the steel exporter whose approved ORSs lack answers an update must add.
            _store.Add(DevExporterOrganisation(DevExporterOrg.SteelMissingAnswers, ["905201", "905202"]));
            // The in-year ORS update journey's org.
            _store.Add(
                DevExporterOrganisation(
                    DevExporterOrg.InYearUpdate,
                    ["902501", "902502", "902503", "902504", "902505"]
                )
            );
            // RA-600: a mixed in-year change, paid adds and free updates in one request.
            _store.Add(
                DevExporterOrganisation(
                    DevExporterOrg.InYearMixed,
                    ["904201", "904202", "904203", "904204", "904205", "904206", "904207"]
                )
            );
            // RA-600: more registered ORSs than a card payment can cover. RA-934: OverCardLimitExtraSites more from
            // 911001, to go over the £50,000 limit.
            _store.Add(
                DevExporterOrganisation(
                    DevExporterOrg.OverCardLimit,
                    [
                        .. Enumerable
                            .Range(904301, 1 + DevExporterOrg.OverCardLimitOriginalRegisteredSites)
                            .Concat(Enumerable.Range(911001, DevExporterOrg.OverCardLimitExtraSites))
                            .Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ]
                )
            );
            // RA-600: registered ORSs to run the payment journeys again and again. RA-934: and OverCardLimitSites more
            // from 910001, to go over the £50,000 card limit.
            _store.Add(
                DevExporterOrganisation(
                    DevExporterOrg.PaymentJourneys,
                    [
                        .. Enumerable
                            .Range(904401, 21)
                            .Concat(Enumerable.Range(910001, DevExporterOrg.OverCardLimitSites))
                            .Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ]
                )
            );
            // RA-600: one org per manual payment test scenario.
            foreach (var scenario in DevExporterOrg.PaymentScenarios)
                _store.Add(
                    DevExporterOrganisation(
                        scenario.Org,
                        [.. scenario.SiteIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))]
                    )
                );
            // RA-765: the manage page's apply banner orgs. Any year's accreditation is served from here, so each
            // holds the years it was granted, which a new application is seeded from.
            foreach (var org in DevExporterOrg.Reapply)
                _store.Add(DevExporterOrganisation(org, []));
        }

        // RA-512: perftest fixtures, generated (not hand-written) because 200
        // near-identical literals would be unreviewable. See Impl-RA-512.md.
        AddPerfTestReprocessors();
        AddPerfTestExporters();

        // RA-690: the operator landing page links to these two orgs, but until now the stub had no
        // fixture for them, so their applications showed "Stub Reprocessing Ltd" and a stub
        // address. England reprocessors with no regulator code, so the stub's derived registration
        // reference is unchanged. RegistrationNumber is that derived value for a 2027 application
        // (the stub itself never reads it).
        AddPlasticReprocessor(
            50003,
            Reg50003,
            "Delta Green Ltd",
            "R26ER0500036908PL",
            ("Green Works", "Leeds", "LS10 1AB"),
            "info@deltagreen.co.uk"
        );
        AddPlasticReprocessor(
            50011,
            Reg50011,
            "APPDEV RECYCLING LIMITED",
            "R26ER0500114575PL",
            ("Unit 11", "Wigan", "WN1 1AB"),
            "info@appdevrecycling.co.uk"
        );

        // RA-806: two exporters no dev seed touches, so only the seed dual-write writes their Registration, with the
        // status the stub carries from here: approved for 50023, whose manage pages open, and created for 50024,
        // whose change requests are refused. RegistrationNumber is the stub's derived value for a 2027 application, as
        // for 50003 above.
        AddPlasticExporter(
            50023,
            Reg50023,
            "RA-806 Approved Exporter Ltd",
            "R26EX0500230938PL",
            RegistrationStatusApproved,
            ["902301", "902302"]
        );
        AddPlasticExporter(
            50024,
            Reg50024,
            "RA-806 Created Exporter Ltd",
            "R26EX0500242843PL",
            RegistrationStatusCreated,
            ["902401", "902402"]
        );
    }

    // RA-425 orgs: a dedicated exporter, 50018 for the material dashboard pages (/manage) and
    // their ra-425 e2e journey (also a glass reprocessor for RA-697), 50019 for RA-492's in-year
    // add-ORS journey, 50020 for RA-697's empty change-request pages, 50021 for RA-697's registration-only
    // manage pages (registered, never accredited), 50022 for their empty overseas-sites tabs (no ORSs either),
    // 50050 for RA-812's decided ORS withdrawals, 50051 for RA-932's resume-to-pay Scotland (SEPA) org, 50052 for
    // RA-935's steel exporter whose approved ORSs lack answers.
    // DevExporterAccreditationSeedService gives each registration an Approved current-year
    // accreditation with ORSs. Each is its own org because many specs change the shared exporter
    // orgs, and an Approved current-year application on one of them would change its 2027
    // reference behaviour (RA-690). overseasSiteIds lists the seeded ORSs' SiteIds, so a fresh
    // application for the registration has the same ones.
    // No registration number here: WithDatedRegistrationNumber adds it on read.
    private static OrganisationModel DevExporterOrganisation(
        DevExporterOrg org,
        List<string> overseasSiteIds
    ) =>
        new()
        {
            OrgId = org.OrgId,
            SchemaVersion = 1,
            Version = 1,
            BusinessType = BusinessTypeUnincorporated,
            WasteProcessingTypes = org.Reprocessor is null
                ? [WasteProcessingTypeExporter]
                : [WasteProcessingTypeExporter, WasteProcessingTypeReprocessor],
            ReprocessingNations = [org.NationName],
            // RA-600: the agency scenarios name their regulator, as the perftest orgs do, for Case Management's
            // nation filter. The English dev orgs never have, so they are left as they were.
            SubmittedToRegulator = org.NationName == NationEngland ? null : org.RegulatorCode,
            CompanyDetails = new CompanyDetailsModel
            {
                Name = org.Name,
                TradingName = org.TradingName,
                CompaniesHouseNumber = org.CompaniesHouseNumber,
                RegisteredAddress = new RegisteredAddressModel
                {
                    Line1 = org.AddressLine1,
                    Town = org.Town,
                    Postcode = org.Postcode,
                },
            },
            ContactDetails = new ContactDetailsModel
            {
                FullName = "Export Manager",
                Email = org.Email,
            },
            Users = [],
            Accreditations = [],
            Registrations =
            [
                new RegistrationModel
                {
                    Id = org.RegistrationId,
                    SiteId = "REG018",
                    Status = RegistrationStatusApproved,
                    Material = org.Material.ToString().ToLowerInvariant(),
                    WasteProcessingType = WasteProcessingTypeExporter,
                    OverseasSites = overseasSiteIds,
                    WasteManagementPermits =
                    [
                        new WasteManagementPermitModel
                        {
                            PermitNumber = org.PermitNumber,
                        },
                    ],
                },
                .. DevReprocessorRegistrations(org),
            ],
        };

    // RA-697: org 50018's glass reprocessor registration, which the dev seed also accredits.
    private static IEnumerable<RegistrationModel> DevReprocessorRegistrations(DevExporterOrg org) =>
        org.Reprocessor is not { } reprocessor
            ? []
            :
            [
                new RegistrationModel
                {
                    Id = reprocessor.RegistrationId,
                    SiteId = $"REG{org.OrgId % 1000:D3}R",
                    Status = RegistrationStatusApproved,
                    Material = reprocessor.Material.ToString().ToLowerInvariant(),
                    GlassRecyclingProcess = reprocessor.GlassRecyclingProcess switch
                    {
                        GlassRecyclingProcess.Remelt => "glass_re_melt",
                        GlassRecyclingProcess.Other => "glass_other",
                        _ => null,
                    },
                    WasteProcessingType = WasteProcessingTypeReprocessor,
                    SiteAddress = new SiteAddressModel
                    {
                        Line1 = reprocessor.AddressLine1,
                        Town = reprocessor.Town,
                        Postcode = reprocessor.Postcode,
                    },
                    WasteManagementPermits =
                    [
                        new WasteManagementPermitModel { PermitNumber = org.PermitNumber },
                    ],
                },
            ];

    private void AddPlasticExporter(
        int orgId,
        ObjectId registrationId,
        string name,
        string registrationNumber,
        string registrationStatus,
        List<string> overseasSiteIds
    )
    {
        _store.Add(
            new OrganisationModel
            {
                OrgId = orgId,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeExporter],
                ReprocessingNations = [NationEngland],
                SubmittedToRegulator = "ea",
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = name,
                    TradingName = name,
                    RegistrationNumber = registrationNumber,
                    CompaniesHouseNumber = $"12345{orgId % 1000:D3}",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = $"{orgId % 1000} Export Quay",
                        Town = "Hull",
                        Postcode = "HU1 1AA",
                    },
                },
                ContactDetails = new ContactDetailsModel
                {
                    FullName = "Export Manager",
                    Email = $"exports{orgId}@example.com",
                },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = registrationId,
                        SiteId = $"REG{orgId % 1000:D3}",
                        Status = registrationStatus,
                        Material = "plastic",
                        WasteProcessingType = WasteProcessingTypeExporter,
                        OverseasSites = overseasSiteIds,
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = $"WML{orgId}" },
                        ],
                    },
                ],
            }
        );
    }

    private void AddPlasticReprocessor(
        int orgId,
        ObjectId registrationId,
        string name,
        string registrationNumber,
        (string Line1, string Town, string Postcode) site,
        string email
    )
    {
        _store.Add(
            new OrganisationModel
            {
                OrgId = orgId,
                SchemaVersion = 1,
                Version = 1,
                BusinessType = BusinessTypeUnincorporated,
                WasteProcessingTypes = [WasteProcessingTypeReprocessor],
                ReprocessingNations = [NationEngland],
                CompanyDetails = new CompanyDetailsModel
                {
                    Name = name,
                    TradingName = name,
                    RegistrationNumber = registrationNumber,
                    CompaniesHouseNumber = $"12345{orgId % 1000:D3}",
                    RegisteredAddress = new RegisteredAddressModel
                    {
                        Line1 = site.Line1,
                        Town = site.Town,
                        Postcode = site.Postcode,
                    },
                },
                ContactDetails = new ContactDetailsModel { FullName = "Site Manager", Email = email },
                Users = [],
                Accreditations = [],
                Registrations =
                [
                    new RegistrationModel
                    {
                        Id = registrationId,
                        SiteId = $"REG{orgId % 1000:D3}",
                        Status = RegistrationStatusApproved,
                        Material = "plastic",
                        WasteProcessingType = WasteProcessingTypeReprocessor,
                        SiteAddress = new SiteAddressModel
                        {
                            Line1 = site.Line1,
                            Town = site.Town,
                            Postcode = site.Postcode,
                        },
                        WasteManagementPermits =
                        [
                            new WasteManagementPermitModel { PermitNumber = $"WML{orgId}" },
                        ],
                    },
                ],
            }
        );
    }

    private void AddPerfTestReprocessors()
    {
        for (var i = 1; i <= 100; i++)
        {
            var orgId = 60000 + i;
            var (material, materialCode) = PerfTestMaterials[(i - 1) % PerfTestMaterials.Length];
            var (regulatorCode, nation, agencyLetter, town, postcode) = PerfTestRegulatorAreas[
                (i - 1) % PerfTestRegulatorAreas.Length
            ];
            var registrationId = ObjectId.Parse($"aaa{orgId:000000000000000000000}");

            _store.Add(
                new OrganisationModel
                {
                    OrgId = orgId,
                    SchemaVersion = 1,
                    Version = 1,
                    BusinessType = BusinessTypeUnincorporated,
                    WasteProcessingTypes = [WasteProcessingTypeReprocessor],
                    ReprocessingNations = [nation],
                    SubmittedToRegulator = regulatorCode,
                    CompanyDetails = new CompanyDetailsModel
                    {
                        Name = $"PerfTest Reprocessor {i:000}",
                        TradingName = $"PerfTest Reprocessor {i:000}",
                        RegistrationNumber = $"R26{agencyLetter}R{orgId:D6}0001{materialCode}",
                        CompaniesHouseNumber = $"PERF{orgId}",
                        RegisteredAddress = new RegisteredAddressModel
                        {
                            Line1 = $"Unit {i}",
                            Town = town,
                            Postcode = postcode,
                        },
                    },
                    ContactDetails = new ContactDetailsModel
                    {
                        FullName = "Site Manager",
                        Email = $"info@perftest-reprocessor-{i}.co.uk",
                    },
                    Users = [],
                    Accreditations = [],
                    Registrations =
                    [
                        new RegistrationModel
                        {
                            Id = registrationId,
                            SiteId = $"REG{orgId}",
                            Status = RegistrationStatusApproved,
                            Material = material,
                            WasteProcessingType = WasteProcessingTypeReprocessor,
                            SiteAddress = new SiteAddressModel
                            {
                                Line1 = $"Unit {i}",
                                Town = town,
                                Postcode = postcode,
                            },
                            WasteManagementPermits =
                            [
                                new WasteManagementPermitModel { PermitNumber = $"WML{orgId}" },
                            ],
                        },
                    ],
                }
            );
        }
    }

    private void AddPerfTestExporters()
    {
        for (var i = 1; i <= 100; i++)
        {
            var orgId = 61000 + i;
            var (material, materialCode) = PerfTestMaterials[(i - 1) % PerfTestMaterials.Length];
            var (regulatorCode, nation, agencyLetter, town, postcode) = PerfTestRegulatorAreas[
                (i - 1) % PerfTestRegulatorAreas.Length
            ];
            var registrationId = ObjectId.Parse($"aaa{orgId:000000000000000000000}");
            var overseasSiteCount = 2 + (i % 3);
            var overseasSites = Enumerable
                .Range(1, overseasSiteCount)
                .Select(n => $"9{orgId}{n:00}")
                .ToList();

            _store.Add(
                new OrganisationModel
                {
                    OrgId = orgId,
                    SchemaVersion = 1,
                    Version = 1,
                    BusinessType = BusinessTypeUnincorporated,
                    WasteProcessingTypes = [WasteProcessingTypeExporter],
                    ReprocessingNations = [nation],
                    SubmittedToRegulator = regulatorCode,
                    CompanyDetails = new CompanyDetailsModel
                    {
                        Name = $"PerfTest Exporter {i:000}",
                        TradingName = $"PerfTest Exporter {i:000}",
                        RegistrationNumber = $"R26{agencyLetter}X{orgId:D6}0001{materialCode}",
                        CompaniesHouseNumber = $"PERF{orgId}",
                        RegisteredAddress = new RegisteredAddressModel
                        {
                            Line1 = $"Export House {i}",
                            Town = town,
                            Postcode = postcode,
                        },
                    },
                    ContactDetails = new ContactDetailsModel
                    {
                        FullName = "Export Manager",
                        Email = $"info@perftest-exporter-{i}.co.uk",
                    },
                    Users = [],
                    Accreditations = [],
                    Registrations =
                    [
                        new RegistrationModel
                        {
                            Id = registrationId,
                            SiteId = $"REG{orgId}",
                            Status = RegistrationStatusApproved,
                            Material = material,
                            WasteProcessingType = WasteProcessingTypeExporter,
                            OverseasSites = overseasSites,
                            WasteManagementPermits =
                            [
                                new WasteManagementPermitModel { PermitNumber = $"WML{orgId}" },
                            ],
                        },
                    ],
                }
            );
        }
    }

    // RA-765: a dedicated exporter's registration number for the clock's year and accreditation number for a year, by
    // the dev seed's rules, so the stub ReEx reports what that seed wrote and a refresh from it keeps the number. A
    // registration version the dev seed wrote in an earlier year has that year's number, which a refresh does replace.
    // The accreditation number is the one the year would have, whether or not the dev seed accredits it. Null for any
    // other registration.
    internal (string RegistrationNumber, string AccreditationNumber)? DevSeedNumbers(string registrationId, int year)
    {
        if (!_includeDevExporters)
            return null;
        var clockYear = CurrentRegistrationYear();
        foreach (var org in DevExporterOrg.All)
        {
            if (string.Equals(org.RegistrationId.ToString(), registrationId, StringComparison.OrdinalIgnoreCase))
                return (org.RegistrationNumberFor(clockYear), org.AccreditationNumberFor(year));
            if (
                org.Reprocessor is { } reprocessor
                && string.Equals(reprocessor.RegistrationId.ToString(), registrationId, StringComparison.OrdinalIgnoreCase)
            )
                return (reprocessor.RegistrationNumberFor(clockYear), reprocessor.AccreditationNumberFor(year));
        }
        return null;
    }

    // A copy, so a read never changes the store. A dedicated exporter's number is always the
    // clock's, even after an Update replaced its record, so it keeps matching what the dev seed wrote.
    private OrganisationModel WithDatedRegistrationNumber(OrganisationModel organisation)
    {
        if (!_includeDevExporters || DevExporterOrg.Find(organisation.OrgId) is not { } exporter)
            return organisation;

        var dated = organisation.ShallowCopy();
        dated.CompanyDetails = organisation.CompanyDetails?.ShallowCopy() ?? new();
        dated.CompanyDetails.RegistrationNumber = exporter.RegistrationNumberFor(CurrentRegistrationYear());
        return dated;
    }

    private int CurrentRegistrationYear() =>
        _configuration is null ? _clock.GetUtcNow().Year : CurrentYear.Now(_clock, _configuration);

    public Task<bool> CreateAsync(OrganisationModel organisation)
    {
        lock (_lock)
        {
            if (_store.Any(o => o.OrgId == organisation.OrgId))
                return Task.FromResult(false);

            _store.Add(organisation);
            return Task.FromResult(true);
        }
    }

    public Task<OrganisationModel?> GetByOrgIdAsync(int orgId)
    {
        lock (_lock)
        {
            var organisation = _store.FirstOrDefault(o => o.OrgId == orgId);
            return Task.FromResult(
                organisation is null ? null : WithDatedRegistrationNumber(organisation)
            );
        }
    }

    public Task<IEnumerable<OrganisationSummaryModel>> GetAllAsync()
    {
        lock (_lock)
        {
            return Task.FromResult<IEnumerable<OrganisationSummaryModel>>(
                _store.Select(WithDatedRegistrationNumber).Select(ToSummary).ToList()
            );
        }
    }

    public Task<IEnumerable<OrganisationSummaryModel>> SearchByValueAsync(string searchTerm)
    {
        lock (_lock)
        {
            var organisations = _store.Select(WithDatedRegistrationNumber);
            if (string.IsNullOrWhiteSpace(searchTerm))
                return Task.FromResult<IEnumerable<OrganisationSummaryModel>>(
                    organisations.Select(ToSummary).ToList()
                );

            var term = searchTerm.Trim();
            var matches = organisations
                .Where(o =>
                    (
                        o.CompanyDetails?.Name?.Contains(term, StringComparison.OrdinalIgnoreCase)
                        ?? false
                    )
                    || (
                        o.CompanyDetails?.TradingName?.Contains(
                            term,
                            StringComparison.OrdinalIgnoreCase
                        ) ?? false
                    )
                    || (
                        o.CompanyDetails?.RegistrationNumber?.Contains(
                            term,
                            StringComparison.OrdinalIgnoreCase
                        ) ?? false
                    )
                    || (
                        o.ContactDetails?.FullName?.Contains(
                            term,
                            StringComparison.OrdinalIgnoreCase
                        ) ?? false
                    )
                    || (
                        o.ContactDetails?.Email?.Contains(term, StringComparison.OrdinalIgnoreCase)
                        ?? false
                    )
                )
                .Select(ToSummary)
                .ToList();

            return Task.FromResult<IEnumerable<OrganisationSummaryModel>>(matches);
        }
    }

    private static OrganisationSummaryModel ToSummary(OrganisationModel o) =>
        new()
        {
            OrgId = o.OrgId,
            WasteProcessingTypes = o.WasteProcessingTypes,
            ReprocessingNations = o.ReprocessingNations,
            BusinessType = o.BusinessType,
            CompanyDetails = o.CompanyDetails,
            Partnership = o.Partnership,
            ContactDetails = o.ContactDetails,
            SubmittedToRegulator = o.SubmittedToRegulator,
        };

    public Task<bool> UpdateAsync(OrganisationModel organisation)
    {
        lock (_lock)
        {
            var index = _store.FindIndex(o => o.OrgId == organisation.OrgId);
            if (index < 0)
                return Task.FromResult(false);

            _store[index] = organisation;
            return Task.FromResult(true);
        }
    }

    public Task<bool> DeleteAsync(int orgId)
    {
        lock (_lock)
        {
            var existing = _store.FirstOrDefault(o => o.OrgId == orgId);
            if (existing is null)
                return Task.FromResult(false);

            _store.Remove(existing);
            return Task.FromResult(true);
        }
    }

    public Task<bool> UpsertAsync(OrganisationModel organisation)
    {
        lock (_lock)
        {
            var idx = _store.FindIndex(o => o.OrgId == organisation.OrgId);
            if (idx >= 0)
                _store[idx] = organisation;
            else
                _store.Add(organisation);
            return Task.FromResult(true);
        }
    }
}
