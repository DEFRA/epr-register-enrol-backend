using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Utils;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-683: grants an update of a registered ORS's details. The details the operator changed are written to the ORS as a
/// new version of it, valid from when it is recorded (design A6: nothing is back-dated), and, when the registration has a current-year
/// Approved accreditation application, onto the ORS's unselected site on it, which the unit of work's sync links to
/// that ORS. The ORS stays registered: it is never selected, and its status and first approved date are not touched.
/// It runs in the dual-write unit of work with the item's own write, so they commit or roll back together.
/// </summary>
/// <remarks>
/// Safe to run again: each detail the update changed is applied over the ORS as it stands
/// (<see cref="UpdateOverseasSiteRules.GrantedDetails"/>), and an update that changes nothing writes nothing, as the
/// versioned store keeps no version for unchanged content. Every check runs before any write.
/// </remarks>
internal static class ChangeRequestRegisteredUpdateGrant
{
    /// <exception cref="ChangeRequestWriteConflictException">The legacy application changed since it was read.</exception>
    /// <exception cref="InvalidOperationException">
    /// The domain model lacks the registration, or the stored item would remove every recycling operation.
    /// </exception>
    public static async Task<IResult?> ApplyAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestSite item,
        ChangeRequestDecision decision,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        if (
            changeRequest.SubmittedAt is null
            || string.IsNullOrWhiteSpace(item.OrsId)
            || changeRequest.RegistrationId is not { } reExRegistrationId
        )
            return Results.Conflict("The change request has no submission date, ORS id or registration to grant it on.");

        // RA-856: an answer to a query on the update is granted over what the update proposed.
        QueriedItemRules.FoldUpdateAnswers(item, null);

        // Only a broken stored item grants no recycling operations; writing none would wipe the ORS's.
        var probe = new OverseasSiteDetails { OperationCodes = [] };
        if (UpdateOverseasSiteRules.GrantedDetails(probe, item).OperationCodes is null)
        {
            services
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger(nameof(ChangeRequestRegisteredUpdateGrant))
                .LogError(
                    "Registered ORS update has no recycling operations to grant. ChangeRequestId={ChangeRequestId} ItemId={ItemId}",
                    changeRequest.RequestId,
                    item.ItemId
                );
            throw new InvalidOperationException(
                $"Change request {changeRequest.RequestId} item {item.ItemId} has no recycling operations to grant."
            );
        }

        // Without dual-write there is no session and no model to write, as for every other write path.
        ChangeRequestNewSiteGrant.ModelGrant? model = null;
        if (session is not null)
        {
            model = await ChangeRequestNewSiteGrant.ReadModelAsync(
                services,
                reExRegistrationId,
                item.OrsId,
                session,
                cancellationToken
            );
            if (model.Ors is not { Status: OverseasSiteStatus.Active })
                return Results.Conflict($"The registration has no active ORS {item.OrsId}, so its update cannot be granted.");
        }

        var accreditation = await ChangeRequestNewSiteGrant.AccreditationAsync(
            applications,
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<TimeProvider>(),
            changeRequest,
            decision.EffectiveDate,
            session
        );
        var legacy = accreditation?.OverseasSites?.Sites.Find(s => s.OrsId == item.OrsId);
        if (legacy is { Selected: true })
            return Results.Conflict($"ORS {item.OrsId} is now approved on the accreditation, so its registered update cannot be granted.");

        if (accreditation is not null && legacy is not null)
        {
            var before = legacy.ToBsonDocument();
            ApplyToLegacy(legacy, UpdateOverseasSiteRules.GrantedDetails(OverseasSiteDetails.FromRegistered(legacy), item));
            if (!legacy.ToBsonDocument().Equals(before) && await applications.UpdateAsync(accreditation, session) is null)
                throw new ChangeRequestWriteConflictException();
        }

        if (model?.Ors is { } ors)
        {
            var details = UpdateOverseasSiteRules.GrantedDetails(Details(ors), item);
            if (details != Details(ors))
            {
                Apply(ors, details);
                await services
                    .GetRequiredService<OverseasSiteVersionStore>()
                    .Versions.UpdateAsync(
                        ors,
                        ors.Version,
                        ChangeInfo.Of(ChangeReason.ChangeRequestGranted, orsId: ors.OrsId),
                        session,
                        cancellationToken
                    );
            }
        }

        return null;
    }

    private static OverseasSiteDetails Details(OverseasSiteEntity ors) =>
        new()
        {
            SiteName = ors.SiteName,
            AddressLine1 = ors.Address?.Line1,
            AddressLine2 = ors.Address?.Line2,
            TownOrCity = ors.Address?.TownOrCity,
            StateOrRegion = ors.Address?.Region,
            Postcode = ors.Address?.Postcode,
            Country = ors.Country,
            Coordinates = ors.Coordinates,
            ContactName = ors.Contact?.FullName,
            ContactEmail = ors.Contact?.Email,
            ContactPhone = ors.Contact?.Phone,
            RepatriatedLoads = ors.RepatriatedLoads,
            OperationCodes = [.. ors.OperationCodes],
        };

    private static void Apply(OverseasSiteEntity ors, OverseasSiteDetails details)
    {
        ors.SiteName = details.SiteName;
        ors.Address ??= new PostalAddress();
        ors.Address.Line1 = details.AddressLine1;
        ors.Address.Line2 = details.AddressLine2;
        ors.Address.TownOrCity = details.TownOrCity;
        ors.Address.Region = details.StateOrRegion;
        ors.Address.Postcode = details.Postcode;
        ors.Address.Country = details.Country;
        ors.FormattedAddress = OverseasSiteAddress.Format(details.AddressLine1, details.TownOrCity, details.Country);
        ors.Country = details.Country;
        ors.IsEu = details.Country is { } eu && CountryClassifications.IsEu(eu);
        ors.IsOecd = details.Country is { } oecd && CountryClassifications.IsOecd(oecd);
        ors.Coordinates = details.Coordinates;
        ors.Contact ??= new ContactPerson();
        ors.Contact.FullName = details.ContactName;
        ors.Contact.Email = details.ContactEmail;
        ors.Contact.Phone = details.ContactPhone;
        ors.OperationCodes = [.. details.OperationCodes!];
    }

    // The unselected legacy site as the new ORS grant writes it: the details, with the address as one line.
    private static void ApplyToLegacy(OverseasSiteModel site, OverseasSiteDetails details)
    {
        site.SiteName = details.SiteName ?? site.SiteName;
        site.AddressLine1 = details.AddressLine1;
        site.AddressLine2 = details.AddressLine2;
        site.TownOrCity = details.TownOrCity;
        site.StateOrRegion = details.StateOrRegion;
        site.Postcode = details.Postcode;
        site.Country = details.Country;
        site.SiteAddress = OverseasSiteAddress.Format(details.AddressLine1, details.TownOrCity, details.Country);
        site.IsEu = details.Country is { } eu && CountryClassifications.IsEu(eu);
        site.IsOecd = details.Country is { } oecd && CountryClassifications.IsOecd(oecd);
        site.Coordinates = details.Coordinates;
        site.ContactName = details.ContactName;
        site.ContactEmail = details.ContactEmail;
        site.ContactPhone = details.ContactPhone;
        site.OperationCodes = [.. details.OperationCodes!];
    }
}
