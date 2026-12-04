using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

/// <summary>
/// RA-659: submits a change request whose applicant is its accreditation, as every change request was before a
/// request could hold none.
/// </summary>
internal static class CaseWorkingApiAdapterTestExtensions
{
    public static Task<ChangeRequestSubmissionResult> SubmitChangeRequestAsync(
        this ICaseWorkingApiAdapter adapter,
        AccreditationChangeRequest changeRequest,
        AccreditationApplicationModel accreditation,
        CancellationToken cancellationToken = default
    ) =>
        adapter.SubmitChangeRequestAsync(
            changeRequest,
            ChangeRequestApplicant.From(accreditation),
            cancellationToken
        );
}
