using System.Net;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Endpoints;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.CdpUploader.Config;
using EprRegisterEnrolBackend.CdpUploader.Models;
using EprRegisterEnrolBackend.CdpUploader.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.Registrations;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MongoDB.Bson;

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

    /// <summary>RA-697: a registration-only operator's change requests, which have no accreditation.</summary>
    internal const string RegistrationRoute =
        "api/v1/accreditation-changes/{organisationId}/registrations/{registrationId}/{materialType}";

    internal const string ConcurrentEditMessage =
        "The change request was changed by someone else. Reload it and try again.";

    private const string SitesFixedMessage =
        "This change request has already been sent to the regulator, so these sites can't be added or removed. "
        + "Submit it again instead.";

    // RA-682: Case Management may already hold this item's submission and would replay it, ignoring any change.
    private const string ItemFixedMessage =
        "This change has already been sent to the regulator, so it can't be changed. Submit the request again instead.";

    // RA-682 AC02: an update can add BES evidence but not amend what the ORS already holds.
    private const string HeldBesEvidenceMessage =
        "Evidence of broadly equivalent standards that the approved overseas site already holds can't be removed.";

    // RA-659: the registration's one draft already holds another accreditation's items (last year's, say).
    private const string OtherAccreditationsDraftMessage =
        "The registration's draft change request is for another accreditation. Submit it, or remove its changes, first.";

    private const string PaymentReferenceField = nameof(SubmitRequest.PaymentReference);
    private const string PaymentReferenceRequiredMessage = "Payment reference is required.";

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
        // RA-682 AC04: an ORS update's interim site changes. Each needs the ORS's update item in the draft.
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
        // RA-659 (user, 2026-12-03): a new ORS's interim sites, as re-accreditation's add-ORS takes them.
        registration.MapPost("requests/current/new-sites/{itemId:guid}/interim-sites", AddNewSiteInterimSite);
        registration.MapPatch(
            "requests/current/new-sites/{itemId:guid}/interim-sites/{changeId:guid}",
            ChangeNewSiteInterimSite
        );
        registration.MapDelete(
            "requests/current/new-sites/{itemId:guid}/interim-sites/{changeId:guid}",
            RemoveNewSiteInterimSite
        );
    }

    internal sealed record RegistrationServices(
        RegistrationVersionStore Registrations,
        OverseasSiteVersionStore OverseasSites,
        IReExApiAdapter ReEx,
        TimeProvider Clock,
        ILoggerFactory LoggerFactory
    );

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

    // Every write adds or changes overseas sites, which only an exporter has.
    internal static async Task<(
        IResult? Error,
        AccreditationApplicationModel? Accreditation
    )> LoadGrantedExporterAsync(string organisationId, string applicationId, ChangeServices services)
    {
        var (error, accreditation) = await LoadGrantedAsync(organisationId, applicationId, services);
        if (error is null && !accreditation!.IsExporter)
            return (
                Results.Conflict(
                    "Overseas sites can only be added in-year to a granted (Approved) exporter accreditation."
                ),
                null
            );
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
        return draft is null || !IsAccreditationsRequest(draft, applicationId)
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

    /// <summary>RA-659: an Approved registration the organisation holds, with the organisation name ReEx gives it.</summary>
    private sealed record HeldRegistration(RegistrationEntity Registration, string? OrganisationName);

    // RA-697: the registration's current version. 404 for an unknown registration, another material, or an
    // organisation ReEx says does not hold it; 502/503 if ReEx cannot say; 409 if it is not Approved.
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

        var holder = await services.ReEx.GetRegistrationHolderNameAsync(
            organisationId,
            registrationId,
            cancellationToken
        );
        // Fails closed, unlike the registration status endpoint: this view leads on to raising change requests, so
        // without ReEx saying the organisation holds the registration there is none.
        if (holder.IsNotFound)
            return (Results.NotFound(), null);
        if (!holder.IsSuccess)
            return (Results.Problem(statusCode: holder.IsUpstreamFailure ? 502 : 503), null);
        if (registration.Status != RegistrationStatus.Approved)
            return (Results.Conflict("Change requests can only be read for an Approved registration."), null);
        return (null, new HeldRegistration(registration, holder.Value));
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

        return Results.Ok(
            ChangesView(
                new AccreditationChangesView(
                    organisationId,
                    null,
                    held.OrganisationName,
                    registrationId,
                    registration.Material,
                    services.Clock.GetUtcNow().Year,
                    null,
                    registration.RegistrationNumber,
                    [],
                    null,
                    [],
                    []
                ),
                sites.Select(site => (site, SiteAccreditationStatus.Registered)).ToList(),
                requests
            )
        );
    }

    /// <summary>RA-659: the registration's draft and what it is read against.</summary>
    private sealed record RegistrationDraft(
        HeldRegistration Held,
        AccreditationChangeRequest Draft,
        AccreditationApplicationModel? Accreditation,
        IReadOnlyList<OverseasSiteModel> Sites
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
        if (draft is null)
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
        if (draft.ApplicationId is { } applicationId)
        {
            var (accreditationError, accreditation) = await LoadGrantedExporterAsync(
                organisationId,
                applicationId,
                services
            );
            return accreditationError is not null
                ? (accreditationError, null)
                : (null, new RegistrationDraft(held, draft, accreditation, accreditation!.OverseasSites?.Sites ?? []));
        }
        var sites = await RegistrationSitesAsync(held.Registration, registrations, services.CancellationToken);
        return (null, new RegistrationDraft(held, draft, null, sites));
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
        return error is not null ? (error, null) : (null, ChangeRequestRules.ToView(draft, loaded!.Sites));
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
                Year = registrations.Clock.GetUtcNow().Year,
                ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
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
        string organisationId,
        string registrationId,
        string materialType,
        Guid itemId,
        NewOverseasSiteRequest body,
        IValidator<NewOverseasSiteRequest> validator,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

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
            return Results.Conflict(ItemFixedMessage);

        NewOverseasSiteRules.Apply(item!, body);
        if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);
        return Results.Ok(ChangeRequestRules.ToView(draft, loaded.Sites));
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

        draft.Sites.Remove(item!);
        if (!draft.Items.Any())
            return await services.Requests.DeleteDraftAsync(draft, services.CancellationToken)
                ? Results.NoContent()
                : Results.Conflict(ConcurrentEditMessage);

        if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);
        return Results.Ok(ChangeRequestRules.ToView(draft, loaded.Sites));
    }

    // RA-659: the draft's new ORS, open to change, for one of its interim site endpoints.
    private static async Task<(IResult? Error, RegistrationDraft? Loaded, ChangeRequestSite? Item)> LoadOpenNewSiteAsync(
        string organisationId,
        string registrationId,
        string materialType,
        Guid itemId,
        RegistrationServices registrations,
        ChangeServices services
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
            return (error, null, null);
        if (loaded!.Draft.IsFixed(item!))
            return (Results.Conflict(ItemFixedMessage), null, null);
        return (null, loaded, item);
    }

    private static async Task<IResult> SaveNewSiteDraftAsync(RegistrationDraft loaded, ChangeServices services) =>
        await services.Requests.UpdateAsync(loaded.Draft, services.CancellationToken)
            ? Results.Ok(ChangeRequestRules.ToView(loaded.Draft, loaded.Sites))
            : Results.Conflict(ConcurrentEditMessage);

    private static async Task<IResult> AddNewSiteInterimSite(
        string organisationId,
        string registrationId,
        string materialType,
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
        var (error, loaded, item) = await LoadOpenNewSiteAsync(
            organisationId,
            registrationId,
            materialType,
            itemId,
            registrations,
            services
        );
        if (error is not null)
            return error;

        item!.InterimSiteChanges.Add(
            new InterimSiteChange { Action = InterimSiteChangeAction.Add, Proposed = InterimSiteDetails.From(body) }
        );
        return await SaveNewSiteDraftAsync(loaded!, services);
    }

    private static async Task<IResult> ChangeNewSiteInterimSite(
        string organisationId,
        string registrationId,
        string materialType,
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
        var (error, loaded, item) = await LoadOpenNewSiteAsync(
            organisationId,
            registrationId,
            materialType,
            itemId,
            registrations,
            services
        );
        if (error is not null)
            return error;
        var addition = item!.InterimSiteChanges.Find(c => c.ChangeId == changeId);
        if (addition is null)
            return Results.NotFound();

        addition.Proposed = InterimSiteDetails.From(body);
        return await SaveNewSiteDraftAsync(loaded!, services);
    }

    private static async Task<IResult> RemoveNewSiteInterimSite(
        string organisationId,
        string registrationId,
        string materialType,
        Guid itemId,
        Guid changeId,
        [AsParameters] RegistrationServices registrations,
        [AsParameters] ChangeServices services
    )
    {
        var (error, loaded, item) = await LoadOpenNewSiteAsync(
            organisationId,
            registrationId,
            materialType,
            itemId,
            registrations,
            services
        );
        if (error is not null)
            return error;
        if (item!.InterimSiteChanges.RemoveAll(c => c.ChangeId == changeId) == 0)
            return Results.NotFound();
        return await SaveNewSiteDraftAsync(loaded!, services);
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
        return error ?? Results.Ok(ChangeRequestRules.ToView(loaded!.Draft, loaded.Sites));
    }

    // RA-659: submits the registration's draft with the declaration, as the accreditation's Submit does. The applicant
    // Case Management is sent is the draft's accreditation, or the registration when it holds none.
    private static async Task<IResult> SubmitForRegistration(
        string organisationId,
        string registrationId,
        string materialType,
        SubmitRequest body,
        RegistrationVersionStore registrationStore,
        OverseasSiteVersionStore overseasSites,
        IReExApiAdapter reEx,
        TimeProvider clock,
        [AsParameters] ChangeServices services,
        [AsParameters] SubmitServices submit
    )
    {
        // Built here, not bound: [AsParameters] records may not share a member name (LoggerFactory).
        var registrations = new RegistrationServices(registrationStore, overseasSites, reEx, clock, submit.LoggerFactory);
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
        var (held, draft, accreditation, sites) = loaded!;
        var applicant = accreditation is not null
            ? ChangeRequestApplicant.From(accreditation)
            : ChangeRequestApplicant.FromRegistration(held.Registration, held.OrganisationName, organisationId);
        var orsIds = new NewOverseasSiteOrsIds.Scope(
            organisationId,
            registrationId,
            accreditation,
            services.Applications,
            services.Requests,
            registrationStore,
            overseasSites
        );
        return await SubmitDraftAsync(draft, applicant, sites, orsIds, body, services, submit);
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

    private static bool HoldsActiveItemFor(AccreditationChangeRequest request, OverseasSiteModel site) =>
        request.Sites.Exists(item => item.Status.IsActive() && ChangeRequestRules.IsForSite(item, site));

    // The header with its sites, active request, requests and pending ORS ids, from the requests (newest first).
    private static AccreditationChangesView ChangesView(
        AccreditationChangesView header,
        List<(OverseasSiteModel Site, SiteAccreditationStatus Status)> sites,
        List<AccreditationChangeRequest> requests
    )
    {
        // RA-697: a site is in flight while a request holds an active item for it (AC09: a Submitted
        // one stays pending); a granted, refused or withdrawn item no longer holds it. Newest first.
        AccreditationChangeRequest? InFlight(OverseasSiteModel site) =>
            requests.Find(r => HoldsActiveItemFor(r, site));

        var orsSites = sites.Select(s => s.Site).ToList();
        // RA-659: the registration's one draft is the active request, on the registration view and on the view of the
        // accreditation it holds items for (or of any, while it holds none). The caller lists only such requests.
        var draft = requests.FirstOrDefault(r => r.Status == ChangeRequestStatus.InProgress);
        return header with
        {
            Sites = sites
                .Select(s =>
                {
                    var pending = InFlight(s.Site);
                    return new AccreditationChangeSiteView(
                        s.Site.SiteId,
                        s.Site.OrsId,
                        s.Status,
                        pending?.RequestId,
                        pending?.Status,
                        ChangeRequestRules.LockedFields(s.Site),
                        s.Site
                    );
                })
                .ToList(),
            ActiveRequest = draft is null ? null : ChangeRequestRules.ToView(draft, orsSites),
            Requests = requests.Select(r => ChangeRequestRules.ToView(r, orsSites)).ToList(),
            PendingOrsIds = requests
                .SelectMany(r => r.Sites)
                .Where(s => s.Status.IsActive())
                .Select(s => s.OrsId)
                .OfType<string>()
                .Distinct()
                .ToList(),
            // RA-698: while any item is queried the operator answers it, and adds and manages no other ORS.
            HasOpenQuery = requests.Exists(r => r.Sites.Exists(s => s.Status == ChangeItemStatus.Queried)),
        };
    }

    // RA-697: only one change per ORS can be active. RA-659: across every request of the registration, whichever
    // accreditation (if any) it holds. The draft is the registration's one, so an ORS in it is not held elsewhere.
    // Null when the site is free.
    private static IResult? HeldElsewhere(OverseasSiteModel site, List<AccreditationChangeRequest> requests) =>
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

        var site = ChangeRequestRules.FindSite(accreditation!, body.SiteId);
        if (SiteStateProblem(site, isUpdate) is { } stateProblem)
            return stateProblem;

        var requests = await ListRegistrationRequestsAsync(organisationId, applicationId, accreditation!, services);
        if (HeldElsewhere(site!, requests) is { } held)
            return held;

        var draft = requests.FirstOrDefault(r => r.Status == ChangeRequestStatus.InProgress);
        // RA-659: a request holds at most one accreditation, and the registration has one draft.
        if (draft is not null && !IsAccreditationsRequest(draft, applicationId))
            return Results.Conflict(OtherAccreditationsDraftMessage);
        // An ORS is in the draft once, so starting its change again returns the draft as it is.
        if (draft is not null && draft.Sites.Exists(s => ChangeRequestRules.IsForSite(s, site!)))
            return Results.Ok(ChangeRequestRules.ToView(draft, accreditation!));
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
            ? null
            : Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    [nameof(AddChangeRequestSiteRequest.ChangeType)] =
                    [
                        $"ChangeType must be {AccreditationChangeRequest.AddOverseasSiteChangeType} or {AccreditationChangeRequest.UpdateOverseasSiteChangeType}.",
                    ],
                }
            );

    // 404 for a site the GET view does not list (unknown, or never registered), so a client
    // cannot tell the two apart; 409 for a listed site that cannot be added in its state.
    private static IResult? SiteStateProblem(OverseasSiteModel? site, bool isUpdate)
    {
        var status = site is null ? null : ChangeRequestRules.AccreditationStatus(site);
        if (status is null)
            return Results.NotFound();
        var accredited = status == SiteAccreditationStatus.Accredited;
        if (!isUpdate && accredited)
            return Results.Conflict("This overseas site is already approved.");
        if (isUpdate && !accredited)
            return Results.Conflict("Only an approved overseas site's details can be changed.");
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
        draft.Sites.RemoveAll(s => s.SiteId == siteId);

        if (!draft.Items.Any())
            return await services.Requests.DeleteDraftAsync(draft, services.CancellationToken)
                ? Results.NoContent()
                : Results.Conflict(ConcurrentEditMessage);

        // RA-659: a draft left with only registration items holds no accreditation, so any accreditation's can join.
        draft.ReleaseAccreditationIfUnused();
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
        // are checked against the ORS (PatchUpdateAsync) rather than as new values.
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        var invalid = requestSite.IsUpdate
            ? UpdateOverseasSiteRules.WithoutLockedOrsFieldErrors(validation)
            : validation.ToDictionary();
        if (invalid.Count > 0)
            return Results.ValidationProblem(invalid);

        if (draft.IsFixed(requestSite))
            return Results.Conflict(ItemFixedMessage);
        if (requestSite.IsUpdate)
            return await PatchUpdateAsync(body, requestSite, draft, accreditation!, services);
        if (body.HasDetails)
            return Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    ["details"] = ["An overseas site's details can't be changed while it is being added."],
                }
            );

        // The ticket locks these four fields once the ORS holds a value for them.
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

        return await SaveAndViewAsync(draft, accreditation!, services);
    }

    // RA-682 AC02: an update changes only the ORS's editable details. A locked field may be sent, because the form
    // shows it as a read-only input, but only with the value the ORS holds.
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

        var changedLocked = UpdateOverseasSiteRules.ChangedLockedOrsFields(site, body);
        if (changedLocked.Count > 0)
            return Results.ValidationProblem(changedLocked);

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
        if (!item.IsUpdate)
            return (
                Results.Conflict("Interim sites can only be changed as part of a change to an approved overseas site."),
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

        // 422, as the other request rules here: a site inside the EU or OECD, or whose conditions
        // of export are met, takes no BES evidence.
        var ors = ChangeRequestRules.FindSite(accreditation!, siteId);
        if (!ChangeRequestRules.IsBesEvidenceRequired(ors, ChangeRequestRules.Effective(ors, requestSite.Answers)))
            return Results.UnprocessableEntity(
                "This overseas site does not need evidence of broadly equivalent standards."
            );

        var (uploadError, scannedFile) =
            await AccreditationApplicationEndpoints.TryResolveScannedFileAsync(
                body.FileUploadId,
                uploads.PendingUploads,
                services.CancellationToken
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
        var existingFilenames = DuplicateFilenameGuard
            .ExistingFilenames(accreditation!)
            .Concat(draft.Sites.SelectMany(s => s.BesEvidence?.BesEvidenceUploads ?? []).Select(f => f.Filename));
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

        return await SaveAndViewAsync(draft, accreditation!, services, created: true);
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

    /// <summary>
    /// 3bb.49: the upload's cap and duplicate filename rules (<see cref="AddBesEvidenceFile"/>) again at Submit, as a
    /// grant cannot refuse: a draft's files may predate 3bb.38's upload checks, or the accreditation's files may have
    /// changed since. Only the files a grant would add count: a request file the site already holds is skipped
    /// (<see cref="ChangeRequestRules.GrantedBesEvidence"/>).
    /// </summary>
    private static IEnumerable<(string Key, string Message)> BesEvidenceProblems(
        AccreditationApplicationModel accreditation,
        AccreditationChangeRequest draft
    )
    {
        var sites = draft
            .Sites.Select(requestSite =>
            {
                var ors = ChangeRequestRules.FindSite(accreditation, requestSite.SiteId);
                var granted = ChangeRequestRules.GrantedBesEvidence(ors, requestSite.BesEvidence);
                // GrantedBesEvidence lists the site's own files first, then the ones a grant adds.
                var heldCount = ors?.BesEvidence?.BesEvidenceUploads.Count ?? 0;
                return (requestSite.SiteId, Granted: granted, Added: granted.BesEvidenceUploads.Skip(heldCount).ToList());
            })
            .ToList();
        var onAccreditation = DuplicateFilenameGuard.ExistingFilenames(accreditation).ToList();
        var added = sites.SelectMany(s => s.Added).ToList();

        foreach (var (siteId, granted, siteAdded) in sites.Where(s => s.Added.Count > 0))
        {
            if (AccreditationApplicationEndpoints.IsOverBesEvidenceFileCap(granted))
                yield return ($"sites[{siteId}].{BesEvidenceMaxFilesKey}", AccreditationApplicationEndpoints.MaxBesEvidenceFilesMessage);

            var clashes = siteAdded.Any(file =>
                DuplicateFilenameGuard.IsDuplicate(
                    file.Filename,
                    onAccreditation.Concat(added.Where(other => other != file).Select(other => other.Filename))
                )
            );
            if (clashes)
                yield return ($"sites[{siteId}].{BesEvidenceDuplicateFilenameKey}", DuplicateFilenameGuard.DuplicateFilenameMessage);
        }
    }

    private static async Task<IResult> Submit(
        string organisationId,
        string applicationId,
        SubmitRequest body,
        RegistrationVersionStore registrationStore,
        OverseasSiteVersionStore overseasSites,
        [AsParameters] ChangeServices services,
        [AsParameters] SubmitServices submit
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
            draft!,
            ChangeRequestApplicant.From(accreditation!),
            accreditation!.OverseasSites?.Sites ?? [],
            new NewOverseasSiteOrsIds.Scope(
                organisationId,
                accreditation.RegistrationId,
                accreditation,
                services.Applications,
                services.Requests,
                registrationStore,
                overseasSites
            ),
            body,
            services,
            submit
        );
    }

    // RA-659: submits a draft, whichever route reached it. Its accreditation items are checked and sent against the
    // applicant's accreditation; a draft holding none is sent with the registration as its applicant.
    private static async Task<IResult> SubmitDraftAsync(
        AccreditationChangeRequest draft,
        ChangeRequestApplicant applicant,
        IReadOnlyList<OverseasSiteModel> orsSites,
        NewOverseasSiteOrsIds.Scope orsIds,
        SubmitRequest body,
        ChangeServices services,
        SubmitServices submit
    )
    {
        // RA-739: the validator is shared with application submit, where the payment reference is optional.
        // Case Management requires it on a charged change request: it is the reference the operator was told to
        // quote. RA-682 AC05: a request that only changes ORS details costs nothing, so has none.
        var chargeableSites = ChangeRequestRules.ChargeableSites(draft);
        if (chargeableSites > 0 && string.IsNullOrWhiteSpace(body.PaymentReference))
            return Results.ValidationProblem(
                new Dictionary<string, string[]> { [PaymentReferenceField] = [PaymentReferenceRequiredMessage] }
            );

        if (applicant.Accreditation is { } accreditation)
            RebaseUpdatesOnCurrent(accreditation, draft);

        var incomplete = IncompleteProblems(applicant.Accreditation, orsSites, draft);
        if (incomplete.Count > 0)
            return Results.ValidationProblem(
                incomplete,
                title: "The change request is incomplete.",
                statusCode: StatusCodes.Status422UnprocessableEntity
            );

        // RA-659: a new ORS gets its ORS id now, before it is saved as Submitted and sent.
        if (await NewOverseasSiteOrsIds.AllocateAsync(draft, orsIds, services.CancellationToken) is { } full)
            return full;

        return await SaveAndSendAsync(draft, applicant, orsSites, body, chargeableSites, services, submit);
    }

    // RA-682 AC07: an update's previous details are the ORS's as it stands now, not when the change was started.
    private static void RebaseUpdatesOnCurrent(
        AccreditationApplicationModel accreditation,
        AccreditationChangeRequest draft
    )
    {
        foreach (var update in draft.Sites.Where(s => s.IsUpdate && !draft.IsFixed(s)))
        {
            if (ChangeRequestRules.FindSite(accreditation, update.SiteId) is { } current)
                UpdateOverseasSiteRules.RebaseOnCurrent(update, current);
        }
    }

    // AC02: nothing is submitted while any site is missing required information. A site Case Management may
    // hold is skipped: it is replayed as first sent, and it can't be changed or removed to put anything right.
    // RA-659: each item is checked against its ORS among orsSites, the accreditation's or the registration's.
    private static Dictionary<string, string[]> IncompleteProblems(
        AccreditationApplicationModel? accreditation,
        IReadOnlyList<OverseasSiteModel> orsSites,
        AccreditationChangeRequest draft
    )
    {
        var incomplete = draft
            .Sites.Where(requestSite => !draft.IsFixed(requestSite))
            .SelectMany(requestSite =>
                ChangeRequestRules
                    .MissingFields(
                        orsSites.FirstOrDefault(site => ChangeRequestRules.IsForSite(requestSite, site)),
                        requestSite,
                        draft.MaterialType
                    )
                    .Select(field =>
                        (
                            Key: $"sites[{requestSite.SiteId}].{field}",
                            Message: ChangeRequestRules.MissingFieldMessages[field]
                        )
                    )
            )
            .ToDictionary(e => e.Key, e => new[] { e.Message });
        if (draft.Sites.Count == 0)
            incomplete["sites"] = ["Add at least one change."];
        // BES evidence is held on the accreditation, so only a draft holding one has any to check.
        if (accreditation is not null)
            foreach (var (key, message) in BesEvidenceProblems(accreditation, draft))
                incomplete[key] = [message];
        return incomplete;
    }

    private static async Task<IResult> SaveAndSendAsync(
        AccreditationChangeRequest draft,
        ChangeRequestApplicant applicant,
        IReadOnlyList<OverseasSiteModel> orsSites,
        SubmitRequest body,
        int chargeableSites,
        ChangeServices services,
        SubmitServices submit
    )
    {
        draft.SubmittedBy = new SubmittedByModel
        {
            FullName = body.FullName,
            JobTitle = body.JobTitle,
            Email = body.Email,
        };
        // RA-682 AC05: a request with nothing to pay keeps no payment reference, whatever the form sent.
        draft.PaymentReference = chargeableSites > 0 ? body.PaymentReference : null;
        draft.SetCharge(ChangeRequestRules.Charge(chargeableSites));
        draft.ChangeType = ChangeRequestRules.RequestChangeType(draft);
        draft.Status = ChangeRequestStatus.Submitted;
        draft.SetItemStatuses(ChangeItemStatus.Submitted);
        draft.SubmittedAt = DateTime.UtcNow;

        // Saved, with its version check, before Case Management hears of it: of two concurrent
        // submits only one gets past here, so a lost race never creates a work item.
        if (!await services.Requests.UpdateAsync(draft, services.CancellationToken))
            return Results.Conflict(ConcurrentEditMessage);

        var logger = submit.LoggerFactory.CreateLogger(typeof(AccreditationChangeEndpoints));
        ChangeRequestSubmissionResult result;
        try
        {
            // The submission's operatorRequestId is the request's id on every attempt, so Case Management can
            // recognise a retry after work items it created but whose response never arrived (a timeout).
            result = await submit.CaseWorking.SubmitChangeRequestAsync(
                draft,
                applicant,
                services.CancellationToken
            );
        }
        catch (Exception ex)
        {
            // Whatever went wrong, the request goes back to InProgress, so its sites are not held
            // by a request the regulator never received. Only Case Management's own failures are
            // a 503; anything else is a defect and goes to the exception handler.
            // A timeout reopens the request too, but ManagementBe may already hold the submission and
            // replays a resubmit on operatorRequestId with the sites it first received. So once it may
            // hold it, the request's sites are fixed: an added site would never get a reference and a
            // removed one would leave its work item behind.
            MarkWhetherCaseManagementMayHold(draft, ex);
            await ReopenAsync(draft, services, logger);
            // A defect, or the caller going away, is rethrown rather than answered as Case Management's failure.
            if (!CaseWorkingSubmissionFailure.IsCaseManagementFailure(ex))
                throw;
            logger.LogError(
                ex,
                "Case Management did not accept change request {RequestId}; it is back InProgress",
                draft.RequestId
            );
            return Results.Problem(
                detail: "The change request could not be sent to the regulator. Try again.",
                statusCode: StatusCodes.Status503ServiceUnavailable
            );
        }

        // RA-739: each site is its own work item with its own reference; the adapter has checked
        // that every submitted site has one.
        draft.SetSubmissionReferences(result.SubmissionReferences);
        foreach (var site in result.Sites)
        {
            var item = draft.Sites.Single(s => s.SiteId == site.SiteId);
            item.CaseManagementReference = site.CaseReference;
            item.CaseManagementWorkItemId = site.WorkItemId;
        }
        // Not cancellable: Case Management holds the work items now, and a Submitted request can't
        // be sent again, so its references must be saved even if the caller has gone. Nothing else
        // writes a Submitted request, so this only fails if the store does.
        if (!await services.Requests.UpdateAsync(draft, CancellationToken.None))
            logger.LogError(
                "Change request {RequestId} was sent to Case Management as {SubmissionReferences} but its references were not saved",
                draft.RequestId,
                string.Join(',', result.SubmissionReferences)
            );
        return Results.Ok(ChangeRequestRules.ToView(draft, orsSites));
    }

    // One submission, so every item shares its fate. A failure that may follow a save holds them; a refusal
    // ManagementBe answered proves it holds nothing; anything else (a defect, nothing configured) sent nothing, so
    // what an earlier attempt left stands.
    private static void MarkWhetherCaseManagementMayHold(AccreditationChangeRequest draft, Exception ex)
    {
        foreach (var item in draft.Sites)
        {
            item.CaseManagementMayHold = CaseWorkingSubmissionFailure.MayHold(ex)
                || (!CaseWorkingSubmissionFailure.ProvesNothingHeld(ex) && draft.IsFixed(item));
        }
        draft.SentToCaseManagement = draft.Sites.Exists(s => s.CaseManagementMayHold == true);
    }

    // Undoes Submit's save after Case Management failed. Not cancellable: the caller may have gone,
    // and the request must not be left Submitted.
    private static async Task ReopenAsync(
        AccreditationChangeRequest draft,
        ChangeServices services,
        ILogger logger
    )
    {
        draft.Status = ChangeRequestStatus.InProgress;
        draft.SetItemStatuses(ChangeItemStatus.InProgress);
        draft.SubmittedAt = null;
        draft.SubmittedBy = null;
        draft.PaymentReference = null;
        draft.ClearCharge();
        draft.SetSubmissionReferences([]);
        foreach (var item in draft.Items)
        {
            item.CaseManagementReference = null;
            item.CaseManagementWorkItemId = null;
        }
        // Fails only if another draft was started for the accreditation in the moment the request
        // was Submitted, which the one-draft rule then refuses.
        if (!await services.Requests.UpdateAsync(draft, CancellationToken.None))
            logger.LogError(
                "Change request {RequestId} could not be reopened after Case Management failed; it stays Submitted without a work item",
                draft.RequestId
            );
    }
}
