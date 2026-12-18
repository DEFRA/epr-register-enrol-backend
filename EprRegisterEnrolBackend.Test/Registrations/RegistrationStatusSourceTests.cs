using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace EprRegisterEnrolBackend.Test.Registrations;

// RA-885: ReEx masters registration status; the domain model's copy is only what the seed last copied, so it is
// never used in ReEx's place.
public sealed class RegistrationStatusSourceTests
{
    private readonly CapturingLogger<RegistrationStatusSourceTests> _logger = new();

    private static RegistrationEntity Stored(RegistrationStatus status) =>
        new() { ReExRegistrationId = "reg-1", Status = status };

    private static ReExResult<RegistrationHolder> Holder(string? rawStatus) =>
        ReExResult<RegistrationHolder>.Success(new RegistrationHolder("Org", "reex-org-1", 500518, rawStatus), 200);

    // The RA-885 case: approved in ReEx after the seed copied Created. Every status ReEx has (epr-backend's
    // REGISTRATION_STATUS), matched ignoring case.
    [Theory]
    [InlineData("created", RegistrationStatus.Created)]
    [InlineData("approved", RegistrationStatus.Approved)]
    [InlineData("cancelled", RegistrationStatus.Cancelled)]
    [InlineData("Rejected", RegistrationStatus.Rejected)]
    public void ReExAnswered_GivesReExsStatus_NotTheStoredOne(string rawStatus, RegistrationStatus expected)
    {
        var stored = expected == RegistrationStatus.Created ? RegistrationStatus.Approved : RegistrationStatus.Created;

        var result = RegistrationStatusSource.Resolve(Stored(stored), Holder(rawStatus), "org-1", _logger);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(expected);
        _logger.Entries.Should().BeEmpty();
    }

    // No answer from ReEx is no status: 503, logged at Error with the registration and organisation.
    [Theory]
    [InlineData(ReExErrorKind.ServerError)]
    [InlineData(ReExErrorKind.Timeout)]
    [InlineData(ReExErrorKind.AuthError)]
    public void ReExCouldNotAnswer_FailsWithServiceUnavailable_AndLogsAnError(ReExErrorKind kind)
    {
        var holder = ReExResult<RegistrationHolder>.Fail(new ReExError(kind), 500);

        var result = RegistrationStatusSource.Resolve(Stored(RegistrationStatus.Approved), holder, "org-1", _logger);

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(503);
        result.Error!.Kind.Should().Be(kind);
        _logger.Entries.Should().ContainSingle(e =>
            e.LogLevel == LogLevel.Error && e.Message.Contains("reg-1") && e.Message.Contains("org-1")
        );
    }

    // A status ReEx doesn't have today, or none: bad data from the master, 500, logged at Error.
    [Theory]
    [InlineData(null)]
    [InlineData("suspended")]
    public void ReExStatusMissingOrUnrecognised_FailsWithInternalServerError_AndLogsAnError(string? rawStatus)
    {
        var result = RegistrationStatusSource.Resolve(
            Stored(RegistrationStatus.Cancelled),
            Holder(rawStatus),
            "org-1",
            _logger
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
        _logger.Entries.Should().ContainSingle(e =>
            e.LogLevel == LogLevel.Error && e.Message.Contains("reg-1") && e.Message.Contains("reex-org-1")
        );
    }

    // ReEx records no id for the holder: the status still fails, logged without one.
    [Fact]
    public void ReExStatusUnrecognised_HolderHasNoReExId_StillFails()
    {
        var holder = ReExResult<RegistrationHolder>.Success(new RegistrationHolder("Org", null, 500518, "suspended"), 200);

        var result = RegistrationStatusSource.Resolve(Stored(RegistrationStatus.Approved), holder, "org-1", _logger);

        result.StatusCode.Should().Be(500);
        _logger.Entries.Should().ContainSingle(e => e.LogLevel == LogLevel.Error && e.Message.Contains("reg-1"));
    }

    // RA-925: a registration found by number in ReEx, which the domain model may have no record of, gets ReEx's status
    // from the holder ReEx already gave.
    [Fact]
    public void ByReExRegistrationId_ReExAnswered_GivesReExsStatus()
    {
        var result = RegistrationStatusSource.Resolve(Holder("approved").Value!, "reg-1", _logger);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(RegistrationStatus.Approved);
        _logger.Entries.Should().BeEmpty();
    }

    // RA-925: as for a registration the domain model holds, a status ReEx doesn't have is bad data from the master.
    [Fact]
    public void ByReExRegistrationId_ReExStatusUnrecognised_FailsWithInternalServerError_AndLogsAnError()
    {
        var result = RegistrationStatusSource.Resolve(Holder("suspended").Value!, "reg-1", _logger);

        result.StatusCode.Should().Be(500);
        _logger.Entries.Should().ContainSingle(e =>
            e.LogLevel == LogLevel.Error && e.Message.Contains("reg-1") && e.Message.Contains("reex-org-1")
        );
    }
}
