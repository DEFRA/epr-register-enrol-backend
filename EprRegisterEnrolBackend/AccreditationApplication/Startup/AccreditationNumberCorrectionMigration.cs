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

    /// <summary>The Jira ticket that asked for the correction, such as <c>RA-785</c>. Logged with every line.</summary>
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
/// The application is found by the number it holds. An accreditation number belongs to one application, so it is the
/// only key needed; the dry run logs the application, organisation and registration it found, so the reviewer can check
/// it is the one the ticket means. Every outcome is decided before anything is written:
/// </para>
/// <list type="bullet">
/// <item>one application holds the old number and none holds the new one: correct it;</item>
/// <item>none holds the old number and one holds the new one: already done, nothing is written;</item>
/// <item>anything else (neither held, both held, either held more than once): abort, nothing is written.</item>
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
/// Leaving the config in place after an apply is safe: the next run finds the correction already done. A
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

    // A{yy}{agency and process}{org}{sequence}{material}, such as A27ER5003240164PL.
    [GeneratedRegex(
        "^A(?<year>\\d{2})[A-Z]{2}\\d{6}\\d{4}(?<material>[A-Z]{2})$",
        RegexOptions.None,
        matchTimeoutMilliseconds: 250
    )]
    private static partial Regex AccreditationNumber();

    [GeneratedRegex("^RA-\\d+$", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex Ticket();

    private sealed record Correction(string Ticket, string OldNumber, string NewNumber);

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
            // Planning writes nothing and the write is guarded, so the next run re-plans from whatever state this left.
            logger.LogError(ex, "Accreditation number correction failed");
        }
    }

    // Extracted so tests can await the run - BackgroundService's StartAsync only starts ExecuteAsync.
    internal async Task<RunResult> RunAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var mode = ParseMode(settings.Mode);
        if (mode is null)
        {
            logger.LogError(
                "Accreditation number correction: Mode {Mode} is not Off, DryRun or Apply, so nothing was done",
                settings.Mode
            );
            return RunResult.Invalid;
        }
        if (mode == Mode.Off)
            return RunResult.Off;

        var correction = Validate(settings);
        if (correction is null)
            return RunResult.Invalid;

        var apply = mode == Mode.Apply;
        if (apply && string.IsNullOrWhiteSpace(settings.SpotCheckConfirmedBy))
        {
            logger.LogError(
                "{Ticket} accreditation number correction: Mode is Apply but SpotCheckConfirmedBy is not set, so "
                    + "running as a DRY RUN. Set it to whoever reviewed the dry run against the live records.",
                correction.Ticket
            );
            apply = false;
        }

        var label = apply ? "APPLY" : "DRY RUN";
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "{Ticket} accreditation number correction starting. Mode={Mode}: {OldNumber} -> {NewNumber}",
                correction.Ticket,
                label,
                correction.OldNumber,
                correction.NewNumber
            );
        }

        var persistence = serviceProvider.GetRequiredService<IAccreditationApplicationPersistence>();
        var holdingOld = await persistence.GetByAccreditationReferenceAsync(
            correction.OldNumber,
            cancellationToken
        );
        var holdingNew = await persistence.GetByAccreditationReferenceAsync(
            correction.NewNumber,
            cancellationToken
        );

        if (holdingOld.Count == 0 && holdingNew.Count == 1)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "{Ticket} {Mode}: {Application} already holds {NewNumber}; nothing to do",
                    correction.Ticket,
                    label,
                    Describe(holdingNew[0]),
                    correction.NewNumber
                );
            }
            return RunResult.AlreadyDone;
        }

        if (holdingOld.Count != 1 || holdingNew.Count != 0 || holdingOld[0].Id is not { } applicationId)
        {
            logger.LogError(
                "{Ticket} ABORTED, nothing written: {OldNumber} is held by {OldCount} application(s) ({OldHolders}) and "
                    + "{NewNumber} by {NewCount} ({NewHolders}); expected exactly one to hold {OldNumber} and none "
                    + "to hold {NewNumber}",
                correction.Ticket,
                correction.OldNumber,
                holdingOld.Count,
                string.Join("; ", holdingOld.Select(Describe)),
                correction.NewNumber,
                holdingNew.Count,
                string.Join("; ", holdingNew.Select(Describe)),
                correction.OldNumber,
                correction.NewNumber
            );
            return RunResult.Aborted;
        }

        var target = holdingOld[0];
        if (!apply)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "{Ticket} DRY RUN would correct {Application}: {OldNumber} -> {NewNumber}. Nothing written.",
                    correction.Ticket,
                    Describe(target),
                    correction.OldNumber,
                    correction.NewNumber
                );
            }
            return RunResult.DryRun;
        }

        return await ApplyAsync(persistence, correction, target, applicationId, cancellationToken);
    }

    private async Task<RunResult> ApplyAsync(
        IAccreditationApplicationPersistence persistence,
        Correction correction,
        AccreditationApplicationModel target,
        ObjectId applicationId,
        CancellationToken cancellationToken
    )
    {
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
                // The guard didn't match, so nothing was written and there is nothing to roll back.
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
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation(
                        "{Ticket} APPLIED: {Application}: {OldNumber} -> {NewNumber}. Spot check confirmed",
                        correction.Ticket,
                        Describe(target),
                        correction.OldNumber,
                        correction.NewNumber
                    );
                }
                return RunResult.Applied;
            case IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent }:
                logger.LogError(
                    "{Ticket} application {ApplicationId} no longer holds {OldNumber}; it changed after planning, so "
                        + "nothing was written. Re-run the dry run to see its current state.",
                    correction.Ticket,
                    applicationId,
                    correction.OldNumber
                );
                return RunResult.NotWritten;
            default:
                // The unit of work has rolled it back and logged why.
                logger.LogError(
                    "{Ticket} application {ApplicationId}: the correction was rolled back, so nothing was written",
                    correction.Ticket,
                    applicationId
                );
                return RunResult.NotWritten;
        }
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
            // Thrown so the unit of work rolls back the legacy write too: the two must not disagree.
            throw new InvalidOperationException(
                $"Accreditation {accreditation.EntityId} holds {accreditation.AccreditationNumber}, "
                    + $"not {correction.OldNumber}."
            );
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

    private static Mode? ParseMode(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Mode.Off
        : Enum.TryParse<Mode>(value.Trim(), ignoreCase: true, out var mode)
        && Enum.IsDefined(mode)
            ? mode
        : null;

    private Correction? Validate(AccreditationNumberCorrectionOptions settings)
    {
        var ticket = settings.Ticket?.Trim() ?? "";
        var oldNumber = settings.OldNumber?.Trim() ?? "";
        var newNumber = settings.NewNumber?.Trim() ?? "";

        string? problem = null;
        var oldMatch = AccreditationNumber().Match(oldNumber);
        var newMatch = AccreditationNumber().Match(newNumber);
        if (!Ticket().IsMatch(ticket))
            problem = "Ticket must be a Jira key such as RA-785";
        else if (!oldMatch.Success || !newMatch.Success)
            problem = "OldNumber and NewNumber must both be accreditation numbers such as A27ER5003240164PL";
        else if (oldNumber == newNumber)
            problem = "OldNumber and NewNumber are the same";
        else if (oldMatch.Groups["year"].Value != newMatch.Groups["year"].Value)
            problem = "OldNumber and NewNumber are for different years";
        else if (oldMatch.Groups["material"].Value != newMatch.Groups["material"].Value)
            problem = "OldNumber and NewNumber are for different materials";

        if (problem is null)
            return new Correction(ticket, oldNumber, newNumber);

        logger.LogError(
            "Accreditation number correction: {Problem} (Ticket {Ticket}, OldNumber {OldNumber}, NewNumber {NewNumber}), "
                + "so nothing was done",
            problem,
            settings.Ticket,
            settings.OldNumber,
            settings.NewNumber
        );
        return null;
    }

    private static string Describe(AccreditationApplicationModel application) =>
        $"application {application.Id} ({application.ApplicationReference}, org {application.OrgId} "
        + $"{application.OrganisationName}, registration {application.RegistrationReference}, {application.Year}, "
        + $"{application.MaterialType}{(application.IsExporter ? " exporter" : "")})";
}
