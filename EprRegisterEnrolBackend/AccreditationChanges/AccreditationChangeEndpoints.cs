using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Endpoints;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.CdpUploader.Config;
using EprRegisterEnrolBackend.CdpUploader.Models;
using EprRegisterEnrolBackend.CdpUploader.Services;
using EprRegisterEnrolBackend.Utils;
using FluentValidation;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using static EprRegisterEnrolBackend.AccreditationChanges.ChangeRequestEndpointHelpers;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-492: in-year change requests against a granted accreditation - adding existing registered
/// overseas reprocessing sites to it. Keyed by the Approved accreditation application, which is
/// only ever read here: the sites stay Registered (pending) until a regulator decision.
/// </summary>
public static class AccreditationChangeEndpoints
{
    internal const string RoutePrefix =
        "api/v1/accreditation-changes/{organisationId}/{applicationId}";

    internal const string ConcurrentEditMessage =
        "The change request was changed by someone else. Reload it and try again.";

    // RA-682 AC02: an update can add BES evidence but not amend what the ORS already holds.
    private const string HeldBesEvidenceMessage =
        "Evidence of broadly equivalent standards that the approved overseas site already holds can't be removed.";

    // RA-659: the registration's one draft already holds another accreditation's items (last year's, say).
    private const string OtherAccreditationsDraftMessage =
        "The registration's draft change request is for another accreditation. Submit it, or remove its changes, first.";

    public static void UseAccreditationChangeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(RoutePrefix)
            .RequireAuthorization(policy =>
                policy
                    .AddAuthenticationSchemes(FrontendAuthenticationHandler.SchemeName)
                    .RequireAuthenticatedUser()
            );

