using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.ReadModel;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-497 T6 (RA-838 AC04/AC10): grants a tonnage band upgrade item when Case Management pushes its approval, which
/// it sends at confirm contact (Granted) with the approval date as the effective date. The legacy accreditation
/// application's planned tonnage band becomes the requested band. It runs inside the dual-write unit of work with the
/// item's own write, so they commit or roll back together.
/// </summary>
/// <remarks>Each write is skipped when it is already made, so a replayed grant writes nothing again.</remarks>
internal static class ChangeRequestTonnageGrant
{
    /// <summary>
    /// The date a granted band holds to: the accreditation's end, 31 December of its year, as a date (00:00 UTC). It is
    /// inclusive (review BE F8, <see cref="ChangeItemValidity"/>): the band holds for the whole of 31 December.
    /// </summary>
    public static DateTime AccreditationEnd(int year) => new(year, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Applies the grant to everything but the item, which the caller writes last. Returns a 409 before any write when
    /// there is nothing to grant: no accreditation, or one already on a higher band than the one asked for. One with no
    /// band recorded is on "Up to 500 tonnes" (<see cref="TonnageUpgradeCharges.CurrentBand"/>, RA-497 AC17).
    /// </summary>
    /// <exception cref="ChangeRequestWriteConflictException">The legacy application changed since it was read.</exception>
    public static async Task<IResult?> ApplyAsync(
        AccreditationChangeRequest changeRequest,
        TonnageBandUpgradeItem item,
        ChangeRequestDecision decision,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        if (changeRequest.AccreditationApplicationIdOf(item) is not { } applicationId)
            return Results.Conflict("The change request has no accreditation to grant it on.");
        var application = await applications.GetByIdAsync(changeRequest.OrganisationId, applicationId, session);
        if (application is null)
            return Results.Conflict("The accreditation is no longer there, so the tonnage band cannot be granted.");

        if (application.Prns.PlannedTonnageBand != item.RequestedBand)
        {
            if (!TonnageUpgradeCharges.IsUpgrade(TonnageUpgradeCharges.CurrentBand(application).Band, item.RequestedBand))
                return Results.Conflict(
                    "The accreditation is already on a higher tonnage band, so the upgrade cannot be granted."
                );
            application.Prns.PlannedTonnageBand = item.RequestedBand;
            if (await applications.UpdateAsync(application, session) is null)
                throw new ChangeRequestWriteConflictException();
        }

        // Without dual-write there is no session and no model to write, as for every other grant. The model's stores
        // are resolved only here: they exist only with dual-write on.
        if (session is not null)
            await GrantInModelAsync(
                services.GetRequiredService<ApplicationGroupStores>(),
                application.Id!.Value,
                item.RequestedBand,
                decision.EffectiveDate,
                session,
                cancellationToken
            );

        return null;
    }

    /// <summary>
    /// The model's Accreditation takes the band in a new version, recorded as a band change, with the approval date as
    /// the date the band was last changed (TonnageBandHistoryProjection reads the band's history from its versions).
    /// The unit of work's sync brings the Application version's PRNs section in line with the legacy band. Nothing is
    /// written when the Accreditation already holds both, so a replay is a no-op.
    /// </summary>
    /// <exception cref="InvalidOperationException">The domain model lacks the application or its Accreditation.</exception>
    private static async Task GrantInModelAsync(
        ApplicationGroupStores stores,
        ObjectId applicationId,
        PlannedTonnageBand requestedBand,
        DateTime approvedOn,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        // The lookup an upgrade's eligibility makes too (TonnageBandUpgradeEndpoints), so an upgrade the operator could
        // ask for finds its Accreditation here.
        var (entity, found) = await ModelAccreditations.FindAsync(stores, applicationId, session, cancellationToken);
        if (entity is null)
            throw new InvalidOperationException($"Application {applicationId} is not in the domain model.");
        var accreditation =
            found ?? throw new InvalidOperationException($"Application {applicationId} has no Accreditation.");

        var band = TonnageBandConversion.FromLegacy(requestedBand);
        if (accreditation.TonnageBand == band && accreditation.TonnageBandUpdatedAt == approvedOn)
            return;
        accreditation.TonnageBand = band;
        accreditation.TonnageBandUpdatedAt = approvedOn;
        await stores.Accreditations.Versions.UpdateAsync(
            accreditation,
            accreditation.Version,
            ChangeInfo.Of(ChangeReason.TonnageBandChanged, applicationId),
            session,
            cancellationToken
        );
    }
}
