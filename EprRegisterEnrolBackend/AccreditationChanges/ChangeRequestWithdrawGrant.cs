using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-676: grants a withdraw-overseas-site change request item: the approved ORS is withdrawn from the accreditation
/// as of the effective date the caseworker entered, which may be in the past or the future. The legacy site is no longer
/// selected and holds that date as its <c>validTo</c> (its answers stay, so the ORS can be added again; its BES evidence does not, and is asked for again);
/// its interim sites are withdrawn, under this ORS only. In the domain model the Accreditation is written in a new
/// version without the ORS's entry, and the ORS's interim sites are withdrawn in a new version of the ORS. The ORS itself
/// stays on the registration, Registered.
/// It runs inside the dual-write unit of work with the item's own write, so they all commit or roll back together.
/// </summary>
/// <remarks>
/// Safe to run again: a site already withdrawn on this date is not written again, an entry already removed is not
/// removed twice, and a versioned update that changes nothing writes nothing. A future date is stored and not waited for,
/// as an add-ORS grant stores a future <c>validFrom</c>: the ORS is Registered from the push.
/// </remarks>
internal static class ChangeRequestWithdrawGrant
{
    private const string NotApprovedMessage =
        "The overseas site is no longer approved on the accreditation, so its withdrawal cannot be granted.";

    /// <exception cref="ChangeRequestWriteConflictException">The legacy application changed since it was read.</exception>
    /// <exception cref="InvalidOperationException">The domain model lacks the application, Accreditation or ORS.</exception>
    public static async Task<IResult?> ApplyAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestSite item,
        DateTime validTo,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        if (changeRequest.ApplicationId is null)
            return Results.Conflict("The change request has no accreditation to grant it on.");

        // Mongo keeps dates to the millisecond: a date finer than that would not match what is read back on a replay.
        validTo = ToMilliseconds(validTo);
        var validToText = SiteApprovalDate.Format(validTo);

        var application = await applications.GetByIdAsync(
            changeRequest.OrganisationId,
            changeRequest.ApplicationId,
            session
        );
        var site = application?.OverseasSites?.Sites.Find(s => s.SiteId == item.SiteId && s.OrsId == item.OrsId);
        if (application is null || site is null)
            return Results.Conflict("The overseas site is no longer on the accreditation, so its withdrawal cannot be granted.");

        // Withdrawn already, on this date, is this grant's own earlier write; withdrawn any other way, there is
        // nothing to withdraw.
        if (!site.Selected && site.ValidTo != validToText)
            return Results.Conflict(NotApprovedMessage);

        if (site.Selected)
        {
            WithdrawSite(site, validTo);
            if (await applications.UpdateAsync(application, session) is null)
                throw new ChangeRequestWriteConflictException();
        }

        // The item keeps its own record of the interim sites it took. On a replay the ORS still holds them, unless it
        // has been added again since, which clears them: then what the item already recorded stands.
        if (site.WithdrawnInterimSiteIds.Count > 0 || item.WithdrawnInterimSiteIds is null)
            item.WithdrawnInterimSiteIds = [.. site.WithdrawnInterimSiteIds];

        // Without dual-write there is no session and no model to write, as for every other write path.
        if (session is not null)
        {
            await GrantInModelAsync(
                services.GetRequiredService<ApplicationGroupStores>(),
                application.Id!.Value,
                site,
                session,
                cancellationToken
            );
        }

        return null;
    }

    /// <summary>
    /// What the grant does to the ORS in the legacy document: it is no longer selected, it is valid to the date, and
    /// its active interim sites are withdrawn with it and recorded. RA-812: the dev seed uses it too, so the seeded
    /// withdrawal cannot drift from a real one.
    /// </summary>
    internal static void WithdrawSite(OverseasSiteModel site, DateTime validTo)
    {
        InterimSiteSync.Normalise(site);
        site.Selected = false;
        site.ValidTo = SiteApprovalDate.Format(validTo);
        // Its BES evidence is not kept: adding the ORS again asks for new evidence (RA-676 review, Q9 descoped).
        site.BesEvidence = null;
        var active = InterimSiteSync.Active(site).ToList();
        site.WithdrawnInterimSiteIds = active.Select(i => i.SiteId).ToList();
        foreach (var interim in active)
            InterimSiteStatusHistory.Withdraw(interim, validTo);
        InterimSiteSync.SyncMirror(site);
    }

    private static DateTime ToMilliseconds(DateTime instant)
    {
        var utc =
            instant.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(instant, DateTimeKind.Utc)
                : instant.ToUniversalTime();
        return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    private static async Task GrantInModelAsync(
        ApplicationGroupStores stores,
        ObjectId applicationId,
        OverseasSiteModel site,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var (entity, ors) = await ChangeRequestGrant.FindInModelAsync(
            stores,
            applicationId,
            site.OrsId,
            session,
            cancellationToken
        );
        var change = ChangeInfo.Of(ChangeReason.ChangeRequestWithdrawalGranted, applicationId, ors.OrsId);

        // The interim sites this grant withdrew, under this ORS only: an interim site shared with another ORS is that
        // ORS's own entry and is not touched (RA-676 Q7). One ORS version for all of them; a versioned update that
        // changes nothing writes nothing, so a replay is a no-op.
        foreach (var interim in InterimSiteSync.All(site).Where(i => site.WithdrawnInterimSiteIds.Contains(i.SiteId)))
            ChangeRequestUpdateGrant.ApplyInterim(ors, site, interim, InterimSiteStatus.Withdrawn);
        await stores.OverseasSites.Versions.UpdateAsync(ors, ors.Version, change, session, cancellationToken);

        // The Accreditation gains a version without the ORS, so the accreditation stops serving it as accredited.
        var accreditation =
            await ChangeRequestGrant.FindAccreditationAsync(stores, entity, session, cancellationToken)
            ?? throw new InvalidOperationException($"Application {applicationId} has no Accreditation.");
        if (accreditation.AccreditationOverseasSites.RemoveAll(e => e.OverseasSiteId == ors.EntityId) == 0)
            return;
        await stores.Accreditations.Versions.UpdateAsync(
            accreditation,
            accreditation.Version,
            change,
            session,
            cancellationToken
        );
    }
}
