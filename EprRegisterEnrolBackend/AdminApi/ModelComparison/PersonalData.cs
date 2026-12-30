using System.Text.RegularExpressions;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.AdminApi.ModelComparison;

/// <summary>
/// RA-931: which fields of a Legacy application are personal data, so the model comparison never returns their values.
/// The rule is the Admin UI's (<c>src/server/common/helpers/mask-personal-data.js</c> in epr-register-enrol-admin),
/// copied so the values never leave this service: a field is personal when any part of its path is a personal field
/// name, when it sits under a section masked whole, or when its name ends in "email". Company data on Companies House
/// (the registered office address and postcode) is not personal, on purpose, as there. A string that looks like an
/// email address is never returned, wherever it is.
/// </summary>
internal static partial class PersonalData
{
    /// <summary>mask-personal-data.js <c>ADDRESS_FIELDS</c>.</summary>
    internal static readonly string[] AddressFields =
    [
        "address",
        "noticeAddress",
        "formattedAddress",
        "siteAddress",
        "siteAddressPostcode",
        "addressLine1",
        "addressLine2",
        "townOrCity",
        "stateOrRegion",
        "postcode",
    ];

    /// <summary>mask-personal-data.js <c>PERSONAL_FIELDS</c>, less the address fields it spreads in.</summary>
    internal static readonly string[] PersonalFields =
    [
        "fullName",
        "contactName",
        "assignedToName",
        "createdByName",
        "assigneeName",
        "previousAssigneeName",
        "responderFullName",
        "respondedBy",
        "uploadedBy",
        "recyclingOperationsUpdatedBy",
        "spotCheckConfirmedBy",
        "recordedByName",
        "name",
        "tradingName",
        "changedBy",
        "submittedBy",
        "signatories",
        "samplingPlanFiles",
        "contactDetails",
        "managementContactDetails",
        "submitterContactDetails",
        "contact",
    ];

    /// <summary>mask-personal-data.js <c>PERSONAL_TOP_LEVEL_FIELDS</c>: sections masked whole.</summary>
    internal static readonly string[] PersonalTopLevelFields =
    [
        "lastChange",
        "query",
        "details",
        "site",
        "users",
        "partnership",
        "prns",
        "samplingPlan",
        "overseasSites",
        "besEvidence",
    ];

    /// <summary>mask-personal-data.js <c>COMPANIES_HOUSE_ADDRESS_FIELDS</c>: on a public record, so not personal.</summary>
    internal static readonly string[] CompaniesHouseAddressFields =
    [
        "registeredAddress",
        "formattedRegisteredAddress",
        "companyRegisteredAddress",
        "companyRegisterAddressPostcode",
    ];

    private static readonly HashSet<string> s_personal = new(
        PersonalFields.Concat(AddressFields),
        StringComparer.OrdinalIgnoreCase
    );

    private static readonly HashSet<string> s_personalTopLevel = new(
        PersonalTopLevelFields,
        StringComparer.OrdinalIgnoreCase
    );

    private static readonly HashSet<string> s_companiesHouse = new(
        CompaniesHouseAddressFields,
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>Whether the value at a comparison path such as <c>submitterContactDetails.email</c> is personal.</summary>
    public static bool IsPersonal(string path)
    {
        var names = path.Split('.').Select(name => name.Replace("[]", string.Empty, StringComparison.Ordinal)).ToArray();
        if (s_companiesHouse.Contains(names[0]))
        {
            return false;
        }

        return s_personalTopLevel.Contains(names[0])
            || names.Any(IsPersonalName);
    }

    /// <summary>
    /// Whether a value may be returned for this path: the field is not personal, no key anywhere inside the value is a
    /// personal field name (a whole sub-document can be returned under a container's path), and no string in it is an
    /// email address.
    /// </summary>
    public static bool MayShow(string path, BsonValue value) => !IsPersonal(path) && !HoldsPersonalData(value);

    private static bool IsPersonalName(string name) =>
        s_personal.Contains(name) || name.EndsWith("email", StringComparison.OrdinalIgnoreCase);

    private static bool HoldsPersonalData(BsonValue value) =>
        value switch
        {
            BsonString text => EmailAddress().IsMatch(text.Value),
            BsonArray items => items.Any(HoldsPersonalData),
            BsonDocument document => document.Any(element =>
                IsPersonalName(element.Name) || HoldsPersonalData(element.Value)
            ),
            _ => false,
        };

    // mask-personal-data.js EMAIL_ADDRESS.
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+$")]
    private static partial Regex EmailAddress();
}
