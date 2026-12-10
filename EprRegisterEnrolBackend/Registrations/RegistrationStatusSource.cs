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
    /// The status ReEx gives in <paramref name="holder"/>. When ReEx could not answer, the domain model's status,
    /// with a warning: a caller that fails closed on a ReEx failure answers that first, as every caller answers a
    /// NotFound first. Fails, as bad ReEx data (not an upstream failure), when ReEx answered with a status that is
    /// missing or isn't one: ReEx is the master, so a stale status is no stand-in for its answer.
    /// </summary>
    public static ReExResult<RegistrationStatus> Resolve(
        RegistrationEntity current,
        ReExResult<RegistrationHolder> holder,
        ILogger logger
    )
    {
        if (!holder.IsSuccess)
        {
            logger.LogWarning(
                "ReEx could not give the status of registration {RegistrationId} ({ErrorKind}); using the domain "
                    + "model's {Status}, which may be stale",
                current.ReExRegistrationId,
                holder.Error?.Kind,
                current.Status
            );
            return ReExResult<RegistrationStatus>.Success(current.Status, 200);
        }

        return ReExRegistrationStatusMapper.Map(
            holder.Value!.RegistrationStatus,
            holder.Value.ReExOrganisationId ?? "",
            current.ReExRegistrationId,
            logger
        );
    }
}
