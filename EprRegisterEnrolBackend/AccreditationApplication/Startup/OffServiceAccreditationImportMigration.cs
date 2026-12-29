using System.Security.Cryptography;
using System.Text;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Seeding;
using Microsoft.Extensions.Options;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.AccreditationApplication.Startup;

// RA-930: bound from Migrations:Ra930OffServiceImport. Every setting defaults off.
public sealed class OffServiceAccreditationImportOptions
{
    public const string SectionName = "Migrations:Ra930OffServiceImport";

    // Off: the migration does nothing at all (not even a read).
    public bool Enabled { get; set; }

    // Off (with Enabled on): dry run - reads ReEx, logs what it would import, writes nothing.
    public bool Apply { get; set; }

    // Who spot-checked this environment's dry run. Required before Apply takes effect.
    // It is a person's name, so it is never logged.
    public string? SpotCheckConfirmedBy { get; set; }

    // The accreditations to import.
    public List<OffServiceAccreditationEntry> Accreditations { get; set; } = [];
}

// RA-930: one accreditation approved off service, as the product team identifies it, plus ReEx's own organisation id:
// our ReEx credentials can't search ReEx by number, only read an organisation by its id. Public register data and an
// internal id, not personal data, so it may be logged.
public sealed class OffServiceAccreditationEntry
{
    // ReEx's 24-character id for the organisation.
    public string? ReExOrganisationId { get; set; }

    // The organisation number on the public register (e.g. 500027).
    public int? OrganisationNumber { get; set; }

    public string? RegistrationNumber { get; set; }

    public string? AccreditationNumber { get; set; }

    // A MaterialType name, e.g. Plastic.
    public string? Material { get; set; }
}

