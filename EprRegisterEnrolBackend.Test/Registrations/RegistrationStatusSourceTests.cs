using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace EprRegisterEnrolBackend.Test.Registrations;

// RA-885: ReEx masters registration status; the domain model's copy is only what the seed last copied.
public sealed class RegistrationStatusSourceTests
{
    private readonly CapturingLogger<RegistrationStatusSourceTests> _logger = new();

    private static RegistrationEntity Stored(RegistrationStatus status) =>
        new() { ReExRegistrationId = "reg-1", Status = status };

    private static ReExResult<RegistrationHolder> Holder(string? rawStatus) =>
        ReExResult<RegistrationHolder>.Success(new RegistrationHolder("Org", "reex-org-1", 500518, rawStatus), 200);

    // The RA-885 case: approved in ReEx after the seed copied Created.
    [Theory]
    [InlineData("approved", RegistrationStatus.Approved)]
    [InlineData("cancelled", RegistrationStatus.Cancelled)]
    [InlineData("Rejected", RegistrationStatus.Rejected)]
    public void ReExAnswered_GivesReExsStatus_NotTheStoredOne(string rawStatus, RegistrationStatus expected)
    {
        var result = RegistrationStatusSource.Resolve(Stored(RegistrationStatus.Created), Holder(rawStatus), _logger);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(expected);
    }

    [Theory]
    [InlineData(ReExErrorKind.ServerError)]
    [InlineData(ReExErrorKind.Timeout)]
    [InlineData(ReExErrorKind.AuthError)]
    public void ReExCouldNotAnswer_FallsBackToTheStoredStatus_AndWarns(ReExErrorKind kind)
    {
        var holder = ReExResult<RegistrationHolder>.Fail(new ReExError(kind), 500);

        var result = RegistrationStatusSource.Resolve(Stored(RegistrationStatus.Approved), holder, _logger);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(RegistrationStatus.Approved);
        _logger.Entries.Should().ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.Contains("reg-1"));
    }

    // Bad data from the master is not an outage: no made-up or stale status.
    [Theory]
    [InlineData(null)]
    [InlineData("pending")]
    public void ReExStatusMissingOrUnrecognised_Fails(string? rawStatus)
    {
        var result = RegistrationStatusSource.Resolve(Stored(RegistrationStatus.Approved), Holder(rawStatus), _logger);

        result.IsSuccess.Should().BeFalse();
        result.IsUpstreamFailure.Should().BeFalse();
    }
}
