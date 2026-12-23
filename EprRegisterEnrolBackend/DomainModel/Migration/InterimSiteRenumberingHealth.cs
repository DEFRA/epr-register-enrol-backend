using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>RA-872: the interim site renumbering sender's settings, under <c>DomainModel:InterimSiteRenumbering</c>.</summary>
public sealed class InterimSiteRenumberingOptions
{
    public const string SectionName = "DomainModel:InterimSiteRenumbering";

    /// <summary>
    /// Whether the sender asks Case Management to renumber its work items, with its readiness check. Off by default:
    /// dual-write, which records the renumberings, is already on everywhere, so deploying the sender changes nothing
    /// in Case Management until an environment opts in. The renumberings are recorded either way, so turning it on
    /// later sends every one. Needs <c>DomainModel:DualWrite</c>.
    /// </summary>
    public bool SendEnabled { get; set; }

    /// <summary>
    /// The final resend before phase 5: every renumbering done before this time is sent to Case Management once more,
    /// to reach work items created after it was first sent (they still carry the legacy number). Each is then done
    /// again after this time, so it is sent once. Set it in config just before the phase 5 switch; a time still in
    /// the future is ignored until it has passed. Unset, nothing is resent.
    /// </summary>
    public DateTimeOffset? ResendDoneBefore { get; set; }
}

/// <summary>
/// RA-872: what the last sender pass left unsettled, for readiness. Kept in memory and updated by the sender, so the
/// readiness probe never queries Mongo, and a Mongo problem never turns readiness Unhealthy.
/// </summary>
public sealed class InterimSiteRenumberingHealth
{
    // Nothing is known until a pass has counted, so it starts Degraded: the phase 5 gate must not read a false Healthy.
    private volatile Holder _result = new(
        HealthCheckResult.Degraded("Interim site renumberings not yet checked.")
    );

    public HealthCheckResult Result => _result.Value;

    /// <summary>A pass failed (its error kind only), so what Case Management holds is not known.</summary>
    public void RecordFailure(string errorKind) =>
        _result = new(
            HealthCheckResult.Degraded(
                $"The last interim site renumbering pass failed ({errorKind}); what Case Management holds is not known."
            )
        );

    public void Record(long pending, long needsAttention) =>
        _result = new(
            pending + needsAttention == 0
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Degraded(
                    $"{pending + needsAttention} interim site renumbering(s) not yet in Case Management: {pending} pending, {needsAttention} need attention."
                )
        );

    // A reference, so the result can be swapped atomically.
    private sealed record Holder(HealthCheckResult Value);
}

/// <summary>RA-872: Degraded while Case Management has still to be told about an interim site renumbering.</summary>
public sealed class InterimSiteRenumberingHealthCheck(InterimSiteRenumberingHealth health) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(health.Result);
}
