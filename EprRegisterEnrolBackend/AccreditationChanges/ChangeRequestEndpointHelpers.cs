using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Endpoints;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using static EprRegisterEnrolBackend.AccreditationChanges.AccreditationChangeEndpoints;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// What the accreditation-keyed (<see cref="AccreditationChangeEndpoints"/>) and registration-keyed
/// (<see cref="RegistrationChangeEndpoints"/>) change request endpoints share: the changes view and the submission.
/// </summary>
internal static class ChangeRequestEndpointHelpers
{
    internal const string SitesFixedMessage =
        "This change request has already been sent to the regulator, so these sites can't be added or removed. "
        + "Submit it again instead.";

    // RA-682: Case Management may already hold this item's submission and would replay it, ignoring any change.
    internal const string ItemFixedMessage =
        "This change has already been sent to the regulator, so it can't be changed. Submit the request again instead.";

    private const string PaymentReferenceField = nameof(SubmitRequest.PaymentReference);
    private const string PaymentReferenceRequiredMessage = "Payment reference is required.";

    private const string MixedTonnageMessage =
        "A tonnage band upgrade is submitted on its own, without overseas site changes.";

    internal static bool HoldsActiveItemFor(AccreditationChangeRequest request, OverseasSiteModel site) =>
        request.Sites.Exists(item => item.Status.IsActive() && ChangeRequestRules.IsForSite(item, site));

    /// <summary>
    /// RA-497: the registration's ORS draft (<see cref="AccreditationChangeRequest.OrsDraft"/>). Its tonnage band
    /// upgrade draft is a draft of its own (<see cref="TonnageBandUpgradeEndpoints"/>).
    /// </summary>
    internal static bool IsOrsDraft(AccreditationChangeRequest request) => request.IsOrsDraft;

    /// <summary>
    /// RA-667 po9.19: whether the draft's new ORSs are asked "add it to an existing accreditation?", as the frontend
    /// asks it: the registration has the current-year approved accreditation a grant would add one to. Only looked up
    /// while a new ORS has still to answer.
    /// </summary>
    internal static async Task<bool> AccreditationQuestionAppliesAsync(
        AccreditationChangeRequest draft,
        IAccreditationApplicationPersistence applications,
        IConfiguration configuration,
        TimeProvider clock
    ) =>
        draft.Status == ChangeRequestStatus.InProgress
        && draft.Sites.Exists(NewOverseasSiteRules.IsUnanswered)
        && await ChangeRequestNewSiteGrant.AccreditationAsync(
            applications,
            configuration,
            clock,
            draft,
            clock.GetUtcNow().UtcDateTime,
            null
        ) is not null;

