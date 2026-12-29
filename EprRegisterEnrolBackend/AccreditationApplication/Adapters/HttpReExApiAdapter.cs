using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.ReEx.Dtos;
using EprRegisterEnrolBackend.Utils;

namespace EprRegisterEnrolBackend.AccreditationApplication.Adapters;

public partial class HttpReExApiAdapter(IReExClient reExClient, ILogger<HttpReExApiAdapter> logger)
    : IReExApiAdapter
{
    private static readonly Dictionary<string, PlannedTonnageBand> TonnageBandMap = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ["up_to_500"] = PlannedTonnageBand.UpTo500,
        ["up_to_5000"] = PlannedTonnageBand.UpTo5000,
        ["up_to_10000"] = PlannedTonnageBand.UpTo10000,
        ["over_10000"] = PlannedTonnageBand.Over10000,
    };

    private static readonly Dictionary<string, GlassRecyclingProcess> GlassRecyclingProcessMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["glass_re_melt"] = GlassRecyclingProcess.Remelt,
            ["glass_other"] = GlassRecyclingProcess.Other,
        };

    private static readonly Dictionary<string, Action<ReExBusinessPlanDto, int>> BusinessPlanMap =
        new(StringComparer.Ordinal)
        {
            ["New reprocessing infrastructure and maintaining existing infrastructure"] = (
                dto,
                v
            ) => dto.NewInfrastructurePercent = v,
            ["Price support for buying packaging waste or selling recycled packaging waste"] = (
                dto,
                v
            ) => dto.PriceSupportPercent = v,
            ["Support for business collections"] = (dto, v) => dto.BusinessCollectionsPercent = v,
            ["Communications, including information campaigns"] = (dto, v) =>
                dto.CommunicationsPercent = v,
            ["Developing new markets for products made from recycled packaging waste"] = (dto, v) =>
                dto.NewMarketsPercent = v,
            ["Developing new uses for recycled packaging waste"] = (dto, v) =>
                dto.NewUsesPercent = v,
            ["Activities or investment not covered by the other categories"] = (dto, v) =>
                dto.OtherPercent = v,
        };

    public Task<ReExResult<ReExAccreditationDto>> GetAccreditationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int year,
        OverseasSitesNotFound overseasSitesNotFound = OverseasSitesNotFound.Fail
    ) =>
        GetAccreditationAsync(
            organisationId,
            registrationId,
            materialType,
            ValidFromYears.Exactly(year),
            overseasSitesNotFound
        );

    public Task<ReExResult<ReExAccreditationDto>> GetAccreditationBeforeAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int beforeYear
    ) =>
        GetAccreditationAsync(
            organisationId,
            registrationId,
            materialType,
            ValidFromYears.UpTo(beforeYear - 1),
            OverseasSitesNotFound.NoSites
        );

    // RA-928: the years, inclusive, whose accreditation a lookup accepts, by its validFrom year.
    private readonly record struct ValidFromYears(int Earliest, int Latest)
    {
        // No earliest year: any year up to Latest.
        private const int AnyEarlierYear = int.MinValue;

        public static ValidFromYears Exactly(int year) => new(year, year);

        public static ValidFromYears UpTo(int latest) => new(AnyEarlierYear, latest);

        public bool IsExact => Earliest == Latest;

        public bool Contains(int year) => year >= Earliest && year <= Latest;

        public override string ToString() => IsExact ? $"{Latest}" : $"{Latest} or earlier";
    }

    private async Task<ReExResult<ReExAccreditationDto>> GetAccreditationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        ValidFromYears years,
        OverseasSitesNotFound overseasSitesNotFound
    )
    {
        var orgResult = await reExClient.GetOrganisationsAsync(organisationId);
        if (!orgResult.IsSuccess)
        {
            LogOrganisationLookupFailure(orgResult, organisationId);
            return ReExResult<ReExAccreditationDto>.Fail(orgResult.Error!, orgResult.StatusCode);
        }

        var org = orgResult.Value!;

        // Locate the registration matching the requested registrationId
        var registration = (org.Registrations ?? []).FirstOrDefault(r => r.Id == registrationId);
        if (registration is null)
        {
            logger.LogWarning(
                "No registration found for registrationId={RegistrationId} in org={OrganisationId}",
                registrationId,
                organisationId
            );
            return ReExResult<ReExAccreditationDto>.Fail(
                new ReExError(ReExErrorKind.NotFound, $"Registration {registrationId} not found"),
                404
            );
        }

        var isExporter = registration is ExporterRegistrationDto;

        // RA-526: registeredAddress is the proper UK registered-office address and is tried
        // first; address is a fallback. If neither has anything mappable, this organisation's
        // company details are unusable and the seed must abort rather than silently persist an
        // application with no company address at all.
        if (
            !TryGetCompanyAddress(
                org,
                out var companyAddressSource,
                out var isUkRegisteredAddress
            )
        )
        {
            logger.LogError(
                "Could not map registeredAddress nor address from companyDetails for org={OrganisationId} reg={RegistrationId} registrationNumber={RegistrationNumber}",
                organisationId,
                registrationId,
                registration.RegistrationNumber
            );
            return ReExResult<ReExAccreditationDto>.Fail(
                new ReExError(
                    ReExErrorKind.ClientError,
                    "Organisation has no mappable registeredAddress or address in companyDetails."
                ),
                500
            );
        }

        if (isExporter && string.IsNullOrWhiteSpace(companyAddressSource?.Postcode))
        {
            // ROA: was a hard refusal (LogError + Fail 500) to avoid a silent regulator
            // fallback downstream. Every other postcode->nation resolution point in the
            // ecosystem (frontend nation-from-postcode.js, management-be NationResolver,
            // management-be ApplicationReferenceGenerator) already fails open to England
            // rather than blocking, so this refusal was the odd one out — it just moved the
            // failure here instead of preventing it. Source data quality for the missing
            // postcode is tracked separately; this adapter now matches the rest of the
            // ecosystem by continuing with a null postcode and logging a warning so the gap
            // stays observable. RA-526: this is a softer, distinct case from the hard-fail
            // above — an address is present, just without a postcode specifically.
            logger.LogWarning(
                "Exporter org={OrganisationId} has no registered-office postcode; continuing without it — downstream nation resolution will default to England",
                organisationId
            );
        }

        // RA-526: Regulator Nation is derived from THIS registration's own regulator, never the
        // organisation's (an org can hold registrations approved by different regulators) and
        // never from postcode. Missing/unrecognised codes default to England; an unrecognised
        // non-null code is logged so the gap stays observable, same precedent as the postcode
        // warning above.
        var nationMapped = RegulatorNationMapper.TryMap(registration.SubmittedToRegulator, out var nation);
        if (!nationMapped)
        {
            logger.LogWarning(
                "Unrecognised regulator code {RegulatorCode} for org={OrganisationId} reg={RegistrationId}; defaulting to England",
                registration.SubmittedToRegulator,
                organisationId,
                registrationId
            );
        }

        // RA-806: ReEx masters the registration's status; a missing or unknown one fails the seed.
        var registrationStatus = ReExRegistrationStatusMapper.Map(
            registration.Status,
            organisationId,
            registration.Id,
            logger
        );
        if (!registrationStatus.IsSuccess)
            return ReExResult<ReExAccreditationDto>.Fail(
                registrationStatus.Error!,
                registrationStatus.StatusCode
            );

        string? siteAddress = registration is ReprocessorRegistrationDto reprocessor
            ? FormatAddress(reprocessor.Site?.Address)
            : null;

        var glassRecyclingProcess = MapGlassRecyclingProcess(registration);

        var companyRegisteredAddress = FormatAddress(companyAddressSource);

        var permitNumbers = registration
            .WasteManagementPermits.Select(p => p.PermitNumber)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .ToList();

        // Find the accreditation linked to this registration
        var accreditationId = registration.AccreditationId;
        var matches = org.Accreditations.Where(a => a.Id == accreditationId).ToList();

        if (matches.Count == 0)
        {
            logger.LogWarning(
                "No accreditation found for accreditationId={AccreditationId} (reg={RegistrationId} org={OrganisationId})",
                accreditationId,
                registrationId,
                organisationId
            );
            return ReExResult<ReExAccreditationDto>.Fail(
                new ReExError(ReExErrorKind.NotFound, $"Accreditation {accreditationId} not found"),
                404
            );
        }

        if (matches.Count > 1)
        {
            logger.LogError(
                "Duplicate accreditation IDs found for accreditationId={AccreditationId} (reg={RegistrationId} org={OrganisationId})",
                accreditationId,
                registrationId,
                organisationId
            );
            return ReExResult<ReExAccreditationDto>.Fail(
                new ReExError(
                    ReExErrorKind.ClientError,
                    "Duplicate accreditation IDs — data integrity violation"
                ),
                500
            );
        }

        var accreditation = matches[0];

        // Validate the year against the accreditation's validFrom date
        if (!DateOnly.TryParse(accreditation.ValidFrom, out var validFrom))
        {
            logger.LogError(
                "AccreditationId={AccreditationId}: validFrom is missing or unparseable ({Raw})",
                accreditationId,
                accreditation.ValidFrom
            );
            return ReExResult<ReExAccreditationDto>.Fail(
                new ReExError(
                    ReExErrorKind.ClientError,
                    "Accreditation validFrom is missing or unparseable"
                ),
                500
            );
        }

        if (!years.Contains(validFrom.Year))
            return AccreditationYearMismatch(years, validFrom.Year, accreditationId);

        // Map PRNs
        var prnIssuance = accreditation.PrnIssuance;

        var plannedTonnageBand = MapPlannedTonnageBand(prnIssuance);

        var authorisers =
            prnIssuance
                ?.Signatories.Select(s => new PrnsAuthoriser
                {
                    FullName = s.FullName ?? string.Empty,
                    Email = s.Email ?? string.Empty,
                })
                .ToList()
            ?? [];

        var businessPlan = MapBusinessPlan(prnIssuance);

        var overseasSites = await GetOverseasSitesAsync(
            isExporter,
            organisationId,
            registrationId,
            accreditation.Id!,
            overseasSitesNotFound
        );
        if (!overseasSites.IsSuccess)
            return ReExResult<ReExAccreditationDto>.Fail(
                overseasSites.Error!,
                overseasSites.StatusCode
            );

        return ReExResult<ReExAccreditationDto>.Success(
            new ReExAccreditationDto
            {
                AccreditationId = accreditation.Id,
                AccreditationNumber = accreditation.AccreditationNumber,
                OrganisationId = organisationId,
                MaterialType = materialType,
                // RA-928: the accreditation's own year, which a lookup for an earlier year may
                // not have asked for.
                Year = validFrom.Year,
                ValidFrom = validFrom,
                AccreditationStatus = accreditation.Status,
                AccreditationMaterial = accreditation.Material,
                // RA-930: TryMap answers true for a missing code (England, quietly) and false for an unknown one.
                NationDefaulted = !nationMapped || string.IsNullOrWhiteSpace(registration.SubmittedToRegulator),
                OrganisationName = org.CompanyDetails?.Name,
                OrganisationNumber = org.OrgId,
                RegistrationReference = registration.RegistrationNumber,
                RegistrationStatus = registrationStatus.Value,
                SiteAddress = siteAddress,
                IsExporter = isExporter,
                Nation = nation,
                CompanyRegisterAddressPostcode = companyAddressSource?.Postcode,
                CompanyRegisteredAddress = companyRegisteredAddress,
                CompanyAddress = companyAddressSource,
                IsUkRegisteredAddress = isUkRegisteredAddress,
                CompaniesHouseNumber = org.CompanyDetails?.CompaniesHouseNumber,
                PermitNumbers = permitNumbers,
                WasteProcessingType = isExporter ? "exporter" : "reprocessor",
                GlassRecyclingProcess = glassRecyclingProcess,
                OverseasSites = overseasSites.Value!,
                Prns = new ReExPrnsDto
                {
                    PlannedTonnageBand = plannedTonnageBand,
                    Authorisers = authorisers,
                },
                BusinessPlan = businessPlan,
                SubmitterContactDetails = MapSubmitterContactDetails(org.SubmitterContactDetails),
            },
            200
        );
    }

    private void LogOrganisationLookupFailure(
        ReExResult<OrganisationDto> orgResult,
        string organisationId
    )
    {
        if (orgResult.IsNotFound)
            logger.LogWarning(
                "ReEx organisation not found for organisationId={OrganisationId}",
                organisationId
            );
        else
            logger.LogError(
                "ReEx GetOrganisations failed for organisationId={OrganisationId}: {Error}",
                organisationId,
                orgResult.Error?.Message
            );
    }

    // RA-526: registeredAddress is tried first, then address. False when neither is mappable.
    private static bool TryGetCompanyAddress(
        OrganisationDto org,
        out RegisteredAddressDto? companyAddressSource,
        out bool isUkRegisteredAddress
    )
    {
        if (HasMappableFields(org.CompanyDetails?.RegisteredAddress))
        {
            companyAddressSource = org.CompanyDetails!.RegisteredAddress;
            isUkRegisteredAddress = true;
            return true;
        }

        if (HasMappableFields(org.CompanyDetails?.Address))
        {
            companyAddressSource = org.CompanyDetails!.Address;
            isUkRegisteredAddress = false;
            return true;
        }

        companyAddressSource = null;
        isUkRegisteredAddress = false;
        return false;
    }

    private ReExResult<ReExAccreditationDto> AccreditationYearMismatch(
        ValidFromYears years,
        int validFromYear,
        string? accreditationId
    )
    {
        // Year stays numeric: a lookup for an earlier year logs its latest year apart.
        if (years.IsExact)
        {
            var year = years.Latest;
            logger.LogWarning(
                "Accreditation year mismatch: requested={Year} validFrom={ValidFromYear} (accreditationId={AccreditationId})",
                year,
                validFromYear,
                accreditationId
            );
        }
        else
        {
            var latestYear = years.Latest;
            logger.LogWarning(
                "Accreditation year mismatch: requested={LatestYear} or earlier validFrom={ValidFromYear} (accreditationId={AccreditationId})",
                latestYear,
                validFromYear,
                accreditationId
            );
        }
        return ReExResult<ReExAccreditationDto>.Fail(
            new ReExError(ReExErrorKind.NotFound, $"No accreditation for year {years}"),
            404
        );
    }

    private PlannedTonnageBand? MapPlannedTonnageBand(PrnIssuanceDto? prnIssuance)
    {
        if (prnIssuance?.TonnageBand is not { } rawBand)
            return null;
        if (TonnageBandMap.TryGetValue(rawBand, out var mapped))
            return mapped;

        logger.LogWarning("Unrecognised TonnageBand value: {Value}", rawBand);
        return null;
    }

    private ReExBusinessPlanDto MapBusinessPlan(PrnIssuanceDto? prnIssuance)
    {
        var businessPlan = new ReExBusinessPlanDto();
        foreach (var entry in prnIssuance?.IncomeBusinessPlan ?? [])
        {
            if (entry.UsageDescription is null || entry.PercentIncomeSpent is null)
                continue;

            if (BusinessPlanMap.TryGetValue(entry.UsageDescription, out var setter))
                setter(businessPlan, entry.PercentIncomeSpent.Value);
            else
                logger.LogWarning(
                    "Unrecognised IncomeBusinessPlan usageDescription: {Desc}",
                    entry.UsageDescription
                );
        }
        return businessPlan;
    }

    // RA-580-1: only ORS-A (accreditation-scoped overseas-sites) is called. ReEx's real
    // implementation of ORS-R (registration-scoped) and ORS-A always return the same site
    // membership — both resolve from the registration's own overseas-site map — so calling
    // both and merging by id (the original RA-580 approach) bought nothing: it added a
    // network call whose result was always a strict subset of ORS-A's. ORS-A alone carries
    // everything needed, including each site's ValidFrom (approval date), which is the
    // actual per-site "accredited or not" signal — see MapOverseasSite. A reprocessor has no
    // overseas sites, so none are fetched for it.
    private async Task<ReExResult<List<OverseasSiteModel>>> GetOverseasSitesAsync(
        bool isExporter,
        string organisationId,
        string registrationId,
        string accreditationId,
        OverseasSitesNotFound overseasSitesNotFound
    )
    {
        if (!isExporter)
            return ReExResult<List<OverseasSiteModel>>.Success([], 200);

        var accreditationSitesResult = await reExClient.GetOverseasSiteAsync(
            organisationId,
            registrationId,
            accreditationId,
            CancellationToken.None
        );

        if (accreditationSitesResult.IsSuccess)
            return ReExResult<List<OverseasSiteModel>>.Success(
                accreditationSitesResult
                    .Value!.Select(kvp => MapOverseasSite(kvp.Key, kvp.Value))
                    .ToList(),
                200
            );

        // RA-928: a 404 is ReEx holding no overseas sites for the accreditation, so a seed
        // starts without them and the operator adds them on the application.
        if (
            accreditationSitesResult.IsNotFound
            && overseasSitesNotFound == OverseasSitesNotFound.NoSites
        )
        {
            logger.LogWarning(
                "ReEx has no overseas sites for accreditationId={AccreditationId} "
                    + "(registrationId={RegistrationId}, organisationId={OrganisationId}), "
                    + "so the accreditation is used with none",
                accreditationId,
                registrationId,
                organisationId
            );
            return ReExResult<List<OverseasSiteModel>>.Success([], 200);
        }

        logger.LogError(
            "Accreditation overseas sites call failed for accreditationId={AccreditationId}: {Error}",
            accreditationId,
            accreditationSitesResult.Error?.Message
        );
        return ReExResult<List<OverseasSiteModel>>.Fail(
            accreditationSitesResult.Error!,
            accreditationSitesResult.StatusCode
        );
    }

    private static SubmitterContactDetailsDto? MapSubmitterContactDetails(
        ContactDetailsDto? submitterContact
    ) =>
        submitterContact is null
            ? null
            : new SubmitterContactDetailsDto
            {
                FullName = submitterContact.FullName,
                Email = submitterContact.Email,
                Phone = submitterContact.Phone,
                JobTitle = submitterContact.JobTitle,
            };

    public async Task<ReExResult<LinkedDefraOrganisationResult>> GetLinkedDefraOrganisationAsync(
        string organisationId,
        CancellationToken cancellationToken = default
    )
    {
        var orgResult = await reExClient.GetOrganisationsAsync(organisationId, cancellationToken);
        if (!orgResult.IsSuccess)
        {
            if (orgResult.IsNotFound)
                logger.LogWarning(
                    "ReEx organisation not found for organisationId={OrganisationId}",
                    organisationId
                );
            else
                logger.LogError(
                    "ReEx GetOrganisations failed for organisationId={OrganisationId}: {Error}",
                    organisationId,
                    orgResult.Error?.Message
                );
            return ReExResult<LinkedDefraOrganisationResult>.Fail(
                orgResult.Error!,
                orgResult.StatusCode
            );
        }

        var linkedOrgId = orgResult.Value!.LinkedDefraOrganisation?.OrgId;
        if (linkedOrgId is null)
            logger.LogWarning(
                "ReEx organisation {OrganisationId} has no linkedDefraOrganisation.orgId",
                organisationId
            );

        return ReExResult<LinkedDefraOrganisationResult>.Success(
            new LinkedDefraOrganisationResult
            {
                OrganisationId = organisationId,
                LinkedDefraOrganisationId = linkedOrgId,
            },
            200
        );
    }

    public async Task<ReExResult<int?>> GetOrganisationNumberAsync(
        string organisationId,
        CancellationToken cancellationToken = default
    )
    {
        var orgResult = await reExClient.GetOrganisationsAsync(organisationId, cancellationToken);
        if (!orgResult.IsSuccess)
        {
            if (orgResult.IsNotFound)
                logger.LogWarning(
                    "ReEx organisation not found for organisationId={OrganisationId}",
                    organisationId
                );
            else
                logger.LogError(
                    "ReEx GetOrganisations failed for organisationId={OrganisationId}: {Error}",
                    organisationId,
                    orgResult.Error?.Message
                );
            return ReExResult<int?>.Fail(orgResult.Error!, orgResult.StatusCode);
        }

        var orgNumber = orgResult.Value!.OrgId;
        if (orgNumber is null)
            logger.LogWarning(
                "ReEx organisation {OrganisationId} has no numeric orgId; a regulatory number "
                    + "cannot be generated from it",
                organisationId
            );

        return ReExResult<int?>.Success(orgNumber, 200);
    }

    public async Task<ReExResult<RegistrationHolder>> GetRegistrationHolderAsync(
        string organisationId,
        string registrationId,
        CancellationToken cancellationToken = default
    )
    {
        var orgResult = await reExClient.GetOrganisationsAsync(organisationId, cancellationToken);
        if (!orgResult.IsSuccess)
        {
            logger.LogWarning(
                "ReEx GetOrganisations failed for organisationId={OrganisationId}: {Error}",
                organisationId,
                orgResult.Error?.Message
            );
            return ReExResult<RegistrationHolder>.Fail(orgResult.Error!, orgResult.StatusCode);
        }

        var org = orgResult.Value!;
        var registration = (org.Registrations ?? []).FirstOrDefault(r => r.Id == registrationId);
        if (registration is null)
        {
            logger.LogWarning(
                "ReEx organisation {OrganisationId} does not hold registration {RegistrationId}",
                organisationId,
                registrationId
            );
            return ReExResult<RegistrationHolder>.Fail(
                new ReExError(ReExErrorKind.NotFound, $"Registration {registrationId} not found"),
                404
            );
        }

        return ReExResult<RegistrationHolder>.Success(
            new RegistrationHolder(org.CompanyDetails?.Name, org.Id, org.OrgId, registration.Status),
            200
        );
    }

    public async Task<ReExResult<ReExRegistration>> GetRegistrationByNumberAsync(
        string organisationId,
        string registrationNumber,
        CancellationToken cancellationToken = default
    )
    {
        var orgResult = await reExClient.GetOrganisationsAsync(organisationId, cancellationToken);
        if (!orgResult.IsSuccess)
        {
            logger.LogWarning(
                "ReEx GetOrganisations failed for organisationId={OrganisationId}: {Error}",
                organisationId,
                orgResult.Error?.Message
            );
            return ReExResult<ReExRegistration>.Fail(orgResult.Error!, orgResult.StatusCode);
        }

        var org = orgResult.Value!;
        var numbered = (org.Registrations ?? []).Where(r => r.RegistrationNumber == registrationNumber).ToList();
        var registration = numbered.FirstOrDefault(r => r.Id is not null);
        if (registration is null)
        {
            if (numbered.Count == 0)
                logger.LogWarning(
                    "ReEx organisation {OrganisationId} holds no registration numbered {RegistrationNumber}",
                    organisationId,
                    registrationNumber
                );
            else
                logger.LogWarning(
                    "ReEx registration numbered {RegistrationNumber} in organisation {OrganisationId} has no id",
                    registrationNumber,
                    organisationId
                );
            return ReExResult<ReExRegistration>.Fail(
                new ReExError(ReExErrorKind.NotFound, $"Registration {registrationNumber} not found"),
                404
            );
        }

        return ReExResult<ReExRegistration>.Success(
            new ReExRegistration(
                new RegistrationHolder(org.CompanyDetails?.Name, org.Id, org.OrgId, registration.Status),
                registration.Id!,
                registrationNumber,
                MapMaterial(registration),
                MapGlassRecyclingProcess(registration),
                registration is ExporterRegistrationDto,
                registration is ReprocessorRegistrationDto reprocessor
                    ? NullIfEmpty(FormatAddress(reprocessor.Site?.Address))
                    : null
            ),
            200
        );
    }

    // RA-925: a material that isn't one of ours is left for the caller to refuse, as only it knows if it needs one.
    private MaterialType? MapMaterial(RegistrationBaseDto registration)
    {
        if (
            registration.Material is { } raw
            && Enum.TryParse<MaterialType>(raw, ignoreCase: true, out var material)
            && Enum.IsDefined(material)
        )
            return material;

        logger.LogWarning(
            "ReEx registration {RegistrationId} has a missing or unrecognised material: {Material}",
            registration.Id,
            ReExRegistrationStatusMapper.ForLog(registration.Material)
        );
        return null;
    }

    // ReEx returns glassRecyclingProcess as an array of 0 or 1 elements; take the first
    // element defensively if ReEx ever returns more than one.
    private GlassRecyclingProcess? MapGlassRecyclingProcess(RegistrationBaseDto registration)
    {
        if (registration.GlassRecyclingProcess is not [var rawGlassRecyclingProcess, ..])
            return null;
        if (GlassRecyclingProcessMap.TryGetValue(rawGlassRecyclingProcess, out var mapped))
            return mapped;

        logger.LogWarning("Unrecognised GlassRecyclingProcess value: {Value}", rawGlassRecyclingProcess);
        return null;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    public async Task<ReExResult<Nation>> GetNationAsync(
        string organisationId,
        string registrationId,
        CancellationToken cancellationToken = default
    )
    {
        var orgResult = await reExClient.GetOrganisationsAsync(organisationId, cancellationToken);
        if (!orgResult.IsSuccess)
        {
            if (orgResult.IsNotFound)
                logger.LogWarning(
                    "ReEx organisation not found for organisationId={OrganisationId}",
                    organisationId
                );
            else
                logger.LogError(
                    "ReEx GetOrganisations failed for organisationId={OrganisationId}: {Error}",
                    organisationId,
                    orgResult.Error?.Message
                );
            return ReExResult<Nation>.Fail(orgResult.Error!, orgResult.StatusCode);
        }

        var registration = (orgResult.Value!.Registrations ?? []).FirstOrDefault(r =>
            r.Id == registrationId
        );
        if (registration is null)
        {
            logger.LogWarning(
                "No registration found for registrationId={RegistrationId} in org={OrganisationId}",
                registrationId,
                organisationId
            );
            return ReExResult<Nation>.Fail(
                new ReExError(ReExErrorKind.NotFound, $"Registration {registrationId} not found"),
                404
            );
        }

        if (!RegulatorNationMapper.TryMap(registration.SubmittedToRegulator, out var nation))
            logger.LogWarning(
                "Unrecognised regulator code {RegulatorCode} for org={OrganisationId} reg={RegistrationId}; defaulting to England",
                registration.SubmittedToRegulator,
                organisationId,
                registrationId
            );

        return ReExResult<Nation>.Success(nation, 200);
    }

    public async Task<ReExResult<string?>> GetRawRegistrationStatusAsync(
        string organisationId,
        string registrationId,
        CancellationToken cancellationToken = default
    )
    {
        var orgResult = await reExClient.GetOrganisationsAsync(organisationId, cancellationToken);
        if (!orgResult.IsSuccess)
        {
            if (orgResult.IsNotFound)
                logger.LogWarning(
                    "ReEx organisation not found for organisationId={OrganisationId}",
                    organisationId
                );
            else
                logger.LogError(
                    "ReEx GetOrganisations failed for organisationId={OrganisationId}: {Error}",
                    organisationId,
                    orgResult.Error?.Message
                );
            return ReExResult<string?>.Fail(orgResult.Error!, orgResult.StatusCode);
        }

        var registration = (orgResult.Value!.Registrations ?? []).FirstOrDefault(r =>
            r.Id == registrationId
        );
        if (registration is null)
        {
            logger.LogWarning(
                "No registration found for registrationId={RegistrationId} in org={OrganisationId}",
                registrationId,
                organisationId
            );
            return ReExResult<string?>.Fail(
                new ReExError(ReExErrorKind.NotFound, $"Registration {registrationId} not found"),
                404
            );
        }

        return ReExResult<string?>.Success(registration.Status, 200);
    }

    private static OverseasSiteModel MapOverseasSite(string key, OverseasSiteDto dto) =>
        new()
        {
            SiteId = int.TryParse(key, out var id) ? id : 0,
            // RA-507: key is the existing ORS id ReEx already assigned this site (ReEx's own
            // overseas-sites endpoint keys its response by "the three-digit ORS id"), not just a
            // local site index. Populating it here lets OrsIdGenerator see ReEx-assigned ids when
            // computing the next one for an operator-added site, avoiding duplicate ORS ids.
            OrsId = key,
            SiteName = dto.Name ?? string.Empty,
            SiteAddress = FormatSiteAddress(dto.Address),
            // RA-580-2: the structured fields, not just the flattened SiteAddress above — the
            // frontend's promote/edit wizard (select-overseas-sites/wizard-entry.controller.js)
            // reads these directly to pre-fill its form for a ReEx-seeded site, the same shape
            // AddOverseasSiteRequest/UpdateOverseasSiteRequest use for an operator-entered one.
            // Leaving them null forced a blank, required address field on every such promote/
            // edit action even though ReEx already had the data.
            AddressLine1 = dto.Address?.Line1,
            AddressLine2 = dto.Address?.Line2,
            TownOrCity = dto.Address?.TownOrCity,
            Country = dto.Country,
            IsEu = CountryClassifications.IsEu(dto.Country),
            IsOecd = CountryClassifications.IsOecd(dto.Country),
            Coordinates = MapCoordinates(dto.Coordinates),
            ValidFrom = dto.ValidFrom,
            // RA-580-1: ReEx's ORS-A (accreditation-scoped overseas-sites) always returns every
            // site on the registration, approved or not — confirmed against epr-backend's own
            // implementation and test suite, which explicitly serves "approved and unapproved"
            // sites from the same response. ValidFrom is the actual per-site accredited signal:
            // non-null means the site is approved/included for this accreditation, null means
            // it's registered but not yet accredited. Not a hardcoded literal, and not the same
            // thing as a user's UI selection — see OverseasSiteModel.Selected.
            Selected = !string.IsNullOrWhiteSpace(dto.ValidFrom),
            IsNewSite = false,
        };

    // ReEx's own spec types coordinates as a plain string ("lat, long"), but the DTO keeps it
    // as JsonElement since real ReEx responses have only ever sent null so far. Accepts either
    // that decimal shape (more than 10 d.p. trimmed to 10, RA-914) or a DMS string (RA-580-2,
    // see TryParseDms) — anything else (absent, null, wrong shape, malformed, out of range)
    // falls back to null rather than persisting a value the rest of the domain wouldn't accept
    // from a user. This fallback never throws.
    private static string? MapCoordinates(JsonElement? coordinates)
    {
        if (coordinates is not { ValueKind: JsonValueKind.String } element)
            return null;

        // RA-914: more than 10 d.p. is trimmed to 10 rather than dropped.
        var value = CoordinatesValidation.TrimToMaxDecimalPlaces(element.GetString());
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (
            CoordinatesValidation.FormatRegex.IsMatch(value)
            && CoordinatesValidation.IsWithinRange(value)
        )
            return value;

        return TryParseDms(value);
    }

    // RA-580-2: DMS (degrees/minutes/seconds) input support, scoped to this ReEx import path
    // only — e.g. 40°00'00.0"N 74°00'00.0"E or 42°01'34.0"S 74°00'00.0"W. Deliberately not on
    // CoordinatesValidation itself: that class is the shared, decimal-only rule the manual
    // Add/Promote overseas-site request validators enforce, and must stay that way. Lenient
    // about formatting ReEx might actually send: the unicode degree/minute/second marks or a
    // plausible ASCII substitute ("deg", a straight ' or "), variable whitespace, and either a
    // comma or whitespace between the lat and long components.
    //
    // S6444: given an explicit timeout for the same reason as CoordinatesValidation.FormatRegex
    // — this reads untrusted (if indirectly, via ReEx) input.
    // Minutes and seconds are bounded to [0-5]?\d so a malformed value (e.g. 99 minutes)
    // fails the match and falls back to null, rather than silently converting to a
    // plausible-looking but wrong decimal coordinate (60 minutes would otherwise add a full
    // degree that was never really there).
    // Source-generated, not RegexOptions.Compiled: Compiled builds and JITs its matcher during the first match, which
    // took over 100 ms on a busy machine and so ran out the timeout on a well-formed value (RA-939).
    [GeneratedRegex(
        @"^\s*(?<latDeg>\d{1,2})\s*(?:°|deg\.?)\s*(?<latMin>[0-5]?\d)\s*(?:'|′)\s*(?<latSec>[0-5]?\d(?:\.\d+)?)\s*(?:""|″)\s*(?<latDir>[NSns])\s*(?:,\s*|\s+)(?<lonDeg>\d{1,3})\s*(?:°|deg\.?)\s*(?<lonMin>[0-5]?\d)\s*(?:'|′)\s*(?<lonSec>[0-5]?\d(?:\.\d+)?)\s*(?:""|″)\s*(?<lonDir>[EWew])\s*$",
        RegexOptions.None,
        matchTimeoutMilliseconds: 100
    )]
    private static partial Regex DmsRegex();

    // Converts a successfully-parsed DMS pair to a decimal "lat, long" string — no new stored
    // format, it lands in the same field a decimal value would. Re-validated through
    // CoordinatesValidation before being returned, so a DMS value that converts to something
    // out of range (or that would sit outside the 4-10 dp window) falls back to null exactly
    // like a bad decimal value would, rather than bypassing the rule via a different input path.
    private static string? TryParseDms(string value)
    {
        var match = DmsRegex().Match(value);
        if (!match.Success)
            return null;

        var groups = match.Groups;
        var latitude = DmsToDecimalDegrees(
            groups["latDeg"].Value,
            groups["latMin"].Value,
            groups["latSec"].Value,
            groups["latDir"].Value
        );
        var longitude = DmsToDecimalDegrees(
            groups["lonDeg"].Value,
            groups["lonMin"].Value,
            groups["lonSec"].Value,
            groups["lonDir"].Value
        );
        var converted =
            $"{latitude.ToString("F6", CultureInfo.InvariantCulture)}, {longitude.ToString("F6", CultureInfo.InvariantCulture)}";

        return
            CoordinatesValidation.FormatRegex.IsMatch(converted)
            && CoordinatesValidation.IsWithinRange(converted)
            ? converted
            : null;
    }

    // dd = d + m/60 + s/3600, negated for S/W — the standard DMS-to-decimal-degrees formula.
    private static double DmsToDecimalDegrees(
        string degrees,
        string minutes,
        string seconds,
        string direction
    )
    {
        var decimalDegrees =
            double.Parse(degrees, CultureInfo.InvariantCulture)
            + double.Parse(minutes, CultureInfo.InvariantCulture) / 60.0
            + double.Parse(seconds, CultureInfo.InvariantCulture) / 3600.0;
        return direction is "S" or "s" or "W" or "w" ? -decimalDegrees : decimalDegrees;
    }

    // RA-580-2: flattened display string for an overseas site's address — mirrors the join
    // pattern the FormatAddress overloads below use for domestic addresses. StateOrRegion and
    // Postcode are deliberately not included: OverseasSiteModel has no fields for them and
    // neither does the frontend's own field set for a main (non-interim) overseas site.
    private static string? FormatSiteAddress(OverseasSiteAddressDto? addr) =>
        addr is null ? null : AddressFormatting.Join(addr.Line1, addr.Line2, addr.TownOrCity);

    private static string? FormatAddress(SiteAddressDto? addr) =>
        addr is null ? null : AddressFormatting.Join(addr.Line1, addr.Town, addr.Postcode);

    private static string? FormatAddress(RegisteredAddressDto? addr) =>
        addr is null
            ? null
            : AddressFormatting.Join(addr.Line1, addr.Line2, addr.Town, addr.County, addr.Postcode);

    // RA-526: "mappable" means at least one field is non-null/non-empty - an address object
    // with every field null or "" carries nothing worth mapping, and is treated the same as no
    // address at all when deciding whether to fall back / abort.
    private static bool HasMappableFields(RegisteredAddressDto? addr) =>
        addr is not null
        && new[]
        {
            addr.Line1,
            addr.Line2,
            addr.Town,
            addr.County,
            addr.Country,
            addr.Postcode,
        }.Any(s => !string.IsNullOrWhiteSpace(s));
}
