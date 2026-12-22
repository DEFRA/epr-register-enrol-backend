using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Seeding;
using EprRegisterEnrolBackend.Utils;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>
/// Reshapes a legacy application's overseas and interim sites into ORS entities (design doc §6.1 steps 2 and 3).
/// Status, origin and numbering are decided by <see cref="ApplicationGroupMigrator"/>, not here.
/// </summary>
public static class LegacySiteMapper
{
    /// <summary>A new ORS holding the site's details, with no status, origin or interim sites set.</summary>
    public static OverseasSiteEntity NewOverseasSite(
        ObjectId registrationId,
        OverseasSiteModel site
    )
    {
        var entity = new OverseasSiteEntity { RegistrationId = registrationId };
        SeedEntityMapper.ApplyTo(entity, site);
        entity.Contact = Contact(site.ContactName, site.ContactEmail, site.ContactPhone);
        entity.OperationCodes = [.. site.OperationCodes];
        entity.RepatriatedLoads = site.RepatriatedLoads;
        entity.ConditionsOfExport = site.ConditionsOfExport;
        return entity;
    }

    /// <summary>
    /// The ORS with its details replaced by the site's, keeping what the model owns: identity, status, origin, the
    /// proposing application and the interim sites.
    /// </summary>
    public static OverseasSiteEntity WithDetailsOf(
        OverseasSiteEntity current,
        OverseasSiteModel site
    )
    {
        var next = NewOverseasSite(current.RegistrationId, site);
        next.EntityId = current.EntityId;
        next.Status = current.Status;
        next.Origin = current.Origin;
        next.ProposedByApplicationId = current.ProposedByApplicationId;
        next.AdoptFirstApproval(
            current.FirstApprovedAt,
            current.FirstApprovalSource,
            current.ReExValidFrom
        );

        next.InterimSites = current.InterimSites;
        next.Coordinates ??= current.Coordinates;
        return next;
    }

    /// <summary>An interim site entry under <paramref name="siteNumber"/>, with no status set.</summary>
    public static InterimSiteEntry ToInterimSite(InterimSiteModel site, string siteNumber) =>
        new()
        {
            SiteNumber = siteNumber,
            SiteName = site.SiteName,
            Address = new PostalAddress
            {
                Line1 = site.AddressLine1,
                Line2 = site.AddressLine2,
                TownOrCity = site.TownOrCity,
                Region = site.StateOrRegion,
                Postcode = site.Postcode,
                Country = site.Country,
            },
            Contact = Contact(site.ContactName, site.ContactEmail, site.ContactPhone),
            OperationCodes = [.. site.OperationCodes],
            CreatedAt = site.CreatedAt,
            RemovedAt = site.RemovedAt,
        };

    /// <summary>
    /// The ORS fields this application's copy of the site differs on, as the overlay its
    /// <see cref="ApplicationOverseasSiteEntry.ProposedChanges"/> holds; null when it matches.
    /// </summary>
    public static BsonDocument? ProposedChanges(OverseasSiteEntity current, OverseasSiteModel site)
    {
        var proposed = Details(NewOverseasSite(current.RegistrationId, site));
        var stored = Details(current);
        var changes = new BsonDocument(proposed.Where(e => !e.Value.Equals(stored[e.Name])));
        return changes.ElementCount > 0 ? changes : null;
    }

    /// <summary>
    /// The interim site fields this application's copy differs on, withdrawal included, as the overlay its
    /// <see cref="ApplicationInterimSiteEntry.ProposedChanges"/> holds; null when it matches.
    /// </summary>
    public static BsonDocument? InterimProposedChanges(
        InterimSiteEntry current,
        InterimSiteModel site
    )
    {
        var proposed = InterimDetails(ToInterimSite(site, current.SiteNumber));
        var stored = InterimDetails(current);
        var changes = new BsonDocument(proposed.Where(e => !e.Value.Equals(stored[e.Name])));
        return changes.ElementCount > 0 ? changes : null;
    }

    /// <summary>
    /// The interim site on <paramref name="ors"/> with <paramref name="siteNumber"/>, or the one the migration
    /// renumbered from it (found through its record of the old number). Shared by the migration and the sync.
    /// </summary>
    public static InterimSiteEntry? FindInterim(OverseasSiteEntity? ors, string siteNumber) =>
        ors?.InterimSites.Find(i =>
            i.SiteNumber == siteNumber || i.PreviousSiteNumbers.Contains(siteNumber)
        );

