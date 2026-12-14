using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Endpoints;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.CdpUploader.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.Registrations;
using FluentValidation;
using static EprRegisterEnrolBackend.AccreditationChanges.AccreditationChangeEndpoints;
using static EprRegisterEnrolBackend.AccreditationChanges.ChangeRequestEndpointHelpers;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-697 / RA-659: change requests keyed by the registration rather than an accreditation: a registration-only
/// operator's view, the registration's one draft, its new ORSs and its submission. The accreditation-keyed endpoints
/// are <see cref="AccreditationChangeEndpoints"/>.
/// </summary>
public static class RegistrationChangeEndpoints
{
    /// <summary>RA-697: a registration-only operator's change requests, which have no accreditation.</summary>
    internal const string RegistrationRoute =
        "api/v1/accreditation-changes/{organisationId}/registrations/{registrationId}/{materialType}";

    public static void UseRegistrationChangeEndpoints(this IEndpointRouteBuilder app)
    {
        // RA-659: the registration's own draft, which holds registration-only and accreditation items alike.
        var registration = app.MapGroup(RegistrationRoute)
            .RequireAuthorization(policy =>
                policy
                    .AddAuthenticationSchemes(FrontendAuthenticationHandler.SchemeName)
                    .RequireAuthenticatedUser()
            );
        registration.MapGet("", GetForRegistration);
        registration.MapGet("requests/current", GetRegistrationDraft);
        registration.MapPost("requests/current/submit", SubmitForRegistration);
        // RA-659: a new ORS, added to the registration step by step.
        registration.MapPost("requests/current/new-sites", AddNewSite);
        registration.MapPatch("requests/current/new-sites/{itemId:guid}", PatchNewSite);
        registration.MapDelete("requests/current/new-sites/{itemId:guid}", RemoveNewSite);
        // RA-667: a new approved ORS's BES evidence, keyed by its item.
        registration.MapPost("requests/current/new-sites/{itemId:guid}/bes-evidence/initiate", InitiateNewSiteBesUpload);
        registration.MapPost("requests/current/new-sites/{itemId:guid}/bes-evidence/files", AddNewSiteBesFile);
        registration.MapDelete(
            "requests/current/new-sites/{itemId:guid}/bes-evidence/files/{fileId}",
            DeleteNewSiteBesFile
        );
        // RA-667: a new approved ORS's interim sites, keyed by its item. It has none of its own yet, so it only takes
        // adds: added, edited and removed (the draft entry goes). The ORS-keyed routes never find it.
        registration.MapPost("requests/current/new-sites/{itemId:guid}/interim-sites", AddNewSiteInterim);
        registration.MapPatch(
            "requests/current/new-sites/{itemId:guid}/interim-site-changes/{changeId:guid}",
            EditNewSiteInterim
        );
        registration.MapDelete(
            "requests/current/new-sites/{itemId:guid}/interim-site-changes/{changeId:guid}",
            RemoveNewSiteInterim
        );
        // RA-667 task 013: the operator's response to a query on a new ORS, keyed by its item. A new ORS isn't on an
        // accreditation until it is granted, so it is answered here rather than on the accreditation's item routes.
        QueriedItemEndpoints.MapRegistration(registration);
        // RA-683: a registered ORS's details changed, by the ORS's id.
        registration.MapPost("requests/current/site-updates/{siteId:int}", AddSiteUpdate);
        registration.MapPatch("requests/current/site-updates/{siteId:int}", PatchSiteUpdate);
        registration.MapDelete("requests/current/site-updates/{siteId:int}", RemoveSiteUpdate);
    }

    internal sealed record RegistrationServices(
        RegistrationVersionStore Registrations,
        OverseasSiteVersionStore OverseasSites,
        IReExApiAdapter ReEx,
        TimeProvider Clock,
        IConfiguration Configuration,
        ILoggerFactory LoggerFactory
    );

    // The registration route's keys, bound as one [AsParameters] argument so handlers stay under Sonar's
    // 7-parameter limit (S107).
    internal sealed record RegistrationRouteKeys(string OrganisationId, string RegistrationId, string MaterialType);

    // RegistrationServices less its LoggerFactory, for a handler that also binds SubmitServices: [AsParameters]
    // records may not share a member name.
    internal sealed record RegistrationStores(
        RegistrationVersionStore Registrations,
        OverseasSiteVersionStore OverseasSites,
        IReExApiAdapter ReEx,
        TimeProvider Clock,
        IConfiguration Configuration
    );

    /// <summary>RA-659: an Approved registration the organisation holds, with the organisation name ReEx gives it.</summary>
    internal sealed record HeldRegistration(RegistrationEntity Registration, string? OrganisationName);

