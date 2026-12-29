using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.ReEx.Dtos;

namespace EprRegisterEnrolBackend.AccreditationApplication.Adapters;

public interface IReExApiAdapter
{
    /// <summary>
    /// The registration's accreditation when it is valid from exactly <paramref name="year"/>.
    /// RA-928: <paramref name="overseasSitesNotFound"/> says what an exporter's overseas-sites 404
    /// does. It fails by default (<see cref="OverseasSitesNotFound.Fail"/>), as the RA-794 IsNewSite
    /// scanner needs; only a seed passes <see cref="OverseasSitesNotFound.NoSites"/>. Implementations
    /// repeat the same default, so a call through either type behaves alike.
    /// </summary>
    Task<ReExResult<ReExAccreditationDto>> GetAccreditationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int year,
        OverseasSitesNotFound overseasSitesNotFound = OverseasSitesNotFound.Fail
    );

    /// <summary>
    /// RA-928: the registration's accreditation when it is valid from a year before
    /// <paramref name="beforeYear"/>, whichever year that is, for a re-accreditation's seed. ReEx
    /// keeps one accreditation per registration, so the year before may not be the one it holds.
    /// The result's <c>Year</c> is the accreditation's own validFrom year. Fails NotFound when its
    /// year is <paramref name="beforeYear"/> or later. <see cref="GetAccreditationAsync"/> is the
    /// same lookup for exactly one year. Being a seed's lookup, an exporter's overseas-sites 404
    /// gives no sites (<see cref="OverseasSitesNotFound.NoSites"/>).
    /// </summary>
    Task<ReExResult<ReExAccreditationDto>> GetAccreditationBeforeAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int beforeYear
    );

    Task<ReExResult<LinkedDefraOrganisationResult>> GetLinkedDefraOrganisationAsync(
        string organisationId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-475: the ReEx organisation's own numeric <c>orgId</c> - the value the
    /// 6-digit organisation segment of a regulatory number is defined to be.
    ///
    /// Deliberately NOT <see cref="LinkedDefraOrganisationResult.LinkedDefraOrganisationId"/>,
    /// which is the linked Defra Customer organisation's id and is a UUID (see
    /// LinkedDefraOrganisationDto), and deliberately NOT the <c>{organisationId}</c>
    /// route segment either, which is the ReEx organisation id and is also a UUID.
    /// Neither can be parsed into the number format's <c>{OrgId:D6}</c> segment.
    ///
    /// <c>Value</c> is null when ReEx returned the organisation but it carries no
    /// <c>orgId</c> - a data gap, distinct from a failed lookup (<c>IsSuccess</c> false).
    /// </summary>
    Task<ReExResult<int?>> GetOrganisationNumberAsync(
        string organisationId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-697: the ReEx organisation holding the registration, for a registration-only operator's manage pages,
    /// which have no accreditation to read its name from or to tie the registration to the organisation. With the
    /// ids of the organisation ReEx found, so a caller given the organisation's number can learn its ReEx id, and
    /// check that the number is the organisation's. RA-885: and the registration's status, which ReEx masters. Fails
    /// NotFound when the organisation is unknown or doesn't hold the registration.
    /// </summary>
    Task<ReExResult<RegistrationHolder>> GetRegistrationHolderAsync(
        string organisationId,
        string registrationId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-925: the registration ReEx's organisation <paramref name="organisationId"/> holds under
    /// <paramref name="registrationNumber"/>, with the organisation holding it and what a registration-only
    /// operator's manage pages show of it, all from ReEx. The manage pages' URLs carry the number, and a registration
    /// with no accreditation was never imported, so ReEx is the only place it is certain to be. Fails NotFound when
    /// the organisation is unknown or holds no registration with the number.
    /// </summary>
    Task<ReExResult<ReExRegistration>> GetRegistrationByNumberAsync(
        string organisationId,
        string registrationNumber,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-526: the Nation a single registration belongs to, derived from that
    /// registration's own <c>submittedToRegulator</c> via
    /// <see cref="EprRegisterEnrolBackend.AccreditationApplication.Models.RegulatorNationMapper"/>
    /// - the same source <see cref="GetAccreditationAsync"/> uses at Seed time. Exists as its
    /// own lightweight lookup (mirroring <see cref="GetOrganisationNumberAsync"/>) so a caller
    /// that only needs Nation - e.g. backfilling it onto an application that predates this
    /// field - does not have to supply a material type and year it may not have to hand.
    /// </summary>
    Task<ReExResult<Nation>> GetNationAsync(
        string organisationId,
        string registrationId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-816: a single registration's <c>status</c> exactly as ReEx holds it, for the caller to map with
    /// <see cref="ReExRegistrationStatusMapper"/>. Fails only when the lookup fails (NotFound when the organisation is
    /// unknown or doesn't hold the registration); a null or unrecognised status is a success carrying it.
    /// </summary>
    Task<ReExResult<string?>> GetRawRegistrationStatusAsync(
        string organisationId,
        string registrationId,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// The Defra organisation an operator must be related to in order to access the given
/// ReEx organisation. LinkedDefraOrganisationId is null when ReEx has no link recorded.
/// </summary>
public class LinkedDefraOrganisationResult
{
    public required string OrganisationId { get; set; }
    public string? LinkedDefraOrganisationId { get; set; }
}

/// <summary>
/// The ReEx organisation holding a registration. <c>ReExOrganisationId</c> is ReEx's own id for it (internal, never
/// shown to a person) and <c>OrganisationNumber</c> the number people see; either is null when ReEx records none.
/// RA-885: <c>RegistrationStatus</c> is the registration's <c>status</c> exactly as ReEx holds it, for
/// <see cref="EprRegisterEnrolBackend.Registrations.RegistrationStatusSource"/> to map.
/// </summary>
public sealed record RegistrationHolder(
    string? Name,
    string? ReExOrganisationId,
    int? OrganisationNumber,
    string? RegistrationStatus
);

/// <summary>
/// RA-925: a registration as ReEx holds it, found by its number. <c>Material</c> is null when ReEx's is missing or
/// isn't one of ours; <c>SiteAddress</c> is a reprocessor's site, null for an exporter or when ReEx records none.
/// </summary>
public sealed record ReExRegistration(
    RegistrationHolder Holder,
    string RegistrationId,
    string RegistrationNumber,
    MaterialType? Material,
    GlassRecyclingProcess? GlassRecyclingProcess,
    bool IsExporter,
    string? SiteAddress
);

public class ReExAccreditationDto
{
    public string? AccreditationId { get; set; }

    // RA-763: the prior-year accreditation's own number (e.g. A26ER5003240164PL), as ReEx
    // issued it. Null when ReEx holds none. The next year's number is derived from this.
    public string? AccreditationNumber { get; set; }

    public string? OrganisationId { get; set; }
    public MaterialType MaterialType { get; set; }
    public int Year { get; set; }

    // RA-930: the accreditation's validFrom date, whose year is Year. An off-service import approves it from this date.
    public DateOnly? ValidFrom { get; set; }

    // RA-930: the accreditation's own status and material exactly as ReEx holds them (MaterialType above is the one
    // asked for). An off-service import imports only an accreditation ReEx holds as approved, of that material.
    public string? AccreditationStatus { get; set; }
    public string? AccreditationMaterial { get; set; }

    // RA-930: true when the registration's regulator was missing or unrecognised and Nation is the England default
    // (RA-526). The off-service import refuses such an entry: its case would be routed to a nation it was not given.
    public bool NationDefaulted { get; set; }

    public string? OrganisationName { get; set; }

    // The organisation's numeric orgId, the public register's "Org Id" (e.g. 500027 in the Public register of
    // reprocessors and exporters). From the same organisation document, so a seed has it without a second ReEx call.
    // Null when ReEx holds none.
    public int? OrganisationNumber { get; set; }

    public string? RegistrationReference { get; set; }

    // RA-806: the matched registration's ReEx status, which the seed copies onto the domain model's Registration.
    // Required: a missing or unknown ReEx status fails GetAccreditationAsync instead, so there is no default.
    public required RegistrationStatus RegistrationStatus { get; set; }

    public string? SiteAddress { get; set; }
    public bool IsExporter { get; set; }

    // RA-526: derived from the matched registration's SubmittedToRegulator (never the
    // organisation's) - see RegulatorNationMapper. Replaces postcode-derived nation lookup.
    public Nation Nation { get; set; }

    public string? CompanyRegisterAddressPostcode { get; set; }
    public string? CompanyRegisteredAddress { get; set; }

    // The address CompanyRegisteredAddress was flattened from, for the domain model.
    public RegisteredAddressDto? CompanyAddress { get; set; }

    // RA-526: true when CompanyRegisteredAddress was mapped from CompanyDetails.RegisteredAddress
    // (the proper UK registered-office address); false when it fell back to CompanyDetails.Address.
    public bool IsUkRegisteredAddress { get; set; }

    public string? CompaniesHouseNumber { get; set; }
    public List<string> PermitNumbers { get; set; } = [];
    public string? WasteProcessingType { get; set; }
    public GlassRecyclingProcess? GlassRecyclingProcess { get; set; }
    public List<OverseasSiteModel> OverseasSites { get; set; } = [];

    public ReExPrnsDto? Prns { get; set; }
    public ReExBusinessPlanDto? BusinessPlan { get; set; }

    // RA-480: the original registration submitter's contact details, as captured by ReEx at
    // registration time. Distinct from SubmittedBy (captured at Case Management service submit
    // time, a different person) and QuerySubmitterContactDetails (the query/withdrawal responder).
    public SubmitterContactDetailsDto? SubmitterContactDetails { get; set; }
}

public class SubmitterContactDetailsDto
{
    public string? FullName { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? JobTitle { get; set; }
}

public class ReExPrnsDto
{
    public PlannedTonnageBand? PlannedTonnageBand { get; set; }
    public List<PrnsAuthoriser> Authorisers { get; set; } = [];
}

public class ReExBusinessPlanDto
{
    public int? NewInfrastructurePercent { get; set; }
    public int? PriceSupportPercent { get; set; }
    public int? BusinessCollectionsPercent { get; set; }
    public int? CommunicationsPercent { get; set; }
    public int? NewMarketsPercent { get; set; }
    public int? NewUsesPercent { get; set; }
    public int? OtherPercent { get; set; }
}
