using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationApplication.Startup;

// RA-883: bound from Migrations:Ra883OrganisationAddressCorrection. Every flag defaults off, so the
// migration is a no-op in every environment until deliberately switched on.
public sealed class OrganisationAddressCorrectionOptions
{
    public const string SectionName = "Migrations:Ra883OrganisationAddressCorrection";

    // Off: the migration does nothing at all (not even a read).
    public bool Enabled { get; set; }

    // Off (with Enabled on): dry run - logs each planned correction, writes nothing.
    public bool Apply { get; set; }

    // Who reviewed the dry-run output against the live records. Required before Apply takes
    // effect; logged with every applied change so the authorisation outlives the env var.
    public string? SpotCheckConfirmedBy { get; set; }
}

// RA-883: Exim Routes UK Ltd (organisation 500038) has changed its registered office, and ReEx
// already holds the new one. An application keeps the copy of the address taken when it was
// started, and the domain model organisation keeps its own, so this one-off corrects every copy:
// the legacy application's CompanyRegisteredAddress and CompanyRegisterAddressPostcode, on every
// year's application, and the domain organisation's FormattedRegisteredAddress and structured
// RegisteredAddress. Scoped to exactly one organisation: there is deliberately no query that could
// widen it. The new address is the one Companies House shows.
//
// The stored string is Line1, Line2, Town, County, Postcode, with no country. The old structured
// address is read from that string and from what ReEx held, so a record is matched on the exact
// old text (ignoring stray spaces) and anything else aborts rather than being overwritten.
//
// Matching rule: the applications are found by OrgId, and by the ReEx organisation id for drafts
// not yet holding an OrgId. They must all share one ReEx organisation id, hold OrgId null or
// 500038, and hold the old address, the new one, or none. An application holding any other
// address or postcode aborts the run, as does one with a postcode but no address. At least one
// application must hold the old or the new address, proving these are the records we were asked
// about. The domain organisation is found by that ReEx organisation id or by number 500038; more
// than one match, a mismatched key, another address, or the old address still held in its
// separate Address aborts. Every record is planned before anything is written, so an abort means
// no writes at all.
//
// Each correction is a single targeted update guarded on the record still holding the address it
// was planned from, so a re-run is a no-op and a concurrent write cannot be clobbered. Only the
// address fields are set: name, status, references and history are left alone and no audit entry
// is written. The legacy write also bumps UpdatedAt and Version, as every UpdateFieldsAsync does.
// The domain organisation is written alongside the applications, not in one transaction: each
// write is independently guarded, so a failure part-way is repaired by the next run, which means
// the flag must stay on and the migration be re-run until the log shows every record corrected.
//
// A BackgroundService, so a Mongo failure here logs rather than crash-looping the host. The
// persistence is resolved only once the migration is enabled, so a disabled migration never
// constructs (and index-builds) it during host startup.
//
// Removal: RA-883 is a one-off, and RA-923 tracks deleting it. When it has done its work, delete this class, its options and
// registration, GetByOrgIdAsync on IAccreditationApplicationPersistence (and its three
// implementations), CorrectRegisteredAddressAsync and the case-management twin together.
// FindByReExOrganisationIdOrNumberAsync stays until OrganisationNameCorrectionMigration is gone too.
public class OrganisationAddressCorrectionMigration(
    IServiceProvider serviceProvider,
    IOptions<OrganisationAddressCorrectionOptions> options,
    ILogger<OrganisationAddressCorrectionMigration> logger
) : BackgroundService
{
    internal const int OrgId = 500038;
    internal const string OldAddress = "71-75 Shelton Street, Covent Garden, LONDON, London, WC2H 9JQ";
    internal const string OldPostcode = "WC2H 9JQ";
    internal const string NewAddress = "40 Ada Lewis House, 1 Dalmeny Avenue, London, N7 0LD";
    internal const string NewPostcode = "N7 0LD";

    internal enum RunResult
    {
        Disabled,
        DryRun,
        Applied,
        Aborted,
    }

    // Which address a stored string is. Other aborts the run.
    private enum Held
    {
        Nothing,
        Old,
        New,
        Other,
    }

    private sealed record ApplicationPlan(
        ObjectId Id,
        string? ApplicationReference,
        int Year,
        ApplicationStatus Status,
        string? StoredAddress,
        string? StoredPostcode,
        bool NeedsWrite
    );

    private sealed record OrganisationPlan(
        ObjectId Id,
        string? StoredFormatted,
        string StoredRegistered,
        string? NewFormatted,
        PostalAddress? NewRegisteredAddress,
        bool NeedsWrite
    );

    private sealed record Plan(
        IReadOnlyList<ApplicationPlan> Applications,
        OrganisationPlan? Organisation
    );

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
            // Every plan check runs before any write, and each write is independently guarded,
            // so a failure part-way leaves a state the next run re-plans from safely.
            logger.LogError(ex, "RA-883 organisation address correction failed");
        }
    }

    // Extracted so tests can await the run deterministically - BackgroundService's StartAsync only
    // kicks ExecuteAsync off as a background task.
    internal async Task<RunResult> RunAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
            return RunResult.Disabled;

        // Null for a dry run; otherwise who authorised the apply.
        var confirmedBy = AuthorisedReviewer(options.Value);
        var mode = confirmedBy is null ? "DRY RUN (nothing will be written)" : "APPLY";
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("RA-883 organisation address correction starting. Mode={Mode}", mode);

        var applications = serviceProvider.GetRequiredService<IAccreditationApplicationPersistence>();
        // Registered only with DomainModel:ExpandEnabled; without it there is no domain organisation.
        var organisations = serviceProvider.GetService<OrganisationPersistence>();

        var plan = await PlanAsync(applications, organisations, cancellationToken);
        if (plan is null)
        {
            logger.LogError(
                "RA-883 organisation address correction aborted: nothing has been written"
            );
            return RunResult.Aborted;
        }

        // After the cut (LegacyWrites off) the applications are projected from the domain organisation, so
        // there is no legacy document to correct: a write here would only add a history version that holds
        // nothing, and the organisation write below is what changes what they show.
        var projected =
            serviceProvider.GetService<IOptions<DomainModelConfig>>()?.Value.LegacyWrites == false;
        if (projected && plan.Organisation is null)
        {
            logger.LogError(
                "RA-883 {OrgId}: legacy writes are off, so the applications show the domain model "
                    + "organisation's address, but there is no such organisation to correct: nothing "
                    + "has been written",
                OrgId
            );
            return RunResult.Aborted;
        }

        foreach (var application in projected ? [] : plan.Applications)
        {
            await ReportAndApplyAsync(
                new Report(
                    "application",
                    application.Id,
                    $" ({application.Year} application {application.ApplicationReference ?? "(null)"}, status {application.Status})",
                    $"address \"{application.StoredAddress}\" -> \"{NewAddress}\", postcode \"{application.StoredPostcode}\" -> \"{NewPostcode}\""
                ),
                !application.NeedsWrite,
                mode,
                confirmedBy,
                async () =>
                    await applications.UpdateFieldsAsync(
                        application.Id,
                        Builders<AccreditationApplicationModel>.Filter.Eq(
                            a => a.CompanyRegisteredAddress,
                            application.StoredAddress
                        ),
                        Builders<AccreditationApplicationModel>
                            .Update.Set(a => a.CompanyRegisteredAddress, NewAddress)
                            .Set(a => a.CompanyRegisterAddressPostcode, NewPostcode),
                        cancellationToken: cancellationToken
                    ) is not null
            );
        }

        if (projected && logger.IsEnabled(LogLevel.Information))
            logger.LogInformation(
                "RA-883 {Mode}: legacy writes are off; {Count} application(s) show the domain model "
                    + "organisation's address, so only the organisation is corrected",
                mode,
                plan.Applications.Count
            );

        if (plan.Organisation is { } organisation)
        {
            await ReportAndApplyAsync(
                new Report(
                    "domain model organisation",
                    organisation.Id,
                    "",
                    $"formatted address \"{organisation.StoredFormatted}\" -> \"{organisation.NewFormatted ?? organisation.StoredFormatted}\", registered address {organisation.StoredRegistered} -> {Describe(organisation.NewRegisteredAddress)}"
                ),
                !organisation.NeedsWrite,
                mode,
                confirmedBy,
                () =>
                    organisations!.CorrectRegisteredAddressAsync(
                        organisation.Id,
                        organisation.StoredFormatted,
                        organisation.NewFormatted,
                        organisation.NewRegisteredAddress,
                        cancellationToken
                    )
            );
        }
        else if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation(
                "RA-883 {Mode}: no domain model organisation for {OrgId}; skipped",
                mode,
                OrgId
            );

        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation(
                "RA-883 organisation address correction complete. Mode={Mode}. {Count} "
                    + "application(s) in scope",
                mode,
                plan.Applications.Count
            );
        return confirmedBy is null ? RunResult.DryRun : RunResult.Applied;
    }

    // Apply takes effect only with a named reviewer; without one the run stays a dry run.
    private string? AuthorisedReviewer(OrganisationAddressCorrectionOptions settings)
    {
        if (!settings.Apply)
            return null;
        if (!string.IsNullOrWhiteSpace(settings.SpotCheckConfirmedBy))
            return settings.SpotCheckConfirmedBy;

        logger.LogError(
            "RA-883 organisation address correction: Apply is set but SpotCheckConfirmedBy is not, "
                + "so running as a DRY RUN. Set it to whoever reviewed the dry-run output against "
                + "the live records."
        );
        return null;
    }

    private async Task<Plan?> PlanAsync(
        IAccreditationApplicationPersistence applications,
        OrganisationPersistence? organisations,
        CancellationToken cancellationToken
    )
    {
        var found = await FindApplicationsAsync(applications, cancellationToken);
        if (found is null)
            return null;

        var applicationPlans = new List<ApplicationPlan>();
        foreach (var application in found.Applications)
        {
            var applicationPlan = PlanApplication(application);
            if (applicationPlan is null)
                return null;
            applicationPlans.Add(applicationPlan);
        }

        if (!found.Applications.Any(a => HeldAddress(a.CompanyRegisteredAddress) is Held.Old or Held.New))
        {
            logger.LogError(
                "RA-883 {OrgId}: none of its {Count} applications holds the old or the new address; "
                    + "expected the old address \"{OldAddress}\"",
                OrgId,
                found.Applications.Count,
                OldAddress
            );
            return null;
        }

        if (organisations is null)
            return new Plan(applicationPlans, null);

        var organisationPlan = await PlanOrganisationAsync(
            organisations,
            found.ReExOrganisationId,
            cancellationToken
        );
        return organisationPlan.Ok ? new Plan(applicationPlans, organisationPlan.Plan) : null;
    }

    private sealed record FoundApplications(
        IReadOnlyList<AccreditationApplicationModel> Applications,
        string ReExOrganisationId
    );

    // Every application for the organisation, in any year: by OrgId, plus drafts not yet holding
    // an OrgId found by the ReEx organisation id. Null (after logging) when the set is not the one
    // we were asked about.
    private async Task<FoundApplications?> FindApplicationsAsync(
        IAccreditationApplicationPersistence applications,
        CancellationToken cancellationToken
    )
    {
        var seeds = await applications.GetByOrgIdAsync(OrgId, cancellationToken);
        if (seeds.Count == 0)
        {
            logger.LogError("RA-883 {OrgId}: no application found; expected its applications", OrgId);
            return null;
        }

        var reExOrganisationIds = seeds.Select(a => a.OrganisationId).Distinct().ToList();
        if (reExOrganisationIds.Count != 1)
        {
            logger.LogError(
                "RA-883 {OrgId}: its applications hold {Count} different ReEx organisation ids "
                    + "({ReExOrganisationIds}); expected one",
                OrgId,
                reExOrganisationIds.Count,
                string.Join(", ", reExOrganisationIds)
            );
            return null;
        }

        var seedIds = seeds.Select(a => a.Id).ToHashSet();
        var byReExId = await applications.GetByOrganisationAsync(reExOrganisationIds[0]);
        var all = seeds.Concat(byReExId.Where(a => !seedIds.Contains(a.Id))).ToList();

        // OrgId is resolved on first submission (RA-503), so a draft may not hold it yet. Any other
        // OrgId under this ReEx organisation is not the organisation we were asked about.
        var stranger = all.FirstOrDefault(a => a.OrgId is not null && a.OrgId != OrgId);
        if (stranger is not null)
        {
            logger.LogError(
                "RA-883 {OrgId}: application {ApplicationId} under ReEx organisation "
                    + "{ReExOrganisationId} holds OrgId {OtherOrgId}; expected {ExpectedOrgId} or none",
                OrgId,
                stranger.Id,
                reExOrganisationIds[0],
                stranger.OrgId,
                OrgId
            );
            return null;
        }

        return new FoundApplications(all, reExOrganisationIds[0]);
    }

    private ApplicationPlan? PlanApplication(AccreditationApplicationModel application)
    {
        var address = HeldAddress(application.CompanyRegisteredAddress);
        var postcode = HeldPostcode(application.CompanyRegisterAddressPostcode);
        var consistent =
            address != Held.Other
            && postcode != Held.Other
            && !(address == Held.Nothing && postcode != Held.Nothing)
            && application.Id is not null;
        if (!consistent)
        {
            logger.LogError(
                "RA-883 {OrgId}: application {ApplicationId} ({Year}, status {Status}) holds address "
                    + "\"{Address}\" and postcode \"{Postcode}\"; expected the old address "
                    + "\"{OldAddress}\" with postcode \"{OldPostcode}\", the new one, or neither",
                OrgId,
                application.Id,
                application.Year,
                application.ApplicationStatus,
                application.CompanyRegisteredAddress,
                application.CompanyRegisterAddressPostcode,
                OldAddress,
                OldPostcode
            );
            return null;
        }

        return new ApplicationPlan(
            application.Id!.Value,
            application.ApplicationReference,
            application.Year,
            application.ApplicationStatus,
            application.CompanyRegisteredAddress,
            application.CompanyRegisterAddressPostcode,
            NeedsWrite: address == Held.Old || postcode == Held.Old
        );
    }

    private async Task<(bool Ok, OrganisationPlan? Plan)> PlanOrganisationAsync(
        OrganisationPersistence organisations,
        string reExOrganisationId,
        CancellationToken cancellationToken
    )
    {
        var found = await organisations.FindByReExOrganisationIdOrNumberAsync(
            reExOrganisationId,
            OrgId,
            cancellationToken
        );
        if (found.Count == 0)
            return (true, null);

        if (found.Count > 1)
        {
            logger.LogError(
                "RA-883 {OrgId}: {Count} domain model organisations match ReEx organisation "
                    + "{ReExOrganisationId} or number {ExpectedOrgId}; expected at most one",
                OrgId,
                found.Count,
                reExOrganisationId,
                OrgId
            );
            return (false, null);
        }

        var organisation = found[0];
        var formatted = HeldAddress(organisation.FormattedRegisteredAddress);
        var structured = PlanStructured(organisation.RegisteredAddress);
        var otherAddressHoldsOld = HoldsOldAddress(organisation.Address);
        var identityOk =
            organisation.ReExOrganisationId == reExOrganisationId
            && (organisation.OrganisationNumber is null or OrgId);
        if (
            !identityOk
            || formatted is Held.Other
            || structured is null
            || otherAddressHoldsOld
        )
        {
            logger.LogError(
                "RA-883 {OrgId}: domain model organisation {OrganisationId} is ReEx organisation "
                    + "{ActualReExOrganisationId}, number {OrganisationNumber}, formatted address "
                    + "\"{Formatted}\", registered address {Registered}, Address {Address}; expected "
                    + "{ReExOrganisationId}, {ExpectedOrgId}, the old or the new address in "
                    + "FormattedRegisteredAddress and RegisteredAddress, and neither held in Address",
                OrgId,
                organisation.Id,
                organisation.ReExOrganisationId,
                organisation.OrganisationNumber,
                organisation.FormattedRegisteredAddress,
                Describe(organisation.RegisteredAddress),
                Describe(organisation.Address),
                reExOrganisationId,
                OrgId
            );
            return (false, null);
        }

        return (
            true,
            new OrganisationPlan(
                organisation.Id,
                organisation.FormattedRegisteredAddress,
                Describe(organisation.RegisteredAddress),
                // An organisation that never held a formatted address is not given one.
                string.IsNullOrWhiteSpace(organisation.FormattedRegisteredAddress) ? null : NewAddress,
                structured.NewValue,
                NeedsWrite: formatted == Held.Old || structured.Changed
            )
        );
    }

    private sealed record StructuredPlan(PostalAddress? NewValue, bool Changed);

    // The domain organisation's structured address: absent, postcode-only (what the legacy seed
    // wrote), or the full old or new address. Null for anything else.
    private static StructuredPlan? PlanStructured(PostalAddress? address)
    {
        if (address is null || IsEmpty(address))
            return new StructuredPlan(null, false);

        var postcode = HeldPostcode(address.Postcode);
        if (IsPostcodeOnly(address))
            return postcode is Held.Old or Held.New
                ? new StructuredPlan(new PostalAddress { Postcode = NewPostcode }, postcode == Held.Old)
                : null;

        var isOld = Matches(address, OldStructured);
        return isOld || Matches(address, NewStructured)
            ? new StructuredPlan(NewStructured, isOld)
            : null;
    }

    private static PostalAddress OldStructured =>
        new()
        {
            Line1 = "71-75 Shelton Street",
            Line2 = "Covent Garden",
            TownOrCity = "LONDON",
            Region = "London",
            Postcode = OldPostcode,
        };

    // Companies House: 40 Ada Lewis House, 1 Dalmeny Avenue, London, England, N7 0LD. No county.
    private static PostalAddress NewStructured =>
        new()
        {
            Line1 = "40 Ada Lewis House",
            Line2 = "1 Dalmeny Avenue",
            TownOrCity = "London",
            Region = null,
            Postcode = NewPostcode,
            Country = "England",
        };

    // Country is not compared: the stored string omits it, and ReEx may hold it in several forms.
    private static bool Matches(PostalAddress a, PostalAddress expected) =>
        Same(a.Line1, expected.Line1)
        && Same(a.Line2, expected.Line2)
        && Same(a.TownOrCity, expected.TownOrCity)
        && Same(a.Region, expected.Region)
        && HeldPostcode(a.Postcode) == HeldPostcode(expected.Postcode);

    private static bool Same(string? a, string? b) =>
        string.Equals(Collapse(a), Collapse(b), StringComparison.Ordinal);

    private static bool IsEmpty(PostalAddress a) =>
        string.IsNullOrWhiteSpace(a.Line1)
        && string.IsNullOrWhiteSpace(a.Line2)
        && string.IsNullOrWhiteSpace(a.TownOrCity)
        && string.IsNullOrWhiteSpace(a.Region)
        && string.IsNullOrWhiteSpace(a.Postcode)
        && string.IsNullOrWhiteSpace(a.Country);

    private static bool IsPostcodeOnly(PostalAddress a) =>
        !string.IsNullOrWhiteSpace(a.Postcode)
        && string.IsNullOrWhiteSpace(a.Line1)
        && string.IsNullOrWhiteSpace(a.Line2)
        && string.IsNullOrWhiteSpace(a.TownOrCity)
        && string.IsNullOrWhiteSpace(a.Region);

    // The organisation's separate Address is not corrected here: if it still holds the old address,
    // the run aborts so the migration can be extended rather than leave the old address showing.
    private static bool HoldsOldAddress(PostalAddress? address) =>
        address is not null
        && (Same(address.Line1, OldStructured.Line1) || HeldPostcode(address.Postcode) == Held.Old);

    private static string Describe(PostalAddress? a) =>
        a is null
            ? "(null)"
            : $"[{a.Line1} | {a.Line2} | {a.TownOrCity} | {a.Region} | {a.Postcode} | {a.Country}]";

    private static Held HeldAddress(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return Held.Nothing;
        var collapsed = Collapse(stored);
        if (string.Equals(collapsed, OldAddress, StringComparison.Ordinal))
            return Held.Old;
        return string.Equals(collapsed, NewAddress, StringComparison.Ordinal) ? Held.New : Held.Other;
    }

    private static Held HeldPostcode(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return Held.Nothing;
        var collapsed = Collapse(stored);
        if (string.Equals(collapsed, OldPostcode, StringComparison.OrdinalIgnoreCase))
            return Held.Old;
        return string.Equals(collapsed, NewPostcode, StringComparison.OrdinalIgnoreCase)
            ? Held.New
            : Held.Other;
    }

    // Trims and collapses runs of whitespace, so stray spaces in a stored value do not hide a match.
    private static string? Collapse(string? value) =>
        value is null
            ? null
            : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // Logs one planned correction (or skip) and, when confirmedBy is set (an authorised apply run),
    // runs the guarded write.
    private sealed record Report(string Record, ObjectId Id, string Details, string Change);

    private async Task ReportAndApplyAsync(
        Report report,
        bool alreadyCorrect,
        string mode,
        string? confirmedBy,
        Func<Task<bool>> write
    )
    {
        if (alreadyCorrect)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation(
                    "RA-883 {Mode}: {OrgId} {Record} {Id}{Details} already holds \"{NewAddress}\" "
                        + "(or holds no address); skipped",
                    mode,
                    OrgId,
                    report.Record,
                    report.Id,
                    report.Details,
                    NewAddress
                );
            return;
        }

        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation(
                "RA-883 {Mode}: {OrgId} {Record} {Id}{Details}: {Change}",
                mode,
                OrgId,
                report.Record,
                report.Id,
                report.Details,
                report.Change
            );

        if (confirmedBy is null)
            return;

        var written = await write();
        LogApplied(report.Record, report.Id, report.Change, written, confirmedBy);
    }

    private void LogApplied(
        string record,
        ObjectId id,
        string change,
        bool written,
        string confirmedBy
    )
    {
        if (!written)
        {
            logger.LogError(
                "RA-883 {OrgId} {Record} {Id} no longer holds the address it was planned from; it "
                    + "changed after planning, so nothing was written to it. Re-run the dry run to "
                    + "see its current state.",
                OrgId,
                record,
                id
            );
            return;
        }

        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation(
                "RA-883 APPLIED: {OrgId} {Record} {Id}: {Change}. Spot check confirmed by {ConfirmedBy}",
                OrgId,
                record,
                id,
                change,
                confirmedBy
            );
    }
}
