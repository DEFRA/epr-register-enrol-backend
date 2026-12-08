using System.Net;
using EprRegisterEnrolBackend.ReEx;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

// RA-816: the raw status passes through unmapped; only a failed lookup fails.
public partial class HttpReExApiAdapterTests
{
    [Theory]
    [InlineData("approved")]
    [InlineData("Cancelled")]
    [InlineData("suspended")]
    [InlineData(null)]
    public async Task GetRawRegistrationStatusAsync_ReturnsTheStatusUnmapped(string? rawStatus)
    {
        var sut = BuildSut(OrganisationJsonWithReprocessorStatus(rawStatus));

        var result = await sut.GetRawRegistrationStatusAsync(
            StatusOrganisationId,
            "reg-reprocessor-1",
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value.Should().Be(rawStatus);
    }

    [Theory]
    [InlineData("does-not-exist", HttpStatusCode.OK, 404)]
    [InlineData("reg-reprocessor-1", HttpStatusCode.NotFound, 404)]
    [InlineData("reg-reprocessor-1", HttpStatusCode.InternalServerError, 500)]
    public async Task GetRawRegistrationStatusAsync_FailedLookup_Fails(
        string registrationId,
        HttpStatusCode organisationStatusCode,
        int expected
    )
    {
        var sut = BuildSut(OrganisationJson, organisationStatusCode: organisationStatusCode);

        var result = await sut.GetRawRegistrationStatusAsync(
            StatusOrganisationId,
            registrationId,
            TestContext.Current.CancellationToken
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(expected);
    }
}
