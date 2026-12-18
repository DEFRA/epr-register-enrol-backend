using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.Utils;

namespace EprRegisterEnrolBackend.Registrations;

/// <summary>
/// RA-925: what a registration-only operator's manage pages show of a registration the domain model holds, shared by
/// the by-id status route and the stub ReEx adapter's lookup by number, so the two can't drift apart.
/// </summary>
public static class RegistrationPageFields
{
    public static bool IsExporter(RegistrationEntity registration) =>
        registration.WasteProcessingType == WasteProcessingKind.Exporter;

    // As an accreditation application's site address is (Line1, town, postcode). An address with nothing in it
    // is no address, so null rather than "".
    public static string? SiteAddress(RegistrationEntity registration)
    {
        var address = registration.Site?.Address;
        var joined = address is null
            ? ""
            : AddressFormatting.Join(address.Line1, address.TownOrCity, address.Postcode);
        return joined.Length == 0 ? null : joined;
    }
}
