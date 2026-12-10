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

        RegistrationStatusSource.Resolve(Stored(stored), Holder(rawStatus), _logger).Should().Be(expected);

        _logger.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ReExErrorKind.ServerError)]
    [InlineData(ReExErrorKind.Timeout)]
    [InlineData(ReExErrorKind.AuthError)]
    public void ReExCouldNotAnswer_FallsBackToTheStoredStatus_AndWarns(ReExErrorKind kind)
    {
        var holder = ReExResult<RegistrationHolder>.Fail(new ReExError(kind), 500);

        RegistrationStatusSource.Resolve(Stored(RegistrationStatus.Approved), holder, _logger)
            .Should()
            .Be(RegistrationStatus.Approved);

        _logger.Entries.Should().ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.Contains("reg-1"));
    }

    // A status ReEx doesn't have today, or none: the stored one, logged at Error, as bad data from the master.
    [Theory]
    [InlineData(null)]
    [InlineData("suspended")]
    public void ReExStatusMissingOrUnrecognised_FallsBackToTheStoredStatus_AndLogsAnError(string? rawStatus)
    {
        RegistrationStatusSource.Resolve(Stored(RegistrationStatus.Cancelled), Holder(rawStatus), _logger)
            .Should()
            .Be(RegistrationStatus.Cancelled);

        _logger.Entries.Should().Contain(e => e.LogLevel == LogLevel.Error);
    }
}
