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
/// after the effective date the caseworker entered, which may be in the past or the future. The legacy site is no longer
/// selected and holds that date as its <c>validTo</c>, the last day it is accredited (review BE F8: inclusive,
/// <see cref="ChangeItemValidity"/>). Its answers stay, so the ORS can be added again; its BES evidence does not, and
/// is asked for again.
/// RA-667: its interim sites are left alone: the ORS's withdrawn state makes them inactive for the accreditation, and
/// only an operator's Remove sets an interim site's <c>RemovedAt</c>, so an ORS added again has them back as they were.
/// In the domain model the Accreditation is written in a new version without the ORS's entry. The ORS itself stays on
/// the registration, Registered, unchanged.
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
    /// What the grant does to the ORS in the legacy document: it is no longer selected and it is valid to the date;
    /// its interim sites are left alone (RA-667). RA-812: the dev seed uses it too, so the seeded withdrawal cannot
    /// drift from a real one.
    /// </summary>
    internal static void WithdrawSite(OverseasSiteModel site, DateTime validTo)
    {
        site.Selected = false;
        site.ValidTo = SiteApprovalDate.Format(validTo);
        // Its BES evidence is not kept: adding the ORS again asks for new evidence (RA-676 review, Q9 descoped).
        site.BesEvidence = null;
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