    /// <summary>
    /// The status a legacy interim site starts with in the model: Withdrawn when removed, whoever added it; Active
    /// when it was not added in an application; otherwise <paramref name="whenAdded"/>, which the caller decides from
    /// the applications holding it. Shared by the migration and the sync so the two cannot drift.
    /// </summary>
    public static InterimSiteStatus InterimStatus(
        InterimSiteModel interim,
        InterimSiteStatus whenAdded
    )
    {
        if (interim.RemovedAt is not null)
        {
            return InterimSiteStatus.Withdrawn;
        }

        return interim.IsNewSite ? whenAdded : InterimSiteStatus.Active;
    }

    /// <summary>
    /// RA-869: why an interim site is withdrawn, derived from the legacy ORS it sits on. A withdrawn interim site is
    /// <see cref="InterimWithdrawalCause.WithParentOrs"/> when the ORS's own withdrawal took it (its id is in
    /// <see cref="OverseasSiteModel.WithdrawnInterimSiteIds"/>, which only the pre-RA-667 withdrawal grant set and a
    /// re-add clears; RA-667's withdrawal leaves the interim sites as they were),
    /// otherwise <see cref="InterimWithdrawalCause.Independent"/>; an active interim site is
    /// <see cref="InterimWithdrawalCause.None"/>. The one place the model's withdrawal cause is decided, so the
    /// migration, the dual-write sync and the change-request grants cannot drift on it.
    /// </summary>
    /// <remarks>
    /// <see cref="InterimSiteModel.RemovedAt"/> decides it first: an interim site with no <c>RemovedAt</c> is
    /// <see cref="InterimWithdrawalCause.None"/> even if its id is in
    /// <see cref="OverseasSiteModel.WithdrawnInterimSiteIds"/> (inconsistent legacy data). The projection then omits
    /// it, so reconciliation would report a persistent difference for that application until the legacy data is fixed.
    /// </remarks>
    public static InterimWithdrawalCause WithdrawalCause(OverseasSiteModel ors, InterimSiteModel interim)
    {
        if (interim.RemovedAt is null)
        {
            return InterimWithdrawalCause.None;
        }

        return ors.WithdrawnInterimSiteIds.Contains(interim.SiteId)
            ? InterimWithdrawalCause.WithParentOrs
            : InterimWithdrawalCause.Independent;
    }

    /// <summary>Whether <paramref name="siteNumber"/> is in the current format: exactly three digits, such as <c>001</c>.</summary>
    public static bool IsThreeDigitNumber(string? siteNumber) =>
        siteNumber is { Length: 3 } && siteNumber.All(char.IsAsciiDigit);

    // RA-914: coordinates as an application's copy holds them (OverseasSiteModel trims to 10 d.p. as it is set), so an
    // ORS stored with more before that rule does not differ from the application copy it was made from.
    internal static BsonDocument Details(OverseasSiteEntity site) =>
        new()
        {
            { "siteName", Value(site.SiteName) },
            { "formattedAddress", Value(site.FormattedAddress) },
            { "address", site.Address?.ToBsonDocument() ?? (BsonValue)BsonNull.Value },
            { "country", Value(site.Country) },
            { "isEu", site.IsEu },
            { "isOecd", site.IsOecd },
            { "coordinates", Value(CoordinatesValidation.TrimToMaxDecimalPlaces(site.Coordinates)) },
            { "contact", site.Contact?.ToBsonDocument() ?? (BsonValue)BsonNull.Value },
            { "operationCodes", new BsonArray(site.OperationCodes) },
            { "baselOecdCodes", new BsonArray(site.BaselOecdCodes) },
            { "repatriatedLoads", Value(site.RepatriatedLoads) },
            {
                "conditionsOfExport",
                site.ConditionsOfExport is { } conditions ? (BsonValue)conditions : BsonNull.Value
            },
        };

    internal static BsonDocument InterimDetails(InterimSiteEntry site) =>
        new()
        {
            { "siteName", Value(site.SiteName) },
            { "address", site.Address?.ToBsonDocument() ?? (BsonValue)BsonNull.Value },
            { "contact", site.Contact?.ToBsonDocument() ?? (BsonValue)BsonNull.Value },
            { "operationCodes", new BsonArray(site.OperationCodes) },
            {
                "removedAt",
                site.RemovedAt is { } removedAt ? new BsonDateTime(removedAt) : BsonNull.Value
            },
        };

    private static ContactPerson? Contact(string? name, string? email, string? phone) =>
        string.IsNullOrWhiteSpace(name)
        && string.IsNullOrWhiteSpace(email)
        && string.IsNullOrWhiteSpace(phone)
            ? null
            : new ContactPerson
            {
                FullName = name,
                Email = email,
                Phone = phone,
            };

    private static BsonValue Value(string? value) =>
        value is null ? BsonNull.Value : new BsonString(value);
}