    // The header with its sites, active request, requests and pending ORS ids, from the requests (newest first).
    // RA-667 po9.19: accreditationQuestionApplies as AccreditationQuestionAppliesAsync says of the draft.
    internal static AccreditationChangesView ChangesView(
        AccreditationChangesView header,
        List<(OverseasSiteModel Site, SiteAccreditationStatus Status)> sites,
        List<AccreditationChangeRequest> requests,
        bool accreditationQuestionApplies = false
    )
    {
        // RA-659: a draft kept only for its retired ORS ids is no request to show.
        requests = [.. requests.Where(r => !r.IsEmpty)];
        // RA-697: a site is in flight while a request holds an active item for it (AC09: a Submitted
        // one stays pending); a granted, refused or withdrawn item no longer holds it. Newest first.
        AccreditationChangeRequest? InFlight(OverseasSiteModel site) =>
            requests.Find(r => HoldsActiveItemFor(r, site));

        var orsSites = sites.Select(s => s.Site).ToList();
        // RA-659: the registration's one draft is the active request, on the registration view and on the view of the
        // accreditation it holds items for (or of any, while it holds none). The caller lists only such requests.
        var draft = requests.FirstOrDefault(IsOrsDraft);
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
                        s.Site,
                        UpdateOverseasSiteRules.AddableFields(s.Site, header.MaterialType),
                        ChangeRequestRules.HeldBaselCodes(s.Site)
                    );
                })
                .ToList(),
            ActiveRequest = draft is null
                ? null
                : ChangeRequestRules.ToView(draft, orsSites, accreditationQuestionApplies),
            Requests = requests
                .Select(r => ChangeRequestRules.ToView(r, orsSites, accreditationQuestionApplies && r == draft))
                .ToList(),
            PendingOrsIds = requests
                .SelectMany(r => r.Sites)
                .Where(s => s.Status.IsActive())
                .Select(s => s.OrsId)
                .OfType<string>()
                .Distinct()
                .ToList(),
            // RA-698: informational only. The queried ORS alone is held, by the one-active-change rule (HeldElsewhere);
            // every other ORS can still be added, changed or withdrawn while the query is open.
            HasOpenQuery = requests.Exists(r => r.Sites.Exists(s => s.Status == ChangeItemStatus.Queried)),
        };
    }

    /// <summary>
    /// 3bb.49: the upload's cap and duplicate filename rules (<see cref="AccreditationChangeEndpoints.AddBesEvidenceFile"/>) again at Submit, as a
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

    // The draft to submit and what it is read against: the applicant Case Management is sent, the ORSs its items are
    // checked against, the registration its new ORSs are numbered on, and whether its new ORSs are asked "add it to an
    // existing accreditation?" (AccreditationQuestionAppliesAsync).
    internal sealed record DraftSubmission(
        AccreditationChangeRequest Draft,
        ChangeRequestApplicant Applicant,
        IReadOnlyList<OverseasSiteModel> OrsSites,
        string? RegistrationId,
        bool AccreditationQuestionApplies
    );

    // RA-659: submits a draft, whichever route reached it. Its accreditation items are checked and sent against the
    // applicant's accreditation; a draft holding none is sent with the registration as its applicant.
    internal static async Task<IResult> SubmitDraftAsync(
        DraftSubmission submission,
        SubmitRequest body,
        ChangeServices services,
        SubmitServices submit
    )
    {
        var (draft, applicant, orsSites, registrationId, accreditationQuestionApplies) = submission;
        // RA-497 AC7: a tonnage band upgrade is a request of its own and never shares one with ORS changes.
        if (draft.IsTonnageBandUpgrade && draft.Sites.Count > 0)
            return Results.ValidationProblem(
                new Dictionary<string, string[]> { ["tonnageBandUpgrade"] = [MixedTonnageMessage] },
                title: "The change request is incomplete.",
                statusCode: StatusCodes.Status422UnprocessableEntity
            );
        // RA-739: the validator is shared with application submit, where the payment reference is optional.
        // Case Management requires it on a charged change request: it is the reference the operator was told to
        // quote. RA-682 AC05: a request that only changes ORS details costs nothing, so has none. RA-497: a tonnage
        // band upgrade is always charged.
        var chargeableSites = ChangeRequestRules.ChargeableSites(draft);
        var charged = IsCharged(draft, chargeableSites);
        if (charged && string.IsNullOrWhiteSpace(body.PaymentReference))
            return Results.ValidationProblem(
                new Dictionary<string, string[]> { [PaymentReferenceField] = [PaymentReferenceRequiredMessage] }
            );

        if (applicant.Accreditation is { } accreditation)
            RebaseUpdatesOnCurrent(accreditation, draft);
        RebaseRegisteredUpdatesOnCurrent(orsSites, draft);

        var incomplete = IncompleteProblems(applicant.Accreditation, orsSites, draft, accreditationQuestionApplies);
        if (incomplete.Count > 0)
            return Results.ValidationProblem(
                incomplete,
                title: "The change request is incomplete.",
                statusCode: StatusCodes.Status422UnprocessableEntity
            );

        // RA-659: a new ORS gets its ORS id now, before it is saved as Submitted and sent.
        var allocated = await NewOverseasSiteOrsIds.AllocateAsync(
            draft,
            registrationId,
            applicant.Accreditation,
            submit.RegistrationOrsIds,
            services.CancellationToken
        );
        if (allocated is { } full)
            return full;

        return await SaveAndSendAsync(draft, applicant, orsSites, body, chargeableSites, services, submit);
    }

    // RA-682 AC07: an update's previous details are the ORS's as it stands now, not when the change was started.
    private static void RebaseUpdatesOnCurrent(
        AccreditationApplicationModel accreditation,
        AccreditationChangeRequest draft
    )
    {
        foreach (var update in draft.Sites.Where(s => s.IsUpdate && !s.IsRegisteredUpdate && !draft.IsFixed(s)))
        {
            if (ChangeRequestRules.FindSite(accreditation, update.SiteId) is { } current)
                UpdateOverseasSiteRules.RebaseOnCurrent(update, current);
        }
        // RA-667: an add's interim site changes are rebased the same way. It has no details of its own to rebase.
        foreach (var add in draft.Sites.Where(s => s.Kind == SiteChangeKind.AddToAccreditation && !draft.IsFixed(s)))
        {
            if (ChangeRequestRules.FindSite(accreditation, add.SiteId) is { } current)
                UpdateOverseasSiteRules.RebaseInterimChanges(add, current);
        }
    }

    // RA-683: a registered ORS update's previous details are the ORS's as it stands now, found among the ORSs the draft
    // is read against (the registration's, or the accreditation's, which lists it unselected).
    private static void RebaseRegisteredUpdatesOnCurrent(
        IReadOnlyList<OverseasSiteModel> orsSites,
        AccreditationChangeRequest draft
    )
    {
        foreach (var update in draft.Sites.Where(s => s.IsRegisteredUpdate && !draft.IsFixed(s)))
        {
            if (orsSites.FirstOrDefault(site => ChangeRequestRules.IsForSite(update, site)) is { } current)
                UpdateOverseasSiteRules.RebaseOnCurrent(update, current);
        }
    }

    // AC02: nothing is submitted while any site is missing required information. A site Case Management may
    // hold is skipped: it is replayed as first sent, and it can't be changed or removed to put anything right.
    // RA-659: each item is checked against its ORS among orsSites, the accreditation's or the registration's.
    private static Dictionary<string, string[]> IncompleteProblems(
        AccreditationApplicationModel? accreditation,
        IReadOnlyList<OverseasSiteModel> orsSites,
        AccreditationChangeRequest draft,
        bool accreditationQuestionApplies
    )
    {
        var incomplete = draft
            .Sites.Where(requestSite => !draft.IsFixed(requestSite))
            .SelectMany(requestSite =>
                ChangeRequestRules
                    .MissingFields(
                        orsSites.FirstOrDefault(site => ChangeRequestRules.IsForSite(requestSite, site)),
                        requestSite,
                        draft.MaterialType,
                        accreditationQuestionApplies
                    )
                    .Select(field =>
                        (
                            Key: $"sites[{requestSite.SiteId}].{field}",
                            Message: ChangeRequestRules.MissingFieldMessages[field]
                        )
                    )
            )
            .ToDictionary(e => e.Key, e => new[] { e.Message });
        // RA-497: a tonnage band upgrade is a change too, with no sites.
        if (draft.IsEmpty)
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
        draft.PaymentReference = IsCharged(draft, chargeableSites) ? body.PaymentReference : null;
        // RA-497: a tonnage band upgrade's charge is its band fee difference plus the admin fee, from the band it moves
        // from as Submit has just set it.
        draft.SetCharge(ChangeRequestRules.Charge(chargeableSites), TonnageChargeAtSubmit(draft));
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
        // RA-497: a tonnage band upgrade is one work item of its own.
        if (draft.TonnageBandUpgrade is { } upgrade && result.TonnageBandUpgrade is { } sent)
        {
            upgrade.CaseManagementReference = sent.CaseReference;
            upgrade.CaseManagementWorkItemId = sent.WorkItemId;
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

    // RA-682 AC05: ORS detail changes alone cost nothing. RA-497: a tonnage band upgrade is always charged.
    private static bool IsCharged(AccreditationChangeRequest draft, int chargeableSites) =>
        chargeableSites > 0 || draft.IsTonnageBandUpgrade;

    private static TonnageUpgradeCharge? TonnageChargeAtSubmit(AccreditationChangeRequest draft) =>
        draft.TonnageBandUpgrade is { } upgrade
            ? TonnageUpgradeCharges.Charge(
                upgrade.FromBand
                    ?? throw new InvalidOperationException($"Tonnage band upgrade {upgrade.ItemId} has no current band."),
                upgrade.RequestedBand
            )
            : null;

    // One submission, so every item shares its fate. A failure that may follow a save holds them; a refusal
    // ManagementBe answered proves it holds nothing; anything else (a defect, nothing configured) sent nothing, so
    // what an earlier attempt left stands.
    private static void MarkWhetherCaseManagementMayHold(AccreditationChangeRequest draft, Exception ex)
    {
        foreach (var item in draft.Items)
        {
            item.CaseManagementMayHold = CaseWorkingSubmissionFailure.MayHold(ex)
                || (!CaseWorkingSubmissionFailure.ProvesNothingHeld(ex) && draft.IsFixed(item));
        }
        draft.SentToCaseManagement = draft.Items.Any(i => i.CaseManagementMayHold == true);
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
