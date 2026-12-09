using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>
/// Shared scaffolding for the model backfills that fill a value a legacy application holds but an Application version
/// written before a feature existed does not. For one legacy id it reads the current model version, fills it from the
/// legacy document when the version still lacks the value, and writes a new version; a retry absorbs a concurrent
/// write. The migration cannot do this — it skips applications already in the model — so each backfill runs at
/// startup. RA-868 (<see cref="InterimSiteStatusHistoryBackfill"/>) and RA-869 (<see cref="WithdrawalCauseBackfill"/>)
/// share it; each supplies the ids to visit, the fill, and the reason the new version is written under.
/// </summary>
public abstract class LegacyApplicationBackfill(
    IVersionedPersistence<ApplicationEntity> applications,
    IAccreditationApplicationPersistence legacy
)
{
    private const int MaxAttempts = 3;

    /// <summary>The reason a filled version is written under.</summary>
    protected abstract ChangeReason Reason { get; }

    /// <summary>Fills the model details from the legacy application's sites; returns whether anything changed.</summary>
    protected abstract bool Fill(
        AccreditationDetails details,
        AccreditationApplicationOverseasSites legacySites
    );

    /// <summary>
    /// Fills one application, retrying on a concurrent write: whoever wrote the version meanwhile need not have filled
    /// the value. <see cref="FillAsync"/> does nothing when the version already holds it, so a retry is safe.
    /// </summary>
    protected async Task<bool> FillWithRetryAsync(ObjectId id, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt < MaxAttempts; attempt++)
        {
            try
            {
                return await FillAsync(id, cancellationToken);
            }
            catch (VersionConflictException)
            {
                // Try again on the newer version.
            }
        }

        return await FillAsync(id, cancellationToken);
    }

    private async Task<bool> FillAsync(ObjectId id, CancellationToken cancellationToken)
    {
        var application = await applications.Versions.GetCurrentAsync(
            id,
            cancellationToken: cancellationToken
        );
        // Not in the model yet: the migration copies the value with everything else.
        if (application?.Details is not AccreditationDetails details)
        {
            return false;
        }

        var source = await legacy.GetByIdAsync(application.ReExOrganisationId, id.ToString());
        if (source?.OverseasSites is not { } sites || !Fill(details, sites))
        {
            return false;
        }

        await applications.UpdateAsync<AccreditationDetails>(
            application,
            application.Version,
            new ChangeInfo { Reason = Reason },
            cancellationToken: cancellationToken
        );
        return true;
    }
}