        group.MapGet("", Get);
        group.MapPost("requests/current/sites", AddSite);
        group.MapPatch("requests/current/sites/{siteId:int}", PatchSite);
        group.MapDelete("requests/current/sites/{siteId:int}", RemoveSite);
        group.MapPost("requests/current/bes-evidence/initiate", InitiateBesEvidenceUpload);
        group.MapPost("requests/current/sites/{siteId:int}/bes-evidence/files", AddBesEvidenceFile);
        group.MapDelete(
            "requests/current/sites/{siteId:int}/bes-evidence/files/{fileId}",
            DeleteBesEvidenceFile
        );
        group.MapPost("requests/current/submit", Submit);
        // RA-682 AC04: an ORS update's interim site changes. Each needs the ORS's update item in the draft, or
        // (RA-667) its add item.
        group.MapPost("requests/current/sites/{siteId:int}/interim-sites", AddInterimSiteChange);
        group.MapPatch("requests/current/sites/{siteId:int}/interim-sites/{interimSiteId:int}", ChangeInterimSite);
        group.MapDelete("requests/current/sites/{siteId:int}/interim-sites/{interimSiteId:int}", RemoveInterimSite);
        group.MapDelete(
            "requests/current/sites/{siteId:int}/interim-site-changes/{changeId:guid}",
            UndoInterimSiteChange
        );
        group.MapPatch(
            "requests/current/sites/{siteId:int}/interim-site-changes/{changeId:guid}",
            ChangeInterimSiteAddition
        );
        QueriedItemEndpoints.Map(group);
        // RA-497: a tonnage band upgrade, for an exporter or a reprocessor.
        TonnageBandUpgradeEndpoints.Map(group);
    }

    internal sealed record ChangeServices(
        IAccreditationApplicationPersistence Applications,
        IChangeRequestPersistence Requests,
        CancellationToken CancellationToken
    );

    internal sealed record UploadServices(
        ICdpUploaderService CdpUploader,
        IPendingUploadService PendingUploads,
        IOptions<CdpUploaderConfig> CdpConfig,
        IOptions<AppConfig> AppConfig
    );

    internal sealed record SubmitServices(
        IValidator<SubmitRequest> Validator,
        ICaseWorkingApiAdapter CaseWorking,
        RegistrationOrsIds RegistrationOrsIds,
        ILoggerFactory LoggerFactory
    );

    // Saves the request with its version check, then returns its view; 409 if someone else saved it first.
    internal static async Task<IResult> SaveAndViewAsync(
        AccreditationChangeRequest request,
        AccreditationApplicationModel accreditation,
        ChangeServices services,
        bool created = false
    )
    {
        if (!await services.Requests.UpdateAsync(request, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);
        var view = ChangeRequestRules.ToView(request, accreditation);
        return created ? Results.Created(string.Empty, view) : Results.Ok(view);
    }

    // Any granted (Approved) accreditation, exporter or reprocessor.
    internal static async Task<(
        IResult? Error,
        AccreditationApplicationModel? Accreditation
    )> LoadGrantedAsync(string organisationId, string applicationId, ChangeServices services)
    {
        if (!ObjectId.TryParse(applicationId, out _))
            return (Results.NotFound(), null);
        var accreditation = await services.Applications.GetByIdAsync(
            organisationId,
            applicationId
        );
        if (accreditation is null)
            return (Results.NotFound(), null);
        if (accreditation.ApplicationStatus != ApplicationStatus.Approved)
            return (
                Results.Conflict("Change requests can only be made to a granted (Approved) accreditation."),
                null
            );
        return (null, accreditation);
    }

    internal const string ExporterOnlyMessage =
        "Overseas sites can only be added in-year to a granted (Approved) exporter accreditation.";

    // Every write adds or changes overseas sites, which only an exporter has.
    internal static async Task<(
        IResult? Error,
        AccreditationApplicationModel? Accreditation
    )> LoadGrantedExporterAsync(string organisationId, string applicationId, ChangeServices services)
    {
        var (error, accreditation) = await LoadGrantedAsync(organisationId, applicationId, services);
        if (error is null && !accreditation!.IsExporter)
            return (Results.Conflict(ExporterOnlyMessage), null);
        return (error, accreditation);
    }

    internal static async Task<(
        IResult? Error,
        AccreditationApplicationModel? Accreditation,
        AccreditationChangeRequest? Draft
    )> LoadDraftAsync(string organisationId, string applicationId, ChangeServices services)
    {
        var (error, accreditation) = await LoadGrantedExporterAsync(organisationId, applicationId, services);
        if (error is not null)
            return (error, null, null);
        var draft = await FindDraftAsync(organisationId, applicationId, accreditation!, services);
        return draft is null || draft.IsEmpty || !IsAccreditationsRequest(draft, applicationId)
            ? (Results.NotFound(), null, null)
            : (null, accreditation, draft);
    }

    /// <summary>
    /// RA-659: the draft an accreditation's item steps work on: its registration's one draft. An accreditation with no
    /// registration id (legacy data) has its own.
    /// </summary>
    private static async Task<AccreditationChangeRequest?> FindDraftAsync(
        string organisationId,
        string applicationId,
        AccreditationApplicationModel accreditation,
        ChangeServices services
    ) =>
        accreditation.RegistrationId is { } registrationId
            ? await services.Requests.GetDraftForRegistrationAsync(
                organisationId,
                registrationId,
                accreditation.MaterialType,
                services.CancellationToken
            )
            : await services.Requests.GetDraftAsync(organisationId, applicationId, services.CancellationToken);

    /// <summary>
    /// RA-659: every request of the accreditation's registration, newest first, as the one-change-per-ORS rule spans
    /// them all. An accreditation with no registration id (legacy data) has only its own.
    /// </summary>
    private static async Task<List<AccreditationChangeRequest>> ListRegistrationRequestsAsync(
        string organisationId,
        string applicationId,
        AccreditationApplicationModel accreditation,
        ChangeServices services
    ) =>
        accreditation.RegistrationId is { } registrationId
            ? await services.Requests.ListForRegistrationAsync(
                organisationId,
                registrationId,
                accreditation.MaterialType,
                services.CancellationToken
            )
            : await services.Requests.ListAsync(organisationId, applicationId, services.CancellationToken);

    /// <summary>
    /// RA-659: a request the accreditation's pages work on: one holding this accreditation's items, or none (a
    /// registration-only request). A request holds at most one accreditation, so another's is not this one's.
    /// </summary>
    private static bool IsAccreditationsRequest(AccreditationChangeRequest request, string applicationId) =>
        request.ApplicationId is null || request.ApplicationId == applicationId;

    private static async Task<IResult> Get(
        string organisationId,
        string applicationId,
        [AsParameters] ChangeServices services,
        ILoggerFactory loggerFactory
    )
    {
        // RA-697: a reprocessor reads its (tonnage) requests too; it has no overseas sites.
        var (error, accreditation) = await LoadGrantedAsync(organisationId, applicationId, services);
        if (error is not null)
            return error;

        // RA-697: the registration's registration-only requests for the accreditation's material show too, so nothing
        // disappears when an accreditation is granted mid-year. RA-659: whatever their year, as the registration's
        // requests have none; another accreditation's requests are not this one's.
        var requests = (await ListRegistrationRequestsAsync(organisationId, applicationId, accreditation!, services))
            .Where(r => IsAccreditationsRequest(r, applicationId))
            .ToList();
        // A never-registered site has no status and is left out, as RA-425's page shows it on neither tab.
        var allSites = accreditation!.IsExporter ? accreditation.OverseasSites?.Sites ?? [] : [];
        var sites = allSites
            .Select(site => (Site: site, Status: ChangeRequestRules.AccreditationStatus(site)))
            .Where(s => s.Status is not null)
            .Select(s => (s.Site, s.Status!.Value))
            .ToList();
        // RA-739: a registered site without an ORS id is left out too, and logged so the data can be fixed.
        var withoutOrsId = allSites.Count(s =>
            s is { Selected: false, IsNewSite: false } && string.IsNullOrWhiteSpace(s.OrsId)
        );
        if (withoutOrsId > 0)
            loggerFactory
                .CreateLogger(typeof(AccreditationChangeEndpoints))
                .LogWarning(
                    "Left {Count} registered ORS without an ORS id out of accreditation {ApplicationId}'s sites",
                    withoutOrsId,
                    applicationId
                );

        return Results.Ok(
            ChangesView(
                new AccreditationChangesView(
                    organisationId,
                    applicationId,
                    accreditation.OrganisationName,
                    accreditation.RegistrationId,
                    accreditation.MaterialType,
                    accreditation.Year,
                    accreditation.AccreditationReference,
                    accreditation.RegistrationReference,
                    [],
                    null,
                    [],
                    []
                ),
                sites,
                requests
            )
        );
    }

    // RA-697: only one change per ORS can be active. RA-659: across every request of the registration, whichever
    // accreditation (if any) it holds. The draft is the registration's one, so an ORS in it is not held elsewhere.
    // Null when the site is free.
    internal static IResult? HeldElsewhere(OverseasSiteModel site, List<AccreditationChangeRequest> requests) =>
        requests.Exists(r => r.Status == ChangeRequestStatus.Submitted && HoldsActiveItemFor(r, site))
            ? Results.Conflict("This overseas site already has a change request waiting for a regulator decision.")
            : null;

    private static async Task<IResult> AddSite(
        string organisationId,
        string applicationId,
        AddChangeRequestSiteRequest body,
        [AsParameters] ChangeServices services
    )
    {
        var (error, accreditation) = await LoadGrantedExporterAsync(organisationId, applicationId, services);
        if (error is not null)
            return error;

        // RA-682: an item adds a registered ORS (RA-492, the default) or changes an accredited one's details.
        var changeType = body.ChangeType ?? AccreditationChangeRequest.AddOverseasSiteChangeType;
        if (InvalidChangeType(changeType) is { } invalid)
            return invalid;
        var isUpdate = changeType == AccreditationChangeRequest.UpdateOverseasSiteChangeType;
        var isWithdrawal = changeType == AccreditationChangeRequest.WithdrawOverseasSiteChangeType;

        var site = ChangeRequestRules.FindSite(accreditation!, body.SiteId);
        // RA-676: a withdrawal, like an update, is of an approved ORS.
        if (SiteStateProblem(site, isUpdate, isWithdrawal) is { } stateProblem)
            return stateProblem;

        var requests = await ListRegistrationRequestsAsync(organisationId, applicationId, accreditation!, services);
        if (HeldElsewhere(site!, requests) is { } held)
            return held;

        var draft = requests.FirstOrDefault(IsOrsDraft);
        // RA-659: a request holds at most one accreditation, and the registration has one draft.
        if (draft is not null && !IsAccreditationsRequest(draft, applicationId))
            return Results.Conflict(OtherAccreditationsDraftMessage);
        // An ORS is in the draft once, so starting its change again returns the draft as it is.
        if (draft?.Sites.Find(s => ChangeRequestRules.IsForSite(s, site!)) is { } inDraft)
        {
            // RA-676 Q8: an ORS with a change in progress can't be withdrawn, nor changed while it is to be withdrawn.
            if (inDraft.ChangeType != changeType)
                return Results.Conflict("This overseas site is already in the draft change request with a different change.");
            return Results.Ok(ChangeRequestRules.ToView(draft, accreditation!));
        }
        // RA-767: Case Management replays the request's one submission as it first received it, so nothing can join
        // a request it may already hold.
        if (draft is not null && draft.Sites.Exists(draft.IsFixed))
            return Results.Conflict(SitesFixedMessage);

        var requestSite = new ChangeRequestSite
        {
            ChangeType = changeType,
            SiteId = site!.SiteId,
            OrsId = site.OrsId,
            SiteName = site.SiteName,
            Previous = isUpdate ? OverseasSiteDetails.From(site) : null,
            Proposed = isUpdate ? OverseasSiteDetails.From(site) : null,
            // Never sent, so Case Management can't hold it, whatever the draft's earlier attempts left.
            CaseManagementMayHold = false,
            AccreditationApplicationId = applicationId,
        };

        return await SaveSiteToDraftAsync(organisationId, applicationId, accreditation!, draft, requestSite, services);
    }

    private static IResult? InvalidChangeType(string changeType) =>
        changeType
            is AccreditationChangeRequest.AddOverseasSiteChangeType
                or AccreditationChangeRequest.UpdateOverseasSiteChangeType
                or AccreditationChangeRequest.WithdrawOverseasSiteChangeType
            ? null
            : Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    [nameof(AddChangeRequestSiteRequest.ChangeType)] =
                    [
                        $"ChangeType must be {AccreditationChangeRequest.AddOverseasSiteChangeType}, {AccreditationChangeRequest.UpdateOverseasSiteChangeType} or {AccreditationChangeRequest.WithdrawOverseasSiteChangeType}.",
                    ],
                }
            );

    // 404 for a site the GET view does not list (unknown, or never registered), so a client
    // cannot tell the two apart; 409 for a listed site that cannot be added in its state.
    private static IResult? SiteStateProblem(OverseasSiteModel? site, bool isUpdate, bool isWithdrawal)
    {
        var status = site is null ? null : ChangeRequestRules.AccreditationStatus(site);
        if (status is null)
            return Results.NotFound();
        var approved = status == SiteAccreditationStatus.Approved;
        var needsApproved = isUpdate || isWithdrawal;
        if (!needsApproved && approved)
            return Results.Conflict("This overseas site is already approved.");
        if (isUpdate && !approved)
            return Results.Conflict("Only an approved overseas site's details can be changed.");
        if (isWithdrawal && !approved)
            return Results.Conflict("Only an approved overseas site can be withdrawn.");
        return null;
    }

    private static async Task<IResult> SaveSiteToDraftAsync(
        string organisationId,
        string applicationId,
        AccreditationApplicationModel accreditation,
        AccreditationChangeRequest? draft,
        ChangeRequestSite requestSite,
        ChangeServices services
    )
    {
        if (draft is null)
        {
            draft = new AccreditationChangeRequest
            {
                OrganisationId = organisationId,
                ApplicationId = applicationId,
                RegistrationId = accreditation.RegistrationId,
                MaterialType = accreditation.MaterialType,
                Year = accreditation.Year,
                AccreditationReference = accreditation.AccreditationReference,
                Sites = [requestSite],
            };
            if (!await services.Requests.InsertAsync(draft, services.CancellationToken))
                return Results.Conflict(ConcurrentEditMessage);
        }
        else
        {
            // The caller has refused a draft holding another accreditation, so this only takes up a free one.
            draft.TryHoldAccreditation(applicationId, accreditation.AccreditationReference, accreditation.Year);
            draft.Sites.Add(requestSite);
            if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
                return Results.Conflict(ConcurrentEditMessage);
        }

        return Results.Created(string.Empty, ChangeRequestRules.ToView(draft, accreditation));
    }

    private static async Task<IResult> RemoveSite(
        string organisationId,
        string applicationId,
        int siteId,
        [AsParameters] ChangeServices services
    )
    {
        var (error, accreditation, draft) = await LoadDraftAsync(
            organisationId,
            applicationId,
            services
        );
        if (error is not null)
            return error;
        var removing = draft!.Sites.Find(s => s.SiteId == siteId);
        if (removing is null)
            return Results.NotFound();
        // RA-682: only an item Case Management may hold is fixed.
        if (draft.IsFixed(removing))
            return Results.Conflict(SitesFixedMessage);
        if (draft.RemoveSite(removing))
            return await services.Requests.DeleteDraftAsync(draft, services.CancellationToken)
                ? Results.NoContent()
                : Results.Conflict(ConcurrentEditMessage);

        // RA-659: a draft left with only registration items holds no accreditation, so any accreditation's can join.
        draft.ReleaseAccreditationIfUnused();
        // RA-659: one emptied but kept for its retired ORS ids reads as no draft, as if it had been deleted.
        if (draft.IsEmpty)
            return await services.Requests.UpdateAsync(draft, services.CancellationToken)
                ? Results.NoContent()
                : Results.Conflict(ConcurrentEditMessage);
        return await SaveAndViewAsync(draft, accreditation!, services);
    }

    private static async Task<IResult> PatchSite(
        string organisationId,
        string applicationId,
        int siteId,
        PatchChangeRequestSiteRequest body,
        IValidator<PatchChangeRequestSiteRequest> validator,
        [AsParameters] ChangeServices services
    )
    {
        var (error, accreditation, draft) = await LoadDraftAsync(
            organisationId,
            applicationId,
            services
        );
        if (error is not null)
            return error;
        var requestSite = draft!.Sites.Find(s => s.SiteId == siteId);
        if (requestSite is null)
            return Results.NotFound();

        // An update's locked fields are echoed back from read-only inputs, blank when the ORS has no value, so they
        // are checked against the ORS (PatchUpdateAsync) rather than as new values. RA-935: those it may add aren't.
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        var invalid = requestSite.IsUpdate
            ? UpdateOverseasSiteRules.WithoutLockedOrsFieldErrors(
                validation,
                UpdateOverseasSiteRules.AddableFields(
                    ChangeRequestRules.FindSite(accreditation!, siteId),
                    requestSite,
                    draft.MaterialType
                )
            )
            : validation.ToDictionary();
        if (invalid.Count > 0)
            return Results.ValidationProblem(invalid);

        if (draft.IsFixed(requestSite))
            return Results.Conflict(ItemFixedMessage);
        // RA-676: a withdrawal holds no answers or details; the only thing to do with it is remove it from the request.
        if (requestSite.IsWithdrawal)
            return Results.Conflict("A withdrawal has nothing to change. Remove it from the request instead.");
        if (requestSite.IsUpdate)
            return await PatchUpdateAsync(body, requestSite, draft, accreditation!, services);
        if (body.HasDetails)
            return Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    ["details"] = ["An overseas site's details can't be changed while it is being added."],
                }
            );

        // RA-667: conditions of export are only asked of steel and aluminium; an answer for another material is refused
        // so it can't excuse the site from BES evidence.
        if (body.ConditionsOfExport is not null && !ConditionsOfExportRule.AppliesTo(draft.MaterialType))
            return Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    [ChangeRequestRules.ConditionsOfExport] = [ConditionsOfExportRule.NotApplicableMessage],
                }
            );

        // The ticket locks these fields once the ORS holds a value for them.
        var locked = ChangeRequestRules.LockedFields(
            ChangeRequestRules.FindSite(accreditation!, siteId)
        );
        var lockedErrors = ChangeRequestRules
            .SuppliedFields(
                new ChangeRequestSiteAnswers
                {
                    Country = body.Country,
                    Coordinates = body.Coordinates,
                    OperationCodes = body.OperationCodes,
                    ConditionsOfExport = body.ConditionsOfExport,
                    BaselCodes = body.BaselCodes,
                    RejectedLoadsArrangements = body.RejectedLoadsArrangements,
                }
            )
            .Where(locked.Contains)
            .ToDictionary(
                field => field,
                field => new[]
                {
                    $"{field} is already recorded for this overseas site and cannot be changed.",
                }
            );
        if (lockedErrors.Count > 0)
            return Results.ValidationProblem(lockedErrors);

        var answers = requestSite.Answers;
        answers.Country = body.Country?.Trim() ?? answers.Country;
        answers.Coordinates = body.Coordinates?.Trim() ?? answers.Coordinates;
        answers.OperationCodes = body.OperationCodes ?? answers.OperationCodes;
        answers.ConditionsOfExport = body.ConditionsOfExport ?? answers.ConditionsOfExport;
        answers.BaselCodes = body.BaselCodes is null ? answers.BaselCodes : BaselOecdCodes.Normalise(body.BaselCodes);
        answers.RejectedLoadsArrangements = body.RejectedLoadsArrangements?.Trim() ?? answers.RejectedLoadsArrangements;

        return await SaveAndViewAsync(draft, accreditation!, services);
    }

    // RA-682 AC02: an update changes only the ORS's editable details. A locked field may be sent, because the form
    // shows it as a read-only input, but only with the value the ORS holds. RA-935: an accreditation answer the ORS
    // holds none of may be added, and is kept in the item's answers.
    private static async Task<IResult> PatchUpdateAsync(
        PatchChangeRequestSiteRequest body,
        ChangeRequestSite requestSite,
        AccreditationChangeRequest draft,
        AccreditationApplicationModel accreditation,
        ChangeServices services
    )
    {
        var site = ChangeRequestRules.FindSite(accreditation, requestSite.SiteId);
        if (site is null)
            return Results.NotFound();

        var addable = UpdateOverseasSiteRules.AddableFields(site, requestSite, draft.MaterialType);
        var changedLocked = UpdateOverseasSiteRules.ChangedLockedOrsFields(site, body, addable);
        if (changedLocked.Count > 0)
            return Results.ValidationProblem(changedLocked);

        UpdateOverseasSiteRules.ApplyAddedAnswers(requestSite.Answers, body, addable);

        // SiteName stays the ORS's current name: it is how the item is listed and sent to Case Management, and the
        // new name is in Proposed.
        requestSite.Proposed = UpdateOverseasSiteRules.ApplyDetails(
            requestSite.Proposed ?? OverseasSiteDetails.From(site),
            OverseasSiteDetails.From(body)
        );

        return await SaveAndViewAsync(draft, accreditation, services);
    }

    /// <summary>RA-682 AC04: the draft's update item for an ORS, with the ORS itself.</summary>
    private sealed record UpdateItem(
        AccreditationApplicationModel Accreditation,
        AccreditationChangeRequest Draft,
        ChangeRequestSite Item,
        OverseasSiteModel Site
    );

    // RA-682 AC04: the draft's update item for an ORS, or why there isn't one.
    private static async Task<(IResult? Error, UpdateItem? Update)> LoadUpdateItemAsync(
        string organisationId,
        string applicationId,
        int siteId,
        ChangeServices services
    )
    {
        var (error, accreditation, draft) = await LoadDraftAsync(organisationId, applicationId, services);
        if (error is not null)
            return (error, null);
        var item = draft!.Sites.Find(s => s.SiteId == siteId);
        var site = ChangeRequestRules.FindSite(accreditation!, siteId);
        if (item is null || site is null)
            return (Results.NotFound(), null);
        // RA-667: adding a registered ORS to the accreditation (RA-492) manages its interim sites as an update does.
        if (item.Kind is not (SiteChangeKind.Update or SiteChangeKind.AddToAccreditation))
            return (
                Results.Conflict(
                    "Interim sites can only be changed when adding an overseas site to the accreditation or changing an approved one."
                ),
                null
            );
        if (draft.IsFixed(item))
            return (Results.Conflict(ItemFixedMessage), null);
        return (null, new UpdateItem(accreditation!, draft, item, site));
    }

    private static async Task<IResult> AddInterimSiteChange(
        string organisationId,
        string applicationId,
        int siteId,
        AddInterimSiteRequest body,
        IValidator<AddInterimSiteRequest> validator,
        [AsParameters] ChangeServices services
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());
        var (error, update) = await LoadUpdateItemAsync(
            organisationId,
            applicationId,
            siteId,
            services
        );
        if (error is not null)
            return error;
        var (accreditation, draft, item, _) = update!;

        item.InterimSiteChanges.Add(
            new InterimSiteChange { Action = InterimSiteChangeAction.Add, Proposed = InterimSiteDetails.From(body) }
        );
        return await SaveAndViewAsync(draft, accreditation, services);
    }

    private static async Task<IResult> ChangeInterimSite(
        string organisationId,
        string applicationId,
        int siteId,
        int interimSiteId,
        AddInterimSiteRequest body,
        IValidator<AddInterimSiteRequest> validator,
        [AsParameters] ChangeServices services
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        var invalid = UpdateOverseasSiteRules.WithoutLockedInterimFieldErrors(validation);
        if (invalid.Count > 0)
            return Results.ValidationProblem(invalid);
        var (error, update) = await LoadUpdateItemAsync(
            organisationId,
            applicationId,
            siteId,
            services
        );
        if (error is not null)
            return error;
        var (accreditation, draft, item, site) = update!;
        var interim = UpdateOverseasSiteRules.ActiveInterimSite(site, interimSiteId);
        if (interim is null)
            return Results.NotFound();
        var locked = UpdateOverseasSiteRules.ChangedLockedInterimFields(interim, body);
        if (locked.Count > 0)
            return Results.ValidationProblem(locked);

        UpdateOverseasSiteRules.SetInterimChange(item, interim, InterimSiteDetails.From(body));
        return await SaveAndViewAsync(draft, accreditation, services);
    }

    private static async Task<IResult> RemoveInterimSite(
        string organisationId,
        string applicationId,
        int siteId,
        int interimSiteId,
        [AsParameters] ChangeServices services
    )
    {
        var (error, update) = await LoadUpdateItemAsync(
            organisationId,
            applicationId,
            siteId,
            services
        );
        if (error is not null)
            return error;
        var (accreditation, draft, item, site) = update!;
        var interim = UpdateOverseasSiteRules.ActiveInterimSite(site, interimSiteId);
        if (interim is null)
            return Results.NotFound();

        UpdateOverseasSiteRules.SetInterimRemoval(item, interim);
        return await SaveAndViewAsync(draft, accreditation, services);
    }

    // Drops one interim site change: an added interim site that won't be added after all, or a change or removal
    // that's no longer wanted.
    private static async Task<IResult> UndoInterimSiteChange(
        string organisationId,
        string applicationId,
        int siteId,
        Guid changeId,
        [AsParameters] ChangeServices services
    )
    {
        var (error, update) = await LoadUpdateItemAsync(
            organisationId,
            applicationId,
            siteId,
            services
        );
        if (error is not null)
            return error;
        var (accreditation, draft, item, _) = update!;
        if (item.InterimSiteChanges.RemoveAll(c => c.ChangeId == changeId) == 0)
            return Results.NotFound();
        return await SaveAndViewAsync(draft, accreditation, services);
    }

    private static async Task<IResult> ChangeInterimSiteAddition(
        string organisationId,
        string applicationId,
        int siteId,
        Guid changeId,
        AddInterimSiteRequest body,
        IValidator<AddInterimSiteRequest> validator,
        [AsParameters] ChangeServices services
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());
        var (error, update) = await LoadUpdateItemAsync(
            organisationId,
            applicationId,
            siteId,
            services
        );
        if (error is not null)
            return error;
        var (accreditation, draft, item, _) = update!;
        var addition = item.InterimSiteChanges.Find(c => c.ChangeId == changeId && c.Action == InterimSiteChangeAction.Add);
        if (addition is null)
            return Results.NotFound();

        addition.Proposed = InterimSiteDetails.From(body);
        return await SaveAndViewAsync(draft, accreditation, services);
    }

    private static async Task<IResult> InitiateBesEvidenceUpload(
        string organisationId,
        string applicationId,
        InitiateUploadRequest body,
        [AsParameters] ChangeServices services,
        [AsParameters] UploadServices uploads
    )
    {
        var (error, _, _) = await LoadDraftAsync(organisationId, applicationId, services);
        if (error is not null)
            return error;

        return await AccreditationApplicationEndpoints.StartCdpUploadAsync(
            organisationId,
            applicationId,
            body,
            uploads.CdpConfig.Value.BesEvidenceBucket,
            new(uploads.CdpUploader, uploads.PendingUploads, uploads.AppConfig.Value),
            services.CancellationToken
        );
    }

    private static async Task<IResult> AddBesEvidenceFile(
        string organisationId,
        string applicationId,
        int siteId,
        AddBesEvidenceFileRequest body,
        IValidator<AddBesEvidenceFileRequest> validator,
        [AsParameters] ChangeServices services,
        [AsParameters] UploadServices uploads
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, accreditation, draft) = await LoadDraftAsync(
            organisationId,
            applicationId,
            services
        );
        if (error is not null)
            return error;
        var requestSite = draft!.Sites.Find(s => s.SiteId == siteId);
        if (requestSite is null)
            return Results.NotFound();
        // RA-682 AC02: an update can add new BES evidence (the ORS's own files are untouched), by the same rules as an
        // add, so it is refused for an ORS that needs none.
        // Case Management may hold this site with the files it was sent, and would replay them.
        if (draft.IsFixed(requestSite))
            return Results.Conflict(ItemFixedMessage);
        // RA-676: a withdrawal takes no evidence.
        if (requestSite.IsWithdrawal)
            return Results.UnprocessableEntity("A withdrawal does not take evidence of broadly equivalent standards.");

        // 422, as the other request rules here: an update to a site inside the EU or OECD, or whose conditions
        // of export are met, takes no BES evidence. RA-902: an add to the accreditation takes it for any site,
        // optional where the rule doesn't require it.
        var ors = ChangeRequestRules.FindSite(accreditation!, siteId);
        if (!ChangeRequestRules.BesEvidenceOffered(requestSite)
            && !ChangeRequestRules.IsBesEvidenceRequired(
                ors,
                ChangeRequestRules.Effective(ors, requestSite.Answers),
                draft.MaterialType
            ))
            return Results.UnprocessableEntity(
                "This overseas site does not need evidence of broadly equivalent standards."
            );

        var rejection = await AttachBesEvidenceFileAsync(
            draft,
            requestSite,
            ors,
            DuplicateFilenameGuard.ExistingFilenames(accreditation!),
            body,
            uploads.PendingUploads,
            services.CancellationToken
        );
        if (rejection is not null)
            return rejection;

        return await SaveAndViewAsync(draft, accreditation!, services, created: true);
    }

    /// <summary>
    /// Attaches a scanned upload to the item's BES evidence (unsaved), or returns why not. RA-667: shared with a new
    /// approved ORS, which has no ORS on the accreditation (<paramref name="ors"/> null) yet.
    /// </summary>
    internal static async Task<IResult?> AttachBesEvidenceFileAsync(
        AccreditationChangeRequest draft,
        ChangeRequestSite requestSite,
        OverseasSiteModel? ors,
        IEnumerable<string?> accreditationFilenames,
        AddBesEvidenceFileRequest body,
        IPendingUploadService pendingUploads,
        CancellationToken cancellationToken
    )
    {
        var (uploadError, scannedFile) =
            await AccreditationApplicationEndpoints.TryResolveScannedFileAsync(
                body.FileUploadId,
                pendingUploads,
                cancellationToken
            );
        if (uploadError is not null)
            return uploadError;

        // Same cap as RA-605 on the application, at the same point. 3bb.38: across the files the site already holds
        // on the accreditation and the request's, as a grant adds the request's to the site's.
        var overCap = AccreditationApplicationEndpoints.BesEvidenceFileCapRejection(
            ChangeRequestRules.GrantedBesEvidence(ors, requestSite.BesEvidence)
        );
        if (overCap is not null)
            return overCap;

        // Same rule as RA-571 on the application. 3bb.38: no file on the accreditation application (where a grant
        // puts the request's files) or in the request may share the upload's name.
        var existingFilenames = accreditationFilenames.Concat(
            draft.Sites.SelectMany(s => s.BesEvidence?.BesEvidenceUploads ?? []).Select(f => f.Filename)
        );
        if (DuplicateFilenameGuard.IsDuplicate(scannedFile!.Filename, existingFilenames))
            return AccreditationApplicationEndpoints.DuplicateFilenameRejection();

        requestSite.BesEvidence ??= new BesEvidenceModel();
        requestSite.BesEvidence.BesEvidenceUploads.Add(
            new BesEvidenceFileModel
            {
                FileId = scannedFile!.FileId!,
                Filename = scannedFile.Filename!,
                ContentType = scannedFile.ContentType ?? scannedFile.DetectedContentType,
                ScanStatus = AccreditationApplicationEndpoints.ScanStatusOf(scannedFile).ToString(),
                BesEvidenceValidFromDate = body.BesEvidenceValidFromDate,
                BesEvidenceExpiryDate = body.BesEvidenceExpiryDate,
                S3Key = scannedFile.S3Key!,
                S3Bucket = scannedFile.S3Bucket,
            }
        );

        return null;
    }

    private static async Task<IResult> DeleteBesEvidenceFile(
        string organisationId,
        string applicationId,
        int siteId,
        string fileId,
        [AsParameters] ChangeServices services
    )
    {
        var (error, accreditation, draft) = await LoadDraftAsync(
            organisationId,
            applicationId,
            services
        );
        if (error is not null)
            return error;
        var holder = draft!.Sites.Find(s => s.SiteId == siteId);
        if (holder is not null && draft.IsFixed(holder))
            return Results.Conflict(ItemFixedMessage);
        // Only a file uploaded on this request is removed. RA-682 AC02: an update can't remove one the ORS holds.
        var uploads = holder?.BesEvidence?.BesEvidenceUploads;
        if (uploads is not null && uploads.RemoveAll(f => f.FileId == fileId) > 0)
            return await SaveAndViewAsync(draft, accreditation!, services);
        if (holder is { IsUpdate: true } && HoldsBesEvidenceFile(accreditation!, siteId, fileId))
            return Results.UnprocessableEntity(HeldBesEvidenceMessage);
        return Results.NotFound();
    }

    private static bool HoldsBesEvidenceFile(AccreditationApplicationModel accreditation, int siteId, string fileId) =>
        ChangeRequestRules.FindSite(accreditation, siteId)?.BesEvidence?.BesEvidenceUploads.Exists(f => f.FileId == fileId)
        == true;

    internal const string BesEvidenceMaxFilesKey = "besEvidenceMaxFiles";
    internal const string BesEvidenceDuplicateFilenameKey = "besEvidenceDuplicateFilename";

    private static async Task<IResult> Submit(
        string organisationId,
        string applicationId,
        SubmitRequest body,
        [AsParameters] ChangeServices services,
        [AsParameters] SubmitServices submit,
        IConfiguration configuration,
        TimeProvider clock
    )
    {
        var validation = await submit.Validator.ValidateAsync(body, services.CancellationToken);
        var errors = validation.ToDictionary();
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var (error, accreditation, draft) = await LoadDraftAsync(
            organisationId,
            applicationId,
            services
        );
        if (error is not null)
            return error;

        return await SubmitDraftAsync(
            new DraftSubmission(
                draft!,
                ChangeRequestApplicant.From(accreditation!),
                accreditation!.OverseasSites?.Sites ?? [],
                accreditation.RegistrationId,
                await AccreditationQuestionAppliesAsync(
                    draft!,
                    services.Applications,
                    configuration,
                    clock
                )
            ),
            body,
            services,
            submit
        );
    }
}
