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
        group.MapPost("items/{itemId:guid}/bes-evidence/initiate", InitiateBesEvidenceUpload);
        group.MapPost("items/{itemId:guid}/bes-evidence/files", AddBesEvidenceFile);
        group.MapDelete("items/{itemId:guid}/bes-evidence/files/{fileId}", DeleteBesEvidenceFile);
        group.MapPost("items/{itemId:guid}/resubmit", Resubmit);
    }

    public static void MapCaseManagement(IEndpointRouteBuilder app) =>
        app.MapPost(QueryRoute, QueryFromCaseManagement).RequireCaseManagementCaller();

    // A queried item of a request the accreditation holds, with the ORS it is for. 404 for an unknown item, 409 when it
    // is not Queried (the only state in which anything on it may change) or its ORS has left the accreditation.
    private static async Task<(
        IResult? Error,
        AccreditationApplicationModel? Accreditation,
        AccreditationChangeRequest? Request,
        ChangeRequestSite? Item,
        OverseasSiteModel? Site
    )> LoadQueriedAsync(
        string organisationId,
        string applicationId,
        Guid itemId,
        AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var (error, accreditation) = await AccreditationChangeEndpoints.LoadGrantedExporterAsync(
            organisationId,
            applicationId,
            services
        );
        if (error is not null)
            return (error, null, null, null, null);
        var requests = await services.Requests.ListAsync(organisationId, applicationId, services.CancellationToken);
        var request = requests.Find(r => r.Sites.Exists(s => s.ItemId == itemId));
        var item = request?.Sites.Find(s => s.ItemId == itemId);
        if (request is null || item is null)
            return (Results.NotFound(), null, null, null, null);
        if (item.Status != ChangeItemStatus.Queried || item.Query is null)
            return (Results.Conflict(NotQueriedMessage), null, null, null, null);
        var site = ChangeRequestRules.FindSite(accreditation!, item.SiteId);
        if (site is null)
            return (Results.Conflict("The overseas site is no longer on the accreditation."), null, null, null, null);
        return (null, accreditation, request, item, site);
    }

    private static async Task<IResult> PatchAnswers(
        string organisationId,
        string applicationId,
        Guid itemId,
        PatchQueriedSiteRequest body,
        IValidator<PatchQueriedSiteRequest> validator,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var locked = QueriedItemRules.LockedViolations(body, interim: false);
        if (locked.Count > 0)
            return Results.ValidationProblem(locked, statusCode: StatusCodes.Status422UnprocessableEntity);
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, accreditation, request, item, site) = await LoadQueriedAsync(
            organisationId,
            applicationId,
            itemId,
            services
        );
        if (error is not null)
            return error;

        QueriedItemRules.Apply(item!.Answers, body, site!);
        return await AccreditationChangeEndpoints.SaveAndViewAsync(request!, accreditation!, services);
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
            (organisationId, applicationId, itemId),
            body,
            validator,
            services,
            (item, site) =>
                QueriedItemRules.ActiveInterimSites(site).FirstOrDefault(s => s.SiteId == interimSiteId) is { } interim
                    ? (interim, a => a.SiteId == interimSiteId, () => new() { SiteId = interimSiteId })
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
            (organisationId, applicationId, itemId),
            body,
            validator,
            services,
            (item, _) =>
                QueriedItemRules.AddedInterimSites(item).FirstOrDefault(c => c.ChangeId == changeId) is { } addition
                    ? (addition.Proposed!, a => a.ChangeId == changeId, () => new() { ChangeId = changeId })
                    : null
        );

    // The interim site an answer is for: its values before any answer, which answers are its, and a new empty one.
    private delegate (
        IInterimSiteFields Base,
        Predicate<ChangeRequestInterimSiteAnswers> IsFor,
        Func<ChangeRequestInterimSiteAnswers> Create
    )? InterimTarget(ChangeRequestSite item, OverseasSiteModel site);

    private static async Task<IResult> PatchInterimAsync(
        (string OrganisationId, string ApplicationId, Guid ItemId) ids,
        PatchQueriedSiteRequest body,
        IValidator<PatchQueriedSiteRequest> validator,
        AccreditationChangeEndpoints.ChangeServices services,
        InterimTarget target
    )
    {
        var locked = QueriedItemRules.LockedViolations(body, interim: true);
        if (locked.Count > 0)
            return Results.ValidationProblem(locked, statusCode: StatusCodes.Status422UnprocessableEntity);
        // An interim site's fields are required as InterimFields says (its phone is), not as the ORS's are.
        var validation = await validator.ValidateAsync(
            new ValidationContext<PatchQueriedSiteRequest>(body)
            {
                RootContextData = { [PatchQueriedSiteRequestValidator.InterimContextKey] = true },
            },
            services.CancellationToken
        );
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, accreditation, request, item, site) = await LoadQueriedAsync(
            ids.OrganisationId,
            ids.ApplicationId,
            ids.ItemId,
            services
        );
        if (error is not null)
            return error;

        // No adding or removing interim sites: only an active one of this ORS, or one the item adds, can be answered.
        if (target(item!, site!) is not var (interimBase, isFor, create))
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

        var answers = item!.Answers.InterimSites.Find(isFor);
        if (answers is null)
        {
            answers = create();
            item.Answers.InterimSites.Add(answers);
        }
        QueriedItemRules.Apply(answers, body, interimBase);
        // An interim site back at its own values holds no answers.
        item.Answers.InterimSites.RemoveAll(a => isFor(a) && !HasAnswer(a));
        return await AccreditationChangeEndpoints.SaveAndViewAsync(request!, accreditation!, services);
    }

    private static bool HasAnswer(ChangeRequestInterimSiteAnswers answers) =>
        QueriedItemRules.InterimFields.Any(f => f.Get(answers) is not null);

    private static async Task<IResult> InitiateBesEvidenceUpload(
        string organisationId,
        string applicationId,
        Guid itemId,
        InitiateUploadRequest body,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services,
        [AsParameters] AccreditationChangeEndpoints.UploadServices uploads
    )
    {
        var (error, _, _, _, _) = await LoadQueriedAsync(organisationId, applicationId, itemId, services);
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
        Guid itemId,
        AddBesEvidenceFileRequest body,
        IValidator<AddBesEvidenceFileRequest> validator,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services,
        [AsParameters] AccreditationChangeEndpoints.UploadServices uploads
    )
    {
        var validation = await validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, accreditation, request, item, site) = await LoadQueriedAsync(
            organisationId,
            applicationId,
            itemId,
            services
        );
        if (error is not null)
            return error;

        var (uploadError, scannedFile) = await AccreditationApplicationEndpoints.TryResolveScannedFileAsync(
            body.FileUploadId,
            uploads.PendingUploads,
            services.CancellationToken
        );
        if (uploadError is not null)
            return uploadError;

        // The same caps as the draft's upload: across the files the site holds and the item's, and no file in the
        // accreditation or in this request may share the upload's name.
        var overCap = AccreditationApplicationEndpoints.BesEvidenceFileCapRejection(
            ChangeRequestRules.GrantedBesEvidence(site, item!.BesEvidence)
        );
        if (overCap is not null)
            return overCap;
        var existingFilenames = DuplicateFilenameGuard
            .ExistingFilenames(accreditation!)
            .Concat(request!.Sites.SelectMany(s => s.BesEvidence?.BesEvidenceUploads ?? []).Select(f => f.Filename));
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

        return await AccreditationChangeEndpoints.SaveAndViewAsync(request, accreditation!, services, created: true);
    }

    private static async Task<IResult> DeleteBesEvidenceFile(
        string organisationId,
        string applicationId,
        Guid itemId,
        string fileId,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var (error, accreditation, request, item, _) = await LoadQueriedAsync(
            organisationId,
            applicationId,
            itemId,
            services
        );
        if (error is not null)
            return error;

        // Only a file added in response to the query can be removed.
        if (item!.Query!.BesFileIdsAtQuery.Contains(fileId))
            return Results.UnprocessableEntity("A file uploaded before the query cannot be removed.");
        var uploads = item.BesEvidence?.BesEvidenceUploads;
        if (uploads is null || uploads.RemoveAll(f => f.FileId == fileId) == 0)
            return Results.NotFound();

        return await AccreditationChangeEndpoints.SaveAndViewAsync(request!, accreditation!, services);
    }

    internal sealed record ResubmitServices(
        IValidator<ResubmitItemRequest> Validator,
        ICaseWorkingApiAdapter CaseWorking,
        TimeProvider Clock
    );

    private static async Task<IResult> Resubmit(
        string organisationId,
        string applicationId,
        Guid itemId,
        ResubmitItemRequest body,
        [AsParameters] ResubmitServices resubmit,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var validation = await resubmit.Validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, accreditation, request, item, site) = await LoadQueriedAsync(
            organisationId,
            applicationId,
            itemId,
            services
        );
        if (error is not null)
            return error;
        ArgumentNullException.ThrowIfNull(item);

        var changed = QueriedItemRules.ChangedFields(item);
        var newFiles = QueriedItemRules.NewBesFiles(item);
        var notReady = ResubmitPrecondition(item, site, request!.MaterialType, changed, newFiles);
        if (notReady is not null)
            return notReady;

        var now = resubmit.Clock.GetUtcNow().UtcDateTime;
        var response = BuildQueryResponse(now, item, site!, changed, newFiles);
        var sent = JsonSerializer.Serialize(response);

        // ManagementBe first, as for an application: the item is Updated only once the regulator's side knows.
        var contact = new QuerySubmitterContactDetails
        {
            FullName = body.FullName,
            Email = body.Email ?? request!.SubmittedBy?.Email ?? string.Empty,
            Role = body.JobTitle,
        };
        var result = await resubmit.CaseWorking.ResumeChangeRequestItemFromQueryAsync(
            item,
            contact,
            response,
            services.CancellationToken
        );
        if (!result.IsSuccess)
            return Results.Problem(
                detail: "Your response could not be sent to the regulator. Try again.",
                statusCode: StatusCodes.Status503ServiceUnavailable
            );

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
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            item.Query!.QuerySubmissions.Add(submission);
            item.Status = ChangeItemStatus.Updated;
            if (await services.Requests.UpdateAsync(request!, services.CancellationToken))
                return Results.Ok(ChangeRequestRules.ToView(request!, accreditation!));
            if (attempt == MaxAttempts)
                break;

            (error, accreditation, request, item, site) = await LoadQueriedAsync(
                organisationId,
                applicationId,
                itemId,
                services
            );
            if (error is not null)
                return error;
            ArgumentNullException.ThrowIfNull(item);
            if (!MatchesSent(sent, now, item, site!))
            {
                await RecordSentAsync(
                    (organisationId, applicationId, itemId),
                    (request!, item),
                    (sentAnswers, sentFileIds),
                    services
                );
                break;
            }
        }

        return Results.Conflict(AccreditationChangeEndpoints.ConcurrentEditMessage);
    }

    /// <summary>
    /// Records on the reloaded item what case management received, without touching its status, in the same
    /// version-checked write as any other save; reloads and retries a refused write, and gives up quietly (the 409 is
    /// returned either way, and the operator's next resubmit then only compares against the query's answers).
    /// </summary>
    private static async Task RecordSentAsync(
        (string OrganisationId, string ApplicationId, Guid ItemId) ids,
        (AccreditationChangeRequest Request, ChangeRequestSite Item) loaded,
        (ChangeRequestSiteAnswers Answers, List<string> FileIds) sent,
        AccreditationChangeEndpoints.ChangeServices services
    )
    {
        var (request, item) = loaded;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            item.Query!.AnswersSent = sent.Answers;
            item.Query.BesFileIdsSent = sent.FileIds;
            if (await services.Requests.UpdateAsync(request, services.CancellationToken))
                return;
            var (error, _, reloaded, reloadedItem, _) = await LoadQueriedAsync(
                ids.OrganisationId,
                ids.ApplicationId,
                ids.ItemId,
                services
            );
            if (error is not null)
                return;
            (request, item) = (reloaded!, reloadedItem!);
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
        // Required BES evidence still has to be in place and scanned clean.
        var effective = ChangeRequestRules.Effective(site, item.Answers);
        if (
            ChangeRequestRules.IsBesEvidenceRequired(site, effective, material)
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
    private static bool MatchesSent(string sent, DateTime now, ChangeRequestSite item, OverseasSiteModel site)
    {
        var changed = QueriedItemRules.ChangedFields(item);
        var response = BuildQueryResponse(now, item, site, changed, QueriedItemRules.NewBesFiles(item));
        return string.Equals(sent, JsonSerializer.Serialize(response), StringComparison.Ordinal);
    }

    private static ChangeRequestQueryResponse BuildQueryResponse(
        DateTime now,
        ChangeRequestSite item,
        OverseasSiteModel site,
        IReadOnlyCollection<string> changed,
        List<BesEvidenceFileModel> newFiles
    )
    {
        // An answer undone since the query is sent as the ORS's own value, which case management must now hold.
        var siteChanges = QueriedItemRules
            .OrsFields.Where(f => changed.Contains(f.Key))
            .ToDictionary(f => f.Key, f => (string?)(f.Get(item.Answers) ?? f.Base(site) ?? string.Empty));

        // An interim site withdrawn since its answer was saved is no longer the ORS's, so its answer is not sent.
        // RA-667: an interim site the item adds has no id or number yet, so it is sent by its add change's id.
        var interimSites = QueriedItemRules
            .ActiveInterimSites(site)
            .Select(interimSite => new InterimSiteResponse(
                interimSite.SiteId,
                interimSite.SiteNumber,
                BuildInterimChanges(
                    item.Answers.InterimSites.Find(a => a.SiteId == interimSite.SiteId),
                    interimSite,
                    key => QueriedItemRules.InterimKey(interimSite.SiteId, key),
                    changed
                )
            ))
            .Concat(
                QueriedItemRules
                    .AddedInterimSites(item)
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
        return new ChangeRequestQueryResponse(now, siteChanges, interimSites, newFiles, removed.Count > 0 ? removed : null);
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
