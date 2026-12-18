using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Organisation.Services;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.Registrations;

// RA-425: the frontend asks for a registration's current status before showing any of the
// material dashboard pages. Driven through the real host and auth pipeline against a real ephemeral
// Mongo, with the domain model's Expand flag both off and on. Mapped only with
// FeatureFlags:InYearChangesEnabled. The Expand-on runs, including every auth test, are outside
// Development, where the Frontend scheme's bypass would hide a missing gate. The Expand-off runs use
// Development: elsewhere the flag needs DomainModel:DualWrite, which needs Expand.
public sealed class RegistrationStatusEndpointTests(MongoIntegrationFixture fixture) : IAsyncDisposable
{
    private const string FrontendSecret = "integration-frontend-secret";
    private static readonly string ReExRegistrationId =
        FakeOrganisationPersistence.Reg50003.ToString();
    private static readonly string StatusPath = $"/api/v1/registrations/{ReExRegistrationId}/status";
    // RA-697: organisationId is required; FakeOrganisationPersistence's org 50003 holds the registration.
    private static readonly string HeldStatusPath = $"{StatusPath}?organisationId=50003";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private EphemeralMongoTestFactory Factory(
        bool expandEnabled,
        bool inYearChangesEnabled = true,
        bool? dualWrite = null
    ) =>
        new(
            fixture,
            "registration_status",
            expandEnabled ? Environments.Production : Environments.Development,
            new Dictionary<string, string?>
            {
                ["AUTH_SHARED_SECRET:FRONTEND"] = FrontendSecret,
                ["AUTH_SHARED_SECRET:MANAGEMENT_BE"] = "integration-management-be-secret",
                ["CaseWorking:UseStub"] = "true",
                // RA-697: the organisation name comes from the stub ReEx registry's org 50003.
                ["ReExApi:UseStub"] = "true",
                ["DomainModel:ExpandEnabled"] = expandEnabled ? "true" : "false",
                ["DomainModel:DualWrite"] = (dualWrite ?? expandEnabled) ? "true" : "false",
                [FeatureFlags.InYearChangesEnabledKey] = inYearChangesEnabled ? "true" : "false",
            }
        );

