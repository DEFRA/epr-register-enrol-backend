using System.Net;
using System.Text;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.ReEx.Config;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

/// <summary>
/// Regression coverage for RA-334: HttpReExApiAdapter.GetAccreditationAsync used to source
/// RegistrationReference from org.CompanyDetails.RegistrationNumber, which the real ReEx API
/// never populates — the actual EPR registration number lives per-registration, under
/// registrations[].registrationNumber. Every other test that exercises accreditation submission
/// mocks IReExApiAdapter entirely, so nothing previously exercised this adapter's own mapping
/// logic against realistic ReEx JSON shape.
/// </summary>
public partial class HttpReExApiAdapterTests
{
    private static IReExApiAdapter BuildSut(
        string organisationJson,
        // ORS-A: sites tied to this specific accreditation — the only overseas-sites endpoint
        // called since RA-580-1 (see HttpReExApiAdapter.cs for why ORS-R was redundant).
        string overseasSitesJson = "{}",
        HttpStatusCode organisationStatusCode = HttpStatusCode.OK,
        HttpStatusCode overseasSitesStatusCode = HttpStatusCode.OK,
        ILogger<HttpReExApiAdapter>? logger = null
    )
    {
        var handler = new RoutingHandler(
            organisationJson,
            overseasSitesJson,
            organisationStatusCode,
            overseasSitesStatusCode
        );
        var httpClient = new HttpClient(handler);
        var config = Options.Create(new ReExConfig { BaseUrl = "http://localhost:5000/" });
        var reExClient = new ReExClient(httpClient, config, EnabledNullLogger<ReExClient>.Instance);
        return new HttpReExApiAdapter(
            reExClient,
            logger ?? EnabledNullLogger<HttpReExApiAdapter>.Instance
        );
    }

