using EprRegisterEnrolBackend.AccreditationApplication.Models;

namespace EprRegisterEnrolBackend.AccreditationApplication.Services;

/// <summary>
/// RA-928: whether an operator can start an application for a year, and how. One rule for the
/// seed and the re-accreditation offer, so the manage page only offers a year the seed will
/// start. It reads the latest earlier approval held here for the organisation, registration and
/// material (not the glass process, as <see
/// cref="IAccreditationApplicationPersistence.GetLatestPreviousAccreditationAsync"/>):
/// <list type="bullet">
/// <item>none (Withdrawn and Rejected count as none): a first application;</item>
/// <item>one with an accreditation number: a re-accreditation of it;</item>
/// <item>one without (approved before RA-927): not allowed, as the new number is a renewal of
/// that one.</item>
/// </list>
/// </summary>
public sealed class ReaccreditationRule(IAccreditationApplicationPersistence persistence)
{
    public async Task<ReaccreditationDecision> DecideAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int year
    )
    {
        var approval = await persistence.GetLatestPreviousApprovalAsync(
            organisationId,
            registrationId,
            materialType,
            year
        );
        if (approval is null)
            return new ReaccreditationDecision(ReaccreditationKind.FirstApplication, null);

        return string.IsNullOrEmpty(approval.AccreditationReference)
            ? new ReaccreditationDecision(ReaccreditationKind.NotAllowed, approval)
            : new ReaccreditationDecision(ReaccreditationKind.Reaccreditation, approval);
    }
}

public enum ReaccreditationKind
{
    FirstApplication,
    Reaccreditation,
    NotAllowed,
}

/// <param name="Approval">The latest earlier approval held here; null for a first application.</param>
public sealed record ReaccreditationDecision(
    ReaccreditationKind Kind,
    AccreditationApplicationModel? Approval
);