    private static HttpClient FrontendClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            FrontendSecret
        );
        return client;
    }

    private static VersionedMongoRepository<RegistrationEntity> Versions(
        WebApplicationFactory<Program> factory
    ) => factory.Services.GetRequiredService<RegistrationVersionStore>().Versions;

    private static RegistrationEntity Registration(RegistrationStatus status) =>
        new()
        {
            OrganisationId = ObjectId.GenerateNewId(),
            ReExRegistrationId = ReExRegistrationId,
            RegistrationNumber = "R25ER0500036908PL",
            Status = status,
            WasteProcessingType = WasteProcessingKind.Reprocessor,
            Material = MaterialType.Plastic,
        };

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturnsTheCurrentVersionsStatus_NotAnOlderVersions(bool expandEnabled)
    {
        using var factory = Factory(expandEnabled);
        using var client = FrontendClient(factory);
        var versions = Versions(factory);
        var created = await versions.InsertAsync(
            Registration(RegistrationStatus.Created),
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );
        await versions.UpdateAsync(
            Registration(RegistrationStatus.Approved).WithEntityId(created.EntityId),
            created.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("registrationId").GetString().Should().Be(ReExRegistrationId);
        body.GetProperty("registrationNumber").GetString().Should().Be("R25ER0500036908PL");
        body.GetProperty("status").GetString().Should().Be("Approved");
    }

    // RA-697: a registration-only operator's manage dashboard is built from these, as there is no
    // accreditation to read them from.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForAnExporter_ReturnsTheOrganisationNameMaterialAndNoSiteAddress(
        bool expandEnabled
    )
    {
        using var factory = Factory(expandEnabled);
        using var client = FrontendClient(factory);
        var exporter = Registration(RegistrationStatus.Approved);
        exporter.WasteProcessingType = WasteProcessingKind.Exporter;
        await Versions(factory)
            .InsertAsync(
                exporter,
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("organisationName").GetString().Should().Be("Delta Green Ltd");
        body.GetProperty("materialType").GetString().Should().Be("Plastic");
        body.GetProperty("glassRecyclingProcess").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("isExporter").GetBoolean().Should().BeTrue();
        body.GetProperty("siteAddress").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("registrationNumber").GetString().Should().Be("R25ER0500036908PL");
        body.GetProperty("status").GetString().Should().Be("Approved");
    }

    [Fact]
    public async Task ForAReprocessor_ReturnsItsMaterialAndSiteAddress()
    {
        using var factory = Factory(expandEnabled: true);
        using var client = FrontendClient(factory);
        var reprocessor = Registration(RegistrationStatus.Approved);
        reprocessor.Material = MaterialType.Glass;
        reprocessor.GlassRecyclingProcess = GlassRecyclingProcess.Remelt;
        reprocessor.Site = new RegistrationSite
        {
            Address = new PostalAddress
            {
                Line1 = "Green Works",
                TownOrCity = "Leeds",
                Postcode = "LS10 1AB",
            },
        };
        await Versions(factory)
            .InsertAsync(
                reprocessor,
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("organisationName").GetString().Should().Be("Delta Green Ltd");
        body.GetProperty("materialType").GetString().Should().Be("Glass");
        body.GetProperty("glassRecyclingProcess").GetString().Should().Be("glass_re_melt");
        body.GetProperty("isExporter").GetBoolean().Should().BeFalse();
        body.GetProperty("siteAddress").GetString().Should().Be("Green Works, Leeds, LS10 1AB");
    }

    // A registration-only page shows these under the URL's organisation, so it must hold the registration.
    [Theory]
    [InlineData("50011")]
    [InlineData("99999")]
    public async Task ForAnOrganisationThatDoesNotHoldTheRegistration_ReturnsNotFound(
        string organisationId
    )
    {
        using var factory = Factory(expandEnabled: true);
        using var client = FrontendClient(factory);
        await Versions(factory)
            .InsertAsync(
                Registration(RegistrationStatus.Approved),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync($"{StatusPath}?organisationId={organisationId}", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // As an accreditation application's site address, which has no Line2 or Region.
    [Fact]
    public async Task SiteAddress_IsLine1TownAndPostcode()
    {
        using var factory = Factory(expandEnabled: true);
        using var client = FrontendClient(factory);
        var reprocessor = Registration(RegistrationStatus.Approved);
        reprocessor.Site = new RegistrationSite
        {
            Address = new PostalAddress
            {
                Line1 = "Green Works",
                Line2 = "Unit 4",
                TownOrCity = "Leeds",
                Region = "West Yorkshire",
                Postcode = "LS10 1AB",
            },
        };
        await Versions(factory)
            .InsertAsync(
                reprocessor,
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        (await Json(response)).GetProperty("siteAddress").GetString()
            .Should()
            .Be("Green Works, Leeds, LS10 1AB");
    }

    // RA-885: the status is ReEx's, so with no answer from ReEx there is none. The domain model's copy is what goes
    // stale, so it never stands in.
    [Theory]
    [InlineData(ReExErrorKind.ServerError)]
    [InlineData(ReExErrorKind.Timeout)]
    [InlineData(ReExErrorKind.AuthError)]
    public async Task ReExFailing_ReturnsServiceUnavailable(ReExErrorKind kind)
    {
        using var baseFactory = Factory(expandEnabled: true);
        using var factory = baseFactory.WithReExFailing(kind);
        using var client = FrontendClient(factory);
        await Versions(factory)
            .InsertAsync(
                Registration(RegistrationStatus.Created),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    // RA-885: ReEx masters registration status. A registration approved in ReEx after the seed copied Created is
    // Approved, not the domain model's stale Created.
    [Theory]
    [InlineData("approved", "Approved")]
    [InlineData("cancelled", "Cancelled")]
    public async Task ReturnsReExsStatus_NotTheStoredOne(string reExStatus, string expected)
    {
        using var baseFactory = Factory(expandEnabled: true);
        using var factory = baseFactory.WithReExRegistrationStatus(reExStatus);
        using var client = FrontendClient(factory);
        await Versions(factory)
            .InsertAsync(
                Registration(RegistrationStatus.Created),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response)).GetProperty("status").GetString().Should().Be(expected);
    }

    // RA-885: a status ReEx doesn't have, or none, is bad data from the master, whatever the domain model's copy says.
    [Theory]
    [InlineData("suspended")]
    [InlineData(null)]
    public async Task ReExStatusMissingOrUnrecognised_ReturnsInternalServerError(string? reExStatus)
    {
        using var baseFactory = Factory(expandEnabled: true);
        using var factory = baseFactory.WithReExRegistrationStatus(reExStatus);
        using var client = FrontendClient(factory);
        await Versions(factory)
            .InsertAsync(
                Registration(RegistrationStatus.Approved),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    // RA-697: without the organisation there is no ReEx check that it holds the registration.
    [Theory]
    [InlineData("")]
    [InlineData("?organisationId=")]
    [InlineData("?organisationId=%20")]
    public async Task WithoutAnOrganisationId_ReturnsBadRequest(string query)
    {
        using var factory = Factory(expandEnabled: true);
        using var client = FrontendClient(factory);
        await Versions(factory)
            .InsertAsync(
                Registration(RegistrationStatus.Approved),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync($"{StatusPath}{query}", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoRegistrationRecord_ReturnsNotFound(bool expandEnabled)
    {
        using var factory = Factory(expandEnabled);
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OnlyAnOlderVersionForTheRegistration_ReturnsNotFound()
    {
        using var factory = Factory(expandEnabled: true);
        using var client = FrontendClient(factory);
        var versions = Versions(factory);
        var created = await versions.InsertAsync(
            Registration(RegistrationStatus.Approved),
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );
        var moved = Registration(RegistrationStatus.Approved).WithEntityId(created.EntityId);
        moved.ReExRegistrationId = "some-other-registration";
        await versions.UpdateAsync(
            moved,
            created.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // Off, the route does not exist, even for a registration that has a current version.
    [Fact]
    public async Task InYearChangesFlagOff_ReturnsNotFound()
    {
        using var factory = Factory(expandEnabled: true, inYearChangesEnabled: false);
        using var client = FrontendClient(factory);
        await Versions(factory)
            .InsertAsync(
                Registration(RegistrationStatus.Approved),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // On CDP only dual-write fills the domain model these routes read, so without it the host refuses to
    // start rather than serve empty pages.
    [Fact]
    public void InYearChangesWithoutDualWrite_RefusesToStart()
    {
        using var factory = Factory(expandEnabled: true, dualWrite: false);

        var act = () => factory.CreateClient();

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("FeatureFlags:InYearChangesEnabled needs DomainModel:DualWrite*");
    }

    [Fact]
    public async Task WithoutTheFrontendSecret_IsRejected()
    {
        using var factory = Factory(expandEnabled: true);
        using var client = factory.CreateClient();

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // RA-739: the manage page URLs carry the registration number, so the frontend reads the status by it.
    private const string RegistrationNumber = "R25ER0500036908PL";
    private const string ByNumberPath = $"/api/v1/registrations/by-number/{RegistrationNumber}/status";
    private const string HeldByNumberPath = $"{ByNumberPath}?organisationId=50003";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ByNumber_ReturnsTheCurrentVersionsStatusWithItsReExRegistrationId(bool expandEnabled)
    {
        using var factory = Factory(expandEnabled);
        using var client = FrontendClient(factory);
        var versions = Versions(factory);
        var created = await versions.InsertAsync(
            Registration(RegistrationStatus.Created),
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );
        await versions.UpdateAsync(
            Registration(RegistrationStatus.Approved).WithEntityId(created.EntityId),
            created.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("registrationId").GetString().Should().Be(ReExRegistrationId);
        body.GetProperty("registrationNumber").GetString().Should().Be(RegistrationNumber);
        body.GetProperty("status").GetString().Should().Be("Approved");
        body.GetProperty("organisationName").GetString().Should().Be("Delta Green Ltd");
        body.GetProperty("materialType").GetString().Should().Be("Plastic");
    }

    // ReEx is asked with the found version's ReEx registration id, so a number another organisation holds is
    // not found under this one.
    [Theory]
    [InlineData("50011")]
    [InlineData("99999")]
    public async Task ByNumber_ForAnOrganisationThatDoesNotHoldTheRegistration_ReturnsNotFound(
        string organisationId
    )
    {
        using var factory = Factory(expandEnabled: true);
        using var client = FrontendClient(factory);
        await Versions(factory)
            .InsertAsync(
                Registration(RegistrationStatus.Approved),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync($"{ByNumberPath}?organisationId={organisationId}", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // RA-925: a registration with no accreditation was never imported, so the domain model has no record of it:
    // everything comes from ReEx.
    [Fact]
    public async Task ByNumber_RegistrationOnlyInReEx_ReturnsReExsRegistration()
    {
        using var baseFactory = Factory(expandEnabled: true);
        using var factory = baseFactory.WithReExRegistration(
            new ReExRegistration(
                new RegistrationHolder("Delta Green Ltd", "6b0043733a116db324a3dbaf", 50003, "approved"),
                "reex-registration-1",
                RegistrationNumber,
                MaterialType.Glass,
                GlassRecyclingProcess.Remelt,
                IsExporter: false,
                "Green Works, Leeds, LS10 1AB"
            )
        );
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("registrationId").GetString().Should().Be("reex-registration-1");
        body.GetProperty("registrationNumber").GetString().Should().Be(RegistrationNumber);
        body.GetProperty("status").GetString().Should().Be("Approved");
        body.GetProperty("organisationName").GetString().Should().Be("Delta Green Ltd");
        body.GetProperty("materialType").GetString().Should().Be("Glass");
        body.GetProperty("glassRecyclingProcess").GetString().Should().Be("glass_re_melt");
        body.GetProperty("isExporter").GetBoolean().Should().BeFalse();
        body.GetProperty("siteAddress").GetString().Should().Be("Green Works, Leeds, LS10 1AB");
        body.GetProperty("reExOrganisationId").GetString().Should().Be("6b0043733a116db324a3dbaf");
    }

    // RA-925: the page can't be built without the material, and ReEx's is bad data from the master. The 500 is
    // logged as an error, so prod has a record of the bad data behind it.
    [Fact]
    public async Task ByNumber_ReExGivesNoMaterial_ReturnsInternalServerErrorAndLogsAnError()
    {
        var logs = new CapturingLoggerFactory();
        using var baseFactory = Factory(expandEnabled: true);
        using var loggingFactory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<ILoggerFactory>(logs))
        );
        using var factory = loggingFactory.WithReExRegistration(
            new ReExRegistration(
                new RegistrationHolder("Delta Green Ltd", "6b0043733a116db324a3dbaf", 50003, "approved"),
                "reex-registration-1",
                RegistrationNumber,
                Material: null,
                GlassRecyclingProcess: null,
                IsExporter: false,
                SiteAddress: null
            )
        );
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        logs.Entries.Should()
            .ContainSingle(e =>
                e.LogLevel == LogLevel.Error && e.Category == nameof(RegistrationStatusEndpoints)
            )
            .Which.Message.Should()
            .Contain(RegistrationNumber)
            .And.Contain("no material");
    }

    // RA-925: the stub ReEx registry has no numbers of its own, so finds a number in the domain model.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ByNumber_NoRegistrationRecord_ReturnsNotFound(bool expandEnabled)
    {
        using var factory = Factory(expandEnabled);
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private readonly List<EphemeralMongoTestFactory> _baseFactories = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var factory in _baseFactories)
        {
            await factory.DisposeAsync();
        }
    }

    private async Task<WebApplicationFactory<Program>> FactoryWithTheApprovedRegistration(
        Func<WebApplicationFactory<Program>, WebApplicationFactory<Program>>? configure = null
    )
    {
        var baseFactory = Factory(expandEnabled: true);
        // A factory derived from it does not dispose it, and disposing it drops the database.
        _baseFactories.Add(baseFactory);
        await Versions(baseFactory)
            .InsertAsync(
                Registration(RegistrationStatus.Approved),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );
        return configure is null ? baseFactory : configure(baseFactory);
    }

    // The organisation in the URL is its number. ReEx's id for it comes back for the frontend's other calls, which
    // are keyed by that id.
    [Fact]
    public async Task ByNumber_ReturnsReExsIdForTheOrganisationHoldingTheNumber()
    {
        using var factory = await FactoryWithTheApprovedRegistration(f =>
            f.WithReExHolder(new RegistrationHolder("Delta Green Ltd", "6b0043733a116db324a3dbaf", 50003, "approved"))
        );
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response))
            .GetProperty("reExOrganisationId")
            .GetString()
            .Should()
            .Be("6b0043733a116db324a3dbaf");
    }

    // ReEx's own id is not an organisation number, so it is not found, though ReEx would answer to it.
    [Fact]
    public async Task ByNumber_OrganisationIdThatIsNotANumber_ReturnsNotFound()
    {
        using var factory = await FactoryWithTheApprovedRegistration(f =>
            f.WithReExHolder(new RegistrationHolder("Delta Green Ltd", "6b0043733a116db324a3dbaf", 50003, "approved"))
        );
        using var client = FrontendClient(factory);

        var response = await client.GetAsync($"{ByNumberPath}?organisationId=6b0043733a116db324a3dbaf", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("-50003")]
    [InlineData("+50003")]
    [InlineData("50003.0")]
    public async Task ByNumber_OrganisationIdThatIsNotWholeDigits_ReturnsNotFound(string organisationId)
    {
        using var factory = await FactoryWithTheApprovedRegistration();
        using var client = FrontendClient(factory);

        var response = await client.GetAsync($"{ByNumberPath}?organisationId={Uri.EscapeDataString(organisationId)}", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // The organisation ReEx found holding the registration has another number than the URL's.
    [Fact]
    public async Task ByNumber_ReExsNumberForTheHolderDiffersFromTheUrls_ReturnsNotFound()
    {
        using var factory = await FactoryWithTheApprovedRegistration(f =>
            f.WithReExHolder(new RegistrationHolder("Delta Green Ltd", "6b0043733a116db324a3dbaf", 999999, "approved"))
        );
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(null, "6b0043733a116db324a3dbaf")]
    [InlineData(50003, null)]
    public async Task ByNumber_ReExRecordsNoNumberOrNoIdForTheHolder_ReturnsNotFound(
        int? organisationNumber,
        string? reExOrganisationId
    )
    {
        using var factory = await FactoryWithTheApprovedRegistration(f =>
            f.WithReExHolder(new RegistrationHolder("Delta Green Ltd", reExOrganisationId, organisationNumber, "approved"))
        );
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // With no answer from ReEx there is no id to return, no check that the pair belongs together and, RA-885, no
    // status: the domain model's copy of the organisation and status never stands in.
    [Theory]
    [InlineData(ReExErrorKind.ServerError)]
    [InlineData(ReExErrorKind.Timeout)]
    [InlineData(ReExErrorKind.AuthError)]
    public async Task ByNumber_ReExFailing_ReturnsServiceUnavailable(ReExErrorKind kind)
    {
        using var factory = await FactoryWithTheApprovedRegistration(f => f.WithReExFailing(kind));
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    // RA-885: the manage page's case. Created in the domain model, approved in ReEx since.
    [Fact]
    public async Task ByNumber_ReturnsReExsStatus_NotTheStoredOne()
    {
        using var baseFactory = Factory(expandEnabled: true);
        await Versions(baseFactory)
            .InsertAsync(
                Registration(RegistrationStatus.Created),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );
        using var factory = baseFactory.WithReExHolder(
            new RegistrationHolder("Delta Green Ltd", "6b0043733a116db324a3dbaf", 50003, "approved")
        );
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response)).GetProperty("status").GetString().Should().Be("Approved");
    }

    // RA-885: the stored registration is Approved, but a status ReEx doesn't have is bad data from the master.
    [Fact]
    public async Task ByNumber_ReExStatusUnrecognised_ReturnsInternalServerError()
    {
        using var factory = await FactoryWithTheApprovedRegistration(f =>
            f.WithReExHolder(new RegistrationHolder("Delta Green Ltd", "6b0043733a116db324a3dbaf", 50003, "suspended"))
        );
        using var client = FrontendClient(factory);

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    // A superseded number belongs to an older version only.
    [Fact]
    public async Task ByNumber_OnlyAnOlderVersionHasTheNumber_ReturnsNotFound()
    {
        using var factory = Factory(expandEnabled: true);
        using var client = FrontendClient(factory);
        var versions = Versions(factory);
        var created = await versions.InsertAsync(
            Registration(RegistrationStatus.Approved),
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );
        var renumbered = Registration(RegistrationStatus.Approved).WithEntityId(created.EntityId);
        renumbered.RegistrationNumber = "R25ER0500036909PL";
        await versions.UpdateAsync(
            renumbered,
            created.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?organisationId=")]
    public async Task ByNumber_WithoutAnOrganisationId_ReturnsBadRequest(string query)
    {
        using var factory = Factory(expandEnabled: true);
        using var client = FrontendClient(factory);

        var response = await client.GetAsync($"{ByNumberPath}{query}", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ByNumber_InYearChangesFlagOff_ReturnsNotFound()
    {
        using var factory = Factory(expandEnabled: true, inYearChangesEnabled: false);
        using var client = FrontendClient(factory);
        await Versions(factory)
            .InsertAsync(
                Registration(RegistrationStatus.Approved),
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ByNumber_WithoutTheFrontendSecret_IsRejected()
    {
        using var factory = Factory(expandEnabled: true);
        using var client = factory.CreateClient();

        var response = await client.GetAsync(HeldByNumberPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WithTheWrongSecret_IsRejected()
    {
        using var factory = Factory(expandEnabled: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            "integration-management-be-secret"
        );

        var response = await client.GetAsync(HeldStatusPath, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}

internal static class RegistrationEntityTestExtensions
{
    public static RegistrationEntity WithEntityId(this RegistrationEntity entity, ObjectId entityId)
    {
        entity.EntityId = entityId;
        return entity;
    }
}
