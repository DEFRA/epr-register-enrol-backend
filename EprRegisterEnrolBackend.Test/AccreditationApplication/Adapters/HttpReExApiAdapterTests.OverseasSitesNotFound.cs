using System.Net;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

// RA-928: ReEx answering 404 for an exporter accreditation's overseas sites (ORS-A) means it
// holds none, so a seed starts with no sites instead of failing. The IsNewSite scanner asks for
// the old behaviour, a 404 failing the lookup. Other ORS-A failures fail every lookup, as
// GetAccreditationAsync_ExporterOverseasSitesCallFails_ReturnsFailureFromUpstream pins.
public partial class HttpReExApiAdapterTests
{
    private const string OrsOrganisationId = "6a2fcd74e16883c137d01188";

    public static TheoryData<string> SeedLookups => ["exact year", "earlier year"];

    // OrganisationJson's exporter accreditation is valid from 2026.
    private static Task<ReExResult<ReExAccreditationDto>> SeedLookupAsync(
        IReExApiAdapter sut,
        string lookup
    ) =>
        lookup == "exact year"
            ? sut.GetAccreditationAsync(
                OrsOrganisationId,
                "reg-exporter-1",
                MaterialType.Aluminium,
                2026,
                OverseasSitesNotFound.NoSites
            )
            : sut.GetAccreditationBeforeAsync(
                OrsOrganisationId,
                "reg-exporter-1",
                MaterialType.Aluminium,
                2028
            );

    [Theory]
    [MemberData(nameof(SeedLookups))]
    public async Task SeedLookup_ExporterOverseasSitesNotFound_SucceedsWithNoSitesAndLogsWarning(
        string lookup
    )
    {
        var logger = new CapturingLogger<HttpReExApiAdapter>();
        var sut = BuildSut(
            OrganisationJson,
            overseasSitesStatusCode: HttpStatusCode.NotFound,
            logger: logger
        );

        var result = await SeedLookupAsync(sut, lookup);

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.IsExporter.Should().BeTrue();
        result.Value.AccreditationNumber.Should().Be("A26EX5000000913AL");
        result.Value.OverseasSites.Should().BeEmpty();
        var warning = logger
            .Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning)
            .Which;
        warning.Message.Should().Contain(OrsOrganisationId);
        warning.Message.Should().Contain("reg-exporter-1");
        warning.Message.Should().Contain("acc-exporter-1");
        logger.Entries.Should().NotContain(e => e.LogLevel == LogLevel.Error);
    }

    [Theory]
    [MemberData(nameof(SeedLookups))]
    public async Task SeedLookup_ExporterOverseasSitesServerError_StillFails(string lookup)
    {
        var sut = BuildSut(
            OrganisationJson,
            overseasSitesStatusCode: HttpStatusCode.ServiceUnavailable
        );

        var result = await SeedLookupAsync(sut, lookup);

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(503);
    }

    [Fact]
    public async Task GetAccreditationAsync_OverseasSitesNotFoundFails_ExporterOverseasSitesNotFound_ReturnsNotFound()
    {
        var sut = BuildSut(OrganisationJson, overseasSitesStatusCode: HttpStatusCode.NotFound);

        var result = await sut.GetAccreditationAsync(
            OrsOrganisationId,
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026,
            OverseasSitesNotFound.Fail
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
        result.IsNotFound.Should().BeTrue();
    }

    // RA-928: no sites on a 404 is for a seed only, so a caller that does not say fails.
    [Fact]
    public async Task GetAccreditationAsync_DefaultOverseasSitesNotFound_ExporterOverseasSitesNotFound_ReturnsNotFound()
    {
        var sut = BuildSut(OrganisationJson, overseasSitesStatusCode: HttpStatusCode.NotFound);

        var result = await sut.GetAccreditationAsync(
            OrsOrganisationId,
            "reg-exporter-1",
            MaterialType.Aluminium,
            2026
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
        result.IsNotFound.Should().BeTrue();
    }
}
