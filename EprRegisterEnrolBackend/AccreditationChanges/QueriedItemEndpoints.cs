using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Endpoints;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.CdpUploader.Models;
using FluentValidation;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-698: the regulator's query on an in-year change request item, and the operator's response to it.
/// <para>
/// Case Management raises the query (<see cref="QueryRoute"/>); the item becomes Queried. While it is, and only
/// then, the operator may change that item's editable fields and add BES files through the item-keyed routes
/// below, and answer with <c>resubmit</c>, which tells ManagementBe and moves the item to Updated. A queried item
/// sits in a Submitted request, so none of this uses the draft's <c>requests/current</c> routes, and no other item
/// or ORS of the request can be changed.
/// </para>
/// <para>
/// RA-667 task 013: a new ORS (approved or registered) is queried the same way, but it isn't on an accreditation until
/// it is granted, so its routes are the registration's (<see cref="MapRegistration"/>) and a response changes the
/// item's own answers, which are the new ORS's details. A new registered ORS has no rejected loads, BES evidence or
/// interim sites to answer.
/// </para>
/// </summary>
public static class QueriedItemEndpoints
{
    internal const string QueryRoute = "api/v1/accreditation-changes/case-management/{workItemId}/query";

    private const int MaxAttempts = 3;

    private const string NotQueriedMessage = "This change request item has not been queried, so it cannot be changed.";

    /// <summary>The item-keyed routes, in the accreditation's group.</summary>
    public static void Map(RouteGroupBuilder group)
    {
        group.MapPatch("items/{itemId:guid}/answers", PatchAnswers);
        group.MapPatch("items/{itemId:guid}/interim-sites/{interimSiteId:int}/answers", PatchInterimSiteAnswers);
        // RA-667: an interim site the item adds, by its add change's id.
        group.MapPatch("items/{itemId:guid}/interim-sites/{changeId:guid}/answers", PatchAddedInterimSiteAnswers);
        // RA-856 AC02B: interim sites added and removed in a response; a DELETE by change id undoes what the response did.
        group.MapPost("items/{itemId:guid}/interim-sites", AddInterimSite);
        group.MapDelete("items/{itemId:guid}/interim-sites/{interimSiteId:int}", RemoveInterimSite);
        group.MapDelete("items/{itemId:guid}/interim-sites/{changeId:guid}", RemoveInterimSiteChange);
        group.MapPost("items/{itemId:guid}/bes-evidence/initiate", InitiateBesEvidenceUpload);
        group.MapPost("items/{itemId:guid}/bes-evidence/files", AddBesEvidenceFile);
        group.MapDelete("items/{itemId:guid}/bes-evidence/files/{fileId}", DeleteBesEvidenceFile);
        group.MapPost("items/{itemId:guid}/resubmit", Resubmit);
    }

    /// <summary>
    /// RA-667 task 013: a new ORS's item-keyed routes, in the registration's group: its answers, the interim sites it
    /// adds (by their add change's id), BES evidence and resubmit.
    /// </summary>
    public static void MapRegistration(RouteGroupBuilder registration)
    {
        registration.MapPatch("items/{itemId:guid}/answers", PatchNewSiteAnswers);
        registration.MapPatch("items/{itemId:guid}/interim-sites/{changeId:guid}/answers", PatchNewSiteInterimAnswers);
        registration.MapPost("items/{itemId:guid}/interim-sites", AddNewSiteInterimSite);
        registration.MapDelete("items/{itemId:guid}/interim-sites/{changeId:guid}", RemoveNewSiteInterimSiteChange);
        registration.MapPost("items/{itemId:guid}/bes-evidence/initiate", InitiateNewSiteBesEvidenceUpload);
        registration.MapPost("items/{itemId:guid}/bes-evidence/files", AddNewSiteBesEvidenceFile);
        registration.MapDelete("items/{itemId:guid}/bes-evidence/files/{fileId}", DeleteNewSiteBesEvidenceFile);
        registration.MapPost("items/{itemId:guid}/resubmit", ResubmitNewSite);
    }

    public static void MapCaseManagement(IEndpointRouteBuilder app) =>
        app.MapPost(QueryRoute, QueryFromCaseManagement).RequireCaseManagementCaller();

    /// <summary>
    /// A queried item with what it is read against: its request, the ORS it is for (none for a new ORS, which isn't
    /// on an accreditation yet), the sites its request's view is read against, and the accreditation (if any) whose
    /// BES filenames a new file may not share.
    /// </summary>
    private sealed record QueriedItem(
        AccreditationChangeRequest Request,
        ChangeRequestSite Item,
        OverseasSiteModel? Site,
        IReadOnlyList<OverseasSiteModel> Sites,
        AccreditationApplicationModel? Accreditation
    );

    /// <summary>Loads (and reloads) the queried item a route is for, or why it can't be answered.</summary>
    private delegate Task<(IResult? Error, QueriedItem? Loaded)> QueriedLoader();

