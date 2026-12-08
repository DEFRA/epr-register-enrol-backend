using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Payments;

// RA-860: bound from Migrations:Ra860GovUkPayServiceBackfill. Both flags default off, so the backfill does nothing in
// any environment until it is switched on there.
public sealed class GovUkPayServiceBackfillOptions
{
    public const string SectionName = "Migrations:Ra860GovUkPayServiceBackfill";

    // Off: the backfill does nothing at all (not even a read).
    public bool Enabled { get; set; }

    // Off (with Enabled on): dry run - logs how many payments it would set, writes nothing.
    public bool Apply { get; set; }
}

// RA-860: records the GOV.UK Pay service on card payments made before each payment recorded its own. Until RA-860 there
// was one API key, GOV_PAY__API_KEY, for the RE/EX Payment Sandbox service, which became the England (EA) service, so
// every such payment, Welsh ones included, was taken by it: each gets govUkPay.service "EA". Switch it on only where that
// holds, the non-prod environments (prod took no card payments before RA-860). Once it has run, a card payment with no
// service is a fault: PaymentLifecycle logs it as an error and doesn't ask GOV.UK Pay about it.
//
// A one-off startup migration like ChangeRequestItemBackfill: raw BSON, so a missing field is read as missing.
// Idempotent: it only finds card payments with no service. The update bumps each payment's version, as
// PaymentPersistence.UpdateAsync does, so a copy read before it can't be saved back over it; UpdatedAt is left alone,
// as this is not a change to the payment. A BackgroundService, so a Mongo failure here logs rather than crash-looping
// the host.
public class GovUkPayServiceBackfill(
    IMongoDbClientFactory mongo,
    IOptions<GovUkPayServiceBackfillOptions> options,
    ILogger<GovUkPayServiceBackfill> logger
) : BackgroundService
{
    // The service every card payment made before RA-860 was taken by.
    internal const string ServiceBeforeRa860 = "EA";

    internal enum RunResult
    {
        Disabled,
        DryRun,
        Applied,
    }

    /// <summary>What a run did (or, dry, would do): how many card payments it set the service on.</summary>
    internal sealed record Outcome(RunResult Result, long Payments);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up by anything below.
        await Task.Yield();
        try
        {
            await RunAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "RA-860 GOV.UK Pay service backfill failed; it runs again at the next start");
        }
    }

    internal async Task<Outcome> RunAsync(CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.Enabled)
            return new Outcome(RunResult.Disabled, 0);

        var collection = mongo.GetCollection<BsonDocument>(PaymentPersistence.CollectionName);
        var filter = Builders<BsonDocument>.Filter;
        // A null service matches a missing one too.
        var noService =
            filter.Eq("method", nameof(PaymentMethod.GovUkPay))
            & filter.Type("govUkPay", BsonType.Document)
            & filter.Eq("govUkPay.service", BsonNull.Value);

        if (!settings.Apply)
        {
            var found = await collection.CountDocumentsAsync(noService, cancellationToken: ct);
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation(
                    "RA-860 GOV.UK Pay service backfill (dry run): {Count} card payments would get service {Service}",
                    found,
                    ServiceBeforeRa860
                );
            return new Outcome(RunResult.DryRun, found);
        }

        var result = await collection.UpdateManyAsync(
            noService,
            Builders<BsonDocument>.Update.Set("govUkPay.service", ServiceBeforeRa860).Inc("version", 1L),
            cancellationToken: ct
        );
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation(
                "RA-860 GOV.UK Pay service backfill: {Count} card payments now have service {Service}",
                result.ModifiedCount,
                ServiceBeforeRa860
            );
        return new Outcome(RunResult.Applied, result.ModifiedCount);
    }
}
