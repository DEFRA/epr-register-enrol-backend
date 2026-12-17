using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Status;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-495: Case Management pushes each add-ORS work item's status changes to the change request item it was raised
/// for. The same caller, auth scheme, body and guards as the accreditation application's case-management status
/// route (<c>AccreditationApplicationEndpoints.StatusChangedFromCaseManagement</c>), applied to one item rather than
/// a whole application. RA-495 task 007: every push runs in the dual-write unit of work, and <c>approved</c> grants the
/// site there (<see cref="ChangeRequestGrant"/>), so the item and the accreditation commit together or not at all.
/// AC6: <c>approved</c> for an add-ORS item must carry the <c>effectiveDate</c> the caseworker entered, which the site
/// is accredited from; without it the push is a 400 and nothing is written. RA-782: an update-ORS item takes effect from
/// its approval date, which Case Management sends as <c>effectiveDate</c> (the UK date the update was determined). A
/// push without one, from a Case Management that predates it, falls back to the UK date of <c>occurredAt</c>.
/// RA-676: <c>approved</c> for a withdraw-ORS item must carry the <c>effectiveDate</c> the caseworker entered, which the
/// site is withdrawn from, like an add. RA-812: that date is the item's <c>validTo</c>, held as a date (00:00 UTC) as
/// entered. Review BE F8: valid-to is inclusive (<see cref="ChangeItemValidity"/>): the ORS is still accredited on
/// that day and not on the day after.
/// RA-497 T6: a tonnage band upgrade's item is pushed to as a site's is; <c>approved</c> moves the accreditation to the
/// requested band (<see cref="ChangeRequestTonnageGrant"/>) from the approval date, falling back as an update does.
/// </summary>
public static class ChangeRequestStatusEndpoints
{
    internal const string Route = "api/v1/accreditation-changes/case-management/{workItemId}/status";

    // Sibling items share their request's document, so pushes for them can race on its version. Without dual-write
    // each lost race is read again; past this the push fails with a 503, which Case Management's push pipeline
    // retries. With dual-write the transaction itself retries a write conflict, and anything else rolls back as a 500.
    private const int MaxAttempts = 3;

    private const string Operation = "ChangeRequestStatusChangedFromCaseManagement";