    // A queried item of a request the accreditation holds, with the ORS it is for. 404 for an unknown item, 409 when it
    // is not Queried (the only state in which anything on it may change) or its ORS has left the accreditation.
    private static QueriedLoader AccreditationLoader(
        string organisationId,
        string applicationId,
        Guid itemId,
        AccreditationChangeEndpoints.ChangeServices services
    ) =>
        async () =>
        {
            var (error, accreditation) = await AccreditationChangeEndpoints.LoadGrantedExporterAsync(
                organisationId,
                applicationId,
                services
            );
            if (error is not null)
                return (error, null);
            var requests = await services.Requests.ListAsync(organisationId, applicationId, services.CancellationToken);
            var request = requests.Find(r => r.Sites.Exists(s => s.ItemId == itemId));
            var item = request?.Sites.Find(s => s.ItemId == itemId);
            // RA-667: a new ORS is answered on the registration's routes, as RA-856's update of a registered ORS is.
            if (request is null || item is null || item.IsNewSite || item.IsRegisteredUpdate)
                return (Results.NotFound(), null);
            if (item.Status != ChangeItemStatus.Queried || item.Query is null)
                return (Results.Conflict(NotQueriedMessage), null);
            var site = ChangeRequestRules.FindSite(accreditation!, item.SiteId);
            if (site is null)
                return (Results.Conflict("The overseas site is no longer on the accreditation."), null);
            return (null, new QueriedItem(request, item, site, accreditation!.OverseasSites?.Sites ?? [], accreditation));
        };

    // RA-667 task 013: a queried new ORS of the registration; RA-856: or an update of one of its registered ORSs (answered
    // over the ORS it updates). 404 for an unknown item or one that is neither, 409 when it is not Queried.
    private static QueriedLoader RegistrationLoader(
        RegistrationChangeEndpoints.RegistrationRouteKeys route,
        Guid itemId,
        RegistrationChangeEndpoints.RegistrationServices registrations,
        AccreditationChangeEndpoints.ChangeServices services
    ) =>
        async () =>
        {
            var (error, loaded, item) = await RegistrationChangeEndpoints.LoadNewSiteItemAsync(
                route,
                itemId,
                registrations,
                services,
                includeRegisteredUpdate: true
            );
            if (error is not null)
                return (error, null);
            if (item!.Status != ChangeItemStatus.Queried || item.Query is null)
                return (Results.Conflict(NotQueriedMessage), null);
            // A new ORS is on no registration yet; an update's ORS is.
            var site = item.IsRegisteredUpdate ? loaded!.Sites.FirstOrDefault(s => ChangeRequestRules.IsForSite(item, s)) : null;
            return (null, new QueriedItem(loaded!.Draft, item, site, loaded.Sites, loaded.Accreditation));
        };

    // Saves the request with its version check, then returns its view; 409 if someone else saved it first.
    private static async Task<IResult> SaveAndViewAsync(
        QueriedItem queried,
        AccreditationChangeEndpoints.ChangeServices services,
        bool created = false
    )
    {
        if (!await services.Requests.UpdateAsync(queried.Request, services.CancellationToken))
            return Results.Conflict(AccreditationChangeEndpoints.ConcurrentEditMessage);
        var view = ChangeRequestRules.ToView(queried.Request, queried.Sites);
        return created ? Results.Created(string.Empty, view) : Results.Ok(view);
    }

    // RA-667 / RA-856: what a registered-only ORS (new, or an update of one) has none of, so cannot answer: rejected
    // loads, BES evidence and interim sites.
    private const string NotSelectedMessage =
        "An overseas reprocessing site that is only being registered has no accreditation answers to change.";

