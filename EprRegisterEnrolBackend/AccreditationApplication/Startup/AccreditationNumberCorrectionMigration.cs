using System.Text.RegularExpressions;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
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
    /// Whoever reviewed this environment's dry run. Required for <c>Apply</c>. Not logged: the authorisation is
    /// recorded in cdp-app-config's history.
    /// </summary>
    public string? SpotCheckConfirmedBy { get; set; }
}

/// <summary>
/// RA-785: corrects one accreditation number, at startup, from config: a number issued wrongly from bad source data, or
/// one the regulator asks to change. management-be has the same settings for its copy of the number; this service
/// applies first.
/// </summary>
/// <remarks>
/// <para>
/// The application is found by the number it holds. The dry run logs the application, organisation number,
/// registration and status it found, so the reviewer can check it is the one the ticket means. Every outcome is decided
/// before anything is written, the same way in the dry run as in the apply:
/// </para>
/// <list type="bullet">
/// <item>one application holds the old number, none holds the new one, no other application of the organisation has
/// replaced the new one, and the domain model agrees: correct it;</item>
/// <item>none holds the old number, and one holds the new one with the old one among its replaced numbers: already
/// done, nothing is written;</item>
/// <item>anything else: abort, nothing is written. That covers neither or both numbers held, either held more than
/// once, the new number replaced elsewhere, the new number held without the old one replaced, and a domain model that
/// disagrees (see below).</item>
/// </list>
/// <para>
/// The write goes through the dual-write unit of work, guarded on the application still holding the old number. It sets
/// the new number and adds the old one to <see cref="AccreditationApplicationModel.PreviousAccreditationNumbers"/>,
/// which keeps a record of it. The issuer avoids those numbers when it draws a new sequence, but a continuous renewal's
/// number is fixed by last year's, so a replaced number is not blocked on that path.
/// </para>
/// <para>
/// The domain model: the sync re-projects the model Application from legacy, but never changes an existing
/// Accreditation's number, so the write corrects it itself, in the same transaction. Planning reads the model too,
/// wherever it is registered: an Accreditation holding a third number, another holding the new number, or (with
/// <c>DomainModel:DualWrite</c> off) an Accreditation the write couldn't reach, all abort. If the model changes between
/// planning and writing, the write throws and the unit of work rolls the legacy write back too.
/// </para>
/// <para>
/// Every instance runs this at startup, so two can race: the loser's guard misses, it reads the application again, and
/// reports the correction as already done. Leaving the config in place after an apply re-runs the same checks at every
/// start: they find it done, until the data moves on (for example a later application issued the new number again),
/// when they abort at Error. Set <c>Mode=Off</c> once the correction is confirmed. A <see cref="BackgroundService"/>,
/// so a failure here logs rather than stopping the host.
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

    // A{yy}{agency and process}{org}{sequence}{material}, such as A27ER9999990456PL, with the codes the issuer uses.
    // [0-9] rather than \d, which also matches non-ASCII digits.
    [GeneratedRegex(
        "^A(?<year>[0-9]{2})(?<agencyAndProcess>"
            + AccreditationNumberRules.AgencyAndProcessCodes
            + ")[0-9]{6}[0-9]{4}(?<material>"
            + AccreditationNumberRules.IssuedMaterialCodes
            + ")$",
        RegexOptions.None,
        matchTimeoutMilliseconds: 250
    )]
    private static partial Regex AccreditationNumberPattern();

    // A Jira key (RA-785) or a ServiceNow incident (INC1234567).
    [GeneratedRegex("^([A-Z][A-Z0-9]+-[0-9]+|INC[0-9]+)$", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex TicketPattern();

    private sealed record Correction(string Ticket, string OldNumber, string NewNumber);

    // What planning found: an application to correct, or the outcome that ends the run. Exactly one is set.
    private sealed record Plan
    {
        private Plan(AccreditationApplicationModel? target, RunResult? stop) => (Target, Stop) = (target, stop);

        public AccreditationApplicationModel? Target { get; }

        public RunResult? Stop { get; }

        public static Plan Correct(AccreditationApplicationModel target) => new(target, null);

        public static Plan StopWith(RunResult outcome) => new(null, outcome);
    }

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
                apply ? "APPLY" : "DRY RUN",
                correction.OldNumber,
                correction.NewNumber
            );
        }

        var persistence = serviceProvider.GetRequiredService<IAccreditationApplicationPersistence>();
        var plan = await PlanAsync(persistence, correction, cancellationToken);
        if (plan.Stop is { } stop)
            return stop;

        var target = plan.Target!;
        if (!apply)
        {
            LogTarget(LogLevel.Information, "DRY RUN would correct", correction, target);
            return RunResult.DryRun;
        }

        return await ApplyAsync(persistence, correction, target, cancellationToken);
    }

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
            return Plan.StopWith(RunResult.AlreadyDone);
        }

        if (holdingOld.Count != 1 || holdingNew.Count != 0)
        {
            return Abort(
                correction,
                $"{correction.OldNumber} is held by {holdingOld.Count} application(s) ({Describe(holdingOld)}) and "
                    + $"{correction.NewNumber} by {holdingNew.Count} ({Describe(holdingNew)}). Expected one to hold "
                    + "the old number and none the new one, or, once done, one to hold the new number having "
                    + "replaced the old one."
            );
        }

        var target = holdingOld[0];
        var retiredBy = (await persistence.GetByOrganisationAsync(target.OrganisationId))
            .Where(a => a.Id != target.Id && (a.PreviousAccreditationNumbers ?? []).Contains(correction.NewNumber))
            .ToList();
        if (retiredBy.Count > 0)
        {
            return Abort(
                correction,
                $"{correction.NewNumber} was replaced on {Describe(retiredBy)}, so it is not issued again here"
            );
        }

        var modelProblem = await ModelProblemAsync(correction, target.Id!.Value, cancellationToken);
        return modelProblem is null ? Plan.Correct(target) : Abort(correction, modelProblem);
    }

    // The domain model's view, read outside a transaction: what the write would find, so the dry run sees it too.
    // Null when the model agrees, or its schema isn't set up here (DomainModel:ExpandEnabled off, so there is no model
    // data). The schema's own persistence is checked, not ApplicationGroupStores, which is registered only once
    // dual-write or a later phase is on: model data can outlive those flags being switched off.
    private async Task<string?> ModelProblemAsync(
        Correction correction,
        ObjectId applicationId,
        CancellationToken cancellationToken
    )
    {
        if (serviceProvider.GetService<IVersionedPersistence<AccreditationEntity>>() is not { } accreditations)
            return null;

        var versions = accreditations.Versions;
        var own = await versions.FindCurrentAsync(
            Builders<AccreditationEntity>.Filter.Eq(a => a.ApplicationId, applicationId),
            cancellationToken: cancellationToken
        );
        var holdingNew = await versions.FindCurrentAsync(
            Builders<AccreditationEntity>.Filter.Eq(a => a.AccreditationNumber, correction.NewNumber),
            cancellationToken: cancellationToken
        );

        if (holdingNew is not null && holdingNew.ApplicationId != applicationId)
        {
            return $"the domain model's Accreditation {holdingNew.EntityId} (application {holdingNew.ApplicationId}) "
                + $"already holds {correction.NewNumber}";
        }

        if (own is null || own.AccreditationNumber == correction.NewNumber)
            return null;

        if (own.AccreditationNumber != correction.OldNumber)
        {
            return $"the domain model's Accreditation {own.EntityId} holds {own.AccreditationNumber}, not "
                + $"{correction.OldNumber}. The legacy and model numbers disagree and need putting right first.";
        }

        if (!DualWriteIsOn())
        {
            return $"DomainModel:DualWrite is off, so the domain model's Accreditation {own.EntityId} would keep "
                + $"{correction.OldNumber}, and nothing would put it right later. Apply with DualWrite on.";
        }

        return null;
    }

    private bool DualWriteIsOn() =>
        serviceProvider.GetService<IOptions<DomainModelConfig>>()?.Value.DualWrite == true;

    private Plan Abort(Correction correction, string reason)
    {
        logger.LogError(
            "{Ticket} ABORTED, nothing written ({OldNumber} -> {NewNumber}): {Reason}",
            correction.Ticket,
            correction.OldNumber,
            correction.NewNumber,
            reason
        );
        return Plan.StopWith(RunResult.Aborted);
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
    // created with, so it is corrected here, in the same transaction. Planning has already checked the model, so a
    // mismatch here means it changed in between.
    private async Task CorrectModelAccreditationAsync(
        Correction correction,
        ObjectId applicationId,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var accreditations = serviceProvider.GetRequiredService<IVersionedPersistence<AccreditationEntity>>();
        var accreditation = await accreditations.Versions.FindCurrentAsync(
            Builders<AccreditationEntity>.Filter.Eq(a => a.ApplicationId, applicationId),
            session,
            cancellationToken
        );
        if (accreditation is null || accreditation.AccreditationNumber == correction.NewNumber)
            return;

        if (accreditation.AccreditationNumber != correction.OldNumber)
        {
            logger.LogError(
                "{Ticket} application {ApplicationId}: its domain model Accreditation {AccreditationId} now holds "
                    + "{ModelNumber}, not {OldNumber}, so the whole correction is rolled back",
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
        await accreditations.Versions.UpdateAsync(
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
            return "OldNumber and NewNumber must both be accreditation numbers such as A27ER9999990456PL";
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

    // For abort lines, which can name several applications.
    private static string Describe(IEnumerable<AccreditationApplicationModel> applications) =>
        string.Join(
            "; ",
            applications.Select(a =>
                $"application {a.Id} ({a.ApplicationReference}, org {a.OrgId}, registration "
                + $"{a.RegistrationReference}, {a.ApplicationStatus})"
            )
        );
}