// RA-930: TEMPORARY one-off - remove once the 2027 accreditations approved off service are imported everywhere. Five
// 2027 accreditations were reviewed and approved outside the service, each for a brand new organisation, registration
// and accreditation, and must be usable from 1 January 2027. ReEx already holds their data, so for each configured
// entry this reads ReEx, checks it holds exactly that organisation number, registration number, accreditation number
// and material (on the registration and the accreditation), approved on an approved registration and valid from 2027,
// and on Apply creates:
//
//   - the application, as a seed builds it from ReEx, approved for 2027 with ReEx's accreditation number, approved
//     from ReEx's validFrom (both AccreditedFrom and the approval date), with no charge or payment;
//   - the domain model's organisation, registration, overseas sites and accreditation, through the seed dual writer;
//   - a pre-approved case in Case Management (ImportOffServiceAccreditationAsync), which emails nobody, linked back.
//
// Data ReEx doesn't hold (site contacts, codes, BES evidence) is left empty and doesn't block anything. An exporter with
// no approved sites is still imported. Nothing is ever emailed.
//
// Safe to re-run: an entry whose accreditation number is already held by its approved 2027 application is not created
// again; if its domain model write didn't finish last time (the writer never throws), it is written now; if its case
// wasn't created last time, it is now (Case Management keys the case on the application id, so a case created but not
// linked is handed back, not duplicated). The case is linked by setting only its two fields, so the domain model ids the
// writer stamped on the application are kept. An entry is refused, and nothing written, when its
// number is held by any other application, or the operator already has a live 2027 application for the registration.
//
// Every instance runs this at once. Two can both find nothing and both try to create, so the application's _id is
// derived from its accreditation number (ApplicationIdFor): Mongo refuses the second insert, and that instance counts it
// as already imported and leaves the case to the one that won. Check afterwards with
// tools/domain-model/ra930-off-service-import-check.js.
public sealed class OffServiceAccreditationImportMigration(
    IServiceProvider serviceProvider,
    IOptions<OffServiceAccreditationImportOptions> options,
    ILogger<OffServiceAccreditationImportMigration> logger
) : BackgroundService
{
    public const int ImportYear = 2027;

    // The write path the case link runs as, through the dual-write unit of work (its log line and metric).
    internal const string LinkCaseOperation = "Ra930OffServiceImportLinkCase";
    internal const string CaseReason = "Approved off service; imported from the data ReEx holds";
    internal const string CaseSource = "RA-930 off-service import";

    private const string DryRunMode = "DRY RUN";
    private const string ApplyMode = "APPLY";

    // ReEx's accreditation status for an approved accreditation.
    private const string ApprovedStatus = "approved";

    internal sealed record RunSummary(
        int Entries = 0,
        int Imported = 0,
        int CaseCreated = 0,
        int AlreadyImported = 0,
        int InvalidEntries = 0,
        int ReExErrors = 0,
        int Mismatched = 0,
        int Conflicts = 0,
        int WriteFailed = 0,
        int CaseFailed = 0
    )
    {
        public RunSummary Add(Outcome outcome) =>
            outcome switch
            {
                Outcome.Imported => this with { Imported = Imported + 1 },
                Outcome.ImportedCaseFailed => this with { Imported = Imported + 1, CaseFailed = CaseFailed + 1 },
                Outcome.CaseCreated => this with { CaseCreated = CaseCreated + 1 },
                Outcome.AlreadyImported => this with { AlreadyImported = AlreadyImported + 1 },
                Outcome.InvalidEntry => this with { InvalidEntries = InvalidEntries + 1 },
                Outcome.ReExError => this with { ReExErrors = ReExErrors + 1 },
                Outcome.Mismatched => this with { Mismatched = Mismatched + 1 },
                Outcome.Conflict => this with { Conflicts = Conflicts + 1 },
                Outcome.CaseFailed => this with { CaseFailed = CaseFailed + 1 },
                _ => this with { WriteFailed = WriteFailed + 1 },
            };
    }

    internal enum Outcome
    {
        Imported,
        ImportedCaseFailed,
        CaseCreated,
        AlreadyImported,
        InvalidEntry,
        ReExError,
        Mismatched,
        Conflict,
        WriteFailed,
        CaseFailed,
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up by anything below.
        await Task.Yield();

        // Read once, here: a setting that fails to bind throws on this read, and must not stop the host.
        OffServiceAccreditationImportOptions settings;
        try
        {
            settings = options.Value;
        }
        catch (Exception ex)
        {
            // The type only: the message could echo the bad value.
            logger.LogError(
                "RA-930 {Mode:l}: the settings could not be read, so nothing was done: error={Error}",
                DryRunMode,
                ex.GetType().Name
            );
            return;
        }

        try
        {
            await RunAsync(settings, stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(
                "RA-930 {Mode:l}: off-service import failed: error={Error}",
                ModeOf(settings),
                ex.GetType().Name
            );
        }
    }

    // Apply takes effect only with a named reviewer.
    private static bool Applies(OffServiceAccreditationImportOptions settings) =>
        settings.Apply && !string.IsNullOrWhiteSpace(settings.SpotCheckConfirmedBy);

    private static string ModeOf(OffServiceAccreditationImportOptions settings) =>
        Applies(settings) ? ApplyMode : DryRunMode;

    // The _id an imported application is written with: derived from its accreditation number (case-insensitive), so two
    // instances importing the same accreditation at once write the same _id and Mongo refuses the second insert.
    internal static ObjectId ApplicationIdFor(string accreditationNumber) =>
        new(
            SHA256
                .HashData(Encoding.UTF8.GetBytes("RA-930 off-service import " + accreditationNumber.Trim().ToUpperInvariant()))
                .AsSpan(0, 12)
                .ToArray()
        );

    // Extracted so tests can await the run deterministically.
    internal Task<RunSummary> RunAsync(CancellationToken cancellationToken) =>
        RunAsync(options.Value, cancellationToken);

    private async Task<RunSummary> RunAsync(
        OffServiceAccreditationImportOptions settings,
        CancellationToken cancellationToken
    )
    {
        if (!settings.Enabled)
            return new RunSummary();

        var mode = ModeOf(settings);
        if (settings.Apply && !Applies(settings))
            logger.LogError(
                "RA-930 {Mode:l}: Apply is set without SpotCheckConfirmedBy, so this is a dry run",
                mode
            );

        var importer = new Importer(
            serviceProvider.GetRequiredService<IAccreditationApplicationPersistence>(),
            serviceProvider.GetRequiredService<IReExApiAdapter>(),
            serviceProvider.GetRequiredService<ICaseWorkingApiAdapter>(),
            new DomainModelWriters(
                serviceProvider.GetRequiredService<ISeedDualWriter>(),
                serviceProvider.GetRequiredService<IDualWriteUnitOfWork>()
            ),
            logger,
            Applies(settings)
        );
        logger.LogInformation(
            "RA-930 {Mode:l}: starting: entries={Entries}",
            mode,
            settings.Accreditations.Count
        );

        var summary = new RunSummary(Entries: settings.Accreditations.Count);
        try
        {
            for (var index = 0; index < settings.Accreditations.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                summary = summary.Add(
                    await importer.ImportAsync(index, settings.Accreditations[index], cancellationToken)
                );
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogSummary(LogLevel.Warning, mode, "cancelled part-way", summary);
            throw;
        }

        LogSummary(LogLevel.Information, mode, "finished", summary);
        return summary;
    }

    private void LogSummary(LogLevel level, string mode, string state, RunSummary s) =>
        logger.Log(
            level,
            "RA-930 {Mode:l}: {State:l}: entries={Entries} {ImportedLabel:l}={Imported} case-created={CaseCreated} already-imported={AlreadyImported} invalid-entry={InvalidEntries} reex-error={ReExErrors} mismatched={Mismatched} conflict={Conflicts} write-failed={WriteFailed} case-failed={CaseFailed}",
            mode,
            state,
            s.Entries,
            mode == ApplyMode ? "imported" : "would-import",
            s.Imported,
            s.CaseCreated,
            s.AlreadyImported,
            s.InvalidEntries,
            s.ReExErrors,
            s.Mismatched,
            s.Conflicts,
            s.WriteFailed,
            s.CaseFailed
        );

    // One entry, checked against ReEx and imported. Holds the run's services and mode so each step stays small.
    // The domain model's two writers: the seed's (organisation, registration, sites, accreditation) and the unit of work
    // that syncs a later legacy write into the model, or rolls both back.
    private sealed record DomainModelWriters(ISeedDualWriter Seed, IDualWriteUnitOfWork UnitOfWork);

    private sealed class Importer(
        IAccreditationApplicationPersistence persistence,
        IReExApiAdapter reEx,
        ICaseWorkingApiAdapter caseWorking,
        DomainModelWriters domainModel,
        ILogger logger,
        bool apply
    )
    {
        private readonly string _mode = apply ? ApplyMode : DryRunMode;

        private sealed record Entry(
            string ReExOrganisationId,
            int OrganisationNumber,
            string RegistrationNumber,
            string AccreditationNumber,
            MaterialType Material
        );

        private sealed record Source(ReExRegistration Registration, ReExAccreditationDto Accreditation, DateOnly ValidFrom);

        public async Task<Outcome> ImportAsync(
            int index,
            OffServiceAccreditationEntry configured,
            CancellationToken cancellationToken
        )
        {
            if (Parse(configured) is not { } entry)
            {
                logger.LogError(
                    "RA-930 {Mode:l}: skipped entry {Index}: it needs a ReEx organisation id, organisation number, registration number, accreditation number and a known material: accreditationNumber={AccreditationNumber}",
                    _mode,
                    index,
                    configured.AccreditationNumber
                );
                return Outcome.InvalidEntry;
            }

            try
            {
                var (outcome, source) = await ReadReExAsync(entry, cancellationToken);
                if (source is null)
                    return outcome;

                var (conflict, existing) = await FindExistingAsync(entry, source, cancellationToken);
                if (conflict)
                    return Outcome.Conflict;

                if (existing is null)
                    return await CreateAsync(entry, source, cancellationToken);

                await EnsureDomainModelAsync(entry, source, existing, cancellationToken);
                return await EnsureCaseAsync(entry, existing, source.ValidFrom, created: false, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber} failed part-way, re-run to finish it: error={Error}",
                    _mode,
                    entry.AccreditationNumber,
                    ex.GetType().Name
                );
                return Outcome.WriteFailed;
            }
        }

        private static Entry? Parse(OffServiceAccreditationEntry configured)
        {
            var material = Enum.GetNames<MaterialType>()
                .FirstOrDefault(name => name.Equals(configured.Material?.Trim(), StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrWhiteSpace(configured.ReExOrganisationId)
                || configured.OrganisationNumber is not { } organisationNumber
                || string.IsNullOrWhiteSpace(configured.RegistrationNumber)
                || string.IsNullOrWhiteSpace(configured.AccreditationNumber)
                || material is null
                ? null
                : new Entry(
                    configured.ReExOrganisationId.Trim(),
                    organisationNumber,
                    configured.RegistrationNumber.Trim(),
                    configured.AccreditationNumber.Trim(),
                    Enum.Parse<MaterialType>(material)
                );
        }

        // The registration and its 2027 accreditation as ReEx holds them, when they are exactly the entry's.
        private async Task<(Outcome Outcome, Source? Source)> ReadReExAsync(
            Entry entry,
            CancellationToken cancellationToken
        )
        {
            var registration = await reEx.GetRegistrationByNumberAsync(
                entry.ReExOrganisationId,
                entry.RegistrationNumber,
                cancellationToken
            );
            if (!registration.IsSuccess)
                return (LogReExFailure(entry, "registration", registration.Error?.Kind, registration.StatusCode), null);
            // Checked before the accreditation is asked for, so ReEx is never asked for another material's.
            if (RegistrationMismatch(entry, registration.Value!) is { } registrationMismatch)
                return (LogMismatch(entry, registrationMismatch), null);

            var accreditation = await reEx.GetAccreditationAsync(
                entry.ReExOrganisationId,
                registration.Value!.RegistrationId,
                entry.Material,
                ImportYear,
                OverseasSitesNotFound.NoSites
            );
            if (!accreditation.IsSuccess)
                return (LogReExFailure(entry, "2027 accreditation", accreditation.Error?.Kind, accreditation.StatusCode), null);
            if (AccreditationMismatch(entry, accreditation.Value!) is { } accreditationMismatch)
                return (LogMismatch(entry, accreditationMismatch), null);

            return (Outcome.Imported, new Source(registration.Value, accreditation.Value!, accreditation.Value!.ValidFrom!.Value));
        }

        private Outcome LogMismatch(Entry entry, string mismatch)
        {
            logger.LogError(
                "RA-930 {Mode:l}: skipped accreditationNumber={AccreditationNumber}: ReEx disagrees: {Mismatch}",
                _mode,
                entry.AccreditationNumber,
                mismatch
            );
            return Outcome.Mismatched;
        }

        private Outcome LogReExFailure(Entry entry, string what, object? kind, int? statusCode)
        {
            logger.LogError(
                "RA-930 {Mode:l}: skipped accreditationNumber={AccreditationNumber}: ReEx could not give its {What}: registrationNumber={RegistrationNumber} kind={Kind} statusCode={StatusCode}",
                _mode,
                entry.AccreditationNumber,
                what,
                entry.RegistrationNumber,
                kind,
                statusCode
            );
            return Outcome.ReExError;
        }

        // What ReEx holds that isn't the entry's, or null when it agrees: the first failing check, in order. ReEx's
        // numbers, statuses and material names, never a name of a person or company, so loggable.
        private static string? FirstMismatch(params (bool Fails, string Why)[] checks) =>
            checks.FirstOrDefault(check => check.Fails).Why;

        // An unrecognised material maps to null (RA-925 leaves refusing it to the caller): refused here.
        private static string? RegistrationMismatch(Entry entry, ReExRegistration registration) =>
            FirstMismatch(
                (
                    registration.Holder.OrganisationNumber != entry.OrganisationNumber,
                    $"organisation number {registration.Holder.OrganisationNumber}, not {entry.OrganisationNumber}"
                ),
                (registration.Material is null, "no registration material, or one we don't hold"),
                (registration.Material != entry.Material, $"material {registration.Material}, not {entry.Material}")
            );

        private static string? AccreditationMismatch(Entry entry, ReExAccreditationDto accreditation) =>
            FirstMismatch(
                (
                    !string.Equals(accreditation.AccreditationNumber?.Trim(), entry.AccreditationNumber, StringComparison.OrdinalIgnoreCase),
                    $"accreditation number {accreditation.AccreditationNumber ?? "(none)"}"
                ),
                // The ticket imports an accreditation approved and held in ReEx, on an approved registration.
                (
                    !string.Equals(accreditation.AccreditationStatus, ApprovedStatus, StringComparison.OrdinalIgnoreCase),
                    $"accreditation status {accreditation.AccreditationStatus ?? "(none)"}, not {ApprovedStatus}"
                ),
                (
                    accreditation.RegistrationStatus != RegistrationStatus.Approved,
                    $"registration status {accreditation.RegistrationStatus}, not {RegistrationStatus.Approved}"
                ),
                (
                    !string.Equals(accreditation.AccreditationMaterial, entry.Material.ToString(), StringComparison.OrdinalIgnoreCase),
                    $"accreditation material {accreditation.AccreditationMaterial ?? "(none)"}, not {entry.Material}"
                ),
                (accreditation.ValidFrom is null, "no validFrom date"),
                // The adapter defaults an unmapped regulator to England, which management-be cannot tell from a real one.
                (accreditation.NationDefaulted, "no regulator nation: ReEx gives no regulator we recognise"),
                // Case Management refuses a case without one, which would strand the application with no case.
                (string.IsNullOrWhiteSpace(accreditation.OrganisationName), "no organisation name")
            );

        // This entry's approved 2027 application when it was imported before; a conflict when the number, or a live
        // 2027 application for the registration, belongs to anything else.
        private async Task<(bool Conflict, AccreditationApplicationModel? Existing)> FindExistingAsync(
            Entry entry,
            Source source,
            CancellationToken cancellationToken
        )
        {
            var registrationId = source.Registration.RegistrationId;
            var holders = await persistence.GetByAccreditationReferenceAsync(entry.AccreditationNumber, cancellationToken);
            var mine = holders.Where(h => IsThisImport(h, entry, registrationId)).ToList();
            var others = holders.Count - mine.Count;
            var live = await persistence.GetLiveByRegistrationAsync(
                entry.ReExOrganisationId,
                registrationId,
                entry.Material,
                ImportYear
            );
            var liveElsewhere = live is not null && mine.TrueForAll(m => m.Id != live.Id);
            if (others == 0 && mine.Count <= 1 && !liveElsewhere)
                return (false, mine.FirstOrDefault());

            logger.LogError(
                "RA-930 {Mode:l}: skipped accreditationNumber={AccreditationNumber}: already held here: other-holders={Others} imported-copies={Copies} live-2027-application={LiveId} status={LiveStatus}",
                _mode,
                entry.AccreditationNumber,
                others,
                mine.Count,
                liveElsewhere ? live!.Id : null,
                liveElsewhere ? live!.ApplicationStatus : null
            );
            return (true, null);
        }

        private static bool IsThisImport(AccreditationApplicationModel holder, Entry entry, string registrationId) =>
            holder.ApplicationStatus == ApplicationStatus.Approved
            && holder.Year == ImportYear
            && holder.MaterialType == entry.Material
            && holder.OrganisationId == entry.ReExOrganisationId
            && holder.RegistrationId == registrationId;

        private async Task<Outcome> CreateAsync(Entry entry, Source source, CancellationToken cancellationToken)
        {
            var sites = source.Accreditation.OverseasSites.Count(s => s.Selected);
            logger.LogInformation(
                "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber} registrationNumber={RegistrationNumber} organisationNumber={OrganisationNumber} material={Material} validFrom={ValidFrom} approvedSites={Sites}: {Action:l}",
                _mode,
                entry.AccreditationNumber,
                entry.RegistrationNumber,
                entry.OrganisationNumber,
                entry.Material,
                source.ValidFrom,
                sites,
                apply ? "importing" : "would import"
            );
            if (!apply)
                return Outcome.Imported;

            var application = Approved(entry, source);
            var created = await persistence.CreateAsync(application);
            if (created is null && await IsImportedByAnotherInstanceAsync(entry, source, application.Id!.Value))
            {
                logger.LogInformation(
                    "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber}: another instance imported it at the same moment; it creates the case",
                    _mode,
                    entry.AccreditationNumber
                );
                return Outcome.AlreadyImported;
            }

            if (created is null)
            {
                logger.LogError(
                    "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber}: the application could not be written",
                    _mode,
                    entry.AccreditationNumber
                );
                return Outcome.WriteFailed;
            }

            // Never throws: a failure is logged and counted by the writer, as for a seed, and the reconciler repairs it.
            await domainModel.Seed.WriteAsync(
                new SeedDualWrite(
                    entry.ReExOrganisationId,
                    source.Registration.RegistrationId,
                    entry.Material,
                    source.Accreditation,
                    created
                ),
                cancellationToken
            );
            return await EnsureCaseAsync(entry, created, source.ValidFrom, created: true, cancellationToken);
        }

        // A refused insert of the derived _id: another instance wrote this import between our read and our write.
        private async Task<bool> IsImportedByAnotherInstanceAsync(Entry entry, Source source, ObjectId id) =>
            await persistence.GetByIdAsync(entry.ReExOrganisationId, id.ToString()) is { } holder
            && IsThisImport(holder, entry, source.Registration.RegistrationId);

        // The application a seed builds from ReEx, approved for 2027 with ReEx's number and from ReEx's validFrom, under
        // the _id derived from that number. It renews nothing, so it carries no previous number, and it was never charged.
        private static AccreditationApplicationModel Approved(Entry entry, Source source)
        {
            var application = SeededApplication.Build(
                entry.ReExOrganisationId,
                source.Registration.RegistrationId,
                entry.Material,
                ImportYear,
                source.Accreditation,
                source.Accreditation.GlassRecyclingProcess ?? source.Registration.GlassRecyclingProcess
            );
            application.Id = ApplicationIdFor(entry.AccreditationNumber);
            application.ApplicationStatus = ApplicationStatus.Approved;
            application.AccreditationReference = source.Accreditation.AccreditationNumber!.Trim();
            application.AccreditedFrom = source.ValidFrom;
            application.CaseManagementStatusUpdatedAt = source.ValidFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            application.LastYearsAccreditationNumber = null;
            return application;
        }

        private async Task<Outcome> EnsureCaseAsync(
            Entry entry,
            AccreditationApplicationModel application,
            DateOnly validFrom,
            bool created,
            CancellationToken cancellationToken
        )
        {
            if (application.CaseManagementWorkItemId is not null)
            {
                logger.LogInformation(
                    "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber} already imported: applicationId={ApplicationId} workItemId={WorkItemId}",
                    _mode,
                    entry.AccreditationNumber,
                    application.Id,
                    application.CaseManagementWorkItemId
                );
                return Outcome.AlreadyImported;
            }

            if (!apply)
            {
                logger.LogInformation(
                    "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber} applicationId={ApplicationId}: imported without its case, would create it",
                    _mode,
                    entry.AccreditationNumber,
                    application.Id
                );
                return Outcome.CaseCreated;
            }

            var result = await caseWorking.ImportOffServiceAccreditationAsync(
                application,
                new OffServiceCaseImport(application.AccreditationReference!, validFrom, CaseReason, CaseSource),
                cancellationToken
            );
            if (!result.IsImported)
            {
                logger.LogError(
                    "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber} applicationId={ApplicationId}: the case could not be created, re-run to create it: {Failure}",
                    _mode,
                    entry.AccreditationNumber,
                    application.Id,
                    result.Failure
                );
                return created ? Outcome.ImportedCaseFailed : Outcome.CaseFailed;
            }

            var linked = await LinkCaseAsync(entry, application.Id!.Value, result, cancellationToken);
            if (linked is CaseLink.LinkedElsewhere)
            {
                logger.LogInformation(
                    "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber} applicationId={ApplicationId}: another instance linked case {WorkItemId}",
                    _mode,
                    entry.AccreditationNumber,
                    application.Id,
                    result.WorkItemId
                );
                return Outcome.AlreadyImported;
            }

            if (linked is CaseLink.NotLinked)
            {
                logger.LogError(
                    "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber} applicationId={ApplicationId}: case {WorkItemId} was created but not linked, re-run to link it",
                    _mode,
                    entry.AccreditationNumber,
                    application.Id,
                    result.WorkItemId
                );
                return Outcome.WriteFailed;
            }

            logger.LogInformation(
                "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber} applicationId={ApplicationId} workItemId={WorkItemId} applicationReference={ApplicationReference}: {Action:l}",
                _mode,
                entry.AccreditationNumber,
                application.Id,
                result.WorkItemId,
                result.CaseReference,
                created ? "imported" : "case created"
            );
            return created ? Outcome.Imported : Outcome.CaseCreated;
        }

        private enum CaseLink
        {
            Linked,
            LinkedElsewhere,
            NotLinked,
        }

        // Sets only the case fields, so the domain model ids the seed dual writer stamped (RegistrationEntityId, the
        // sites' entity ids) are kept: a whole-document replace from the copy read before that write would drop them.
        // Guarded on no case being linked yet; when another instance linked this same case first, that is fine.
        private async Task<CaseLink> LinkCaseAsync(
            Entry entry,
            ObjectId applicationId,
            OffServiceCaseImportResult result,
            CancellationToken cancellationToken
        )
        {
            var filter = MongoDB.Driver.Builders<AccreditationApplicationModel>.Filter;
            var update = MongoDB.Driver.Builders<AccreditationApplicationModel>.Update;
            // Through the dual-write unit of work, as every legacy write path is: with DomainModel:DualWrite on, it
            // syncs the change into the model's application in the same transaction, or rolls both back; with it off,
            // it is the legacy write alone.
            var written = await domainModel.UnitOfWork.RunAsync(
                LinkCaseOperation,
                applicationId.ToString(),
                async (session, token) =>
                    await persistence.UpdateFieldsAsync(
                        applicationId,
                        filter.Eq(a => a.CaseManagementWorkItemId, null),
                        update.Combine(
                            update.Set(a => a.ApplicationReference, result.CaseReference),
                            update.Set(a => a.CaseManagementWorkItemId, result.WorkItemId)
                        ),
                        session,
                        token
                    )
                        is null
                        ? Microsoft.AspNetCore.Http.Results.Conflict()
                        : Microsoft.AspNetCore.Http.Results.Ok(),
                cancellationToken
            );
            if (written is Microsoft.AspNetCore.Http.IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK })
                return CaseLink.Linked;

            var stored = await persistence.GetByIdAsync(entry.ReExOrganisationId, applicationId.ToString());
            return stored?.CaseManagementWorkItemId is { } linked && linked == result.WorkItemId
                ? CaseLink.LinkedElsewhere
                : CaseLink.NotLinked;
        }

        // RA-930: the seed dual writer never throws, so a failed write leaves the application without its domain
        // model registration id. An import found again with none gets the write again; one that has it is left alone.
        private async Task EnsureDomainModelAsync(
            Entry entry,
            Source source,
            AccreditationApplicationModel application,
            CancellationToken cancellationToken
        )
        {
            if (application.RegistrationEntityId is not null)
                return;

            logger.LogWarning(
                "RA-930 {Mode:l}: accreditationNumber={AccreditationNumber} applicationId={ApplicationId}: imported without its domain model records, {Action:l}",
                _mode,
                entry.AccreditationNumber,
                application.Id,
                apply ? "writing them" : "would write them"
            );
            if (!apply)
                return;

            await domainModel.Seed.WriteAsync(
                new SeedDualWrite(
                    entry.ReExOrganisationId,
                    source.Registration.RegistrationId,
                    entry.Material,
                    source.Accreditation,
                    application
                ),
                cancellationToken
            );
        }
    }
}
