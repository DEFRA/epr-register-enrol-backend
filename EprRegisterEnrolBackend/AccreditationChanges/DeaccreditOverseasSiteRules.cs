using EprRegisterEnrolBackend.AccreditationApplication.Models;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-676 rules for a deaccredit-overseas-site item, which withdraws an accredited ORS, with its interim sites, from the
/// accreditation. Operators see "Withdraw"; the code says deaccredit because "Withdrawn" already means a cancelled item.
/// The item holds no answers, evidence or charge, so the only thing it can be missing is an ORS still accredited. The
/// rules every item shares (charging, grouping, the view) stay in <see cref="ChangeRequestRules"/>.
/// </summary>
public static class DeaccreditOverseasSiteRules
{
    /// <summary>The key a withdrawal is reported under when its ORS is no longer accredited.</summary>
    public const string NotAccredited = "withdrawSite";

    public const string NotAccreditedMessage =
        "This overseas reprocessing site is no longer approved, so it can't be withdrawn. Remove it from the request.";

    /// <summary>A withdrawal is complete while its ORS is still accredited on the accreditation.</summary>
    public static List<string> MissingFields(OverseasSiteModel? site) =>
        site is not null
        && ChangeRequestRules.AccreditationStatus(site) == SiteAccreditationStatus.Accredited
            ? []
            : [NotAccredited];
}
