using EprRegisterEnrolBackend.DomainModel.Migration;

namespace EprRegisterEnrolBackend.DomainModel.Reconciliation;

/// <summary>
/// Which legacy fields each kind of conflict explains, so a conflict only accepts the differences it accounts for and
/// cannot hide unrelated drift on the same application. A kind not listed here explains no field.
/// </summary>
internal static class ConflictExplanations
{
    private const string Site = "overseasSites.sites[].";

    private static readonly string[] s_siteDetails = new[]
    {
        "siteName",
        "siteAddress",
        "addressLine1",
        "addressLine2",
        "townOrCity",
        "country",
        "coordinates",
        "contactName",
        "contactEmail",
        "contactPhone",
        "operationCodes",
        "code1",
        "code2",
        "code3",
        "repatriatedLoads",
        "conditionsOfExport",
        "isEu",
        "isOecd",
    }
        .Select(field => Site + field)
        .ToArray();

    private static readonly string[] s_interimSiteDetails = new[]
    {
        "siteName",
        "country",
        "addressLine1",
        "addressLine2",
        "townOrCity",
        "stateOrRegion",
        "postcode",
        "contactName",
        "contactEmail",
        "contactPhone",
        "operationCodes",
        "removedAt",
    }
        .SelectMany(field =>
            new[] { $"{Site}interimSites[].{field}", $"{Site}interimSite.{field}" }
        )
        .ToArray();

    private static readonly Dictionary<MigrationConflictKind, string[]> s_fields = new()
    {
        [MigrationConflictKind.OrsDetailsDiffer] = s_siteDetails,
        [MigrationConflictKind.ReExDetailsDiffer] = s_siteDetails,
        [MigrationConflictKind.InterimSiteDetailsDiffer] = s_interimSiteDetails,
        [MigrationConflictKind.RegistrationNumberDiffers] =
        [
            "registrationReference",
            "previousRegistrationNumbers",
        ],
        [MigrationConflictKind.SiteApprovalDatesDiffer] = [Site + "validFrom"],
        [MigrationConflictKind.SeededDetailsDiffer] =
        [
            "organisationName",
            "companiesHouseNumber",
            "companyRegisteredAddress",
            "companyRegisterAddressPostcode",
            "isUkRegisteredAddress",
            "submitterContactDetails",
            "siteAddress",
            "permitNumbers",
        ],
    };

    public static bool Explains(IReadOnlyCollection<MigrationConflictKind> kinds, string path) =>
        kinds.Any(kind =>
            s_fields.TryGetValue(kind, out var fields)
            && Array.Exists(
                fields,
                field => path == field || path.StartsWith(field + ".", StringComparison.Ordinal)
            )
        );

    /// <summary>
    /// Whether a conflict accepts this difference: it explains the field, and the field is not one only the model holds.
    /// A value only the model holds is never accepted, because nothing on the legacy side explains it.
    /// </summary>
    public static bool Accepts(
        DocumentDifferences differences,
        IReadOnlyCollection<MigrationConflictKind> kinds,
        string path
    ) => !differences.ModelOnly.Contains(path) && Explains(kinds, path);

    /// <summary>The differences no recorded conflict accepts.</summary>
    public static HashSet<string> Unaccepted(
        DocumentDifferences differences,
        IReadOnlyCollection<MigrationConflictKind> kinds
    ) => [.. differences.Paths.Where(path => !Accepts(differences, kinds, path))];
}
