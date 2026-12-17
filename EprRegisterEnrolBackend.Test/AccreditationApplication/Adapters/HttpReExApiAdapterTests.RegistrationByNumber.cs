using System.Net;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

// RA-925: the manage pages find a registration by its number in ReEx, as one with no accreditation was never
// imported.
public partial class HttpReExApiAdapterTests
{
    private static readonly RegistrationHolder TestRecyclingSolutions = new(
        "Test Recycling Solutions Ltd",
        "6a2fcd74e16883c137d01188",
        509193,
        "approved"
    );

    // RA-925: OrganisationJson with reg-reprocessor-1 changed by change.
    private static string OrganisationJsonWithReprocessor(Action<JsonObject> change)
    {
        var organisation = JsonNode.Parse(OrganisationJson)!.AsObject();
        change(
            organisation["registrations"]!
                .AsArray()
                .Single(r => (string?)r!["id"] == "reg-reprocessor-1")!
                .AsObject()
        );
        return organisation.ToJsonString();
    }

    [Fact]
    public async Task GetRegistrationByNumberAsync_Reprocessor_ReturnsItsHolderMaterialAndSiteAddress()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetRegistrationByNumberAsync(
            "509193",
            "R25ER5000000912AL",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value.Should().Be(
            new ReExRegistration(
                TestRecyclingSolutions,
                "reg-reprocessor-1",
                "R25ER5000000912AL",
                MaterialType.Aluminium,
                GlassRecyclingProcess: null,
                IsExporter: false,
                "Reprocessor Site Road, Exampleton, HU7 7BX"
            )
        );
    }

    [Fact]
    public async Task GetRegistrationByNumberAsync_Exporter_IsAnExporterWithNoSiteAddress()
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetRegistrationByNumberAsync(
            "509193",
            "R25EX5000000913AL",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.RegistrationId.Should().Be("reg-exporter-1");
        result.Value.IsExporter.Should().BeTrue();
        result.Value.SiteAddress.Should().BeNull();
    }

    [Theory]
    [InlineData("glass_re_melt", GlassRecyclingProcess.Remelt)]
    [InlineData("glass_other", GlassRecyclingProcess.Other)]
    public async Task GetRegistrationByNumberAsync_Glass_ReturnsItsRecyclingProcess(
        string rawProcess,
        GlassRecyclingProcess expected
    )
    {
        var sut = BuildSut(
            OrganisationJsonWithReprocessor(registration =>
            {
                registration["material"] = "glass";
                registration["glassRecyclingProcess"] = new JsonArray(rawProcess);
            })
        );

        var result = await sut.GetRegistrationByNumberAsync(
            "509193",
            "R25ER5000000912AL",
            TestContext.Current.CancellationToken
        );

        result.Value!.Material.Should().Be(MaterialType.Glass);
        result.Value.GlassRecyclingProcess.Should().Be(expected);
    }

    [Theory]
    [InlineData("rubber")]
    [InlineData(null)]
    public async Task GetRegistrationByNumberAsync_MaterialMissingOrNotOurs_HasNoMaterial(string? rawMaterial)
    {
        var sut = BuildSut(
            OrganisationJsonWithReprocessor(registration =>
            {
                registration.Remove("material");
                if (rawMaterial is not null)
                    registration["material"] = rawMaterial;
            })
        );

        var result = await sut.GetRegistrationByNumberAsync(
            "509193",
            "R25ER5000000912AL",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.Material.Should().BeNull();
    }

    [Fact]
    public async Task GetRegistrationByNumberAsync_NumberNotTheOrganisations_ReturnsNotFoundAndWarns()
    {
        var logger = new CapturingLogger<HttpReExApiAdapter>();
        var sut = BuildSut(OrganisationJson, logger: logger);

        var result = await sut.GetRegistrationByNumberAsync(
            "509193",
            "R25ER9999999999AL",
            TestContext.Current.CancellationToken
        );

        result.IsNotFound.Should().BeTrue();
        logger
            .Entries.Should()
            .ContainSingle(e =>
                e.LogLevel == LogLevel.Warning
                && e.Message.Contains("R25ER9999999999AL")
                && e.Message.Contains("509193")
            );
    }

    // RA-925: ReEx holds the number, but with no id the registration can't be answered for: not found, and logged
    // as that, not as a number ReEx doesn't hold.
    [Fact]
    public async Task GetRegistrationByNumberAsync_RegistrationHasNoId_ReturnsNotFoundAndWarnsItHasNoId()
    {
        var logger = new CapturingLogger<HttpReExApiAdapter>();
        var sut = BuildSut(OrganisationJsonWithReprocessor(registration => registration.Remove("id")), logger: logger);

        var result = await sut.GetRegistrationByNumberAsync(
            "509193",
            "R25ER5000000912AL",
            TestContext.Current.CancellationToken
        );

        result.IsNotFound.Should().BeTrue();
        logger
            .Entries.Should()
            .ContainSingle(e =>
                e.LogLevel == LogLevel.Warning
                && e.Message.Contains("R25ER5000000912AL")
                && e.Message.Contains("509193")
                && e.Message.Contains("has no id")
            );
    }

    [Fact]
    public async Task GetRegistrationByNumberAsync_OrganisationServerError_ReturnsFailure()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.InternalServerError);

        var result = await sut.GetRegistrationByNumberAsync(
            "509193",
            "R25ER5000000912AL",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
    }

    [Fact]
    public async Task GetRegistrationByNumberAsync_OrganisationNotFound_ReturnsNotFound()
    {
        var sut = BuildSut("{}", organisationStatusCode: HttpStatusCode.NotFound);

        var result = await sut.GetRegistrationByNumberAsync(
            "509193",
            "R25ER5000000912AL",
            TestContext.Current.CancellationToken
        );

        result.IsNotFound.Should().BeTrue();
    }
}
