using EprRegisterEnrolBackend.DomainModel.Migration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

/// <summary>
/// RA-872: readiness shows Degraded while Case Management has still to be told about an interim site renumbering, so
/// it can be seen before phase 5 is switched on. Never Unhealthy: a renumbering in flight must not take the backend
/// out of service.
/// </summary>
public sealed class InterimSiteRenumberingHealthTests
{
    private static async Task<HealthCheckResult> CheckAsync(InterimSiteRenumberingHealth health) =>
        await new InterimSiteRenumberingHealthCheck(health).CheckHealthAsync(
            new HealthCheckContext(),
            TestContext.Current.CancellationToken
        );

    [Fact]
    public async Task Health_BeforeAnyPass_IsDegradedAsNotYetChecked()
    {
        // Nothing is known until a pass has counted, so readiness must not read Healthy (the phase 5 gate relies on it).
        var result = await CheckAsync(new InterimSiteRenumberingHealth());

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal("Interim site renumberings not yet checked.", result.Description);
    }

    [Fact]
    public async Task Health_APassThatFailed_IsDegradedEvenIfTheLastCountWasHealthy()
    {
        var health = new InterimSiteRenumberingHealth();
        health.Record(pending: 0, needsAttention: 0);
        health.RecordFailure("MongoConnectionException");

        var result = await CheckAsync(health);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(
            "The last interim site renumbering pass failed (MongoConnectionException); what Case Management holds is not known.",
            result.Description
        );
    }

    [Fact]
    public async Task Health_NothingUnsettled_IsHealthy()
    {
        var health = new InterimSiteRenumberingHealth();
        health.Record(pending: 0, needsAttention: 0);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(health)).Status);
    }

    [Theory]
    [InlineData(3, 0, "3 interim site renumbering(s) not yet in Case Management: 3 pending, 0 need attention.")]
    [InlineData(0, 2, "2 interim site renumbering(s) not yet in Case Management: 0 pending, 2 need attention.")]
    public async Task Health_AnythingUnsettled_IsDegradedWithTheCounts(long pending, long needsAttention, string description)
    {
        var health = new InterimSiteRenumberingHealth();
        health.Record(pending, needsAttention);

        var result = await CheckAsync(health);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(description, result.Description);
    }

    [Fact]
    public async Task Health_OnceSettled_IsHealthyAgain()
    {
        var health = new InterimSiteRenumberingHealth();
        health.Record(pending: 1, needsAttention: 0);
        health.Record(pending: 0, needsAttention: 0);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(health)).Status);
    }
}
