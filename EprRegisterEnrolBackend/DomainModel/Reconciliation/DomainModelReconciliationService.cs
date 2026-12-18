using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.Persistence;

namespace EprRegisterEnrolBackend.DomainModel.Reconciliation;

/// <summary>
/// Logs the reconciliation report at startup and every few hours, so a run of clean reports can be seen over days
/// (phase 4). CDP gives no shell, so logs are how a test environment reports back. It never runs in live, whatever
/// the flag says.
/// </summary>
public sealed class DomainModelReconciliationService(
    IServiceProvider services,
    IDomainModelSchemaStatus schema,
    TimeProvider clock,
    ILogger<DomainModelReconciliationService> logger
) : BackgroundService
{
    private const int MaxListedApplications = 200;
    private const int MaxDetailLines = 20;

    // Well under the 16 KB at which the container runtime splits a line (README, logging from one-off jobs).
    private const int MaxLineCharacters = 8000;
    private const string RecordSeparator = "; ";
    private const int MoreFieldsReserve = 30;

    internal Func<string?> CdpEnvironment { get; init; } =
        TestOrganisationsConfig.ReadCdpEnvironment;
    internal TimeSpan Interval { get; init; } = TimeSpan.FromHours(6);
    internal TimeSpan WaitDelay { get; init; } = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up by anything below.
        await Task.Yield();
        if (IsLive())
        {
            logger.LogWarning("DomainModelReconciliation is off: it never runs in live");
            return;
        }

        try
        {
            while (true)
            {
                await ReportOnceAsync(stoppingToken);
                await Task.Delay(Interval, clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is shutting down.
        }
    }

    private bool IsLive() =>
        string.Equals(
            CdpEnvironment()?.Trim(),
            TestOrganisationsConfig.ProductionCdpEnvironment,
            StringComparison.OrdinalIgnoreCase
        );

    // Never lets an exception out: an unhandled one in a background service stops the whole backend. A failed report is
    // logged and tried again at the next interval.
    private async Task ReportOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await schema.WaitUntilBuiltAsync(WaitDelay, clock, cancellationToken);
            // Resolved only now: constructing these builds indexes, which must not hold up startup.
            var reconciler = services.GetRequiredService<ApplicationReconciler>();
            Log(await reconciler.RunAsync(cancellationToken));
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested
            )
        {
            LogFailure(ex);
        }
    }

    // The error kind and the method that threw only: a driver's message can quote document values, and logs must
    // hold no personal data.
    private void LogFailure(Exception ex) =>
        logger.LogError(
            "DomainModelReconciliation failed: error {Error}",
            MongoErrors.Describe(ex)
        );

    internal void Log(ReconciliationReport report)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("DomainModelReconciliation report {Report}", report.ToLogLine());
        }

        foreach (var (kind, applications) in report.UnreadableByKind)
        {
            logger.LogWarning(
                "DomainModelReconciliation unreadable: error {ErrorKind}, applications {Applications}",
                kind,
                applications
            );
        }

        foreach (var (field, applications) in report.DifferencesByField)
        {
            logger.LogWarning(
                "DomainModelReconciliation difference: field {Field}, applications {Applications}",
                field,
                applications
            );
        }

        foreach (var (field, applications) in report.ModelOnlyByField)
        {
            logger.LogWarning(
                "DomainModelReconciliation value only in the model, no legacy value to explain it: field {Field}, applications {Applications}",
                field,
                applications
            );
        }

        LogModelOnlyReasons(report.ModelOnlyReasons);
        LogModelOnlyApplications(report.ModelOnlyApplications);

        if (report.SampleApplicationIds.Count > 0 && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "DomainModelReconciliation example applications: {ApplicationIds}",
                string.Join(",", report.SampleApplicationIds)
            );
        }
    }

    // RA-905: every field and reason, folded into as few lines as fit. A line per pair would be a burst of Warning lines.
    private void LogModelOnlyReasons(IReadOnlyList<ModelOnlyReasonCount> reasons) =>
        LogPacked(
            reasons.Select(r => $"{r.Field}={r.Reason}:{r.Applications}").ToList(),
            ", ",
            "DomainModelReconciliation model-only reasons {First}-{Last} of {Total}: {Records}",
            "DomainModelReconciliation model-only reasons not listed: {Count}"
        );

    // RA-905: which application, which field and why, so a NoSource can be traced to one document. Ids, paths and
    // reason names only. Several applications to a line, as the README asks of a job that logs a lot, and capped in
    // applications and in lines so one bad run cannot flood the log; what is left out is counted.
    private void LogModelOnlyApplications(IReadOnlyList<ModelOnlyApplication> applications) =>
        LogPacked(
            applications.Take(MaxListedApplications).Select(Record).ToList(),
            RecordSeparator,
            "DomainModelReconciliation model-only applications {First}-{Last} of {Total}: {Records}",
            "DomainModelReconciliation model-only applications not listed: {Count}",
            applications.Count
        );

    // One application's fields, cut to what a line holds when there are too many, and saying how many were left out.
    private static string Record(ModelOnlyApplication application)
    {
        var prefix = $"{application.Id}: ";
        var parts = application.Fields.Select(f => $"{f.Field}={f.Reason}").ToList();
        var whole = prefix + string.Join(", ", parts);
        if (whole.Length <= MaxLineCharacters)
        {
            return whole;
        }

        var kept = new System.Text.StringBuilder(prefix);
        var shown = 0;
        foreach (var part in parts)
        {
            if (kept.Length + part.Length + 2 + MoreFieldsReserve > MaxLineCharacters)
            {
                break;
            }

            kept.Append(shown > 0 ? ", " : string.Empty).Append(part);
            shown++;
        }

        return $"{kept}, +{parts.Count - shown} more fields";
    }

    // Packs the records into lines of at most MaxLineCharacters, at most MaxDetailLines of them, and counts what was left
    // out. The limit is hard: a record longer than a whole line is cut to fit.
    private void LogPacked(
        IReadOnlyList<string> records,
        string separator,
        string lineTemplate,
        string leftOutTemplate,
        int? total = null
    )
    {
        var lines = new List<(int First, int Count, string Text)>();
        var current = new System.Text.StringBuilder();
        var first = 0;
        var count = 0;
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i].Length <= MaxLineCharacters ? records[i] : records[i][..(MaxLineCharacters - 3)] + "...";
            if (count > 0 && current.Length + record.Length + separator.Length > MaxLineCharacters)
            {
                lines.Add((first, count, current.ToString()));
                current.Clear();
                first = i;
                count = 0;
            }

            current.Append(count > 0 ? separator : string.Empty).Append(record);
            count++;
        }

        if (count > 0)
        {
            lines.Add((first, count, current.ToString()));
        }

        var listed = 0;
        foreach (var (start, size, text) in lines.Take(MaxDetailLines))
        {
            logger.LogWarning(lineTemplate, start + 1, start + size, total ?? records.Count, text);
            listed += size;
        }

        var all = total ?? records.Count;
        if (all > listed)
        {
            logger.LogWarning(leftOutTemplate, all - listed);
        }
    }
}
