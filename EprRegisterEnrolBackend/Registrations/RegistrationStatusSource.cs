using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;

namespace EprRegisterEnrolBackend.Registrations;

/// <summary>
/// RA-885: where a registration's status comes from. ReEx masters registration data, so it is the status ReEx gives
/// in the registration holder lookup the caller has already made. The domain model's copy is only what the seed last
/// copied (RA-806, corrected once by RA-816's backfill), and goes stale when ReEx approves, rejects or cancels the
/// registration afterwards, so it is never used in ReEx's place: without a status from ReEx there is none. Every
/// read of a registration's status for a decision goes through here, so when the domain model comes to own
/// registration data this is the one place to change.
/// </summary>
public static class RegistrationStatusSource
{
    /// <summary>
    /// The status ReEx gives in <paramref name="holder"/>. Fails, logged at Error, when ReEx could not answer (503,
    /// with ReEx's error), or answered with a status that is missing or isn't one of ReEx's (epr-backend's
    /// REGISTRATION_STATUS: created, approved, cancelled, rejected), which the mapper fails as bad data (500). A
    /// caller answers a NotFound first. <paramref name="organisationId"/> is the organisation ReEx was asked about,
    /// for the log.
    /// </summary>
    public static ReExResult<RegistrationStatus> Resolve(
        RegistrationEntity current,
        ReExResult<RegistrationHolder> holder,
        string organisationId,
        ILogger logger
    )
    {
        if (holder.IsSuccess)
            return Resolve(holder.Value!, current.ReExRegistrationId, logger);

        logger.LogError(
            "ReEx could not give the status of registration {RegistrationId} under organisation {OrganisationId} "
                + "({ErrorKind})",
            current.ReExRegistrationId,
            organisationId,
            holder.Error?.Kind
        );
        return ReExResult<RegistrationStatus>.Fail(
            holder.Error ?? new ReExError(ReExErrorKind.ServerError),
            StatusCodes.Status503ServiceUnavailable
        );
    }

    /// <summary>
    /// RA-925: the status ReEx gives in <paramref name="holder"/>, from a lookup that has already succeeded, for the
    /// registration with ReEx id <paramref name="reExRegistrationId"/>, which the domain model may have no record of.
    /// Fails as the other overload does when ReEx's status is missing or isn't one of ReEx's (500).
    /// </summary>
    public static ReExResult<RegistrationStatus> Resolve(
        RegistrationHolder holder,
        string? reExRegistrationId,
        ILogger logger
    ) =>
        ReExRegistrationStatusMapper.Map(
            holder.RegistrationStatus,
            holder.ReExOrganisationId,
            reExRegistrationId,
            logger
        );
}
