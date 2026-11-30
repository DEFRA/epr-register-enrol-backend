using System.Text.RegularExpressions;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationApplication.Startup;

/// <summary>
/// RA-785: bound from <c>Migrations:AccreditationNumberCorrection</c>. Unset, it does nothing. One correction per run:
/// a new correction is a config change and a restart, not a release.
/// </summary>
public sealed class AccreditationNumberCorrectionOptions
{
    public const string SectionName = "Migrations:AccreditationNumberCorrection";

    /// <summary><c>Off</c> (the default), <c>DryRun</c> or <c>Apply</c>.</summary>
    public string? Mode { get; set; }

    /// <summary>
    /// The ticket that asked for the correction, such as <c>RA-785</c> or <c>INC1234567</c>. It starts every log line
    /// once the config is valid.
    /// </summary>
    public string? Ticket { get; set; }

    /// <summary>The accreditation number the application holds now, which is wrong.</summary>
    public string? OldNumber { get; set; }

    /// <summary>The accreditation number it should hold.</summary>
    public string? NewNumber { get; set; }

    /// <summary>
    /// Whoever reviewed this environment's dry run. Required for <c>Apply</c>. Not logged (it is a person's name): the
    /// authorisation is recorded in cdp-app-config's history.
    /// </summary>
    public string? SpotCheckConfirmedBy { get; set; }
}