    // RA-697: the registration's current version. 404 for an unknown registration, another material, or an
    // organisation ReEx says does not hold it; 502/503 if ReEx cannot say; 500 if ReEx's status for it is missing or
    // unrecognised; 409 if it is not Approved.
    private static async Task<(IResult? Error, HeldRegistration? Held)> LoadRegistrationAsync(
        string organisationId,
        string registrationId,
        string materialType,
        RegistrationServices services,
        CancellationToken cancellationToken
    )
    {
        var registration = await services.Registrations.FindCurrentByReExRegistrationIdAsync(
            registrationId,
            cancellationToken
        );
        // By name only: Enum.TryParse would also take a number, which no URL means as a material.
        var materialMatches = string.Equals(
            registration?.Material.ToString(),
            materialType,
            StringComparison.OrdinalIgnoreCase
        );
        if (registration is null || !materialMatches)
            return (Results.NotFound(), null);

        var holder = await services.ReEx.GetRegistrationHolderAsync(
            organisationId,
            registrationId,
            cancellationToken
        );
        // Fails closed: this view leads on to raising change requests, so without ReEx saying the organisation holds
        // the registration there is none.
        if (holder.IsNotFound)
            return (Results.NotFound(), null);
        if (!holder.IsSuccess)
            return (Results.Problem(statusCode: holder.IsUpstreamFailure ? 502 : 503), null);
        // RA-885: ReEx's status, not the domain model's copy, which goes stale when ReEx approves it later. A status
        // ReEx sends that is missing or unrecognised fails (500) rather than fall back to that copy.
        var status = RegistrationStatusSource.Resolve(
            registration,
            holder,
            organisationId,
            services.LoggerFactory.CreateLogger(nameof(RegistrationChangeEndpoints))
        );
        if (!status.IsSuccess)
            return (Results.Problem(statusCode: status.StatusCode), null);
        if (status.Value != RegistrationStatus.Approved)
            return (Results.Conflict("Change requests can only be read for an Approved registration."), null);
        return (null, new HeldRegistration(registration, holder.Value!.Name));
    }

    // RA-697: the registration's Active domain-model ORSs as Registered sites: an exporter's only.
    private static async Task<List<OverseasSiteModel>> RegistrationSitesAsync(
        RegistrationEntity registration,
        RegistrationServices services,
        CancellationToken cancellationToken
    ) =>
        registration.WasteProcessingType == WasteProcessingKind.Exporter
            ? await RegisteredSitesAsync(registration, services, cancellationToken)
            : [];

    // RA-697: the registration with its sites. RA-659: and every request for the organisation, registration and
    // material, whatever accreditation its items belong to and whatever year. The header's year is the backend
    // clock's.
    private static async Task<IResult> GetForRegistration(
        string organisationId,
        string registrationId,
        string materialType,
        IChangeRequestPersistence requestStore,
        IAccreditationApplicationPersistence applications,
        [AsParameters] RegistrationServices services,
        CancellationToken cancellationToken
    )
    {
        var (error, held) = await LoadRegistrationAsync(
            organisationId,
            registrationId,
            materialType,
            services,
            cancellationToken
        );
        if (error is not null)
            return error;
        var registration = held!.Registration;

        var sites = await RegistrationSitesAsync(registration, services, cancellationToken);
        var requests = await requestStore.ListForRegistrationAsync(
            organisationId,
            registrationId,
            registration.Material,
            cancellationToken
        );
        var draft = requests.Find(r => r.Status == ChangeRequestStatus.InProgress);
        var questionApplies =
            draft is not null && await AccreditationQuestionAppliesAsync(draft, applications, services);

        return Results.Ok(
            ChangesView(
                new AccreditationChangesView(
                    organisationId,
                    null,
                    held.OrganisationName,
                    registrationId,
                    registration.Material,
                    CurrentYear.Now(services.Clock, services.Configuration),
                    null,
                    registration.RegistrationNumber,
                    [],
                    null,
                    [],
                    []
                ),
                sites.Select(site => (site, SiteAccreditationStatus.Registered)).ToList(),
                requests,
                questionApplies
            )
        );
    }

    /// <summary>
    /// RA-659: the registration's draft and what it is read against. RA-667 po9.19: and whether its new ORSs are asked
    /// "add it to an existing accreditation?".
    /// </summary>
    internal sealed record RegistrationDraft(
        HeldRegistration Held,
        AccreditationChangeRequest Draft,
        AccreditationApplicationModel? Accreditation,
        IReadOnlyList<OverseasSiteModel> Sites,
        bool AccreditationQuestionApplies
    )
    {
        public ChangeRequestView View() => ChangeRequestRules.ToView(Draft, Sites, AccreditationQuestionApplies);
    }

    // RA-667 po9.19: whether the draft's new ORSs are asked "add it to an existing accreditation?", as the frontend
    // asks it: the registration has the current-year approved accreditation a grant would add one to.
    private static Task<bool> AccreditationQuestionAppliesAsync(
        AccreditationChangeRequest draft,
        IAccreditationApplicationPersistence applications,
        RegistrationServices registrations
    ) =>
        ChangeRequestEndpointHelpers.AccreditationQuestionAppliesAsync(
            draft,
            applications,
            registrations.Configuration,
            registrations.Clock
        );