    [Fact]
    public async Task GetAccreditationAsync_ReprocessorRegistration_ReturnsRegistrationLevelRegistrationNumber()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.RegistrationReference.Should().Be("R25ER5000000912AL");
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_ReturnsRegistrationLevelRegistrationNumber()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.RegistrationReference.Should().Be("R25EX5000000913AL");
    }

    [Fact]
    public async Task GetAccreditationAsync_ReprocessorRegistration_MapsWasteProcessingTypeAndPostcode()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.WasteProcessingType.Should().Be("reprocessor");
        result.Value!.CompanyRegisterAddressPostcode.Should().Be("AB1 2CD");
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_MapsWasteProcessingTypeAndPostcode()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.WasteProcessingType.Should().Be("exporter");
        result.Value!.CompanyRegisterAddressPostcode.Should().Be("AB1 2CD");
    }

    // RA-444: exporters have no UK processing site, so SiteAddress must stay null — the
    // frontend's nation resolution falls back to England whenever it sees a populated
    // siteAddress with no postcode, so it must instead read CompanyRegisterAddressPostcode
    // (asserted above) for exporters. Pins the exact contract that was silently broken.
    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_SiteAddressIsNull()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.SiteAddress.Should().BeNull();
        result.Value!.CompanyRegisterAddressPostcode.Should().NotBeNullOrEmpty();
    }

    // RA-424: the frontend shows this in place of the (non-existent) overseas site address on
    // the exporter's accreditation application header/landing page.
    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_MapsCompanyRegisteredAddress()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.CompanyRegisteredAddress.Should().Be("1 Example Hill, Exampleton, AB1 2CD");
    }

    // RA-434: companiesHouseNumber lives on companyDetails and is org-wide, not per-registration.
    [Fact]
    public async Task GetAccreditationAsync_MapsCompaniesHouseNumber()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.CompaniesHouseNumber.Should().Be("09876543");
    }

    // RA-930: the off-service import approves an accreditation from the date ReEx holds it valid from.
    [Fact]
    public async Task GetAccreditationAsync_MapsTheAccreditationsValidFromDate()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.ValidFrom.Should().Be(new DateOnly(2026, 1, 1));
        result.Value.Year.Should().Be(2026);
    }

    // RA-930: the off-service import imports only an accreditation ReEx holds as approved, of the material asked for.
    [Fact]
    public async Task GetAccreditationAsync_MapsTheAccreditationsOwnStatusAndMaterial()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.AccreditationStatus.Should().Be("approved");
        result.Value.AccreditationMaterial.Should().Be("aluminium");
    }

    // RA-480: submitterContactDetails is org-wide (the original registration submitter), not
    // per-registration — same rationale as companiesHouseNumber above.
    [Fact]
    public async Task GetAccreditationAsync_MapsSubmitterContactDetails()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        var submitterContactDetails = result.Value!.SubmitterContactDetails;
        submitterContactDetails.Should().NotBeNull();
        submitterContactDetails!.FullName.Should().Be("Barton Deckow");
        submitterContactDetails.Email.Should().Be("REEXServiceTeam@defra.gov.uk");
        submitterContactDetails.Phone.Should().Be("0111 478 4919");
        submitterContactDetails.JobTitle.Should().Be("Human Infrastructure Architect");
    }

    // RA-480: ReEx omits submitterContactDetails entirely for some organisations — must map to
    // null, not throw or default to empty strings.
    [Fact]
    public async Task GetAccreditationAsync_NoSubmitterContactDetails_ReturnsNull()
    {
        var sut = BuildSut(OrganisationJsonReprocessorNoSite);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.SubmitterContactDetails.Should().BeNull();
    }

    // RA-434: only the PermitNumber strings are extracted — a permit with no permitNumber (e.g.
    // a waste exemption) must be dropped rather than surfaced as a null/blank entry.
    [Fact]
    public async Task GetAccreditationAsync_MapsPermitNumbersFromRegistrationOnly()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.PermitNumbers.Should().BeEquivalentTo(["WML123456"]);
    }

    [Fact]
    public async Task GetAccreditationAsync_RegistrationWithNoPermits_ReturnsEmptyPermitNumbers()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.PermitNumbers.Should().BeEmpty();
    }

    // Regression test for RA-424: the real ReEx API sends "up_to_5000" (confirmed by commit
    // c5bdf46, which set this fixture's tonnageBand to "up_to_5000" against a captured
    // production payload), but TonnageBandMap only recognised "up_to_1000" — every real exporter
    // accreditation with this band silently dropped to a null PlannedTonnageBand.
    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_MapsUpTo5000TonnageBand()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.Prns!.PlannedTonnageBand.Should().Be(PlannedTonnageBand.UpTo5000);
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_MapsSeededSitesWithIsNewSiteFalse()
    {
        const string overseasSitesJson = """
            {
              "1": {
                "name": "Overseas Recycling Co",
                "country": "France",
                "address": { "line1": "1 Rue Example", "townOrCity": "Paris" }
              }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites.Should().ContainSingle();
        var site = result.Value!.OverseasSites[0];
        site.SiteId.Should().Be(1);
        site.SiteName.Should().Be("Overseas Recycling Co");
        site.IsNewSite.Should()
            .BeFalse(because: "RA-297: ReEx-seeded sites are the registry, not new sites");
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_PopulatesOrsIdFromResponseKey()
    {
        // RA-507: ReEx's overseas-sites endpoint keys its response by the site's existing,
        // three-digit ORS id (not just an arbitrary index) -- that key must be captured as
        // OrsId, not just SiteId, so OrsIdGenerator can see it when computing the next id for a
        // new operator-added site.
        const string overseasSitesJson = """
            {
              "003": {
                "name": "Overseas Recycling Co",
                "country": "France",
                "address": { "line1": "1 Rue Example", "townOrCity": "Paris" }
              }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites.Should().ContainSingle();
        result.Value!.OverseasSites[0].OrsId.Should().Be("003");
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_MapsStructuredAddressFieldsNotJustSiteAddress()
    {
        // RA-580-2: epr-register-enrol-frontend's promote/edit wizard
        // (select-overseas-sites/wizard-entry.controller.js) reads addressLine1/addressLine2/
        // townOrCity directly to pre-fill its form for a ReEx-seeded site — the flattened
        // SiteAddress string alone isn't enough, and previously wasn't wired at all.
        const string overseasSitesJson = """
            {
              "001": {
                "name": "Overseas Recycling Co",
                "country": "France",
                "address": { "line1": "1 Rue Example", "line2": "Zone Industrielle", "townOrCity": "Paris" }
              }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        var site = result.Value!.OverseasSites[0];
        site.AddressLine1.Should().Be("1 Rue Example");
        site.AddressLine2.Should().Be("Zone Industrielle");
        site.TownOrCity.Should().Be("Paris");
        site.SiteAddress.Should()
            .Be(
                "1 Rue Example, Zone Industrielle, Paris",
                because: "the flattened display string must also incorporate line2"
            );
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_AddressWithNoLine2_OmitsItFromStructuredAndFlattenedFields()
    {
        const string overseasSitesJson = """
            {
              "001": {
                "name": "Overseas Recycling Co",
                "country": "France",
                "address": { "line1": "1 Rue Example", "townOrCity": "Paris" }
              }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        var site = result.Value!.OverseasSites[0];
        site.AddressLine2.Should().BeNull();
        site.SiteAddress.Should().Be("1 Rue Example, Paris");
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_NoAddress_StructuredFieldsAndSiteAddressAreNull()
    {
        const string overseasSitesJson = """
            { "001": { "name": "Overseas Recycling Co", "country": "France" } }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        var site = result.Value!.OverseasSites[0];
        site.AddressLine1.Should().BeNull();
        site.AddressLine2.Should().BeNull();
        site.TownOrCity.Should().BeNull();
        site.SiteAddress.Should().BeNull();
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_MapsIsEuAndIsOecdFromCountry()
    {
        // MapOverseasSite delegates to CountryClassifications.IsEu/IsOecd, which are unit
        // tested directly in CountryClassificationsTests — this pins that MapOverseasSite
        // actually wires their result onto the model, which nothing else here asserts.
        const string overseasSitesJson = """
            {
              "001": { "name": "EU And OECD Site", "country": "France" },
              "002": { "name": "OECD Only Site", "country": "Japan" },
              "003": { "name": "Neither Site", "country": "China" }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        var byOrsId = result.Value!.OverseasSites.ToDictionary(s => s.OrsId!);

        byOrsId["001"].IsEu.Should().BeTrue(because: "France is in the EU");
        byOrsId["001"].IsOecd.Should().BeTrue(because: "France is also in the OECD");

        byOrsId["002"].IsEu.Should().BeFalse(because: "Japan is not in the EU");
        byOrsId["002"].IsOecd.Should().BeTrue(because: "Japan is in the OECD");

        byOrsId["003"].IsEu.Should().BeFalse(because: "China is not in the EU");
        byOrsId["003"].IsOecd.Should().BeFalse(because: "China is not in the OECD");
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_MapsValidCoordinatesString()
    {
        const string overseasSitesJson = """
            {
              "001": { "name": "Site With Coordinates", "country": "France", "coordinates": "51.5034, -0.1275" }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites[0].Coordinates.Should().Be("51.5034, -0.1275");
    }

    // RA-914: more than 10 d.p. comes in trimmed to 10 (cut, not rounded), not blank.
    [Theory]
    [InlineData("51.50341234567891, -0.12759999999999", "51.5034123456, -0.1275999999")]
    [InlineData(
        "51.123456789012345678901234567890,-0.123456789012345678901234567890",
        "51.1234567890, -0.1234567890"
    )]
    public async Task GetAccreditationAsync_ExporterRegistration_TrimsCoordinatesOverTenDecimalPlaces(
        string coordinates,
        string expected
    )
    {
        var overseasSitesJson = $$"""
            {
              "001": { "name": "Site With Long Coordinates", "country": "France", "coordinates": "{{coordinates}}" }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites[0].Coordinates.Should().Be(expected);
    }

    // RA-580-2: DMS (degrees/minutes/seconds) input, ReEx mapping path only — MapCoordinates
    // accepts a DMS string as an alternative to decimal and converts it to decimal degrees
    // before storing, tolerant of unicode vs ASCII degree/minute/second marks, whitespace, and
    // a comma or space separator between the lat and long components.
    [Theory]
    [InlineData("40°00'00.0\"N 74°00'00.0\"E", "40.000000, 74.000000")]
    [InlineData("42°01'34.0\"S 74°00'00.0\"W", "-42.026111, -74.000000")]
    [InlineData("48°51'24.0\"N 2°21'08.0\"E", "48.856667, 2.352222")] // Paris
    [InlineData("36°03'21.0\"N 112°08'22.0\"W", "36.055833, -112.139444")] // Grand Canyon
    [InlineData("40deg00'00.0\"N 74deg00'00.0\"E", "40.000000, 74.000000")] // ASCII "deg" substitute
    [InlineData("40 ° 00 ' 00.0 \" N   74 ° 00 ' 00.0 \" E", "40.000000, 74.000000")] // loose whitespace
    [InlineData("40°00'00.0\"N, 74°00'00.0\"E", "40.000000, 74.000000")] // comma separator
    public async Task GetAccreditationAsync_ExporterRegistration_MapsDmsCoordinatesToDecimal(
        string dmsCoordinates,
        string expectedDecimal
    )
    {
        var overseasSitesJson = $$"""
            {
              "001": { "name": "Site With DMS Coordinates", "country": "France", "coordinates": "{{dmsCoordinates.Replace(
                "\"",
                "\\\""
            )}}" }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites[0].Coordinates.Should().Be(expectedDecimal);
    }

    // RA-580-2: DMS input that looks plausible but is invalid still falls back to null — the
    // existing silent-fallback behaviour is unchanged by adding a second accepted input shape.
    [Theory]
    [InlineData("40°00'00.0\"Q 74°00'00.0\"E")] // invalid hemisphere letter
    [InlineData("91°00'00.0\"N 74°00'00.0\"E")] // DMS-shaped but out of lat range once converted
    [InlineData("40°00'00.0\"N")] // only one component, no longitude
    [InlineData("not a coordinate at all")] // neither decimal nor DMS
    [InlineData("40°99'00.0\"N 74°00'00.0\"E")] // minutes out of 0-59 range
    [InlineData("40°00'99.0\"N 74°00'00.0\"E")] // seconds out of 0-59 range
    public async Task GetAccreditationAsync_ExporterRegistration_MalformedDmsCoordinates_FallsBackToNull(
        string malformedDms
    )
    {
        var overseasSitesJson = $$"""
            {
              "001": { "name": "Site With Malformed DMS Coordinates", "country": "France", "coordinates": "{{malformedDms.Replace(
                "\"",
                "\\\""
            )}}" }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result
            .Value!.OverseasSites[0]
            .Coordinates.Should()
            .BeNull(
                because: "coordinates that are neither valid decimal nor valid DMS must still fall back to null, not throw"
            );
    }

    [Theory]
    [InlineData("null")] // JSON null
    [InlineData("\"not-coordinates\"")] // wrong format
    [InlineData("\"999.1234, 999.1234\"")] // right format, out of lat/long range
    [InlineData("{ \"lat\": 51.5, \"lng\": -0.1 }")] // unexpected shape (object, not string)
    [InlineData("12345")] // unexpected shape (number, not string)
    public async Task GetAccreditationAsync_ExporterRegistration_UnmappableCoordinates_FallsBackToNull(
        string rawCoordinatesJson
    )
    {
        var overseasSitesJson = $$"""
            {
              "001": { "name": "Site With Bad Coordinates", "country": "France", "coordinates": {{rawCoordinatesJson}} }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result
            .Value!.OverseasSites[0]
            .Coordinates.Should()
            .BeNull(
                because: "coordinates must satisfy the same format/range rule a user-submitted value would, or fall back to null"
            );
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_AbsentCoordinatesKey_MapsToNull()
    {
        const string overseasSitesJson = """
            {
              "001": { "name": "Site With No Coordinates Key", "country": "France" }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites[0].Coordinates.Should().BeNull();
    }

    // ── RA-580-1: Selected/ValidFrom derivation from ORS-A alone ────────────────

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_SiteWithValidFrom_IsSelectedTrue()
    {
        const string overseasSitesJson = """
            {
              "001": {
                "name": "Approved Co",
                "country": "France",
                "validFrom": "2024-01-01T00:00:00.000Z"
              }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites.Should().ContainSingle();
        var site = result.Value!.OverseasSites[0];
        site.OrsId.Should().Be("001");
        site.ValidFrom.Should().Be("2024-01-01T00:00:00.000Z");
        site.Selected.Should()
            .BeTrue(
                because: "ValidFrom is set, so ReEx has approved this site for the accreditation"
            );
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_SiteWithNullValidFrom_IsSelectedFalse()
    {
        const string overseasSitesJson = """
            {
              "002": {
                "name": "Unapproved Co",
                "country": "Germany",
                "validFrom": null
              }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites.Should().ContainSingle();
        var site = result.Value!.OverseasSites[0];
        site.ValidFrom.Should().BeNull();
        site.Selected.Should()
            .BeFalse(
                because: "a null ValidFrom means the site is registered but not yet accredited"
            );
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_SiteWithNoValidFromKeyAtAll_IsSelectedFalse()
    {
        // ReEx omits the key entirely for a never-approved site rather than sending an explicit
        // null in some responses — must fall back the same way an explicit null does.
        const string overseasSitesJson = """
            { "003": { "name": "Never Approved Co", "country": "Spain" } }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites[0].Selected.Should().BeFalse();
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_MixOfApprovedAndUnapprovedSites_DerivesSelectedPerSite()
    {
        // Mirrors epr-backend's own accreditation-list.test.js: ORS-A returns every site on the
        // registration in one response, "approved and unapproved" together — never split across
        // two endpoints/dictionaries. This is the regression guard that a single hardcoded
        // Selected literal (the original RA-580 bug) or a membership-based derivation (the
        // RA-580-1 bug this fix addresses) can never handle correctly.
        const string overseasSitesJson = """
            {
              "001": { "name": "Approved Co", "country": "France", "validFrom": "2024-01-01T00:00:00.000Z" },
              "002": { "name": "Unapproved Co", "country": "Germany", "validFrom": null },
              "003": { "name": "Also Approved Co", "country": "Spain", "validFrom": "2025-06-15T00:00:00.000Z" }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        var byOrsId = result.Value!.OverseasSites.ToDictionary(s => s.OrsId!);
        byOrsId["001"].Selected.Should().BeTrue();
        byOrsId["002"].Selected.Should().BeFalse();
        byOrsId["003"].Selected.Should().BeTrue();
    }

    [Fact]
    public async Task GetAccreditationAsync_NoOverseasSites_ReturnsEmptyOverseasSites()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAccreditationAsync_ReprocessorRegistration_DoesNotCallOverseasSitesEndpoint()
    {
        var callLog = new List<string>();
        var handler = new RecordingRoutingHandler(OrganisationJson, callLog);
        var httpClient = new HttpClient(handler);
        var config = Options.Create(new ReExConfig { BaseUrl = "http://localhost:5000/" });
        var reExClient = new ReExClient(httpClient, config, EnabledNullLogger<ReExClient>.Instance);
        IReExApiAdapter sut = new HttpReExApiAdapter(
            reExClient,
            EnabledNullLogger<HttpReExApiAdapter>.Instance
        );

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites.Should().BeEmpty();
        callLog
            .Should()
            .NotContain(
                path => path.Contains("overseas-sites"),
                because: "a reprocessor registration has no overseas sites to fetch"
            );
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterRegistration_NoRegisteredOfficePostcode_SucceedsAndLogsWarning()
    {
        // ROA: this guard used to refuse the whole request (Fail 500) to avoid a silent
        // regulator fallback downstream. Every other postcode->nation resolution point in
        // the ecosystem already fails open to England instead of blocking, so the seed
        // operation must now complete too — with the gap logged as a warning, not an error,
        // and without failing the request.
        var logger = new CapturingLogger<HttpReExApiAdapter>();
        var sut = BuildSut(OrganisationJsonNoCompanyPostcode, logger: logger);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.CompanyRegisterAddressPostcode.Should().BeNullOrEmpty();

        var entry = logger
            .Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning)
            .Which;
        entry.Message.Should().Contain("6a2fcd74e16883c137d01188");
        entry.Message.Should().Contain("no registered-office postcode");
        logger.Entries.Should().NotContain(e => e.LogLevel == LogLevel.Error);
    }

    [Fact]
    public async Task GetAccreditationAsync_ReprocessorRegistration_NoRegisteredOfficePostcode_StillSucceeds()
    {
        var sut = BuildSut(OrganisationJsonNoCompanyPostcode);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result
            .IsSuccess.Should()
            .BeTrue(
                because: "the registered-office postcode guard only applies to exporters — reprocessors derive their regulator postcode from the site address"
            );
    }

    [Fact]
    public async Task GetAccreditationAsync_NoGlassRecyclingProcessKey_MapsToNull()
    {
        // OrganisationJson's registrations carry no glassRecyclingProcess key at all, matching
        // non-glass materials in the real ReEx API.
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.GlassRecyclingProcess.Should().BeNull();
    }

    [Fact]
    public async Task GetAccreditationAsync_EmptyGlassRecyclingProcessArray_MapsToNull()
    {
        var sut = BuildSut(GlassOrganisationJson("[]"));

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Glass,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result
            .Value!.GlassRecyclingProcess.Should()
            .BeNull(because: "an empty array means no recycling process was specified");
    }

    [Fact]
    public async Task GetAccreditationAsync_GlassRecyclingProcessReMelt_MapsToRemeltEnum()
    {
        var sut = BuildSut(GlassOrganisationJson("""["glass_re_melt"]"""));

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Glass,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Remelt);
    }

    [Fact]
    public async Task GetAccreditationAsync_GlassRecyclingProcessOther_MapsToOtherEnum()
    {
        var sut = BuildSut(GlassOrganisationJson("""["glass_other"]"""));

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Glass,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Other);
    }

    [Fact]
    public async Task GetAccreditationAsync_MoreThanOneGlassRecyclingProcessElement_TakesFirstElement()
    {
        var sut = BuildSut(GlassOrganisationJson("""["glass_other", "glass_re_melt"]"""));

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Glass,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result
            .Value!.GlassRecyclingProcess.Should()
            .Be(
                GlassRecyclingProcess.Other,
                because: "ReEx should only ever send 0 or 1 elements, but the first element is used defensively if it ever sends more"
            );
    }

    [Fact]
    public async Task GetAccreditationAsync_UnrecognisedGlassRecyclingProcessValue_MapsToNull()
    {
        var sut = BuildSut(GlassOrganisationJson("""["glass_pulverise"]"""));

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Glass,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result
            .Value!.GlassRecyclingProcess.Should()
            .BeNull(
                because: "an unrecognised wire value should not fail the whole accreditation lookup"
            );
    }

    [Fact]
    public async Task GetAccreditationAsync_OrganisationNotFound_ReturnsNotFoundFailure()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.NotFound);

        var result = await sut.GetAccreditationAsync(
            "does-not-exist",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetAccreditationAsync_OrganisationServerError_ReturnsFailureWithUpstreamStatusCode()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.InternalServerError);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
    }

    [Fact]
    public async Task GetAccreditationAsync_RegistrationIdNotFoundOnOrganisation_ReturnsNotFoundFailure()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-does-not-exist",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
        result.Error!.Message.Should().Contain("reg-does-not-exist");
    }

    [Fact]
    public async Task GetAccreditationAsync_NoAccreditationMatchesAccreditationId_ReturnsNotFoundFailure()
    {
        var sut = BuildSut(OrganisationJsonNoMatchingAccreditation);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetAccreditationAsync_DuplicateAccreditationIds_ReturnsClientErrorFailure()
    {
        var sut = BuildSut(OrganisationJsonDuplicateAccreditations);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();
        result
            .StatusCode.Should()
            .Be(500, because: "duplicate accreditation IDs are a data integrity violation");
    }

    [Fact]
    public async Task GetAccreditationAsync_UnparseableValidFrom_ReturnsFailure()
    {
        var sut = BuildSut(OrganisationJsonBadValidFrom);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
    }

    [Fact]
    public async Task GetAccreditationAsync_YearDoesNotMatchValidFrom_ReturnsNotFoundFailure()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2099
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetAccreditationAsync_ExporterOverseasSitesCallFails_ReturnsFailureFromUpstream()
    {
        var sut = BuildSut(
            OrganisationJson,
            overseasSitesStatusCode: HttpStatusCode.InternalServerError
        );

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
    }

    [Fact]
    public async Task GetAccreditationAsync_MapsBusinessPlanEntries()
    {
        var sut = BuildSut(OrganisationJsonWithBusinessPlan);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.BusinessPlan.Should().NotBeNull();
        result.Value!.BusinessPlan!.NewInfrastructurePercent.Should().Be(10);
        result.Value!.BusinessPlan!.PriceSupportPercent.Should().Be(20);
        result.Value!.BusinessPlan!.BusinessCollectionsPercent.Should().Be(5);
        result.Value!.BusinessPlan!.CommunicationsPercent.Should().Be(5);
        result.Value!.BusinessPlan!.NewMarketsPercent.Should().Be(5);
        result.Value!.BusinessPlan!.NewUsesPercent.Should().Be(5);
        result.Value!.BusinessPlan!.OtherPercent.Should().Be(50);
    }

    [Fact]
    public async Task GetAccreditationAsync_UnrecognisedBusinessPlanEntry_IsIgnored()
    {
        var sut = BuildSut(OrganisationJsonWithUnrecognisedBusinessPlanEntry);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.BusinessPlan!.NewInfrastructurePercent.Should().BeNull();
    }

    [Fact]
    public async Task GetAccreditationAsync_BusinessPlanEntryWithNullUsageDescription_IsSkipped()
    {
        var sut = BuildSut(OrganisationJsonWithNullBusinessPlanFields);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.BusinessPlan!.NewInfrastructurePercent.Should().BeNull();
    }

    [Fact]
    public async Task GetAccreditationAsync_NoPrnIssuance_MapsEmptyAuthorisersAndNullTonnageBand()
    {
        var sut = BuildSut(OrganisationJsonNoPrnIssuance);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.Prns!.PlannedTonnageBand.Should().BeNull();
        result.Value!.Prns!.Authorisers.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAccreditationAsync_UnrecognisedTonnageBand_MapsToNull()
    {
        var sut = BuildSut(OrganisationJsonUnrecognisedTonnageBand);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.Prns!.PlannedTonnageBand.Should().BeNull();
    }

    // Covers FormatAddress(SiteAddressDto?) returning null when a reprocessor registration has
    // no "site" key at all — the ternary's null branch was previously untested (every other
    // fixture supplies a site).
    [Fact]
    public async Task GetAccreditationAsync_ReprocessorRegistrationWithNoSite_SiteAddressIsNull()
    {
        var sut = BuildSut(OrganisationJsonReprocessorNoSite);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result
            .Value!.SiteAddress.Should()
            .BeNull(because: "FormatAddress must handle a missing site gracefully");
    }

    // RA-526: companyDetails with neither a mappable registeredAddress nor a mappable address
    // is a data gap the seed can no longer silently paper over (was: MapsNullRegisteredAddressAndPostcode,
    // returning a success with both fields null) — it must now abort with a logged Error naming
    // orgId and registrationNumber, regardless of reprocessor/exporter, since Regulator Nation no
    // longer depends on this address at all (it comes from SubmittedToRegulator) but a
    // company address is still required data.
    [Fact]
    public async Task GetAccreditationAsync_NoCompanyAddressAtAll_AbortsWithLoggedError()
    {
        var logger = new CapturingLogger<HttpReExApiAdapter>();
        var sut = BuildSut(OrganisationJsonNoCompanyAddress, logger: logger);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();

        var entry = logger.Entries.Should().ContainSingle(e => e.LogLevel == LogLevel.Error).Which;
        entry.Message.Should().Contain("6a2fcd74e16883c137d01188");
        entry.Message.Should().Contain("reg-reprocessor-1");
        entry.Message.Should().Contain("R25ER5000000912AL");
    }

    // RA-526: registeredAddress must be preferred over address when both are present and
    // mappable, and IsUkRegisteredAddress must reflect that it was the source used.
    [Fact]
    public async Task GetAccreditationAsync_RegisteredAddressPresent_PreferredOverAddress()
    {
        var sut = BuildSut(OrganisationJsonWithRegisteredAddress);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.IsUkRegisteredAddress.Should().BeTrue();
        result.Value!.CompanyRegisterAddressPostcode.Should().Be("RO1 1RO");
        result.Value!.CompanyRegisteredAddress.Should().Contain("Registered Office Row");
    }

    // RA-526: an unmappable registeredAddress (all fields null/empty) must fall back to address,
    // and IsUkRegisteredAddress must reflect that the fallback was used, not registeredAddress.
    [Fact]
    public async Task GetAccreditationAsync_RegisteredAddressUnmappable_FallsBackToAddress()
    {
        var sut = BuildSut(OrganisationJsonWithEmptyRegisteredAddress);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.IsUkRegisteredAddress.Should().BeFalse();
        result.Value!.CompanyRegisterAddressPostcode.Should().Be("AB1 2CD");
    }

    // RA-526: the organisation's submittedToRegulator must never be used for Nation derivation -
    // only the specific registration's own value. This fixture deliberately disagrees (org=ea,
    // registration=nrw) to prove the registration's value wins.
    [Fact]
    public async Task GetAccreditationAsync_OrgAndRegistrationRegulatorDisagree_RegistrationValueWins()
    {
        var sut = BuildSut(OrganisationJsonRegistrationRegulatorDiffersFromOrg);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.Nation.Should().Be(Nation.Wales);
    }

    // RA-526: a registration with no submittedToRegulator at all must default to England, not
    // throw or block the seed.
    [Fact]
    public async Task GetAccreditationAsync_RegistrationHasNoSubmittedToRegulator_DefaultsToEngland()
    {
        var sut = BuildSut(OrganisationJsonRegistrationNoSubmittedToRegulator);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.Nation.Should().Be(Nation.England);
        // RA-930: and says so, as the off-service import refuses a nation it was not given.
        result.Value.NationDefaulted.Should().BeTrue();
    }

    // RA-930: an unrecognised regulator code also falls back to England, and says so.
    [Fact]
    public async Task GetAccreditationAsync_UnrecognisedRegulator_IsADefaultedNation()
    {
        var sut = BuildSut(OrganisationJson.Replace("\"submittedToRegulator\": \"ea\"", "\"submittedToRegulator\": \"zz\""));

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.Nation.Should().Be(Nation.England);
        result.Value.NationDefaulted.Should().BeTrue();
    }

    // RA-930: a regulator that maps is not a defaulted nation.
    [Fact]
    public async Task GetAccreditationAsync_RecognisedRegulator_IsNotADefaultedNation()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.NationDefaulted.Should().BeFalse();
    }

    // RA-526 AC5: the missing-postcode warning must still fire (not error) when registeredAddress
    // is the source actually used and only its postcode is blank - not just for the address
    // fallback case already covered by GetAccreditationAsync_ExporterRegistration_NoRegisteredOfficePostcode_SucceedsAndLogsWarning.
    [Fact]
    public async Task GetAccreditationAsync_ExporterRegisteredAddressPresentNoPostcode_SucceedsAndLogsWarning()
    {
        var logger = new CapturingLogger<HttpReExApiAdapter>();
        var sut = BuildSut(OrganisationJsonExporterRegisteredAddressNoPostcode, logger: logger);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.IsUkRegisteredAddress.Should().BeTrue();
        result.Value!.CompanyRegisterAddressPostcode.Should().BeNullOrEmpty();

        var entry = logger
            .Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning)
            .Which;
        entry.Message.Should().Contain("no registered-office postcode");
        logger.Entries.Should().NotContain(e => e.LogLevel == LogLevel.Error);
    }

    // RA-526 AC5: registeredAddress AND address both present but every field null/empty string
    // is "not mapped/mappable" per the ticket, same as neither key being present at all.
    [Fact]
    public async Task GetAccreditationAsync_BothAddressesPresentButAllFieldsEmpty_AbortsWithLoggedError()
    {
        var logger = new CapturingLogger<HttpReExApiAdapter>();
        var sut = BuildSut(OrganisationJsonBothAddressesAllFieldsEmpty, logger: logger);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();
        logger.Entries.Should().ContainSingle(e => e.LogLevel == LogLevel.Error);
    }

    // Covers MapOverseasSite's two defensive ternaries: a non-numeric overseas-site dictionary
    // key falls back to SiteId 0 rather than throwing, and a site with no "address" key maps to
    // a null SiteAddress rather than throwing.
    [Fact]
    public async Task GetAccreditationAsync_ExporterOverseasSite_NonNumericKeyAndNoAddress_FallsBackToDefaults()
    {
        const string overseasSitesJson = """
            {
              "site-A": {
                "name": "Overseas Recycling Co",
                "country": "France"
              }
            }
            """;
        var sut = BuildSut(OrganisationJson, overseasSitesJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OverseasSites.Should().ContainSingle();
        var site = result.Value!.OverseasSites[0];
        site.SiteId.Should()
            .Be(0, because: "a non-numeric overseas site key has no id to fall back to");
        site.OrsId.Should()
            .Be(
                "site-A",
                because: "OrsId is the raw key regardless of whether it parses as an int"
            );
        site.SiteAddress.Should().BeNull(because: "the site had no address in the ReEx payload");
    }

    [Fact]
    public async Task GetLinkedDefraOrganisationAsync_Success_ReturnsLinkedOrgId()
    {
        var sut = BuildSut(OrganisationJsonWithLinkedDefraOrganisation);

        var result = await sut.GetLinkedDefraOrganisationAsync(
            "6a2fcd74e16883c137d01188",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OrganisationId.Should().Be("6a2fcd74e16883c137d01188");
        result.Value!.LinkedDefraOrganisationId.Should().Be("defra-org-123");
    }

    [Fact]
    public async Task GetLinkedDefraOrganisationAsync_NoLinkedOrganisation_ReturnsSuccessWithNullId()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetLinkedDefraOrganisationAsync(
            "6a2fcd74e16883c137d01188",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.LinkedDefraOrganisationId.Should().BeNull();
    }

    [Fact]
    public async Task GetLinkedDefraOrganisationAsync_OrganisationNotFound_ReturnsNotFoundFailure()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.NotFound);

        var result = await sut.GetLinkedDefraOrganisationAsync(
            "does-not-exist",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetLinkedDefraOrganisationAsync_OrganisationServerError_ReturnsFailure()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.InternalServerError);

        var result = await sut.GetLinkedDefraOrganisationAsync(
            "6a2fcd74e16883c137d01188",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
    }

    // The seed takes the organisation number from this one call, rather than a second lookup of the same document.
    [Fact]
    public async Task GetAccreditationAsync_OrganisationWithAnOrgId_CarriesTheOrganisationNumber()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.OrganisationNumber.Should().Be(509193);
    }

    // RA-763: the accreditation's own number was dropped here, so renewals were derived
    // from the registration number instead.
    [Fact]
    public async Task GetAccreditationAsync_CarriesTheAccreditationNumber()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.AccreditationNumber.Should().Be("A26ER5000000912AL");
    }

    // ---------------- RA-475: GetOrganisationNumberAsync ----------------

    [Fact]
    public async Task GetOrganisationNumberAsync_Success_ReturnsOrgId()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetOrganisationNumberAsync(
            "6a2fcd74e16883c137d01188",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value.Should().Be(509193);
    }

    [Fact]
    public async Task GetOrganisationNumberAsync_NoOrgIdRecorded_ReturnsSuccessWithNullValue()
    {
        var sut = BuildSut("{}");

        var result = await sut.GetOrganisationNumberAsync(
            "6a2fcd74e16883c137d01188",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task GetOrganisationNumberAsync_OrganisationNotFound_ReturnsNotFoundFailure()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.NotFound);

        var result = await sut.GetOrganisationNumberAsync(
            "does-not-exist",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetOrganisationNumberAsync_OrganisationServerError_ReturnsFailure()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.InternalServerError);

        var result = await sut.GetOrganisationNumberAsync(
            "6a2fcd74e16883c137d01188",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
    }

    // ---------------- RA-697: GetRegistrationHolderAsync ----------------

    // RA-885: with the registration's status as ReEx holds it, raw, which ReEx masters.
    [Fact]
    public async Task GetRegistrationHolderAsync_Success_ReturnsTheNameBothOrganisationIdsAndTheRegistrationStatus()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetRegistrationHolderAsync(
            "509193",
            "reg-exporter-1",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value.Should().Be(
            new RegistrationHolder("Test Recycling Solutions Ltd", "6a2fcd74e16883c137d01188", 509193, "approved")
        );
    }

    [Fact]
    public async Task GetRegistrationHolderAsync_OrganisationServerError_ReturnsFailure()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.InternalServerError);

        var result = await sut.GetRegistrationHolderAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
    }

    [Fact]
    public async Task GetRegistrationHolderAsync_RegistrationNotTheOrganisations_ReturnsNotFound()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetRegistrationHolderAsync(
            "509193",
            "not-this-organisations-registration",
            TestContext.Current.CancellationToken
        );

        result.IsNotFound.Should().BeTrue();
    }

    // ---------------- RA-526: GetNationAsync ----------------

    [Fact]
    public async Task GetNationAsync_Success_ReturnsNationFromRegistrationRegulator()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetNationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value.Should().Be(Nation.England);
    }

    [Fact]
    public async Task GetNationAsync_UnrecognisedRegulatorCode_DefaultsToEngland()
    {
        var sut = BuildSut(
            """
            {
              "id": "6a2fcd74e16883c137d01188",
              "registrations": [
                { "id": "reg-1", "submittedToRegulator": "not-a-real-regulator" }
              ]
            }
            """
        );

        var result = await sut.GetNationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-1",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value.Should().Be(Nation.England);
    }

    [Fact]
    public async Task GetNationAsync_RegistrationNotFound_ReturnsNotFoundFailure()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetNationAsync(
            "6a2fcd74e16883c137d01188",
            "does-not-exist",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetNationAsync_OrganisationNotFound_ReturnsNotFoundFailure()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.NotFound);

        var result = await sut.GetNationAsync(
            "does-not-exist",
            "reg-1",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetNationAsync_OrganisationServerError_ReturnsFailure()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.InternalServerError);

        var result = await sut.GetNationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-1",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
    }

    // ---------------- RA-697: an organisation whose registrations are null holds none ----------------

    private const string OrganisationJsonNullRegistrations = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "companyDetails": { "name": "Test Recycling Solutions Ltd" },
          "registrations": null
        }
        """;

    [Fact]
    public async Task GetRegistrationHolderAsync_NullRegistrations_ReturnsNotFound()
    {
        var sut = BuildSut(OrganisationJsonNullRegistrations);

        var result = await sut.GetRegistrationHolderAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            TestContext.Current.CancellationToken
        );

        result.IsNotFound.Should().BeTrue();
    }

    [Fact]
    public async Task GetNationAsync_NullRegistrations_ReturnsNotFound()
    {
        var sut = BuildSut(OrganisationJsonNullRegistrations);

        var result = await sut.GetNationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-1",
            TestContext.Current.CancellationToken
        );

        result.IsNotFound.Should().BeTrue();
    }

    [Fact]
    public async Task GetAccreditationAsync_NullRegistrations_ReturnsNotFound()
    {
        var sut = BuildSut(OrganisationJsonNullRegistrations);

        var result = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsNotFound.Should().BeTrue();
    }

    // Realistic redacted ReEx organisation payload — companyDetails deliberately has no
    // registrationNumber key, matching the real API. Mirrors the fixture used in
    // ReExOrganisationFixtureTests.cs.
    private const string OrganisationJson = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor", "exporter"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "tradingName": "Test Recycling Solutions Ltd",
            "companiesHouseNumber": "09876543",
            "address": {
              "line1": "1 Example Hill",
              "postcode": "AB1 2CD",
              "country": "UK",
              "town": "Exampleton"
            }
          },
          "submitterContactDetails": {
            "fullName": "Barton Deckow",
            "email": "REEXServiceTeam@defra.gov.uk",
            "phone": "0111 478 4919",
            "jobTitle": "Human Infrastructure Architect"
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": {
                "address": {
                  "line1": "Reprocessor Site Road",
                  "postcode": "HU7 7BX",
                  "country": "UK",
                  "town": "Exampleton"
                },
                "gridReference": "TQ 132 546"
              },
              "cbduNumber": "CBDU663848",
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "wasteManagementPermits": [
                { "type": "environmental_permit", "permitNumber": "WML123456" },
                { "type": "waste_exemption" }
              ],
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            },
            {
              "id": "reg-exporter-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "noticeAddress": {
                "fullAddress": "1 Example Parade, Example Town",
                "country": "UK"
              },
              "cbduNumber": "CBDU506923",
              "material": "aluminium",
              "exportPorts": ["Southampton", "Portsmouth"],
              "wasteProcessingType": "exporter",
              "accreditationId": "acc-exporter-1",
              "registrationNumber": "R25EX5000000913AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": {
                "tonnageBand": "over_10000",
                "signatories": [
                  { "fullName": "Test Signatory", "email": "signatory@example.test", "phone": "0111 000 0002", "jobTitle": "Director" }
                ],
                "incomeBusinessPlan": []
              },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            },
            {
              "id": "acc-exporter-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "exporter",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": {
                "tonnageBand": "up_to_5000",
                "signatories": [
                  { "fullName": "Test Exporter Signatory", "email": "exporter.signatory@example.test", "phone": "1234567890", "jobTitle": "Director" }
                ],
                "incomeBusinessPlan": []
              },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26EX5000000913AL",
              "status": "approved"
            }
          ]
        }
        """;

    // Same as OrganisationJson but companyDetails.address has no postcode key, reproducing
    // the malformed-upstream-data shape from PR review comment
    // DEFRA/epr-register-enrol-backend#64.
    private const string OrganisationJsonNoCompanyPostcode = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor", "exporter"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "tradingName": "Test Recycling Solutions Ltd",
            "address": {
              "line1": "1 Example Hill",
              "country": "UK",
              "town": "Exampleton"
            }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": {
                "address": {
                  "line1": "Reprocessor Site Road",
                  "postcode": "HU7 7BX",
                  "country": "UK",
                  "town": "Exampleton"
                },
                "gridReference": "TQ 132 546"
              },
              "cbduNumber": "CBDU663848",
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            },
            {
              "id": "reg-exporter-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "noticeAddress": {
                "fullAddress": "1 Example Parade, Example Town",
                "country": "UK"
              },
              "cbduNumber": "CBDU506923",
              "material": "aluminium",
              "exportPorts": ["Southampton", "Portsmouth"],
              "wasteProcessingType": "exporter",
              "accreditationId": "acc-exporter-1",
              "registrationNumber": "R25EX5000000913AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": {
                "tonnageBand": "over_10000",
                "signatories": [
                  { "fullName": "Test Signatory", "email": "signatory@example.test", "phone": "0111 000 0002", "jobTitle": "Director" }
                ],
                "incomeBusinessPlan": []
              },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            },
            {
              "id": "acc-exporter-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "exporter",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": {
                "tonnageBand": "up_to_5000",
                "signatories": [
                  { "fullName": "Test Exporter Signatory", "email": "exporter.signatory@example.test", "phone": "1234567890", "jobTitle": "Director" }
                ],
                "incomeBusinessPlan": []
              },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26EX5000000913AL",
              "status": "approved"
            }
          ]
        }
        """;

    // Minimal single-registration glass organisation payload, with the glassRecyclingProcess
    // array substituted in — used to cover RA-307's array-parsing/enum-mapping cases without
    // duplicating the full dual-registration OrganisationJson fixture above.
    private static string GlassOrganisationJson(string glassRecyclingProcessArrayJson) =>
        $$"""
            {
              "id": "6a2fcd74e16883c137d01188",
              "schemaVersion": 3,
              "orgId": 509193,
              "wasteProcessingTypes": ["reprocessor"],
              "reprocessingNations": ["england"],
              "businessType": "individual",
              "companyDetails": {
                "name": "Test Glass Recycling Ltd",
                "tradingName": "Test Glass Recycling Ltd",
                "address": {
                  "line1": "1 Example Hill",
                  "postcode": "AB1 2CD",
                  "country": "UK",
                  "town": "Exampleton"
                }
              },
              "submittedToRegulator": "ea",
              "registrations": [
                {
                  "id": "reg-reprocessor-1",
                  "submittedToRegulator": "ea",
                  "orgName": "Test Glass Recycling Ltd",
                  "site": {
                    "address": {
                      "line1": "Reprocessor Site Road",
                      "postcode": "HU7 7BX",
                      "country": "UK",
                      "town": "Exampleton"
                    },
                    "gridReference": "TQ 132 546"
                  },
                  "cbduNumber": "CBDU663848",
                  "material": "glass",
                  "wasteProcessingType": "reprocessor",
                  "accreditationId": "acc-reprocessor-1",
                  "registrationNumber": "R25ER5000000912GR",
                  "validFrom": "2026-01-01",
                  "validTo": "2027-01-01",
                  "reprocessingType": "input",
                  "status": "approved",
                  "glassRecyclingProcess": {{glassRecyclingProcessArrayJson}},
                  "accreditation": null
                }
              ],
              "accreditations": [
                {
                  "id": "acc-reprocessor-1",
                  "submittedToRegulator": "ea",
                  "wasteProcessingType": "reprocessor",
                  "material": "glass",
                  "orgName": "Test Glass Recycling Ltd",
                  "prnIssuance": {
                    "tonnageBand": "over_10000",
                    "signatories": [
                      { "fullName": "Test Signatory", "email": "signatory@example.test", "phone": "0111 000 0002", "jobTitle": "Director" }
                    ],
                    "incomeBusinessPlan": []
                  },
                  "validFrom": "2026-01-01",
                  "validTo": "2027-01-01",
                  "accreditationNumber": "A26ER5000000912GR",
                  "reprocessingType": "input",
                  "status": "approved"
                }
              ]
            }
            """;

    // Same as OrganisationJson's reg-reprocessor-1 registration but with no "site" key at all,
    // covering FormatAddress(SiteAddressDto?)'s null branch.
    private const string OrganisationJsonReprocessorNoSite = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    // Same as OrganisationJsonReprocessorNoSite but companyDetails has no "address" key at all,
    // covering FormatAddress(RegisteredAddressDto?)'s null branch.
    private const string OrganisationJsonNoCompanyAddress = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd"
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": {
                "address": {
                  "line1": "Reprocessor Site Road",
                  "postcode": "HU7 7BX",
                  "country": "UK",
                  "town": "Exampleton"
                }
              },
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    // Same as OrganisationJsonReprocessorNoSite but companyDetails has both registeredAddress
    // and address populated with different values, to prove registeredAddress is preferred.
    private const string OrganisationJsonWithRegisteredAddress = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "registeredAddress": { "line1": "1 Registered Office Row", "postcode": "RO1 1RO", "country": "UK", "town": "Registertown" },
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    // Same as OrganisationJsonWithRegisteredAddress but registeredAddress has every field
    // null/empty - unmappable, so the fallback to address must kick in.
    private const string OrganisationJsonWithEmptyRegisteredAddress = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "registeredAddress": { "line1": "", "line2": null, "postcode": "" },
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    // Org-level submittedToRegulator ("ea") deliberately disagrees with the registration-level
    // one ("nrw") to prove RA-526's derivation reads the registration, never the org.
    private const string OrganisationJsonRegistrationRegulatorDiffersFromOrg = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "nrw",
              "orgName": "Test Recycling Solutions Ltd",
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    // Registration has no submittedToRegulator key at all - most test registrations don't set
    // it, per the ticket - so Nation must default to England rather than fail.
    private const string OrganisationJsonRegistrationNoSubmittedToRegulator = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "orgName": "Test Recycling Solutions Ltd",
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    // registeredAddress present (other fields populated) but no postcode key - exercises the
    // ROA warning against the registeredAddress source specifically, not the address fallback.
    private const string OrganisationJsonExporterRegisteredAddressNoPostcode = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["exporter"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "registeredAddress": { "line1": "1 Registered Office Row", "country": "UK", "town": "Registertown" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-exporter-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "noticeAddress": { "fullAddress": "1 Example Parade, Example Town", "country": "UK" },
              "material": "aluminium",
              "exportPorts": ["Southampton"],
              "wasteProcessingType": "exporter",
              "accreditationId": "acc-exporter-1",
              "registrationNumber": "R25EX5000000913AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-exporter-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "exporter",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "up_to_5000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26EX5000000913AL",
              "status": "approved"
            }
          ]
        }
        """;

    // Both registeredAddress and address are present as JSON objects but every field in both is
    // null or empty string - "not mapped/mappable" per the ticket, same as neither key existing.
    private const string OrganisationJsonBothAddressesAllFieldsEmpty = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "registeredAddress": { "line1": "", "line2": null, "town": "", "county": null, "country": "", "postcode": "" },
            "address": { "line1": null, "line2": "", "town": null, "county": "", "country": null, "postcode": "" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    private const string OrganisationJsonNoMatchingAccreditation = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": { "address": { "line1": "Reprocessor Site Road", "postcode": "HU7 7BX", "country": "UK", "town": "Exampleton" } },
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": []
        }
        """;

    private const string OrganisationJsonDuplicateAccreditations = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": { "address": { "line1": "Reprocessor Site Road", "postcode": "HU7 7BX", "country": "UK", "town": "Exampleton" } },
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            },
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000914AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    private const string OrganisationJsonBadValidFrom = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": { "address": { "line1": "Reprocessor Site Road", "postcode": "HU7 7BX", "country": "UK", "town": "Exampleton" } },
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "over_10000", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "not-a-date",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    private const string OrganisationJsonWithBusinessPlan = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": { "address": { "line1": "Reprocessor Site Road", "postcode": "HU7 7BX", "country": "UK", "town": "Exampleton" } },
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": {
                "tonnageBand": "over_10000",
                "signatories": [],
                "incomeBusinessPlan": [
                  { "usageDescription": "New reprocessing infrastructure and maintaining existing infrastructure", "percentIncomeSpent": 10 },
                  { "usageDescription": "Price support for buying packaging waste or selling recycled packaging waste", "percentIncomeSpent": 20 },
                  { "usageDescription": "Support for business collections", "percentIncomeSpent": 5 },
                  { "usageDescription": "Communications, including information campaigns", "percentIncomeSpent": 5 },
                  { "usageDescription": "Developing new markets for products made from recycled packaging waste", "percentIncomeSpent": 5 },
                  { "usageDescription": "Developing new uses for recycled packaging waste", "percentIncomeSpent": 5 },
                  { "usageDescription": "Activities or investment not covered by the other categories", "percentIncomeSpent": 50 }
                ]
              },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    private const string OrganisationJsonWithUnrecognisedBusinessPlanEntry = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": { "address": { "line1": "Reprocessor Site Road", "postcode": "HU7 7BX", "country": "UK", "town": "Exampleton" } },
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": {
                "tonnageBand": "over_10000",
                "signatories": [],
                "incomeBusinessPlan": [
                  { "usageDescription": "Something ReEx invents later", "percentIncomeSpent": 99 }
                ]
              },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    private const string OrganisationJsonWithNullBusinessPlanFields = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": { "address": { "line1": "Reprocessor Site Road", "postcode": "HU7 7BX", "country": "UK", "town": "Exampleton" } },
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": {
                "tonnageBand": "over_10000",
                "signatories": [],
                "incomeBusinessPlan": [
                  { "usageDescription": null, "percentIncomeSpent": 10 },
                  { "usageDescription": "New reprocessing infrastructure and maintaining existing infrastructure", "percentIncomeSpent": null }
                ]
              },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    private const string OrganisationJsonNoPrnIssuance = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": { "address": { "line1": "Reprocessor Site Road", "postcode": "HU7 7BX", "country": "UK", "town": "Exampleton" } },
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    private const string OrganisationJsonUnrecognisedTonnageBand = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "registrations": [
            {
              "id": "reg-reprocessor-1",
              "submittedToRegulator": "ea",
              "orgName": "Test Recycling Solutions Ltd",
              "site": { "address": { "line1": "Reprocessor Site Road", "postcode": "HU7 7BX", "country": "UK", "town": "Exampleton" } },
              "material": "aluminium",
              "wasteProcessingType": "reprocessor",
              "accreditationId": "acc-reprocessor-1",
              "registrationNumber": "R25ER5000000912AL",
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "reprocessingType": "input",
              "status": "approved",
              "accreditation": null
            }
          ],
          "accreditations": [
            {
              "id": "acc-reprocessor-1",
              "submittedToRegulator": "ea",
              "wasteProcessingType": "reprocessor",
              "material": "aluminium",
              "orgName": "Test Recycling Solutions Ltd",
              "prnIssuance": { "tonnageBand": "up_to_a_million", "signatories": [], "incomeBusinessPlan": [] },
              "validFrom": "2026-01-01",
              "validTo": "2027-01-01",
              "accreditationNumber": "A26ER5000000912AL",
              "reprocessingType": "input",
              "status": "approved"
            }
          ]
        }
        """;

    private const string OrganisationJsonWithLinkedDefraOrganisation = """
        {
          "id": "6a2fcd74e16883c137d01188",
          "schemaVersion": 3,
          "orgId": 509193,
          "wasteProcessingTypes": ["reprocessor"],
          "reprocessingNations": ["england"],
          "businessType": "individual",
          "companyDetails": {
            "name": "Test Recycling Solutions Ltd",
            "address": { "line1": "1 Example Hill", "postcode": "AB1 2CD", "country": "UK", "town": "Exampleton" }
          },
          "submittedToRegulator": "ea",
          "linkedDefraOrganisation": { "orgId": "defra-org-123" },
          "registrations": [],
          "accreditations": []
        }
        """;

    // Routes by URL shape, since organisations and ORS-A (accreditation-scoped
    // overseas-sites) each need their own fixed body/status — a single body can't serve both
    // shapes.
    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly string _organisationJson;
        private readonly string _overseasSitesJson;
        private readonly HttpStatusCode _organisationStatusCode;
        private readonly HttpStatusCode _overseasSitesStatusCode;

        public RoutingHandler(
            string organisationJson,
            string overseasSitesJson = "{}",
            HttpStatusCode organisationStatusCode = HttpStatusCode.OK,
            HttpStatusCode overseasSitesStatusCode = HttpStatusCode.OK
        )
        {
            _organisationJson = organisationJson;
            _overseasSitesJson = overseasSitesJson;
            _organisationStatusCode = organisationStatusCode;
            _overseasSitesStatusCode = overseasSitesStatusCode;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var (body, statusCode) =
                ReExFakeRouting.Classify(request.RequestUri!.AbsolutePath)
                == ReExFakeRoute.AccreditationOverseasSites
                    ? (_overseasSitesJson, _overseasSitesStatusCode)
                    : (_organisationJson, _organisationStatusCode);

            return Task.FromResult(
                new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                }
            );
        }
    }

    // Records every requested path so a test can assert an endpoint was (or wasn't) called at
    // all — RoutingHandler only asserts on response bodies, not on which calls actually happened.
    private sealed class RecordingRoutingHandler : HttpMessageHandler
    {
        private readonly string _organisationJson;
        private readonly List<string> _requestedPaths;

        public RecordingRoutingHandler(string organisationJson, List<string> requestedPaths)
        {
            _organisationJson = organisationJson;
            _requestedPaths = requestedPaths;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;
            _requestedPaths.Add(path);
            var isOverseasSites = ReExFakeRouting.Classify(path) != ReExFakeRoute.Organisation;
            var body = isOverseasSites ? "{}" : _organisationJson;

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                }
            );
        }
    }
}
