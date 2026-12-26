using System.Globalization;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.DomainModel.Entities;

namespace EprRegisterEnrolBackend.AccreditationApplication.Adapters;

public interface ICaseWorkingApiAdapter
{
    Task<CaseWorkingSubmissionResult> SubmitApplicationAsync(
        AccreditationApplicationModel application,
        CancellationToken cancellationToken = default
    );

    // RA-492, RA-739: sends a submitted change request to ManagementBe as one submission (RA-767), which
    // creates one work item per site, all or none. Returns the submission reference they share and each site's
    // own work item id and in-year change reference (format: see "Application reference" in
    // ManagementBe's docs/work-items.md). Throws HttpRequestException unless every submitted site
    // came back with a reference; the caller reopens the request on any failure.
    // RA-659: the applicant is the request's accreditation, or for a request holding none its registration.
    Task<ChangeRequestSubmissionResult> SubmitChangeRequestAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestApplicant applicant,
        CancellationToken cancellationToken = default
    );

    // NotificationStatus is null | "sent" | "failed", derived from the linked work item's audit
    // log; SlaDueDate (RA-415) comes straight off the same work item response — the Case
    // Management service's SLA due date is the Registration & Accreditation service's single
    // source of truth for "Due date", so no separate lookup is needed.
    // Must never throw: a missing link, an unreachable ManagementBe, or a malformed response
    // all degrade to an all-null result rather than failing the caller's GetById response
    // (RA102-j7s).
    Task<NotificationStatusResult> GetNotificationStatusAsync(
        AccreditationApplicationModel application,
        CancellationToken cancellationToken = default
    );

    // Calls ManagementBe's resume-from-query action (RA-311 MBE-1) with the resubmitted section
    // keys, current values of those sections, and the submitter's contact details. Unlike
    // GetNotificationStatusAsync this is allowed to throw — the caller (Resubmit) must know
    // whether the call succeeded before persisting the Queried -> Updated transition.
    Task<ResumeFromQueryResult> ResumeFromQueryAsync(
        AccreditationApplicationModel application,
        QuerySubmitterContactDetails contactDetails,
        IReadOnlyList<string> sectionKeys,
        CancellationToken cancellationToken = default
    );

    // RA-698: tells ManagementBe the operator has answered the regulator's query on an add-ORS item: the changed
    // ORS and interim-site values, the new BES files, and who answered. Allowed to throw, and called before the
    // item is saved as Updated, as ResumeFromQueryAsync is for an application.
    Task<ResumeFromQueryResult> ResumeChangeRequestItemFromQueryAsync(
        ChangeRequestSite item,
        QuerySubmitterContactDetails contactDetails,
        ChangeRequestQueryResponse response,
        CancellationToken cancellationToken = default
    );

    // RA-720: tells ManagementBe GOV.UK Pay has confirmed a card payment covering this work item. Never throws:
    // Retry when it could not be told this time (unreachable, 409, 5xx), Rejected when it refused the notice as
    // invalid (400), which sending it again won't change.
    Task<CardPaymentNoticeResult> RecordCardPaymentAsync(
        Guid workItemId,
        CardPaymentNotice payment,
        CancellationToken cancellationToken = default
    );

    // RA-867: asks ManagementBe to correct the ORS IDs its work items hold, as the last step of an ORS ID alignment,
    // while the alignment's transaction is still open. Never throws: an unreachable or misconfigured ManagementBe is
    // NotApplied, so the alignment rolls back. On a refusal, UpdatedWorkItemIds names any work items ManagementBe
    // changed anyway (only a race there does that), so they can be put back.
    Task<CaseManagementOrsIdResult> CorrectOrsIdsAsync(
        CaseManagementOrsIdCorrection correction,
        string userId,
        string? userName,
        CancellationToken cancellationToken = default
    );

    // RA-872: asks ManagementBe to renumber the interim sites its work items hold after the domain model migration
    // renumbered them, on behalf of the migration. Never throws: an unreachable, misconfigured or failing ManagementBe
    // is NotReached, and the renumbering is sent again later.
    Task<CaseManagementInterimSiteRenumberingResult> RenumberInterimSitesAsync(
        CaseManagementInterimSiteRenumbering renumbering,
        CancellationToken cancellationToken = default
    );

    // Courtesy notification fired after a new ORS or interim site is saved (RA-294 AC05 /
    // RA-297 AC04) — not part of the save transaction, so like GetNotificationStatusAsync this
    // must never throw. siteNumber is only populated when siteType == "interim".
    Task NotifySiteAddedAsync(
        AccreditationApplicationModel application,
        string siteType,
        string orsId,
        string? siteNumber,
        bool isNewSite,
        CancellationToken cancellationToken = default
    );

    // Calls ManagementBe's withdraw action (RA-252) so the linked work item — and its
    // automatic audit trail — reflect the withdrawal. Like ResumeFromQueryAsync this is
    // allowed to throw: the caller (Withdraw) must know whether the call succeeded before
    // persisting the Withdrawn transition. contactDetails identifies the user actually
    // withdrawing now, not the application's original submitter.
    Task<WithdrawResult> WithdrawApplicationAsync(
        AccreditationApplicationModel application,
        QuerySubmitterContactDetails contactDetails,
        string reason,
        CancellationToken cancellationToken = default
    );

    // RA-930: asks ManagementBe to record an accreditation approved off service as a re-accreditation case that is
    // already approved (POST /work-items/re-accreditation/off-service-imports). ManagementBe sends no email and pushes
    // nothing back, and keys the case on the application's id, so asking again hands back the same case. Never throws:
    // anything that stops the case being recorded is NotImported with the reason, for the caller to log and retry.
    Task<OffServiceCaseImportResult> ImportOffServiceAccreditationAsync(
        AccreditationApplicationModel application,
        OffServiceCaseImport import,
        CancellationToken cancellationToken = default
    );
}