    // RA-659: the registration's draft. A draft holding accreditation items is read against that accreditation's ORSs,
    // as its item steps are, and needs it still granted; one holding none against the registration's own ORSs.
    private static async Task<(IResult? Error, RegistrationDraft? Loaded)> LoadRegistrationDraftAsync(
        string organisationId,
        string registrationId,
        string materialType,
        RegistrationServices registrations,
        ChangeServices services
    )
    {
        var (error, held) = await LoadRegistrationAsync(
            organisationId,
            registrationId,
            materialType,
            registrations,
            services.CancellationToken
        );
        if (error is not null)
            return (error, null);
        var draft = await services.Requests.GetDraftForRegistrationAsync(
            organisationId,
            registrationId,
            held!.Registration.Material,
            services.CancellationToken
        );
        // RA-659: a draft kept only for its retired ORS ids reads as none.
        if (draft is null || draft.IsEmpty)
            return (Results.NotFound(), null);
        return await ReadDraftAsync(organisationId, held, draft, registrations, services);
    }

    // RA-659: the draft with what it is read against (see LoadRegistrationDraftAsync).
    private static async Task<(IResult? Error, RegistrationDraft? Loaded)> ReadDraftAsync(
        string organisationId,
        HeldRegistration held,
        AccreditationChangeRequest draft,
        RegistrationServices registrations,
        ChangeServices services
    )
    {
        var questionApplies = await AccreditationQuestionAppliesAsync(draft, services.Applications, registrations);
        if (draft.ApplicationId is { } applicationId)
        {
            var (accreditationError, accreditation) = await LoadGrantedExporterAsync(
                organisationId,
                applicationId,
                services
            );
            return accreditationError is not null
                ? (accreditationError, null)
                : (
                    null,
                    new RegistrationDraft(
                        held,
                        draft,
                        accreditation,
                        accreditation!.OverseasSites?.Sites ?? [],
                        questionApplies
                    )
                );
        }
        var sites = await RegistrationSitesAsync(held.Registration, registrations, services.CancellationToken);
        return (null, new RegistrationDraft(held, draft, null, sites, questionApplies));
    }

    // RA-659: the draft's view once a change to it is saved.
    private static async Task<(IResult? Error, ChangeRequestView? View)> DraftViewAsync(
        string organisationId,
        HeldRegistration held,
        AccreditationChangeRequest draft,
        RegistrationServices registrations,
        ChangeServices services
    )
    {
        var (error, loaded) = await ReadDraftAsync(organisationId, held, draft, registrations, services);
        return error is not null ? (error, null) : (null, loaded!.View());
    }

    /// <summary>RA-659: a new ORS just added, and the draft it is in.</summary>
    public sealed record NewOverseasSiteCreatedView(Guid ItemId, ChangeRequestView Request);

    // RA-659: a new ORS has no ORS id until it is submitted, so within its draft it is keyed by a negative site id,
    // which no ORS has.
    private static int NextNewSiteId(AccreditationChangeRequest? draft) =>
        Math.Min(0, draft?.Sites.Select(s => s.SiteId).DefaultIfEmpty(0).Min() ?? 0) - 1;

    // RA-659: starts a new ORS on the registration's draft (starting the draft if there is none) with its name, the
    // journey's first step. Any registered exporter can add one, accredited or not: it belongs to no accreditation, is
    // free, and is not selected.
    private static async Task<IResult> AddNewSite(
        string organisationId,
        string registrationId,
        string materialType,
        NewOverseasSiteRequest body,
        IValidator<NewOverseasSiteRequest> validator,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var errors = (await validator.ValidateAsync(body, services.CancellationToken)).ToDictionary();
        if (body.SiteName is null)
            errors[nameof(NewOverseasSiteRequest.SiteName)] = ["SiteName must not be empty."];
        // RA-667: whether it joins the accreditation is asked after recycling operations, so never when it starts.
        if (body.Selected is not null || body.HasAccreditationAnswers)
            errors[nameof(NewOverseasSiteRequest.Selected)] = [NewOverseasSiteRules.NotSelectedMessage];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var (error, held) = await LoadRegistrationAsync(
            organisationId,
            registrationId,
            materialType,
            registrations,
            services.CancellationToken
        );
        if (error is not null)
            return error;
        var registration = held!.Registration;
        if (registration.WasteProcessingType != WasteProcessingKind.Exporter)
            return Results.Conflict("Overseas sites can only be added to an exporter registration.");

        var draft = await services.Requests.GetDraftForRegistrationAsync(
            organisationId,
            registrationId,
            registration.Material,
            services.CancellationToken
        );
        // RA-767: Case Management replays the request's one submission as it first received it, so nothing can join
        // a request it may already hold.
        if (draft is not null && draft.Sites.Exists(draft.IsFixed))
            return Results.Conflict(SitesFixedMessage);

        var item = new ChangeRequestSite
        {
            ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
            SiteId = NextNewSiteId(draft),
            SiteName = body.SiteName!.Trim(),
            Selected = false,
            CaseManagementMayHold = false,
        };
        NewOverseasSiteRules.Apply(item, body);

        if (draft is null)
        {
            draft = new AccreditationChangeRequest
            {
                OrganisationId = organisationId,
                RegistrationId = registrationId,
                MaterialType = registration.Material,
                // Case Management's references need a year; until an accreditation item joins it is the backend's.
                Year = CurrentYear.Now(registrations.Clock, registrations.Configuration),
                Sites = [item],
            };
            if (!await services.Requests.InsertAsync(draft, services.CancellationToken))
                return Results.Conflict(ConcurrentEditMessage);
        }
        else
        {
            draft.Sites.Add(item);
            if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
                return Results.Conflict(ConcurrentEditMessage);
        }

        var (viewError, view) = await DraftViewAsync(organisationId, held, draft, registrations, services);
        return viewError ?? Results.Created(string.Empty, new NewOverseasSiteCreatedView(item.ItemId, view!));
    }