/// <summary>
/// RA-785: corrects one accreditation number that was issued wrongly, at startup, from config. It replaces RA-691's
/// correction, which had its targets in code, so each new correction needed a release.
/// </summary>
/// <remarks>
/// <para>
/// The application is found by the number it holds. The dry run logs the application, organisation number,
/// registration and status it found, so the reviewer can check it is the one the ticket means. Every outcome is decided
/// before anything is written:
/// </para>
/// <list type="bullet">
/// <item>one application holds the old number, none holds the new one, and no other application of the organisation
/// has replaced the new one: correct it;</item>
/// <item>none holds the old number, and one holds the new one with the old one among its replaced numbers: already
/// done, nothing is written;</item>
/// <item>anything else (neither held, both held, either held more than once, the new number retired elsewhere, or the
/// new number held without the old one replaced): abort, nothing is written.</item>
/// </list>
/// <para>
/// The write goes through the dual-write unit of work, guarded on the application still holding the old number. It sets
/// the new number and adds the old one to <see cref="AccreditationApplicationModel.PreviousAccreditationNumbers"/>,
/// which keeps a record of it and stops it ever being issued again. With <c>DomainModel:DualWrite</c> on, the sync
/// re-projects the domain model Application from the legacy one, but it never changes an existing Accreditation's
/// number, so this does that itself in the same transaction. An Accreditation holding a number that is neither the old
/// nor the new one rolls the whole write back.
/// </para>
/// <para>
/// Every instance runs this at startup, so two can race: the loser's guard misses, it reads the application again, and
/// reports the correction as already done. Leaving the config in place after an apply is safe for the same reason. A
/// <see cref="BackgroundService"/>, so a failure here logs rather than stopping the host.
/// </para>
/// </remarks>
public partial class AccreditationNumberCorrectionMigration(
    IServiceProvider serviceProvider,
    IOptions<AccreditationNumberCorrectionOptions> options,
    ILogger<AccreditationNumberCorrectionMigration> logger
) : BackgroundService
{
    internal const string Operation = "AccreditationNumberCorrection";

    internal enum RunResult
    {
        Off,
        Invalid,
        DryRun,
        Applied,
        AlreadyDone,
        Aborted,
        NotWritten,
    }

    private enum Mode
    {
        Off,
        DryRun,
        Apply,
    }

    // A{yy}{agency and process}{org}{sequence}{material}, such as A27ER5001230456PL.
    [GeneratedRegex(
        "^A(?<year>\\d{2})(?<agencyAndProcess>[A-Z]{2})\\d{6}\\d{4}(?<material>[A-Z]{2})$",
        RegexOptions.None,
        matchTimeoutMilliseconds: 250
    )]
    private static partial Regex AccreditationNumberPattern();

    // A Jira key (RA-785) or a ServiceNow incident (INC1234567).
    [GeneratedRegex("^([A-Z][A-Z0-9]+-\\d+|INC\\d+)$", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex TicketPattern();

    private sealed record Correction(string Ticket, string OldNumber, string NewNumber);

    private sealed record Plan(RunResult Outcome, AccreditationApplicationModel? Target = null);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up by anything below.
        await Task.Yield();
        try
        {
            await RunAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // The type only: a driver message can quote a document. Planning writes nothing and the write is guarded,
            // so the next run re-plans from whatever state this left.
            logger.LogError(
                "{Ticket} accreditation number correction failed with {ExceptionType}; nothing more was written",
                options.Value.Ticket,
                ex.GetType().Name
            );
        }
    }

    // Extracted so tests can await the run - BackgroundService's StartAsync only starts ExecuteAsync.
    internal async Task<RunResult> RunAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var mode = ParseMode(settings.Mode);
        if (mode == Mode.Off)
            return RunResult.Off;

        var correction = Validate(settings);
        if (correction is null)
            return RunResult.Invalid;

        var apply = mode == Mode.Apply && HasSpotCheck(settings, correction);
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "{Ticket} accreditation number correction starting. Mode={Mode}: {OldNumber} -> {NewNumber}",
                correction.Ticket,
                Label(apply),
                correction.OldNumber,
                correction.NewNumber
            );
        }

        var persistence = serviceProvider.GetRequiredService<IAccreditationApplicationPersistence>();
        var plan = await PlanAsync(persistence, correction, cancellationToken);
        if (plan.Outcome != RunResult.DryRun)
            return plan.Outcome;

        var target = plan.Target!;
        if (!apply)
        {
            LogTarget(LogLevel.Information, "DRY RUN would correct", correction, target);
            return RunResult.DryRun;
        }

        return await ApplyAsync(persistence, correction, target, cancellationToken);
    }

    // Decides the outcome from what is held now. DryRun here means "there is one application to correct".
    private async Task<Plan> PlanAsync(
        IAccreditationApplicationPersistence persistence,
        Correction correction,
        CancellationToken cancellationToken
    )
    {
        var holdingOld = await persistence.GetByAccreditationReferenceAsync(
            correction.OldNumber,
            cancellationToken
        );
        var holdingNew = await persistence.GetByAccreditationReferenceAsync(
            correction.NewNumber,
            cancellationToken
        );

        if (holdingOld.Count == 0 && holdingNew.Count == 1 && Replaced(holdingNew[0], correction))
        {
            LogTarget(LogLevel.Information, "already done", correction, holdingNew[0]);
            return new Plan(RunResult.AlreadyDone);
        }

        if (holdingOld.Count != 1 || holdingNew.Count != 0)
        {
            logger.LogError(
                "{Ticket} ABORTED, nothing written: {OldNumber} is held by {OldCount} application(s) ({OldHolders}) "
                    + "and {NewNumber} by {NewCount} ({NewHolders}). Expected one to hold the old number and none the "
                    + "new one, or, once done, one to hold the new number having replaced the old one.",
                correction.Ticket,
                correction.OldNumber,
                holdingOld.Count,
                Describe(holdingOld),
                correction.NewNumber,
                holdingNew.Count,
                Describe(holdingNew)
            );
            return new Plan(RunResult.Aborted);
        }

        var target = holdingOld[0];
        var retiredBy = (await persistence.GetByOrganisationAsync(target.OrganisationId))
            .Where(a => a.Id != target.Id && (a.PreviousAccreditationNumbers ?? []).Contains(correction.NewNumber))
            .ToList();
        if (retiredBy.Count > 0)
        {
            logger.LogError(
                "{Ticket} ABORTED, nothing written: {NewNumber} was replaced on {RetiredBy}, so it must not be issued "
                    + "again",
                correction.Ticket,
                correction.NewNumber,
                Describe(retiredBy)
            );
            return new Plan(RunResult.Aborted);
        }

        return new Plan(RunResult.DryRun, target);
    }

    private async Task<RunResult> ApplyAsync(
        IAccreditationApplicationPersistence persistence,
        Correction correction,
        AccreditationApplicationModel target,
        CancellationToken cancellationToken
    )
    {
        var applicationId = target.Id!.Value;
        var unitOfWork = serviceProvider.GetRequiredService<IDualWriteUnitOfWork>();
        var result = await unitOfWork.RunAsync(
            Operation,
            applicationId.ToString(),
            async (session, token) =>
            {
                var updated = await persistence.UpdateFieldsAsync(
                    applicationId,
                    Builders<AccreditationApplicationModel>.Filter.Eq(
                        a => a.AccreditationReference,
                        correction.OldNumber
                    ),
                    Builders<AccreditationApplicationModel>
                        .Update.Set(a => a.AccreditationReference, correction.NewNumber)
                        .AddToSet(a => a.PreviousAccreditationNumbers, correction.OldNumber),
                    session,
                    token
                );
                // The guard didn't match, so the number was not corrected and there is nothing to roll back.
                if (updated is null)
                    return Results.NoContent();

                if (session is not null)
                    await CorrectModelAccreditationAsync(correction, applicationId, session, token);
                return Results.Ok();
            },
            cancellationToken
        );

        switch (result)
        {
            case IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK }:
                LogTarget(LogLevel.Information, "APPLIED, spot check confirmed", correction, target);
                return RunResult.Applied;
            case IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent }:
                return await ReportGuardMissAsync(persistence, correction, target, cancellationToken);
            default:
                // The unit of work has rolled it back; CorrectModelAccreditationAsync logs a mismatch itself.
                logger.LogError(
                    "{Ticket} application {ApplicationId}: the correction was rolled back, so the number was not "
                        + "corrected",
                    correction.Ticket,
                    applicationId
                );
                return RunResult.NotWritten;
        }
    }

    // The application no longer held the old number when written. Another instance starting at the same time is the
    // usual reason, and then it is done; anything else needs a look.
    private async Task<RunResult> ReportGuardMissAsync(
        IAccreditationApplicationPersistence persistence,
        Correction correction,
        AccreditationApplicationModel target,
        CancellationToken cancellationToken
    )
    {
        var now = (
            await persistence.GetByAccreditationReferenceAsync(correction.NewNumber, cancellationToken)
        ).SingleOrDefault(a => a.Id == target.Id);
        if (now is not null && Replaced(now, correction))
        {
            LogTarget(LogLevel.Information, "already done by another instance", correction, now);
            return RunResult.AlreadyDone;
        }

        logger.LogError(
            "{Ticket} application {ApplicationId} no longer holds {OldNumber}; it changed after planning, so the "
                + "number was not corrected. Re-run the dry run to see its current state.",
            correction.Ticket,
            target.Id,
            correction.OldNumber
        );
        return RunResult.NotWritten;
    }

    // The sync re-projects the model Application from legacy, but an existing Accreditation keeps the number it was
    // created with, so it is corrected here, in the same transaction.
    private async Task CorrectModelAccreditationAsync(
        Correction correction,
        ObjectId applicationId,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var stores = serviceProvider.GetRequiredService<ApplicationGroupStores>();
        var accreditation = await stores.Accreditations.Versions.FindCurrentAsync(
            Builders<AccreditationEntity>.Filter.Eq(a => a.ApplicationId, applicationId),
            session,
            cancellationToken
        );
        if (accreditation is null || accreditation.AccreditationNumber == correction.NewNumber)
            return;

        if (accreditation.AccreditationNumber != correction.OldNumber)
        {
            logger.LogError(
                "{Ticket} application {ApplicationId}: its domain model Accreditation {AccreditationId} holds "
                    + "{ModelNumber}, not {OldNumber}, so the whole correction is rolled back. The legacy and model "
                    + "numbers disagree and need putting right first.",
                correction.Ticket,
                applicationId,
                accreditation.EntityId,
                accreditation.AccreditationNumber,
                correction.OldNumber
            );
            // Thrown so the unit of work rolls back the legacy write too: the two must not disagree.
            throw new InvalidOperationException("The model Accreditation's number is not the old number.");
        }

        accreditation.AccreditationNumber = correction.NewNumber;
        await stores.Accreditations.Versions.UpdateAsync(
            accreditation,
            accreditation.Version,
            new ChangeInfo
            {
                Reason = ChangeReason.AccreditationNumberCorrected,
                ApplicationId = applicationId,
                Details = new Dictionary<string, string>
                {
                    ["from"] = correction.OldNumber,
                    ["to"] = correction.NewNumber,
                    ["reason"] = correction.Ticket,
                },
            },
            session,
            cancellationToken
        );
    }

    // Unset or blank is Off. Only the three names are accepted, so a number such as 2 is not taken as Apply.
    private static Mode? ParseMode(string? value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            null or "" or "OFF" => Mode.Off,
            "DRYRUN" => Mode.DryRun,
            "APPLY" => Mode.Apply,
            _ => null,
        };

    private bool HasSpotCheck(AccreditationNumberCorrectionOptions settings, Correction correction)
    {
        if (!string.IsNullOrWhiteSpace(settings.SpotCheckConfirmedBy))
            return true;

        logger.LogError(
            "{Ticket} accreditation number correction: Mode is Apply but SpotCheckConfirmedBy is not set, so running "
                + "as a DRY RUN. Set it to whoever reviewed the dry run against the live records.",
            correction.Ticket
        );
        return false;
    }

    private Correction? Validate(AccreditationNumberCorrectionOptions settings)
    {
        var problem = Problem(settings);
        if (problem is null)
            return new Correction(settings.Ticket!.Trim(), settings.OldNumber!.Trim(), settings.NewNumber!.Trim());

        logger.LogError(
            "{Ticket} accreditation number correction: {Problem} (Mode {ConfiguredMode}, OldNumber {OldNumber}, "
                + "NewNumber {NewNumber}), so nothing was done",
            settings.Ticket,
            problem,
            settings.Mode,
            settings.OldNumber,
            settings.NewNumber
        );
        return null;
    }

    private static string? Problem(AccreditationNumberCorrectionOptions settings)
    {
        if (ParseMode(settings.Mode) is null)
            return "Mode must be Off, DryRun or Apply";
        if (!TicketPattern().IsMatch(settings.Ticket?.Trim() ?? ""))
            return "Ticket must be a Jira key such as RA-785, or an incident such as INC1234567";

        var oldNumber = AccreditationNumberPattern().Match(settings.OldNumber?.Trim() ?? "");
        var newNumber = AccreditationNumberPattern().Match(settings.NewNumber?.Trim() ?? "");
        if (!oldNumber.Success || !newNumber.Success)
            return "OldNumber and NewNumber must both be accreditation numbers such as A27ER5001230456PL";
        if (oldNumber.Value == newNumber.Value)
            return "OldNumber and NewNumber are the same";

        // The organisation and sequence may change (a renewal keeps last year's, which can carry another
        // organisation's digits); the year, agency, process and material are the application's own.
        foreach (var part in new[] { "year", "agencyAndProcess", "material" })
        {
            if (oldNumber.Groups[part].Value != newNumber.Groups[part].Value)
                return $"OldNumber and NewNumber differ in their {part}";
        }
        return null;
    }

    private static bool Replaced(AccreditationApplicationModel application, Correction correction) =>
        (application.PreviousAccreditationNumbers ?? []).Contains(correction.OldNumber);

    private static string Label(bool apply) => apply ? "APPLY" : "DRY RUN";

    // One line per application, with its identifiers as separate fields so they can be searched. The organisation's
    // name is left out: its number is enough, and a sole trader's name is a person's.
    private void LogTarget(
        LogLevel level,
        string outcome,
        Correction correction,
        AccreditationApplicationModel application
    )
    {
        if (!logger.IsEnabled(level))
            return;
        logger.Log(
            level,
            "{Ticket} {Outcome}: application {ApplicationId} ({ApplicationReference}, org {OrgId}, registration "
                + "{RegistrationReference}, {Year} {MaterialType}, {ApplicationStatus}): {OldNumber} -> {NewNumber}",
            correction.Ticket,
            outcome,
            application.Id,
            application.ApplicationReference,
            application.OrgId,
            application.RegistrationReference,
            application.Year,
            application.MaterialType,
            application.ApplicationStatus,
            correction.OldNumber,
            correction.NewNumber
        );
    }

    private static string Describe(IEnumerable<AccreditationApplicationModel> applications) =>
        string.Join(
            "; ",
            applications.Select(a =>
                $"application {a.Id} ({a.ApplicationReference}, org {a.OrgId}, registration "
                + $"{a.RegistrationReference}, {a.ApplicationStatus})"
            )
        );
}