    public static void UseChangeRequestStatusEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(Route, StatusChangedFromCaseManagement).RequireCaseManagementCaller();
        QueriedItemEndpoints.MapCaseManagement(app);
    }

    /// <summary>
    /// A Case Management state id to the item status it projects onto: the application's mapping
    /// (<see cref="CaseManagementStatusMapping.StatusPushMap"/>, the one table of state ids both push receivers and
    /// the admin API use), projected onto <see cref="ChangeItemStatus"/>. It is not a second table because the state
    /// ids and what they mean are the same; only the target type differs. An item has no AwaitingDecision, so
    /// awaiting-decision, like a state with no entry, leaves the status alone and only advances the item's ordering
    /// watermark (RA-884: except Case Management's close action on a Queried item, which closes the query, see
    /// <see cref="QueryClosedByDeterminationStatus"/>). Awaiting-decision is a known state and is not logged; a state
    /// with no entry is logged at Error unless it is one of
    /// <see cref="CaseManagementStatusMapping.KnownIgnoredStateIds"/>. A status the table gains
    /// that this projection does not name throws, so adding a state id to the table can't silently skip items
    /// (ChangeRequestStatusEndpointTests pins every entry).
    /// </summary>
    internal static ChangeItemStatus? MapState(string toStateId) =>
        CaseManagementStatusMapping.ForStatusPush(toStateId) switch
        {
            null or ApplicationStatus.AwaitingDecision => null,
            ApplicationStatus.Submitted => ChangeItemStatus.Submitted,
            ApplicationStatus.DulyMade => ChangeItemStatus.DulyMade,
            ApplicationStatus.Updated => ChangeItemStatus.Updated,
            // The grant: the site joins the accreditation, or (RA-782) its update is applied to it, in the same
            // transaction (ChangeRequestGrant).
            ApplicationStatus.Approved => ChangeItemStatus.Approved,
            ApplicationStatus.Rejected => ChangeItemStatus.Rejected,
            { } unprojected => throw new InvalidOperationException(
                $"CaseManagementStatusMapping maps toStateId={toStateId} to {unprojected}, which has no change request item status."
            ),
        };

    private static bool IsTerminal(ChangeItemStatus status) =>
        status is ChangeItemStatus.Approved or ChangeItemStatus.Rejected or ChangeItemStatus.Withdrawn;

    private static bool IsUnderAssessment(ChangeItemStatus status) =>
        status is ChangeItemStatus.Submitted or ChangeItemStatus.DulyMade or ChangeItemStatus.Updated;

    private sealed record Push(
        Guid WorkItemId,
        StatusChangedFromCaseManagementRequest Request,
        ChangeItemStatus? MappedStatus,
        string CorrelationId
    );

    private static async Task<IResult> StatusChangedFromCaseManagement(
        Guid workItemId,
        StatusChangedFromCaseManagementRequest request,
        IChangeRequestPersistence persistence,
        IAccreditationApplicationPersistence applications,
        IDualWriteUnitOfWork unitOfWork,
        HttpContext httpContext,
        CancellationToken cancellationToken
    )
    {
        var logger = httpContext
            .RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger(typeof(ChangeRequestStatusEndpoints));
        // Sent by ManagementBe's push hook for tracing only; its absence never fails the request.
        var correlationId = httpContext.Request.Headers.TryGetValue("X-Correlation-Id", out var values)
            ? values.ToString()
            : "(absent)";
        if (
            CaseManagementStatusMapping.RejectMissingToStateId(logger, Operation, workItemId, request, correlationId)
            is { } missingToStateId
        )
            return missingToStateId;
        // awaiting-decision is in the shared table, so it is known here too, though an item has no status for it.
        CaseManagementStatusMapping.LogUnknownState(logger, Operation, workItemId, request, correlationId);

        var push = new Push(workItemId, request, MapState(request.ToStateId), correlationId);
        var stores = new PushStores(persistence, applications, httpContext.RequestServices);

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            // Read once outside the transaction for the accreditation application the unit of work migrates and
            // syncs; the work reads it again in the session.
            var known = await persistence.GetByCaseManagementWorkItemIdAsync(workItemId, cancellationToken);
            if (known is null)
            {
                logger.LogWarning(
                    "Change request status push: no item for workItemId={WorkItemId} correlationId={CorrelationId}",
                    workItemId,
                    correlationId
                );
                return Results.NotFound();
            }

            if (RejectMissingEffectiveDate(logger, known, push) is { } missingEffectiveDate)
                return missingEffectiveDate;

            var unitApplicationId = await UnitApplicationIdAsync(
                known,
                push,
                applications,
                httpContext.RequestServices.GetRequiredService<IConfiguration>(),
                httpContext.RequestServices.GetRequiredService<TimeProvider>()
            );
            try
            {
                var result = await unitOfWork.RunAsync(
                    Operation,
                    unitApplicationId,
                    (session, token) => ApplyPushAsync(stores, logger, push, session, token),
                    cancellationToken
                );
                // RA-723: after the item is saved, a duly make that recorded a payment date records the offline
                // payment, unless the item was already paid by card. No recorder where payments aren't set up.
                // RA-884: a duly make whilst queried too, which leaves the item Queried.
                if (
                    (push.MappedStatus == ChangeItemStatus.DulyMade || CaseManagementStatusMapping.IsDulyMakeWhilstQueried(request))
                    && request.PaymentDate is { } paymentDate
                    && result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK }
                    && httpContext.RequestServices.GetService<EprRegisterEnrolBackend.Payments.OfflinePaymentRecorder>()
                        is { } recorder
                )
                    await recorder.RecordFromDulyMadeAsync(
                        known,
                        new EprRegisterEnrolBackend.Payments.DulyMadePayment(
                            workItemId,
                            paymentDate,
                            request.PaymentRecordedById,
                            request.PaymentRecordedByName
                        ),
                        CancellationToken.None
                    );
                return result;
            }
            catch (ChangeRequestWriteConflictException)
            {
                // Only without dual-write: in a transaction the unit of work rolls it back as a 500.
            }
        }

        logger.LogWarning(
            "Change request status push: lost the version check {Attempts} times for workItemId={WorkItemId} correlationId={CorrelationId}",
            MaxAttempts,
            workItemId,
            correlationId
        );
        return Results.Problem(
            detail: "The change request was being changed at the same time. Try again.",
            statusCode: StatusCodes.Status503ServiceUnavailable
        );
    }

    // The accreditation application the unit of work migrates and syncs: the pushed item's own accreditation. RA-659:
    // a registration-only item has none, but the grant of a new registered ORS also adds it to the registration's
    // current Approved accreditation application, when there is one, so the unit of work syncs that.
    private static async Task<string> UnitApplicationIdAsync(
        AccreditationChangeRequest known,
        Push push,
        IAccreditationApplicationPersistence applications,
        IConfiguration configuration,
        TimeProvider clock
    )
    {
        if (known.Items.FirstOrDefault(i => i.CaseManagementWorkItemId == push.WorkItemId) is not { } item)
            return "";
        if (known.AccreditationApplicationIdOf(item) is { } applicationId)
            return applicationId;
        if (
            item is not ChangeRequestSite pushed
            || !(pushed.IsNewSite || pushed.IsRegisteredUpdate)
            || push.MappedStatus != ChangeItemStatus.Approved
        )
            return "";
        var accreditation = await ChangeRequestNewSiteGrant.AccreditationAsync(
            applications,
            configuration,
            clock,
            known,
            Decision(push.Request).EffectiveDate,
            session: null
        );
        return accreditation?.ApplicationId ?? "";
    }

    // AC6: an add is accredited from the date the caseworker entered, which only Case Management knows. RA-676: a
    // withdrawal is withdrawn from the date the caseworker entered, so it needs one too. RA-782: an
    // update falls back to occurredAt's date, so a Case Management that doesn't send one yet is still accepted.
    // Checked before the unit of work, so nothing is written. RA-497 T6: a tonnage band upgrade falls back as an update
    // does: Case Management sends its approval date.
    private static IResult? RejectMissingEffectiveDate(ILogger logger, AccreditationChangeRequest known, Push push)
    {
        if (push.MappedStatus != ChangeItemStatus.Approved || push.Request.EffectiveDate is not null)
            return null;
        var pushed = known.Items.Single(i => i.CaseManagementWorkItemId == push.WorkItemId);
        if (pushed is not ChangeRequestSite { IsUpdate: false } site)
            return null;

        logger.LogWarning(
            "Change request status push: approved without an effectiveDate for workItemId={WorkItemId} correlationId={CorrelationId}",
            push.WorkItemId,
            push.CorrelationId
        );
        var withdrawal = site.IsWithdrawal;
        return Results.Problem(
            detail: withdrawal
                ? "An approved push must name the effectiveDate the site is withdrawn from."
                : "An approved push must name the effectiveDate the site is accredited from.",
            statusCode: StatusCodes.Status400BadRequest
        );
    }

    // An add is accredited from, and a withdrawal withdrawn from, the date the caseworker entered. RA-782 AC6: an update from its approval date, the
    // effectiveDate Case Management sends (the UK date it was determined); without one, from an older Case Management,
    // the UK date of occurredAt, when it confirmed the contact. RejectMissingEffectiveDate has made sure an add or a withdrawal has one.
    private static ChangeRequestDecision Decision(StatusChangedFromCaseManagementRequest request)
    {
        var decidedAt =
            request.OccurredAt.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(request.OccurredAt, DateTimeKind.Utc)
                : request.OccurredAt.ToUniversalTime();
        var validFrom = request.EffectiveDate ?? UkCalendar.ToUkDate(decidedAt);
        return new ChangeRequestDecision(validFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), decidedAt);
    }

    private sealed record PushStores(
        IChangeRequestPersistence Requests,
        IAccreditationApplicationPersistence Applications,
        IServiceProvider Services
    );

    // One push in the unit of work, every read and write in its session: the guards, the grant when approved, and the
    // item last, so a failure anywhere leaves the item as it was.
    private static async Task<IResult> ApplyPushAsync(
        PushStores stores,
        ILogger logger,
        Push push,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        var changeRequest = await stores.Requests.GetByCaseManagementWorkItemIdAsync(
            push.WorkItemId,
            cancellationToken,
            session
        );
        if (changeRequest is null)
            return Results.NotFound();
        var item = changeRequest.Items.Single(i => i.CaseManagementWorkItemId == push.WorkItemId);

        if (GuardPush(logger, item, push) is { } guarded)
            return guarded;

        if (push.MappedStatus == ChangeItemStatus.Approved)
        {
            var decision = Decision(push.Request);
            var refused = item switch
            {
                ChangeRequestSite site => await ChangeRequestGrant.ApplyAsync(
                    changeRequest,
                    site,
                    decision,
                    stores.Applications,
                    stores.Services,
                    session,
                    cancellationToken
                ),
                // RA-497 T6: the accreditation moves to the requested band.
                TonnageBandUpgradeItem upgrade => await ChangeRequestTonnageGrant.ApplyAsync(
                    changeRequest,
                    upgrade,
                    decision,
                    stores.Applications,
                    stores.Services,
                    session,
                    cancellationToken
                ),
                _ => Results.Conflict($"A '{item.ChangeType}' change request item cannot be granted."),
            };
            if (refused is not null)
            {
                logger.LogWarning(
                    "Change request status push: nothing to grant for workItemId={WorkItemId} correlationId={CorrelationId}",
                    push.WorkItemId,
                    push.CorrelationId
                );
                return refused;
            }
            // RA-812: a withdrawn ORS is valid to the date the caseworker entered; anything else is valid from it.
            // RA-497 T6: a new tonnage band holds until the accreditation ends. Both valid-to dates are inclusive
            // (review BE F8, ChangeItemValidity).
            if (item is ChangeRequestSite { IsWithdrawal: true } withdrawal)
                withdrawal.ValidTo = decision.EffectiveDate;
            else
                item.ValidFrom = decision.EffectiveDate;
            if (item is TonnageBandUpgradeItem granted)
                granted.ValidTo = ChangeRequestTonnageGrant.AccreditationEnd(changeRequest.Year);
        }

        if (push.MappedStatus is { } status)
            item.Status = status;
        else
            CloseQueryIfDetermined(logger, item, push);
        item.CaseManagementStatusUpdatedAt = push.Request.OccurredAt;

        if (!await stores.Requests.UpdateAsync(changeRequest, cancellationToken, session))
            throw new ChangeRequestWriteConflictException();

        LogApplied(logger, item, push);
        return Results.Ok<object>(item);
    }

    // RA-800: Case Management can correct the date until its confirm contact commits, which may be after the grant
    // landed here (a lost reply, or a failed write on its side). Accepting a repeat with another date would let it
    // commit that date while the site stays accredited from this one, so it is a 409. Null when the dates agree, the
    // push is not an approval, the item holds no date to compare, or (RA-782) the item is an update, whose date is
    // the day it was determined, which a caseworker doesn't correct. RA-659: nor a new ORS, which Case Management
    // dates from its confirm contact, so a retry on a later day names a later date, and which no caseworker corrects.
    // It stays registered from the first date. RA-812: a withdrawal's date is its ValidTo, or its ValidFrom if granted
    // before ValidTo existed. RA-497 T6: nor a tonnage band upgrade, which, like an update, takes effect from the day
    // it was determined.
    private static IResult? RefuseAnotherGrantDate(ILogger logger, ChangeRequestItem pushed, Push push)
    {
        if (pushed is not ChangeRequestSite item)
            return null;
        var granted = item.IsWithdrawal ? item.ValidTo ?? item.ValidFrom : item.ValidFrom;
        if (
            push.MappedStatus != ChangeItemStatus.Approved
            || item.IsUpdate
            || item.IsNewSite
            || granted is not { } grantedDate
        )
            return null;

        var grantedOn = DateOnly.FromDateTime(grantedDate);
        if (push.Request.EffectiveDate == grantedOn)
            return null;

        // A withdrawal's date is the one it is valid to; anything else's, the one it is valid from.
        var dateKind = item.IsWithdrawal ? "valid to" : "valid from";
        logger.LogWarning(
            "Change request status push: item already Approved, {DateKind} {GrantedOn}, and cannot take effectiveDate={EffectiveDate} for workItemId={WorkItemId} correlationId={CorrelationId}",
            dateKind,
            grantedOn,
            push.Request.EffectiveDate,
            push.WorkItemId,
            push.CorrelationId
        );
        return Results.Conflict(
            FormattableString.Invariant(
                $"The change request item is already Approved, {dateKind} {grantedOn:yyyy-MM-dd}, and cannot take a different effectiveDate."
            )
        );
    }

    // The application route's guards, in its order: ordering, final status, approve/reject legality. Null when the
    // push may be applied.
    private static IResult? GuardPush(ILogger logger, ChangeRequestItem item, Push push)
    {
        var (workItemId, request, mapped, correlationId) = push;

        // Ordering, not status precedence: a push not strictly after the last one applied is a duplicate or an
        // out-of-order retry, accepted but not applied.
        if (item.CaseManagementStatusUpdatedAt is { } lastUpdated && request.OccurredAt <= lastUpdated)
        {
            LogIgnored(logger, "out-of-order or duplicate push", item, push);
            return Results.Ok<object>(item);
        }

        // A granted, refused or withdrawn item never moves again. A repeat of the final status it already has is
        // Case Management's confirm-contact retry, accepted with no write, unless a repeated approval names another
        // date. Unmapped pushes change no status.
        if (mapped is not null && IsTerminal(item.Status))
        {
            if (mapped == item.Status)
            {
                if (RefuseAnotherGrantDate(logger, item, push) is { } refused)
                    return refused;

                LogIgnored(logger, "idempotent repeat of the final status", item, push);
                return Results.Ok<object>(item);
            }
            logger.LogWarning(
                "Change request status push: item status {Status} is final and cannot take toStateId={ToStateId} for workItemId={WorkItemId} correlationId={CorrelationId}",
                item.Status,
                request.ToStateId,
                workItemId,
                correlationId
            );
            return Results.Conflict(
                "The change request item is already Approved, Rejected or Withdrawn and can no longer be updated."
            );
        }

        if ((mapped is ChangeItemStatus.Approved or ChangeItemStatus.Rejected) && !IsUnderAssessment(item.Status))
        {
            logger.LogWarning(
                "Change request status push: item status {Status} is not valid for toStateId={ToStateId} for workItemId={WorkItemId} correlationId={CorrelationId}",
                item.Status,
                request.ToStateId,
                workItemId,
                correlationId
            );
            return Results.Conflict(
                "The change request item must be 'Submitted', 'DulyMade' or 'Updated' to approve or reject."
            );
        }

        return null;
    }

    /// <summary>
    /// RA-884: the status a queried item goes back to when the regulator makes a determination whilst its query is
    /// open. Case Management only decides a duly made item, so it is DulyMade: under assessment again (an approval or
    /// refusal can follow), and no longer Queried, so the operator can't change it or resubmit (409).
    /// </summary>
    internal const ChangeItemStatus QueryClosedByDeterminationStatus = ChangeItemStatus.DulyMade;

    // RA-884: Case Management closes an open query with its close action, pushed as awaiting-decision, which otherwise
    // has no item status. The query's note and earlier responses stay on the item as its record.
    private static bool ClosesQueryByDetermination(ChangeRequestSite item, Push push) =>
        item.Status == ChangeItemStatus.Queried && CaseManagementStatusMapping.ClosesQueryForDetermination(push.Request);

    private static void CloseQueryIfDetermined(ILogger logger, ChangeRequestItem item, Push push)
    {
        if (item is not ChangeRequestSite queried || !ClosesQueryByDetermination(queried, push))
            return;
        // RA-884: what the operator changed in response and never sent goes, so a grant applies only what the
        // regulator saw.
        var notRestored = QueriedItemRules.DiscardUnsentResponse(queried);
        queried.Status = QueryClosedByDeterminationStatus;
        LogQueryClosedByDetermination(logger, queried, push, notRestored);
    }

    private static void LogQueryClosedByDetermination(
        ILogger logger,
        ChangeRequestSite item,
        Push push,
        QueriedItemRules.SentResponseNotRestored notRestored
    )
    {
        // RA-884: what was sent and has gone from the item since has no copy to put back, so the item may not be what
        // Case Management last received.
        if (!notRestored.IsEmpty)
            logger.LogWarning(
                "Change request status push: query closed by determination, but what was sent and has since gone from item {ItemId} could not be put back: besFileIds={BesFileIds} interimChangeIds={InterimChangeIds} for workItemId={WorkItemId} correlationId={CorrelationId}",
                item.ItemId,
                string.Join(",", notRestored.BesFileIds),
                string.Join(",", notRestored.InterimChangeIds),
                push.WorkItemId,
                push.CorrelationId
            );

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Change request status push: query closed by determination, item {ItemId} is {Status} for workItemId={WorkItemId} actionId={ActionId} correlationId={CorrelationId}",
                item.ItemId,
                QueryClosedByDeterminationStatus,
                push.WorkItemId,
                push.Request.ActionId,
                push.CorrelationId
            );
        }
    }

    private static void LogIgnored(ILogger logger, string reason, ChangeRequestItem item, Push push)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Change request status push: {Reason} ignored for workItemId={WorkItemId} toStateId={ToStateId} occurredAt={OccurredAt} status={Status} lastUpdated={LastUpdated} correlationId={CorrelationId}",
                reason,
                push.WorkItemId,
                push.Request.ToStateId,
                push.Request.OccurredAt,
                item.Status,
                item.CaseManagementStatusUpdatedAt,
                push.CorrelationId
            );
        }
    }

    private static void LogApplied(ILogger logger, ChangeRequestItem item, Push push)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Change request status push applied: item {ItemId} is {Status} for workItemId={WorkItemId} toStateId={ToStateId} correlationId={CorrelationId}",
                item.ItemId,
                item.Status,
                push.WorkItemId,
                push.Request.ToStateId,
                push.CorrelationId
            );
        }
    }
}
