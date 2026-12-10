using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-720 (F29): every <see cref="GovPayConfig.FollowUpInterval"/>, follows up card payments the operator didn't come
/// back to finish (<see cref="PaymentLifecycle.FollowUpAsync"/>), so a payment taken while the operator never returned
/// to the service is still recorded and Case Management told. Several instances may run it at once: each write is
/// version-checked, Case Management accepts the same card payment again, and an instance that loses a version check
/// to another doesn't log the Error alerts again.
/// </summary>
public sealed class OpenPaymentFollowUpService(
    IServiceScopeFactory scopes,
    IOptions<GovPayConfig> config,
    TimeProvider clock,
    ILogger<OpenPaymentFollowUpService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = config.Value.FollowUpInterval;
        if (interval <= TimeSpan.Zero)
        {
            logger.LogInformation("Following up open card payments is turned off");
            return;
        }
        using var timer = new PeriodicTimer(interval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Following up open card payments failed; it will be tried again");
            }
        }
    }

    // Extracted so tests can run one pass without waiting for the timer.
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var settings = config.Value;
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IPaymentPersistence>();
        var lifecycle = scope.ServiceProvider.GetRequiredService<PaymentLifecycle>();
        var openBefore = clock.GetUtcNow().UtcDateTime - settings.FollowUpAfter;
        var records = await store.ListNeedingFollowUpAsync(openBefore, settings.FollowUpBatchSize, ct);
        // RA-844: one line per payment picked up and one per run, even a run that finds nothing, so the dashboard can
        // count both and an alert can tell when the follow-up has stopped running. Grafana matches this wording.
        foreach (var record in records)
            logger.LogInformation(
                "Card payment follow-up picked up payment {PaymentId}: {FollowUpReason}",
                record.PaymentId,
                FollowUpReason(record)
            );
        var unknown = records.Count == 0 ? 0 : await lifecycle.FollowUpAsync(records, ct);
        logger.LogInformation(
            "Followed up {Count} card payments; GOV.UK Pay could not be asked about {Unknown}",
            records.Count,
            unknown
        );
    }

    // Why ListNeedingFollowUpAsync returned it: paid but a work item not told, or still open, with or without the
    // GOV.UK Pay id it is asked about by.
    internal static string FollowUpReason(PaymentRecord payment) =>
        payment switch
        {
            { Paid: true } => "Case Management not told",
            { GovUkPay.PaymentId: not null } => "open in GOV.UK Pay",
            _ => "never given a GOV.UK Pay id",
        };
}