    /// <summary>
    /// RA-667 task 013: the new ORS item with this id in any of the registration's requests (a queried one sits in a
    /// submitted request, not the draft), with what its request is read against. 404 for an unknown item or one that
    /// isn't a new ORS, whose queries are answered on the accreditation's item routes.
    /// </summary>
    internal static async Task<(IResult? Error, RegistrationDraft? Loaded, ChangeRequestSite? Item)> LoadNewSiteItemAsync(
        RegistrationRouteKeys route,
        Guid itemId,
        RegistrationServices registrations,
        ChangeServices services,
        bool includeRegisteredUpdate = false
    )
    {
        var (error, held) = await LoadRegistrationAsync(
            route.OrganisationId,
            route.RegistrationId,
            route.MaterialType,
            registrations,
            services.CancellationToken
        );
        if (error is not null)
            return (error, null, null);
        var requests = await services.Requests.ListForRegistrationAsync(
            route.OrganisationId,
            route.RegistrationId,
            held!.Registration.Material,
            services.CancellationToken
        );
        // RA-856: a registered ORS's update is answered on the registration's routes too (it is on no accreditation).
        var request = requests.Find(r =>
            r.Sites.Exists(s => s.ItemId == itemId && (s.IsNewSite || (includeRegisteredUpdate && s.IsRegisteredUpdate)))
        );
        if (request is null)
            return (Results.NotFound(), null, null);
        var (readError, loaded) = await ReadDraftAsync(route.OrganisationId, held, request, registrations, services);
        return readError is not null
            ? (readError, null, null)
            : (null, loaded, request.Sites.Find(s => s.ItemId == itemId));
    }

    // RA-659: the draft's new ORS with this item id, or why it can't be changed.
    private static async Task<(IResult? Error, RegistrationDraft? Loaded, ChangeRequestSite? Item)> LoadNewSiteAsync(
        string organisationId,
        string registrationId,
        string materialType,
        Guid itemId,
        RegistrationServices registrations,
        ChangeServices services
    )
    {
        var (error, loaded) = await LoadRegistrationDraftAsync(
            organisationId,
            registrationId,
            materialType,
            registrations,
            services
        );
        if (error is not null)
            return (error, null, null);
        var item = loaded!.Draft.Sites.Find(s => s.ItemId == itemId && s.IsNewSite);
        if (item is null)
            return (Results.NotFound(), null, null);
        return (null, loaded, item);
    }