    private static Task<IResult> PatchAnswers(
        string organisationId,
        string applicationId,
        Guid itemId,
        PatchQueriedSiteRequest body,
        IValidator<PatchQueriedSiteRequest> validator,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => PatchAnswersAsync(AccreditationLoader(organisationId, applicationId, itemId, services), body, validator, services);

    private static Task<IResult> PatchNewSiteAnswers(
        [AsParameters] RegistrationChangeEndpoints.RegistrationRouteKeys route,
        Guid itemId,
        PatchQueriedSiteRequest body,
        IValidator<PatchQueriedSiteRequest> validator,
        [AsParameters] RegistrationChangeEndpoints.RegistrationServices registrations,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => PatchAnswersAsync(RegistrationLoader(route, itemId, registrations, services), body, validator, services);

    private static async Task<IResult> PatchAnswersAsync(
        QueriedLoader load,
        PatchQueriedSiteRequest body,
        IValidator<PatchQueriedSiteRequest> validator,
        AccreditationChangeEndpoints.ChangeServices services
    )
    {
        // The body is checked before the item is found. RA-935: but for the accreditation answers an approved ORS's
        // update may add (QueriedItemRules.AddableOrsFields), which need the item and its ORS.
        var locked = QueriedItemRules.LockedViolations(
            body,
            interim: false,
            addable: QueriedItemRules.AccreditationAnswerFields
        );
        if (locked.Count > 0)
            return Results.ValidationProblem(locked, statusCode: StatusCodes.Status422UnprocessableEntity);
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, queried) = await load();
        if (error is not null)
            return error;
        var item = queried!.Item;

        // RA-935: an accreditation answer is locked unless the item may add it, and held to an add's rules if so.
        var addable = QueriedItemRules.AddableOrsFields(item, queried.Site, queried.Request.MaterialType);
        locked = QueriedItemRules.LockedViolations(body, interim: false, addable: addable);
        if (locked.Count > 0)
            return Results.ValidationProblem(locked, statusCode: StatusCodes.Status422UnprocessableEntity);
        validation = await validator.ValidateAsync(
            new ValidationContext<PatchQueriedSiteRequest>(body)
            {
                RootContextData = { [PatchQueriedSiteRequestValidator.AddableContextKey] = addable },
            },
            services.CancellationToken
        );
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        // RA-667: a new registered ORS has no rejected loads to change; RA-856: nor has an update of a registered ORS.
        if (QueriedItemRules.HasNoAccreditationAnswers(item) && body.RejectedLoadsArrangements is not null)
            return Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    [QueriedItemRules.RejectedLoadsArrangements] = [NotSelectedMessage],
                },
                statusCode: StatusCodes.Status422UnprocessableEntity
            );
        if (item.IsNewSite)
        {
            QueriedItemRules.ApplyToNewSite(item, body);
        }
        else
        {
            // RA-856: an update is answered over what it proposes (the answer is kept beside it, not over it).
            QueriedItemRules.Apply(item.Answers, body, QueriedItemRules.BaseSite(item, queried.Site)!);
            // RA-935: kept in the item's answers, as the update's own are, for its grant to write onto the ORS.
            UpdateOverseasSiteRules.ApplyAddedAnswers(item.Answers, body, addable);
        }
        return await SaveAndViewAsync(queried, services);
    }

    private static Task<IResult> PatchInterimSiteAnswers(
        string organisationId,
        string applicationId,
        Guid itemId,
        int interimSiteId,
        PatchQueriedSiteRequest body,
        IValidator<PatchQueriedSiteRequest> validator,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) =>
        PatchInterimAsync(
            AccreditationLoader(organisationId, applicationId, itemId, services),
            body,
            validator,
            services,
            // RA-667: not one the item removes; one it changes is answered over the details it proposes.
            (item, site) =>
                QueriedItemRules
                    .AnswerableInterimSites(item, site)
                    .Where(s => s.Site.SiteId == interimSiteId)
                    .Select(s => s.Base)
                    .FirstOrDefault() is { } interimBase
                    ? (interimBase, a => a.SiteId == interimSiteId, () => new() { SiteId = interimSiteId }, false)
                    : null
        );

    /// <summary>
    /// RA-667: an answer to an interim site the queried item adds: its name, address and contact, over the details it
    /// was submitted with. Its country and recycling operations stay locked, as an existing interim site's do.
    /// </summary>
    private static Task<IResult> PatchAddedInterimSiteAnswers(
        string organisationId,
        string applicationId,
        Guid itemId,
        Guid changeId,
        PatchQueriedSiteRequest body,
        IValidator<PatchQueriedSiteRequest> validator,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) =>
        PatchInterimAsync(
            AccreditationLoader(organisationId, applicationId, itemId, services),
            body,
            validator,
            services,
            AddedInterimTarget(changeId)
        );

    /// <summary>
    /// RA-667 task 013: an answer to an interim site a new approved ORS adds (a new ORS has no others). A new
    /// registered ORS adds none, so nothing is found to answer.
    /// </summary>
    private static Task<IResult> PatchNewSiteInterimAnswers(
        [AsParameters] RegistrationChangeEndpoints.RegistrationRouteKeys route,
        Guid itemId,
        Guid changeId,
        PatchQueriedSiteRequest body,
        IValidator<PatchQueriedSiteRequest> validator,
        [AsParameters] RegistrationChangeEndpoints.RegistrationServices registrations,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) =>
        PatchInterimAsync(
            RegistrationLoader(route, itemId, registrations, services),
            body,
            validator,
            services,
            AddedInterimTarget(changeId)
        );

    private static InterimTarget AddedInterimTarget(Guid changeId) =>
        (item, _) =>
            QueriedItemRules.AddedInterimSites(item).FirstOrDefault(c => c.ChangeId == changeId) is { } addition
                ? (addition.Proposed!, a => a.ChangeId == changeId, () => new() { ChangeId = changeId }, addition.InQueryResponse)
                : null;

    // The interim site an answer is for: its values before any answer, which answers are its, and a new empty one.
    private delegate (
        IInterimSiteFields Base,
        Predicate<ChangeRequestInterimSiteAnswers> IsFor,
        Func<ChangeRequestInterimSiteAnswers> Create,
        bool AddedInResponse
    )? InterimTarget(ChangeRequestSite item, OverseasSiteModel? site);

    private static async Task<IResult> PatchInterimAsync(
        QueriedLoader load,
        PatchQueriedSiteRequest body,
        IValidator<PatchQueriedSiteRequest> validator,
        AccreditationChangeEndpoints.ChangeServices services,
        InterimTarget target
    )
    {
        var (error, queried) = await load();
        if (error is not null)
            return error;
        var item = queried!.Item;

        // No adding or removing interim sites: only an active one of this ORS that the item does not remove, or one the
        // item adds, can be answered.
        if (target(item, queried.Site) is not var (interimBase, isFor, create, addedInResponse))
            return Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    ["interimSiteId"] =
                    [
                        "This is not an active interim site of the queried overseas site or one the request adds.",
                    ],
                },
                statusCode: StatusCodes.Status422UnprocessableEntity
            );

        var locked = QueriedItemRules.LockedViolations(body, interim: true, interimBase, addedInResponse);
        if (locked.Count > 0)
            return Results.ValidationProblem(locked, statusCode: StatusCodes.Status422UnprocessableEntity);

        // Locked fields are refused first (422). An interim site's fields are required as InterimFields says (its
        // phone is), not as the ORS's are.
        var validation = await validator.ValidateAsync(
            new ValidationContext<PatchQueriedSiteRequest>(body)
            {
                RootContextData = { [PatchQueriedSiteRequestValidator.InterimContextKey] = true },
            },
            services.CancellationToken
        );
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var answers = item.Answers.InterimSites.Find(isFor);
        if (answers is null)
        {
            answers = create();
            item.Answers.InterimSites.Add(answers);
        }
        QueriedItemRules.Apply(answers, body, interimBase);
        // An interim site back at its own values holds no answers.
        item.Answers.InterimSites.RemoveAll(a => isFor(a) && !HasAnswer(a));
        return await SaveAndViewAsync(queried, services);
    }

    private static bool HasAnswer(ChangeRequestInterimSiteAnswers answers) =>
        QueriedItemRules.InterimFields.Any(f => f.Get(answers) is not null);

    private static Task<IResult> AddInterimSite(
        string organisationId,
        string applicationId,
        Guid itemId,
        AddInterimSiteRequest body,
        IValidator<AddInterimSiteRequest> validator,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => AddInterimSiteAsync(AccreditationLoader(organisationId, applicationId, itemId, services), body, validator, services);

    private static Task<IResult> AddNewSiteInterimSite(
        [AsParameters] RegistrationChangeEndpoints.RegistrationRouteKeys route,
        Guid itemId,
        AddInterimSiteRequest body,
        IValidator<AddInterimSiteRequest> validator,
        [AsParameters] RegistrationChangeEndpoints.RegistrationServices registrations,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => AddInterimSiteAsync(RegistrationLoader(route, itemId, registrations, services), body, validator, services);

    private static Task<IResult> RemoveInterimSite(
        string organisationId,
        string applicationId,
        Guid itemId,
        int interimSiteId,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => RemoveInterimSiteAsync(AccreditationLoader(organisationId, applicationId, itemId, services), interimSiteId, services);

    private static Task<IResult> RemoveInterimSiteChange(
        string organisationId,
        string applicationId,
        Guid itemId,
        Guid changeId,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => RemoveInterimSiteChangeAsync(AccreditationLoader(organisationId, applicationId, itemId, services), changeId, services);

    private static Task<IResult> RemoveNewSiteInterimSiteChange(
        [AsParameters] RegistrationChangeEndpoints.RegistrationRouteKeys route,
        Guid itemId,
        Guid changeId,
        [AsParameters] RegistrationChangeEndpoints.RegistrationServices registrations,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => RemoveInterimSiteChangeAsync(RegistrationLoader(route, itemId, registrations, services), changeId, services);

    /// <summary>
    /// RA-856 AC02B: the operator adds an interim site in their response to the query. It is held as the item's own
    /// add (so the grant creates it as it does any the item adds), marked as made in this response. 422 for a
    /// registered-only item, which has no interim sites.
    /// </summary>
    private static async Task<IResult> AddInterimSiteAsync(
        QueriedLoader load,
        AddInterimSiteRequest body,
        IValidator<AddInterimSiteRequest> validator,
        AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, queried) = await load();
        if (error is not null)
            return error;
        if (QueriedItemRules.HasNoAccreditationAnswers(queried!.Item))
            return Results.UnprocessableEntity(NotSelectedMessage);

        queried.Item.InterimSiteChanges.Add(
            new InterimSiteChange
            {
                Action = InterimSiteChangeAction.Add,
                Proposed = InterimSiteDetails.From(body),
                InQueryResponse = true,
            }
        );
        return await SaveAndViewAsync(queried, services, created: true);
    }

    /// <summary>
    /// RA-856 AC02B: the operator removes one of the ORS's interim sites in their response (one the item does not already
    /// remove). 404 for any other.
    /// </summary>
    private static async Task<IResult> RemoveInterimSiteAsync(
        QueriedLoader load,
        int interimSiteId,
        AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var (error, queried) = await load();
        if (error is not null)
            return error;
        if (QueriedItemRules.HasNoAccreditationAnswers(queried!.Item))
            return Results.UnprocessableEntity(NotSelectedMessage);

        var interim = QueriedItemRules
            .AnswerableInterimSites(queried.Item, queried.Site)
            .Select(a => a.Site)
            .FirstOrDefault(s => s.SiteId == interimSiteId);
        if (interim is null)
            return Results.NotFound();

        QueriedItemRules.RemoveInterimSite(queried.Item, interim);
        return await SaveAndViewAsync(queried, services);
    }

    /// <summary>
    /// RA-856 AC02B: by the id of a change, deletes an interim site the operator added in their response, undoes a removal
    /// they made, restores an addition they removed, or removes an addition the item was submitted with. 404 when none.
    /// </summary>
    private static async Task<IResult> RemoveInterimSiteChangeAsync(
        QueriedLoader load,
        Guid changeId,
        AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var (error, queried) = await load();
        if (error is not null)
            return error;
        if (QueriedItemRules.HasNoAccreditationAnswers(queried!.Item))
            return Results.UnprocessableEntity(NotSelectedMessage);

        return QueriedItemRules.RemoveOrUndo(queried.Item, changeId)
            ? await SaveAndViewAsync(queried, services)
            : Results.NotFound();
    }

    private static async Task<IResult> InitiateBesEvidenceUpload(
        string organisationId,
        string applicationId,
        Guid itemId,
        InitiateUploadRequest body,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services,
        [AsParameters] AccreditationChangeEndpoints.UploadServices uploads
    )
    {
        var (error, _) = await AccreditationLoader(organisationId, applicationId, itemId, services)();
        if (error is not null)
            return error;

        return await StartBesUploadAsync(organisationId, applicationId, body, services, uploads);
    }

    // RA-667 task 013: as the draft's new ORS upload, the CDP status URL is keyed by the registration.
    private static async Task<IResult> InitiateNewSiteBesEvidenceUpload(
        [AsParameters] RegistrationChangeEndpoints.RegistrationRouteKeys route,
        Guid itemId,
        InitiateUploadRequest body,
        [AsParameters] RegistrationChangeEndpoints.RegistrationServices registrations,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services,
        [AsParameters] AccreditationChangeEndpoints.UploadServices uploads
    )
    {
        var (error, queried) = await RegistrationLoader(route, itemId, registrations, services)();
        if (error is not null)
            return error;
        if (QueriedItemRules.HasNoAccreditationAnswers(queried!.Item))
            return Results.UnprocessableEntity(NotSelectedMessage);

        return await StartBesUploadAsync(route.OrganisationId, route.RegistrationId, body, services, uploads);
    }

    private static Task<IResult> StartBesUploadAsync(
        string organisationId,
        string scopeId,
        InitiateUploadRequest body,
        AccreditationChangeEndpoints.ChangeServices services,
        AccreditationChangeEndpoints.UploadServices uploads
    ) =>
        AccreditationApplicationEndpoints.StartCdpUploadAsync(
            organisationId,
            scopeId,
            body,
            uploads.CdpConfig.Value.BesEvidenceBucket,
            new(uploads.CdpUploader, uploads.PendingUploads, uploads.AppConfig.Value),
            services.CancellationToken
        );

    private static Task<IResult> AddBesEvidenceFile(
        string organisationId,
        string applicationId,
        Guid itemId,
        AddBesEvidenceFileRequest body,
        IValidator<AddBesEvidenceFileRequest> validator,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services,
        [AsParameters] AccreditationChangeEndpoints.UploadServices uploads
    ) =>
        AddBesEvidenceFileAsync(
            AccreditationLoader(organisationId, applicationId, itemId, services),
            body,
            validator,
            services,
            uploads
        );

    private static Task<IResult> AddNewSiteBesEvidenceFile(
        [AsParameters] RegistrationChangeEndpoints.RegistrationRouteKeys route,
        Guid itemId,
        AddBesEvidenceFileRequest body,
        IValidator<AddBesEvidenceFileRequest> validator,
        [AsParameters] RegistrationChangeEndpoints.RegistrationServices registrations,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services,
        [AsParameters] AccreditationChangeEndpoints.UploadServices uploads
    ) =>
        AddBesEvidenceFileAsync(RegistrationLoader(route, itemId, registrations, services), body, validator, services, uploads);

    private static async Task<IResult> AddBesEvidenceFileAsync(
        QueriedLoader load,
        AddBesEvidenceFileRequest body,
        IValidator<AddBesEvidenceFileRequest> validator,
        AccreditationChangeEndpoints.ChangeServices services,
        AccreditationChangeEndpoints.UploadServices uploads
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, queried) = await load();
        if (error is not null)
            return error;
        var (request, item, site, _, accreditation) = queried!;
        // RA-667: a new registered ORS has no BES evidence.
        if (QueriedItemRules.HasNoAccreditationAnswers(item))
            return Results.UnprocessableEntity(NotSelectedMessage);

        var (uploadError, scannedFile) = await AccreditationApplicationEndpoints.TryResolveScannedFileAsync(
            body.FileUploadId,
            uploads.PendingUploads,
            services.CancellationToken
        );
        if (uploadError is not null)
            return uploadError;

        // The same caps as the draft's upload: across the files the site holds and the item's, and no file in the
        // accreditation (RA-667: the one a new ORS joins) or in this request may share the upload's name.
        var overCap = AccreditationApplicationEndpoints.BesEvidenceFileCapRejection(
            ChangeRequestRules.GrantedBesEvidence(site, item.BesEvidence)
        );
        if (overCap is not null)
            return overCap;
        var existingFilenames = (accreditation is null ? [] : DuplicateFilenameGuard.ExistingFilenames(accreditation))
            .Concat(request.Sites.SelectMany(s => s.BesEvidence?.BesEvidenceUploads ?? []).Select(f => f.Filename));
        if (DuplicateFilenameGuard.IsDuplicate(scannedFile!.Filename, existingFilenames))
            return AccreditationApplicationEndpoints.DuplicateFilenameRejection();

        item.BesEvidence ??= new BesEvidenceModel();
        item.BesEvidence.BesEvidenceUploads.Add(
            new BesEvidenceFileModel
            {
                FileId = scannedFile.FileId!,
                Filename = scannedFile.Filename!,
                ContentType = scannedFile.ContentType ?? scannedFile.DetectedContentType,
                ScanStatus = AccreditationApplicationEndpoints.ScanStatusOf(scannedFile).ToString(),
                BesEvidenceValidFromDate = body.BesEvidenceValidFromDate,
                BesEvidenceExpiryDate = body.BesEvidenceExpiryDate,
                S3Key = scannedFile.S3Key!,
                S3Bucket = scannedFile.S3Bucket,
            }
        );

        return await SaveAndViewAsync(queried, services, created: true);
    }

    private static Task<IResult> DeleteBesEvidenceFile(
        string organisationId,
        string applicationId,
        Guid itemId,
        string fileId,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => DeleteBesEvidenceFileAsync(AccreditationLoader(organisationId, applicationId, itemId, services), fileId, services);

    private static Task<IResult> DeleteNewSiteBesEvidenceFile(
        [AsParameters] RegistrationChangeEndpoints.RegistrationRouteKeys route,
        Guid itemId,
        string fileId,
        [AsParameters] RegistrationChangeEndpoints.RegistrationServices registrations,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => DeleteBesEvidenceFileAsync(RegistrationLoader(route, itemId, registrations, services), fileId, services);

    private static async Task<IResult> DeleteBesEvidenceFileAsync(
        QueriedLoader load,
        string fileId,
        AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var (error, queried) = await load();
        if (error is not null)
            return error;
        var item = queried!.Item;

        // Only a file added in response to the query can be removed.
        if (item.Query!.BesFileIdsAtQuery.Contains(fileId))
            return Results.UnprocessableEntity("A file uploaded before the query cannot be removed.");
        var uploads = item.BesEvidence?.BesEvidenceUploads;
        if (uploads is null || uploads.RemoveAll(f => f.FileId == fileId) == 0)
            return Results.NotFound();

        return await SaveAndViewAsync(queried, services);
    }

    internal sealed record ResubmitServices(
        IValidator<ResubmitItemRequest> Validator,
        ICaseWorkingApiAdapter CaseWorking,
        TimeProvider Clock
    );

    // RA-667 task 013: ResubmitServices less its Clock, which RegistrationServices binds: [AsParameters] records may not
    // share a member name.
    internal sealed record NewSiteResubmitServices(
        IValidator<ResubmitItemRequest> Validator,
        ICaseWorkingApiAdapter CaseWorking
    );

    private static Task<IResult> Resubmit(
        string organisationId,
        string applicationId,
        Guid itemId,
        ResubmitItemRequest body,
        [AsParameters] ResubmitServices resubmit,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) => ResubmitAsync(AccreditationLoader(organisationId, applicationId, itemId, services), body, resubmit, services);

    /// <summary>RA-667 task 013: a new ORS's resubmit. As any query response, it adds no charge.</summary>
    private static Task<IResult> ResubmitNewSite(
        [AsParameters] RegistrationChangeEndpoints.RegistrationRouteKeys route,
        Guid itemId,
        ResubmitItemRequest body,
        [AsParameters] NewSiteResubmitServices resubmit,
        [AsParameters] RegistrationChangeEndpoints.RegistrationServices registrations,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    ) =>
        ResubmitAsync(
            RegistrationLoader(route, itemId, registrations, services),
            body,
            new ResubmitServices(resubmit.Validator, resubmit.CaseWorking, registrations.Clock),
            services
        );

    private static async Task<IResult> ResubmitAsync(
        QueriedLoader load,
        ResubmitItemRequest body,
        ResubmitServices resubmit,
        AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var validation = await resubmit.Validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, queried) = await load();
        if (error is not null)
            return error;
        var (request, item, site, _, _) = queried!;

        var changed = QueriedItemRules.ChangedFields(item);
        var newFiles = QueriedItemRules.NewBesFiles(item);
        var notReady = ResubmitPrecondition(item, site, request.MaterialType, changed, newFiles);
        if (notReady is not null)
            return notReady;

        var now = resubmit.Clock.GetUtcNow().UtcDateTime;
        var response = BuildQueryResponse(now, item, site, changed, newFiles);
        var sent = JsonSerializer.Serialize(response);

        // ManagementBe first, as for an application: the item is Updated only once the regulator's side knows.
        var contact = new QuerySubmitterContactDetails
        {
            FullName = body.FullName,
            Email = body.Email ?? request.SubmittedBy?.Email ?? string.Empty,
            Role = body.JobTitle,
        };
        var result = await resubmit.CaseWorking.ResumeChangeRequestItemFromQueryAsync(
            item,
            contact,
            response,
            services.CancellationToken
        );
        if (!result.IsSuccess)
            return await ResumeFailedAsync(load, result);

        var submission = new QuerySubmission
        {
            SubmittedAt = now,
            FullName = body.FullName,
            JobTitle = body.JobTitle,
            ChangedFields = changed,
            NewBesFileIds = [.. newFiles.Select(f => f.FileId)],
        };

        // ManagementBe now holds this response (it moves the item to Updated once; a replay of the resume is a no-op
        // when identical and is applied and audited, without a transition, when it differs, and the response it applies
        // is cumulative). So a save refused as a concurrent edit is retried on the item as it now stands, so it does not
        // stay Queried while ManagementBe is Updated. If the reload holds an answer or BES file that the response did
        // not carry (a second tab saved first), marking it Updated would record it as sent when case management never
        // received it: that is a 409, and what was sent is recorded on the item (status unchanged, best effort) so the
        // next resubmit also compares against it. That sends an answer a second tab undid (as the ORS's own value).
        // A BES file a second tab deleted after it was sent is sent as removed on that next resubmit (it is recorded
        // here with the rest of what was sent), so case management drops it too.
        var sentAnswers = QueriedItemRules.Clone(item.Answers);
        var sentFileIds = newFiles.ConvertAll(f => f.FileId);
        List<Guid> sentInterimChangeIds =
        [
            .. QueriedItemRules
                .ResponseAdditions(item)
                .Concat(QueriedItemRules.ResponseRemovals(item))
                .Concat(QueriedItemRules.ResponseRemovedAdditions(item))
                .Select(c => c.ChangeId),
        ];
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            queried.Item.Query!.QuerySubmissions.Add(submission);
            queried.Item.Status = ChangeItemStatus.Updated;
            if (await services.Requests.UpdateAsync(queried.Request, services.CancellationToken))
                return Results.Ok(ChangeRequestRules.ToView(queried.Request, queried.Sites));
            if (attempt == MaxAttempts)
                break;

            (error, queried) = await load();
            if (error is not null)
                return error;
            ArgumentNullException.ThrowIfNull(queried);
            if (!MatchesSent(sent, now, queried.Item, queried.Site))
            {
                await RecordSentAsync(load, queried, (sentAnswers, sentFileIds, sentInterimChangeIds), services);
                break;
            }
        }

        return Results.Conflict(AccreditationChangeEndpoints.ConcurrentEditMessage);
    }

    // RA-884: ManagementBe refuses the resume once the regulator's determination is closing the query, and that close is
    // pushed here first: an item no longer Queried here is the loader's not-queried 409.
    private static async Task<IResult> ResumeFailedAsync(QueriedLoader load, ResumeFromQueryResult result)
    {
        if (result.Outcome == ResumeFromQueryOutcome.Refused && (await load()).Error is { } closed)
            return closed;
        return Results.Problem(
            detail: "Your response could not be sent to the regulator. Try again.",
            statusCode: StatusCodes.Status503ServiceUnavailable
        );
    }

    /// <summary>
    /// Records on the reloaded item what case management received, without touching its status, in the same
    /// version-checked write as any other save; reloads and retries a refused write, and gives up quietly (the 409 is
    /// returned either way, and the operator's next resubmit then only compares against the query's answers).
    /// </summary>
    private static async Task RecordSentAsync(
        QueriedLoader load,
        QueriedItem loaded,
        (ChangeRequestSiteAnswers Answers, List<string> FileIds, List<Guid> InterimChangeIds) sent,
        AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var queried = loaded;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            queried.Item.Query!.AnswersSent = sent.Answers;
            queried.Item.Query.BesFileIdsSent = sent.FileIds;
            queried.Item.Query.InterimChangeIdsSent = sent.InterimChangeIds;
            if (await services.Requests.UpdateAsync(queried.Request, services.CancellationToken))
                return;
            var (error, reloaded) = await load();
            if (error is not null)
                return;
            queried = reloaded!;
        }
    }

    /// <summary>The 422 for a resubmit with nothing changed or required BES evidence missing, otherwise null.</summary>
    private static IResult? ResubmitPrecondition(
        ChangeRequestSite item,
        OverseasSiteModel? site,
        MaterialType material,
        IReadOnlyCollection<string> changed,
        List<BesEvidenceFileModel> newFiles
    )
    {
        if (changed.Count == 0 && newFiles.Count == 0 && QueriedItemRules.SentBesFilesRemoved(item).Count == 0)
            return Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    ["changes"] = ["Change at least one field or upload a BES file before you resubmit."],
                },
                title: "Nothing has changed.",
                statusCode: StatusCodes.Status422UnprocessableEntity
            );
        // RA-935: as the update itself can't be submitted without them, the required accreditation answers its
        // approved ORS lacks (QueriedItemRules.AddableOrsFields) have to be added.
        var missingAnswers = item.IsUpdate ? UpdateOverseasSiteRules.MissingAnswers(site, item, material) : [];
        if (missingAnswers.Count > 0)
            return Results.ValidationProblem(
                missingAnswers.ToDictionary(
                    field => field,
                    field => new[] { ChangeRequestRules.MissingFieldMessages[field] }
                ),
                statusCode: StatusCodes.Status422UnprocessableEntity
            );
        // Required BES evidence still has to be in place and scanned clean. RA-667: a new ORS's by its own answers.
        var effective = ChangeRequestRules.Effective(site, item.Answers);
        // RA-682 AC02, RA-856: an update never needs new BES evidence, though a response may add some.
        if (
            !item.IsUpdate
            && ChangeRequestRules.BesEvidenceRequired(site, item, effective, material)
            && !ChangeRequestRules.HasCleanBesEvidence(item.BesEvidence)
        )
            return Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    [ChangeRequestRules.BesEvidence] = [ChangeRequestRules.MissingFieldMessages[ChangeRequestRules.BesEvidence]],
                },
                statusCode: StatusCodes.Status422UnprocessableEntity
            );
        return null;
    }

    /// <summary>Whether the item as reloaded would send the same response as the one ManagementBe already holds.</summary>
    private static bool MatchesSent(string sent, DateTime now, ChangeRequestSite item, OverseasSiteModel? site)
    {
        var changed = QueriedItemRules.ChangedFields(item);
        var response = BuildQueryResponse(now, item, site, changed, QueriedItemRules.NewBesFiles(item));
        return string.Equals(sent, JsonSerializer.Serialize(response), StringComparison.Ordinal);
    }

    private static ChangeRequestQueryResponse BuildQueryResponse(
        DateTime now,
        ChangeRequestSite item,
        OverseasSiteModel? site,
        IReadOnlyCollection<string> changed,
        List<BesEvidenceFileModel> newFiles
    )
    {
        // An answer undone since the query is sent as the ORS's own value, which case management must now hold.
        // RA-667: a new ORS's answers are its details, so a cleared optional one is sent blank.
        var siteChanges = QueriedItemRules
            .OrsFields.Where(f => changed.Contains(f.Key))
            .ToDictionary(
                f => f.Key,
                f =>
                    (string?)(
                        f.Get(item.Answers)
                        ?? (QueriedItemRules.BaseSite(item, site) is { } orsBase ? f.Base(orsBase) : null)
                        ?? string.Empty
                    )
            );
        // RA-935: with the accreditation answers an approved ORS's update added in the response, in ManagementBe's
        // format. Each is required, so none can be undone to blank.
        foreach (var (key, value) in QueriedItemRules.AddedAnswerValues(item.Answers))
        {
            if (changed.Contains(key))
                siteChanges[key] = value;
        }

        // An interim site withdrawn since its answer was saved is no longer the ORS's, so its answer is not sent.
        // RA-667: an interim site the item adds has no id or number yet, so it is sent by its add change's id.
        // RA-667: nor is an answer to one the item removes; one the item changes is undone to the details it proposes.
        var interimSites = QueriedItemRules
            .AnswerableInterimSites(item, site)
            .Select(answerable => new InterimSiteResponse(
                answerable.Site.SiteId,
                answerable.Site.SiteNumber,
                BuildInterimChanges(
                    item.Answers.InterimSites.Find(a => a.SiteId == answerable.Site.SiteId),
                    answerable.Base,
                    key => QueriedItemRules.InterimKey(answerable.Site.SiteId, key),
                    changed
                )
            ))
            .Concat(
                QueriedItemRules
                    .AddedInterimSites(item)
                    // RA-856 AC02B: one added in this response is sent whole (AddedInterimSites), answers folded in.
                    .Where(addition => !addition.InQueryResponse)
                    .Select(addition => new InterimSiteResponse(
                        null,
                        null,
                        BuildInterimChanges(
                            QueriedItemRules.AnswersFor(item.Answers, addition),
                            addition.Proposed!,
                            key => QueriedItemRules.InterimKey(addition.ChangeId, key),
                            changed
                        ),
                        addition.ChangeId
                    ))
            )
            .Where(s => s.Changes.Count > 0)
            .ToList();

        // BES files sent by an earlier, refused save and deleted since: case management removes them too.
        var removed = QueriedItemRules.SentBesFilesRemoved(item);

        // RA-856 AC02B: the interim sites added and removed in the response so far (a replacement for what an earlier
        // send held, not a delta). An added site is sent whole, with the operator's answers to it folded in.
        var addedInterimSites = QueriedItemRules
            .ResponseAdditions(item)
            .Select(c => new AddedInterimSiteResponse(
                c.ChangeId,
                QueriedItemRules.Effective(c.Proposed!, QueriedItemRules.AnswersFor(item.Answers, c))
            ))
            .ToList();
        var removedInterimSites = QueriedItemRules
            .ResponseRemovals(item)
            .Select(c => new RemovedInterimSiteResponse(
                c.InterimSiteId,
                QueriedItemRules.InterimSiteNumber(site!, c.InterimSiteId)
            ))
            .Concat(QueriedItemRules.ResponseRemovedAdditions(item).Select(c => new RemovedInterimSiteResponse(null, null, c.ChangeId)))
            .ToList();
        return new ChangeRequestQueryResponse(
            now,
            siteChanges,
            interimSites,
            newFiles,
            removed.Count > 0 ? removed : null,
            addedInterimSites.Count > 0 ? addedInterimSites : null,
            removedInterimSites.Count > 0 ? removedInterimSites : null
        );
    }

    private static Dictionary<string, string?> BuildInterimChanges(
        ChangeRequestInterimSiteAnswers? answer,
        IInterimSiteFields interimSite,
        Func<string, string> keyOf,
        IReadOnlyCollection<string> changed
    ) =>
        QueriedItemRules
            .InterimFields.Where(f => changed.Contains(keyOf(f.Key)))
            .ToDictionary(
                f => f.Key,
                f => (string?)((answer is null ? null : f.Get(answer)) ?? f.Base(interimSite) ?? string.Empty)
            );

    private static async Task<IResult> QueryFromCaseManagement(
        Guid workItemId,
        QueryFromCaseManagementRequest body,
        IValidator<QueryFromCaseManagementRequest> validator,
        IChangeRequestPersistence persistence,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        var validation = await validator.ValidateAsync(body, cancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());
        var logger = loggerFactory.CreateLogger(typeof(QueriedItemEndpoints));

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var request = await persistence.GetByCaseManagementWorkItemIdAsync(workItemId, cancellationToken);
            var item = request?.Sites.Find(s => s.CaseManagementWorkItemId == workItemId);
            if (request is null || item is null)
                return Results.NotFound();

            // One open query per item; and only an item the regulator is assessing can be queried.
            if (item.Status == ChangeItemStatus.Queried)
                return Results.Conflict("The change request item already has an open query.");
            if (item.Status is not (ChangeItemStatus.Submitted or ChangeItemStatus.DulyMade or ChangeItemStatus.Updated))
                return Results.Conflict(
                    $"A change request item that is {item.Status} cannot be queried: it must be Submitted, DulyMade or Updated."
                );

            item.Query = new ItemQuery
            {
                QueryNote = body.Note.Trim(),
                RaisedAt = body.RaisedAt ?? clock.GetUtcNow().UtcDateTime,
                BesFileIdsAtQuery = (item.BesEvidence?.BesEvidenceUploads ?? []).Select(f => f.FileId).ToList(),
                AnswersAtQuery = QueriedItemRules.Clone(item.Answers),
                QuerySubmissions = item.Query?.QuerySubmissions ?? [],
            };
            // RA-856 AC02B: what the last response did to the interim sites is now what the regulator holds.
            QueriedItemRules.StartNewRound(item);
            item.Status = ChangeItemStatus.Queried;
            // Orders the query against Case Management's status pushes: a delayed push older than the query cannot close it.
            item.CaseManagementStatusUpdatedAt = item.CaseManagementStatusUpdatedAt is { } last && last > item.Query.RaisedAt
                ? last
                : item.Query.RaisedAt;

            if (await persistence.UpdateAsync(request, cancellationToken))
            {
                logger.LogInformation(
                    "Change request item {ItemId} queried for workItemId={WorkItemId}",
                    item.ItemId,
                    workItemId
                );
                return Results.Ok(item);
            }
        }

        return Results.Problem(
            detail: "The change request was being changed at the same time. Try again.",
            statusCode: StatusCodes.Status503ServiceUnavailable
        );
    }
}