/// <summary>RA-930: what Case Management records about an accreditation approved off service, beyond the application.</summary>
/// <param name="AccreditationNumber">The number it was approved with.</param>
/// <param name="AccreditationStartDate">The date it is valid from.</param>
/// <param name="Reason">Why it was imported, for the case's history.</param>
/// <param name="Source">Where the import came from, for the case's history.</param>
public sealed record OffServiceCaseImport(
    string AccreditationNumber,
    DateOnly AccreditationStartDate,
    string Reason,
    string Source
);

/// <summary>
/// RA-930: whether Case Management recorded the case. When it did, its application reference and work item id; when
/// not, why not.
/// </summary>
public sealed record OffServiceCaseImportResult(
    bool IsImported,
    string? CaseReference,
    Guid? WorkItemId,
    string? Failure
)
{
    public static OffServiceCaseImportResult Imported(string caseReference, Guid? workItemId) =>
        new(true, caseReference, workItemId, null);

    public static OffServiceCaseImportResult NotImported(string failure) => new(false, null, null, failure);
}

// CaseReference is ManagementBe's case reference for an application: its AP reference (format:
// see "Application reference" in ManagementBe's docs/work-items.md). WorkItemId is null when
// ManagementBe's response didn't carry a usable id (e.g. unparseable body) — that must not fail
// the submission, since the reference is already known.
public sealed record CaseWorkingSubmissionResult(string CaseReference, Guid? WorkItemId);

// RA-739: ManagementBe's answer to a change request: the submission reference shared by its work
// items, and one entry per submitted site, in the request's site order.
// RA-767: a request is one submission, so SubmissionReferences holds its one reference. SubmissionReference is
// the first, or null if there are none.
// RA-497: a tonnage band upgrade request has no sites; its one work item is TonnageBandUpgrade.
public sealed record ChangeRequestSubmissionResult(
    IReadOnlyList<SiteWorkItemResult> Sites,
    IReadOnlyList<string> SubmissionReferences,
    WorkItemReferenceResult? TonnageBandUpgrade = null
)
{
    public string? SubmissionReference => SubmissionReferences.Count > 0 ? SubmissionReferences[0] : null;
}

/// <summary>
/// RA-659: who a change request is made by, as Case Management's payload names them. From the request's accreditation
/// when it holds one, whose ORSs its accreditation items are sent against; otherwise from its registration, with the
/// organisation name ReEx holds and the organisation id (the operator's org number) as the request is keyed.
/// </summary>
public sealed record ChangeRequestApplicant(
    AccreditationApplicationModel? Accreditation,
    string? OrganisationName,
    string? RegistrationReference,
    Nation? Nation,
    string? WasteProcessingType,
    int? OrgNumber
)
{
    public static ChangeRequestApplicant From(AccreditationApplicationModel accreditation) =>
        new(
            accreditation,
            accreditation.OrganisationName,
            accreditation.RegistrationReference,
            accreditation.Nation,
            accreditation.WasteProcessingType,
            accreditation.OrgId
        );

    public static ChangeRequestApplicant FromRegistration(
        RegistrationEntity registration,
        string? organisationName,
        string organisationId
    ) =>
        new(
            null,
            organisationName,
            registration.RegistrationNumber,
            registration.Nation,
            // As an accreditation application holds it: "exporter" or "reprocessor".
            registration.WasteProcessingType.ToString().ToLowerInvariant(),
            int.TryParse(
                organisationId,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var orgNumber
            )
                ? orgNumber
                : null
        );
}