    private static async Task<IResult> PatchNewSite(
        [AsParameters] RegistrationRouteKeys route,
        Guid itemId,
        NewOverseasSiteRequest body,
        IValidator<NewOverseasSiteRequest> validator,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var errors = (await validator.ValidateAsync(body, services.CancellationToken)).ToDictionary();
        // RA-667: as RA-492, conditions of export are only answered for steel and aluminium.
        if (
            body.ConditionsOfExport is not null
            && Enum.TryParse<MaterialType>(route.MaterialType, ignoreCase: true, out var material)
            && !ConditionsOfExportRule.AppliesTo(material)
        )
            errors[ChangeRequestRules.ConditionsOfExport] = [ConditionsOfExportRule.NotApplicableMessage];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var (error, loaded, item) = await LoadNewSiteAsync(
            route.OrganisationId,
            route.RegistrationId,
            route.MaterialType,
            itemId,
            registrations,
            services
        );
        if (error is not null)
            return error;
        var draft = loaded!.Draft;
        if (draft.IsFixed(item!))
            return Results.Conflict(ItemFixedMessage);

        // RA-667: a new ORS can only join the registration's current-year approved accreditation (the one its grant
        // would add it to), and only a site joining it takes accreditation answers.
        // RA-667: a selected new ORS belongs to that accreditation, as an add does: the item carries its id (what Case
        // Management is sent) and the draft holds it, so the request is sent with the accreditation as its applicant.
        if (body.Selected == true)
        {
            var accreditation = await CurrentAccreditationAsync(draft, registrations, services);
            if (accreditation is null)
                return Results.Conflict(NewOverseasSiteRules.NoAccreditationMessage);
            if (
                !draft.TryHoldAccreditation(
                    accreditation.ApplicationId!,
                    accreditation.AccreditationReference,
                    accreditation.Year
                )
            )
                return Results.Conflict(NewOverseasSiteRules.NoAccreditationMessage);
            item!.AccreditationApplicationId = accreditation.ApplicationId;
        }
        if (body.HasAccreditationAnswers && (body.Selected ?? item!.Selected) != true)
            return Results.UnprocessableEntity(NewOverseasSiteRules.NotSelectedMessage);

        NewOverseasSiteRules.Apply(item!, body);
        if (!NewOverseasSiteRules.IsSelected(item!))
        {
            item!.AccreditationApplicationId = null;
            draft.ReleaseAccreditationIfUnused();
        }
        if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);
        return Results.Ok(loaded.View());
    }

    // RA-667: the registration's current-year Approved accreditation, as a new ORS's grant resolves it.
    private static Task<AccreditationApplicationModel?> CurrentAccreditationAsync(
        AccreditationChangeRequest draft,
        RegistrationServices registrations,
        ChangeServices services
    ) =>
        ChangeRequestNewSiteGrant.AccreditationAsync(
            services.Applications,
            registrations.Configuration,
            registrations.Clock,
            draft,
            registrations.Clock.GetUtcNow().UtcDateTime,
            null
        );

    // RA-667: a new approved ORS's BES upload: started for the draft's new ORS. The CDP status URL is keyed by the
    // registration, as the new ORS has no accreditation application of its own yet.
    private static async Task<IResult> InitiateNewSiteBesUpload(
        [AsParameters] RegistrationRouteKeys route,
        Guid itemId,
        InitiateUploadRequest body,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services,
        [AsParameters] UploadServices uploads
    )
    {
        var (error, _, _) = await LoadNewSiteAsync(
            route.OrganisationId,
            route.RegistrationId,
            route.MaterialType,
            itemId,
            registrations,
            services
        );
        if (error is not null)
            return error;
        return await AccreditationApplicationEndpoints.StartCdpUploadAsync(
            route.OrganisationId,
            route.RegistrationId,
            body,
            uploads.CdpConfig.Value.BesEvidenceBucket,
            new(uploads.CdpUploader, uploads.PendingUploads, uploads.AppConfig.Value),
            services.CancellationToken
        );
    }

    internal sealed record NewSiteBesServices(IValidator<AddBesEvidenceFileRequest> Validator);

    // RA-667: attaches a scanned file to a new approved ORS (RA-902: whether or not its site needs BES evidence), by the same rules as an add
    // to the accreditation: the file cap, and no filename shared with the accreditation it joins or the draft.
    private static async Task<IResult> AddNewSiteBesFile(
        [AsParameters] RegistrationRouteKeys route,
        Guid itemId,
        AddBesEvidenceFileRequest body,
        [AsParameters] NewSiteBesServices besServices,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services,
        [AsParameters] UploadServices uploads
    )
    {
        var validation = await besServices.Validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, loaded, item) = await LoadNewSiteAsync(
            route.OrganisationId,
            route.RegistrationId,
            route.MaterialType,
            itemId,
            registrations,
            services
        );
        if (error is not null)
            return error;
        var draft = loaded!.Draft;
        if (draft.IsFixed(item!))
            return Results.Conflict(ItemFixedMessage);
        // RA-902: a new ORS answered Yes takes BES evidence whether or not the rule requires it.
        if (
            !ChangeRequestRules.BesEvidenceOffered(item!)
            && !NewOverseasSiteRules.IsBesEvidenceRequired(item!, draft.MaterialType)
        )
            return Results.UnprocessableEntity(
                "This overseas site does not need evidence of broadly equivalent standards."
            );

        var accreditation = await CurrentAccreditationAsync(draft, registrations, services);
        var rejection = await AttachBesEvidenceFileAsync(
            draft,
            item!,
            null,
            accreditation is null ? [] : DuplicateFilenameGuard.ExistingFilenames(accreditation),
            body,
            uploads.PendingUploads,
            services.CancellationToken
        );
        if (rejection is not null)
            return rejection;
        if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);
        return Results.Created(string.Empty, loaded.View());
    }

    private static async Task<IResult> DeleteNewSiteBesFile(
        [AsParameters] RegistrationRouteKeys route,
        Guid itemId,
        string fileId,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var (error, loaded, item) = await LoadNewSiteAsync(
            route.OrganisationId,
            route.RegistrationId,
            route.MaterialType,
            itemId,
            registrations,
            services
        );
        if (error is not null)
            return error;
        var draft = loaded!.Draft;
        if (draft.IsFixed(item!))
            return Results.Conflict(ItemFixedMessage);
        if (item!.BesEvidence?.BesEvidenceUploads.RemoveAll(f => f.FileId == fileId) is not > 0)
            return Results.NotFound();
        if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);
        return Results.Ok(loaded.View());
    }

    // RA-667: the draft's new approved ORS for an interim site change, or why its interim sites can't be changed: only a
    // site joining the accreditation has interim sites.
    private static async Task<(IResult? Error, RegistrationDraft? Loaded, ChangeRequestSite? Item)> LoadNewSiteForInterimAsync(
        RegistrationRouteKeys route,
        Guid itemId,
        RegistrationServices registrations,
        ChangeServices services
    )
    {
        var (error, loaded, item) = await LoadNewSiteAsync(
            route.OrganisationId,
            route.RegistrationId,
            route.MaterialType,
            itemId,
            registrations,
            services
        );
        if (error is not null)
            return (error, null, null);
        if (loaded!.Draft.IsFixed(item!))
            return (Results.Conflict(ItemFixedMessage), null, null);
        if (!NewOverseasSiteRules.IsSelected(item!))
            return (Results.UnprocessableEntity(NewOverseasSiteRules.NotSelectedInterimMessage), null, null);
        return (null, loaded, item);
    }

    private static async Task<IResult> SaveNewSiteAsync(RegistrationDraft loaded, ChangeServices services) =>
        await services.Requests.UpdateAsync(loaded.Draft, services.CancellationToken)
            ? Results.Ok(loaded.View())
            : Results.Conflict(ConcurrentEditMessage);

    private static async Task<IResult> AddNewSiteInterim(
        [AsParameters] RegistrationRouteKeys route,
        Guid itemId,
        AddInterimSiteRequest body,
        IValidator<AddInterimSiteRequest> validator,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());
        var (error, loaded, item) = await LoadNewSiteForInterimAsync(route, itemId, registrations, services);
        if (error is not null)
            return error;

        item!.InterimSiteChanges.Add(
            new InterimSiteChange { Action = InterimSiteChangeAction.Add, Proposed = InterimSiteDetails.From(body) }
        );
        return await SaveNewSiteAsync(loaded!, services);
    }

    private static async Task<IResult> EditNewSiteInterim(
        [AsParameters] RegistrationRouteKeys route,
        Guid itemId,
        Guid changeId,
        AddInterimSiteRequest body,
        IValidator<AddInterimSiteRequest> validator,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());
        var (error, loaded, item) = await LoadNewSiteForInterimAsync(route, itemId, registrations, services);
        if (error is not null)
            return error;
        var addition = item!.InterimSiteChanges.Find(c =>
            c.ChangeId == changeId && c.Action == InterimSiteChangeAction.Add
        );
        if (addition is null)
            return Results.NotFound();

        addition.Proposed = InterimSiteDetails.From(body);
        return await SaveNewSiteAsync(loaded!, services);
    }

    // A removed interim site was never approved, so its draft entry goes.
    private static async Task<IResult> RemoveNewSiteInterim(
        [AsParameters] RegistrationRouteKeys route,
        Guid itemId,
        Guid changeId,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var (error, loaded, item) = await LoadNewSiteForInterimAsync(route, itemId, registrations, services);
        if (error is not null)
            return error;
        if (item!.InterimSiteChanges.RemoveAll(c => c.ChangeId == changeId && c.Action == InterimSiteChangeAction.Add) == 0)
            return Results.NotFound();
        return await SaveNewSiteAsync(loaded!, services);
    }

    private static async Task<IResult> RemoveNewSite(
        string organisationId,
        string registrationId,
        string materialType,
        Guid itemId,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var (error, loaded, item) = await LoadNewSiteAsync(
            organisationId,
            registrationId,
            materialType,
            itemId,
            registrations,
            services
        );
        if (error is not null)
            return error;
        var draft = loaded!.Draft;
        if (draft.IsFixed(item!))
            return Results.Conflict(SitesFixedMessage);

        // RA-659: a new ORS removed after a failed submit gave it an ORS id keeps that id used up, on the draft.
        if (draft.RemoveSite(item!))
            return await services.Requests.DeleteDraftAsync(draft, services.CancellationToken)
                ? Results.NoContent()
                : Results.Conflict(ConcurrentEditMessage);

        // RA-667: a removed new approved ORS may have been the last item of the draft's accreditation.
        draft.ReleaseAccreditationIfUnused();
        if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);
        // RA-659: emptied but kept for its retired ORS ids, it reads as no draft, as if it had been deleted.
        return draft.IsEmpty ? Results.NoContent() : Results.Ok(loaded.View());
    }

    // RA-683: the draft with the update in it, started if there was none; null when another edit got there first.
    private static async Task<AccreditationChangeRequest?> SaveStartedUpdateAsync(
        AccreditationChangeRequest? draft,
        ChangeRequestSite item,
        RegistrationRouteKeys route,
        MaterialType material,
        RegistrationServices registrations,
        ChangeServices services
    )
    {
        if (draft is not null)
        {
            draft.Sites.Add(item);
            return await services.Requests.UpdateAsync(draft, services.CancellationToken) ? draft : null;
        }
        draft = new AccreditationChangeRequest
        {
            OrganisationId = route.OrganisationId,
            RegistrationId = route.RegistrationId,
            MaterialType = material,
            Year = CurrentYear.Now(registrations.Clock, registrations.Configuration),
            Sites = [item],
        };
        return await services.Requests.InsertAsync(draft, services.CancellationToken) ? draft : null;
    }

    // RA-683: a registered ORS's update, unchanged so far. Never sent, so Case Management can't hold it, whatever the
    // draft's earlier attempts left.
    private static ChangeRequestSite RegisteredUpdateItem(OverseasSiteModel site)
    {
        var details = OverseasSiteDetails.FromRegistered(site);
        return new ChangeRequestSite
        {
            ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
            SiteId = site.SiteId,
            OrsId = site.OrsId,
            SiteName = site.SiteName,
            Previous = details,
            Proposed = details,
            Selected = false,
            CaseManagementMayHold = false,
        };
    }

    // RA-683: starts a change to a registered ORS's details on the registration's draft (starting the draft if there is
    // none). Free, not on any accreditation, and never selected. Starting it again returns the draft as it is.
    private static async Task<IResult> AddSiteUpdate(
        [AsParameters] RegistrationRouteKeys route,
        int siteId,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var (organisationId, registrationId, materialType) = route;
        var (error, held) = await LoadRegistrationAsync(
            organisationId,
            registrationId,
            materialType,
            registrations,
            services.CancellationToken
        );
        if (error is not null)
            return error;
        var registration = held!.Registration;
        if (registration.WasteProcessingType != WasteProcessingKind.Exporter)
            return Results.Conflict("Overseas sites can only be changed on an exporter registration.");

        var sites = await RegistrationSitesAsync(registration, registrations, services.CancellationToken);
        var site = sites.Find(s => s.SiteId == siteId);
        if (site is null)
            return Results.NotFound();
        if (ChangeRequestRules.IsWithdrawn(site))
            return Results.Conflict("A withdrawn overseas site's details can't be changed.");

        var requests = await services.Requests.ListForRegistrationAsync(
            organisationId,
            registrationId,
            registration.Material,
            services.CancellationToken
        );
        if (HeldElsewhere(site, requests) is { } heldElsewhere)
            return heldElsewhere;

        var draft = requests.FirstOrDefault(r => r.Status == ChangeRequestStatus.InProgress);
        if (draft?.Sites.Find(s => ChangeRequestRules.IsForSite(s, site)) is { } inDraft)
        {
            if (!inDraft.IsRegisteredUpdate)
                return Results.Conflict("This overseas site is already in the draft change request with a different change.");
            var (viewError, existing) = await DraftViewAsync(organisationId, held, draft, registrations, services);
            return viewError ?? Results.Ok(existing);
        }
        if (draft is not null && draft.Sites.Exists(draft.IsFixed))
            return Results.Conflict(SitesFixedMessage);

        var item = RegisteredUpdateItem(site);

        draft = await SaveStartedUpdateAsync(draft, item, route, registration.Material, registrations, services);
        if (draft is null)
            return Results.Conflict(ConcurrentEditMessage);

        var (error2, view) = await DraftViewAsync(organisationId, held, draft, registrations, services);
        return error2 ?? Results.Created(string.Empty, view);
    }

    // RA-683: the draft's registered ORS update for this ORS, or why it can't be changed.
    private static async Task<(IResult? Error, RegistrationDraft? Loaded, ChangeRequestSite? Item)> LoadSiteUpdateAsync(
        RegistrationRouteKeys route,
        int siteId,
        RegistrationServices registrations,
        ChangeServices services
    )
    {
        var (error, loaded) = await LoadRegistrationDraftAsync(
            route.OrganisationId,
            route.RegistrationId,
            route.MaterialType,
            registrations,
            services
        );
        if (error is not null)
            return (error, null, null);
        var item = loaded!.Draft.Sites.Find(s => s.SiteId == siteId && s.IsRegisteredUpdate);
        return item is null ? (Results.NotFound(), null, null) : (null, loaded, item);
    }

    // RA-683: both are set when the update starts, so with neither there is nothing to apply the change to.
    private static IResult BrokenSiteUpdate(
        ILoggerFactory loggerFactory,
        AccreditationChangeRequest draft,
        ChangeRequestSite item
    )
    {
        loggerFactory
            .CreateLogger(nameof(RegistrationChangeEndpoints))
            .LogError(
                "Registered ORS update has no stored details. ChangeRequestId={ChangeRequestId} ItemId={ItemId}",
                draft.RequestId,
                item.ItemId
            );
        return Results.Problem(
            "This overseas site update can't be changed. Remove it and start it again.",
            statusCode: StatusCodes.Status500InternalServerError
        );
    }

    private static async Task<IResult> PatchSiteUpdate(
        [AsParameters] RegistrationRouteKeys route,
        int siteId,
        NewOverseasSiteRequest body,
        IValidator<NewOverseasSiteRequest> validator,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, loaded, item) = await LoadSiteUpdateAsync(route, siteId, registrations, services);
        if (error is not null)
            return error;
        var draft = loaded!.Draft;
        if (draft.IsFixed(item!))
            return Results.Conflict(ItemFixedMessage);

        if ((item!.Proposed ?? item.Previous) is not { } current)
            return BrokenSiteUpdate(registrations.LoggerFactory, draft, item);
        item.Proposed = UpdateOverseasSiteRules.ApplyRegisteredDetails(current, body);
        if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);
        return Results.Ok(ChangeRequestRules.ToView(draft, loaded.Sites));
    }

    private static async Task<IResult> RemoveSiteUpdate(
        [AsParameters] RegistrationRouteKeys route,
        int siteId,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var (error, loaded, item) = await LoadSiteUpdateAsync(route, siteId, registrations, services);
        if (error is not null)
            return error;
        var draft = loaded!.Draft;
        if (draft.IsFixed(item!))
            return Results.Conflict(SitesFixedMessage);

        if (draft.RemoveSite(item!))
            return await services.Requests.DeleteDraftAsync(draft, services.CancellationToken)
                ? Results.NoContent()
                : Results.Conflict(ConcurrentEditMessage);
        draft.ReleaseAccreditationIfUnused();
        if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);
        return draft.IsEmpty ? Results.NoContent() : Results.Ok(ChangeRequestRules.ToView(draft, loaded.Sites));
    }

    private static async Task<IResult> GetRegistrationDraft(
        string organisationId,
        string registrationId,
        string materialType,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var (error, loaded) = await LoadRegistrationDraftAsync(
            organisationId,
            registrationId,
            materialType,
            registrations,
            services
        );
        return error ?? Results.Ok(loaded!.View());
    }

    // RA-659: submits the registration's draft with the declaration, as the accreditation's Submit does. The applicant
    // Case Management is sent is the draft's accreditation, or the registration when it holds none.
    private static async Task<IResult> SubmitForRegistration(
        [AsParameters] RegistrationRouteKeys route,
        SubmitRequest body,
        [AsParameters] RegistrationStores stores,
        [AsParameters] ChangeServices services,
        [AsParameters] SubmitServices submit
    )
    {
        var (organisationId, registrationId, materialType) = route;
        // Built here, not bound: [AsParameters] records may not share a member name (LoggerFactory).
        var registrations = new RegistrationServices(
            stores.Registrations,
            stores.OverseasSites,
            stores.ReEx,
            stores.Clock,
            stores.Configuration,
            submit.LoggerFactory
        );
        var validation = await submit.Validator.ValidateAsync(body, services.CancellationToken);
        var errors = validation.ToDictionary();
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var (error, loaded) = await LoadRegistrationDraftAsync(
            organisationId,
            registrationId,
            materialType,
            registrations,
            services
        );
        if (error is not null)
            return error;
        var (held, draft, accreditation, sites, questionApplies) = loaded!;
        var applicant = accreditation is not null
            ? ChangeRequestApplicant.From(accreditation)
            : ChangeRequestApplicant.FromRegistration(held.Registration, held.OrganisationName, organisationId);
        return await SubmitDraftAsync(
            new DraftSubmission(draft, applicant, sites, registrationId, questionApplies),
            body,
            services,
            submit
        );
    }

    // RA-697: the registration's Active ORSs as sites. One without a numeric ORS id cannot be keyed and is left out,
    // with a warning so the gap is seen: the count and registration only, nothing about the sites.
    private static async Task<List<OverseasSiteModel>> RegisteredSitesAsync(
        RegistrationEntity registration,
        RegistrationServices services,
        CancellationToken cancellationToken
    )
    {
        var overseasSites = await services.OverseasSites.FindActiveByRegistrationAsync(
            registration.EntityId,
            cancellationToken
        );
        var sites = RegisteredSiteMapper.ToSites(overseasSites);
        if (sites.Count < overseasSites.Count)
            services
                .LoggerFactory.CreateLogger(typeof(AccreditationChangeEndpoints))
                .LogWarning(
                    "Left {Count} Active ORS without a numeric ORS id out of registration {RegistrationId}'s sites",
                    overseasSites.Count - sites.Count,
                    registration.ReExRegistrationId
                );
        return sites;
    }
}
