using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;

namespace EprRegisterEnrolBackend.Registrations;

/// <summary>
/// RA-885: where a registration's status comes from. ReEx masters registration data, so it is the status ReEx gives
/// in the registration holder lookup the caller has already made. The domain model's copy is only what the seed last
/// copied (RA-806, corrected once by RA-816's backfill), and goes stale when ReEx approves, rejects or cancels the
/// registration afterwards. Every read of a registration's status for a decision goes through here, so when the
/// domain model comes to own registration data this is the one place to change.
/// </summary>
public static class RegistrationStatusSource
{
    /// <summary>
    /// The status ReEx gives in <paramref name="holder"/>. The domain model's status, with a warning, when ReEx
    /// could not answer, or answered with a status that is missing or isn't one of ReEx's (epr-backend's
    /// REGISTRATION_STATUS: created, approved, cancelled, rejected), which the mapper logs at Error as bad data. A
    /// caller that fails closed on a ReEx failure answers that first, as every caller answers a NotFound first.
    /// </summary>
    public static RegistrationStatus Resolve(
        RegistrationEntity current,
        ReExResult<RegistrationHolder> holder,
        ILogger logger
    )
    {
        if (holder.IsSuccess)
        {
            var reExStatus = ReExRegistrationStatusMapper.Map(
                holder.Value!.RegistrationStatus,
                holder.Value.ReExOrganisationId ?? "",
                current.ReExRegistrationId,
                logger
            );
            if (reExStatus.IsSuccess)
                return reExStatus.Value;
        }

        logger.LogWarning(
            "ReEx gave no usable status for registration {RegistrationId} ({ErrorKind}); using the domain model's "
                + "{Status}, which may be stale",
            current.ReExRegistrationId,
            holder.Error?.Kind.ToString() ?? "unrecognised status",
            current.Status
        );
        return current.Status;
    }
}