// WorkItemId is null when ManagementBe's entry carried no usable id; the reference is what counts.
public sealed record SiteWorkItemResult(int SiteId, string CaseReference, Guid? WorkItemId);

// RA-497: a work item that is no site's, such as a tonnage band upgrade's IYC-TON reference and id.
public sealed record WorkItemReferenceResult(string CaseReference, Guid? WorkItemId);

// RA-698: what an operator's response to a queried item carries to ManagementBe. Site holds only the ORS values that
// changed, keyed as the item's editable fields (siteName, addressLine1, ..., rejectedLoadsArrangements); each
// interim site holds its siteId, siteNumber and only the values that changed. RemovedBesFileIds (optional, null or
// empty when none) are BES files an earlier send of this round carried that the operator has since deleted (from
// another tab): ManagementBe removes them from the site's evidence.
public sealed record ChangeRequestQueryResponse(
    DateTime SubmittedAt,
    IReadOnlyDictionary<string, string?> Site,
    IReadOnlyList<InterimSiteResponse> InterimSites,
    IReadOnlyList<BesEvidenceFileModel> NewBesFiles,
    IReadOnlyList<string>? RemovedBesFileIds = null,
    IReadOnlyList<AddedInterimSiteResponse>? AddedInterimSites = null,
    IReadOnlyList<RemovedInterimSiteResponse>? RemovedInterimSites = null
);

// RA-856 AC02B: an interim site the operator added in the response, by the id of the add change it becomes (it has no
// siteId or siteNumber until granted), with its full details. The lists are the response so far, not a delta: ManagementBe
// replaces what an earlier send of this round put on the item.
public sealed record AddedInterimSiteResponse(Guid ChangeId, EprRegisterEnrolBackend.AccreditationChanges.InterimSiteDetails Details);

// RA-856 AC02B: an interim site the operator removed in the response: an existing one (by its siteId and siteNumber), or
// one the item was submitted with (by the changeId of its add).
public sealed record RemovedInterimSiteResponse(int? SiteId, string? SiteNumber, Guid? ChangeId = null);

// RA-667: an interim site the item adds has no siteId or siteNumber until it is granted, so it carries the ChangeId of
// its add change (the item's interimSiteChanges entry case management holds) instead.
public sealed record InterimSiteResponse(
    int? SiteId,
    string? SiteNumber,
    IReadOnlyDictionary<string, string?> Changes,
    Guid? ChangeId = null
);

public sealed record NotificationStatusResult(string? NotificationStatus, DateTime? SlaDueDate);

public sealed record ResumeFromQueryResult(ResumeFromQueryOutcome Outcome)
{
    public static readonly ResumeFromQueryResult Resumed = new(ResumeFromQueryOutcome.Resumed);
    public static readonly ResumeFromQueryResult Refused = new(ResumeFromQueryOutcome.Refused);
    public static readonly ResumeFromQueryResult Failed = new(ResumeFromQueryOutcome.Failed);

    public bool IsSuccess => Outcome == ResumeFromQueryOutcome.Resumed;
}

// RA-884: Refused means ManagementBe answered 409 (the item is no longer queried there, e.g. a determination is
// closing the query), which the caller tells apart from an outage. Failed is every other problem.
public enum ResumeFromQueryOutcome
{
    Resumed,
    Refused,
    Failed,
}

// Refused means ManagementBe answered 409: the application has already been decided.
// Failed is every other problem, which the caller still reports as a service fault.
public enum WithdrawResult
{
    Succeeded,
    Refused,
    Failed,
}

/// <summary>RA-720: whether ManagementBe recorded a card payment notice.</summary>
public enum CardPaymentNoticeResult
{
    Recorded,

    /// <summary>Not told this time (unreachable, timed out, 409 or 5xx): try again on the next read.</summary>
    Retry,

    /// <summary>Refused as invalid (400), such as an amount that doesn't match the charge: needs fixing by hand.</summary>
    Rejected,
}

/// <summary>RA-720: a confirmed GOV.UK Pay card payment, as ManagementBe records it on one work item.</summary>
public sealed record CardPaymentNotice(
    int AmountPence,
    int TotalPaidPence,
    string? PaymentReference,
    DateTime PaidAt,
    string GovUkPayPaymentId
);
