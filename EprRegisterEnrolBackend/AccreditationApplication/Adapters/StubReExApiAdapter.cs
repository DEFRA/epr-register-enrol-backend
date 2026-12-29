using System.Globalization;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.Organisation.Services;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Utils;

namespace EprRegisterEnrolBackend.AccreditationApplication.Adapters;

public class StubReExApiAdapter(
    FakeOrganisationPersistence fakeOrgs,
    ILogger<StubReExApiAdapter> logger,
    RegistrationVersionStore? registrations = null
) : IReExApiAdapter
{
    private static readonly (string Country, bool IsEu, bool IsOecd)[] StubSiteData =
    [
        ("Germany", true, true),
        ("France", true, true),
        ("Japan", false, true),
        ("Vietnam", false, false),
    ];

    // Mirrors HttpReExApiAdapter.GlassRecyclingProcessMap — the stub reads the
    // same wire-value string from FakeOrganisationPersistence's seed data that
    // the real ReEx API would return, so local dev/e2e exercises the same
    // mapping the production adapter does.
    private static readonly Dictionary<string, GlassRecyclingProcess> GlassRecyclingProcessMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["glass_re_melt"] = GlassRecyclingProcess.Remelt,
            ["glass_other"] = GlassRecyclingProcess.Other,
        };

    // RA-000: E2E test organisations ("e2e-" ids) must never hand GOV.UK Notify a deliverable
    // address, so every contact email the stub invents for them is Notify's simulated inbox.
    internal const string TestOrganisationEmail = "simulate-delivered@notifications.service.gov.uk";

    // RA-000: 900000-999999. Six digits, because the org number fills the {OrgId:D6} segment of
    // regulatory numbers; kept above the five-digit FakeOrganisationPersistence fixture ids.
    private const int TestOrganisationNumberBase = 900_000;
    private const int TestOrganisationNumberRange = 100_000;

    // RA-690: the 6-digit OrgId and 4-digit sequence segments of the derived registration
    // reference.
    private const int ReferenceOrganisationNumberRange = 1_000_000;
    private const uint RegistrationSequenceRange = 10_000;

    // RA-928: the stub holds an accreditation for whichever year is asked for, so the latest one
    // before the year is the year before.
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
            beforeYear - 1,
            OverseasSitesNotFound.NoSites
        );

    // The stub calls no overseas-sites endpoint, so it has no 404 for overseasSitesNotFound to act on.
    public async Task<ReExResult<ReExAccreditationDto>> GetAccreditationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int year,
        OverseasSitesNotFound overseasSitesNotFound = OverseasSitesNotFound.Fail
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubReExApiAdapter.GetAccreditationAsync called for org={OrganisationId} reg={RegistrationId} material={MaterialType} year={Year}",
                organisationId,
                registrationId,
                materialType,
                year
            );
        }

        string? organisationName = null;
        string? siteAddress = null;
        string? companyRegisterAddressPostcode = null;
        string? companyRegisteredAddress = null;
        string? companiesHouseNumber = null;
        List<string> permitNumbers = [];
        string? wasteProcessingType = null;
        var isExporter = false;
        GlassRecyclingProcess? glassRecyclingProcess = null;
        List<OverseasSiteModel> overseasSites = [];
        string? submittedToRegulator = null;
        // RA-806: an organisation with no fixture (an E2E test organisation, or any other id the stub makes up) holds
        // a made-up registration, as every other field of it is made up, and an organisation with an accreditation
        // holds an approved registration in ReEx. A fixture organisation's registration must be in its fixture.
        var registrationStatus = RegistrationStatus.Approved;

        if (int.TryParse(organisationId, out var orgIdInt))
        {
            var org = await fakeOrgs.GetByOrgIdAsync(orgIdInt);
            submittedToRegulator = org?.SubmittedToRegulator;
            organisationName = org?.CompanyDetails?.Name;
            companyRegisterAddressPostcode = org?.CompanyDetails?.RegisteredAddress?.Postcode;
            companiesHouseNumber = org?.CompanyDetails?.CompaniesHouseNumber;
            companyRegisteredAddress = org?.CompanyDetails?.RegisteredAddress is { } regAddr
                ? string.Join(
                    ", ",
                    new[]
                    {
                        regAddr.Line1,
                        regAddr.Line2,
                        regAddr.Town,
                        regAddr.County,
                        regAddr.Postcode,
                    }.Where(s => !string.IsNullOrWhiteSpace(s))
                )
                : null;

            var registration = org?.Registrations?.FirstOrDefault(r =>
                r.Id.ToString() == registrationId
            );
            // RA-806: as HttpReExApiAdapter does when ReEx's organisation has no such registration, so a mistyped
            // fixture registration id fails rather than seeding a made-up registration.
            if (org is not null && registration is null)
            {
                logger.LogError(
                    "Stub ReEx organisation {OrganisationId} has no fixture registration {RegistrationId}",
                    organisationId,
                    registrationId
                );
                return ReExResult<ReExAccreditationDto>.Fail(
                    new ReExError(ReExErrorKind.NotFound, $"Registration {registrationId} not found"),
                    404
                );
            }
            wasteProcessingType = registration?.WasteProcessingType;
            if (registration is not null)
            {
                // Read as HttpReExApiAdapter reads ReEx's, so a fixture can hold any of ReEx's statuses.
                var fixtureStatus = ReExRegistrationStatusMapper.Map(
                    registration.Status,
                    organisationId,
                    registrationId,
                    logger
                );
                if (!fixtureStatus.IsSuccess)
                    return ReExResult<ReExAccreditationDto>.Fail(
                        fixtureStatus.Error!,
                        fixtureStatus.StatusCode
                    );
                registrationStatus = fixtureStatus.Value;
            }
            if (
                registration?.GlassRecyclingProcess is { } rawGlassRecyclingProcess
                && GlassRecyclingProcessMap.TryGetValue(
                    rawGlassRecyclingProcess,
                    out var mappedGlassRecyclingProcess
                )
            )
                glassRecyclingProcess = mappedGlassRecyclingProcess;
            isExporter =
                wasteProcessingType?.Equals("exporter", StringComparison.OrdinalIgnoreCase) == true;
            // Mirrors HttpReExApiAdapter: only reprocessors have a UK processing
            // site, so exporters always get a null SiteAddress from the real API.
            siteAddress =
                isExporter ? null
                : registration?.SiteAddress is { } addr
                    ? $"{addr.Line1}, {addr.Town}, {addr.Postcode}"
                : "1 Stub Lane, Stubton, ST1 1AB";

            permitNumbers = (registration?.WasteManagementPermits ?? [])
                .Select(p => p.PermitNumber)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p!)
                .ToList();

            if (registration?.OverseasSites is { Count: > 0 } siteIds)
            {
                overseasSites = siteIds
                    .Select(
                        (id, i) =>
                        {
                            var (country, isEu, isOecd) =
                                i < StubSiteData.Length
                                    ? StubSiteData[i]
                                    : ("Unknown", false, false);
                            return new OverseasSiteModel
                            {
                                SiteId = int.TryParse(id, out var parsed) ? parsed : 900001 + i,
                                // RA-507: NOT `OrsId = id` -- unlike the real ReEx API's key
                                // (always a genuine 3-digit ORS id, per epr-backend's own
                                // contract), FakeOrganisationPersistence's OverseasSites entries
                                // are 6-digit SiteId placeholders (e.g. "900001") with no such
                                // guarantee. Feeding one straight into OrsIdGenerator as an
                                // "existing" id made it compute a next-id past its 999 cap and
                                // fail every AddOverseasSite call for these seeded orgs. Synthesize
                                // a plausible, correctly-shaped 3-digit id from position instead.
                                OrsId = (i + 1).ToString("D3"),
                                SiteName = $"Overseas Site {i + 1} ({country})",
                                SiteAddress = $"Address {id}",
                                Country = country,
                                IsEu = isEu,
                                IsOecd = isOecd,
                                IsNewSite = false,
                            };
                        }
                    )
                    .ToList();
            }
        }

        // RA-553: same source as GetNationAsync below - the fixture's SubmittedToRegulator
        // code, mirroring HttpReExApiAdapter.GetAccreditationAsync deriving Nation from the
        // real ReEx registration's regulator. Without this, seeded stub applications always
        // defaulted to Nation.England regardless of the org's actual regulator/postcode.
        RegulatorNationMapper.TryMap(submittedToRegulator, out var nation);

        // RA-000: E2E test organisations get a recognisable, per-org name so each test can find
        // its own items in Case Management. Nation is England via the mapper default above (no
        // fixture org, so no regulator code).
        var isTestOrganisation = TestOrganisationsConfig.IsTestOrganisation(organisationId);
        if (isTestOrganisation)
            organisationName = $"E2E Organisation {organisationId}";

        // RA-765: a dedicated dev exporter keeps the numbers the dev seed gave it, as real ReEx would.
        var devSeedNumbers = fakeOrgs.DevSeedNumbers(registrationId, year);
        var registrationReference =
            devSeedNumbers?.RegistrationNumber
            ?? DerivedRegistrationReference(
                organisationId,
                registrationId,
                materialType,
                glassRecyclingProcess,
                nation,
                isExporter
            );

        var fixture = new ReExAccreditationDto
        {
            AccreditationId = $"reex-acc-{organisationId}-{materialType}-{year}",
            OrganisationId = organisationId,
            MaterialType = materialType,
            Year = year,
            // RA-930: as ReEx's validFrom, the first day of the year, and an approved accreditation of that material.
            ValidFrom = new DateOnly(year, 1, 1),
            AccreditationStatus = "approved",
            AccreditationMaterial = materialType.ToString().ToLowerInvariant(),
            OrganisationName = organisationName ?? "Stub Reprocessing Ltd",
            OrganisationNumber = StubOrganisationNumber(organisationId),
            RegistrationReference = registrationReference,
            RegistrationStatus = registrationStatus,
            AccreditationNumber =
                devSeedNumbers?.AccreditationNumber
                ?? DerivedAccreditationNumber(registrationReference, registrationId, year),
            SiteAddress = siteAddress,
            IsExporter = isExporter,
            Nation = nation,
            CompanyRegisterAddressPostcode = companyRegisterAddressPostcode ?? "ST1 1AB",
            CompanyRegisteredAddress =
                companyRegisteredAddress ?? "1 Stub Registered Office, Stubton, ST1 1AB",
            CompaniesHouseNumber = companiesHouseNumber ?? "00000001",
            PermitNumbers = permitNumbers,
            WasteProcessingType = wasteProcessingType ?? (isExporter ? "exporter" : "reprocessor"),
            GlassRecyclingProcess = glassRecyclingProcess,
            OverseasSites = overseasSites,
            Prns = new ReExPrnsDto
            {
                PlannedTonnageBand = PlannedTonnageBand.UpTo5000,
                Authorisers =
                [
                    new PrnsAuthoriser
                    {
                        FullName = "Stub Authoriser",
                        Email = isTestOrganisation ? TestOrganisationEmail : "stub@example.com",
                    },
                ],
            },
            BusinessPlan = new ReExBusinessPlanDto
            {
                NewInfrastructurePercent = 20,
                PriceSupportPercent = 20,
                BusinessCollectionsPercent = 15,
                CommunicationsPercent = 15,
                NewMarketsPercent = 10,
                NewUsesPercent = 10,
                OtherPercent = 10,
            },
            SubmitterContactDetails = new SubmitterContactDetailsDto
            {
                FullName = "Stub Submitter",
                Email = isTestOrganisation
                    ? TestOrganisationEmail
                    : "stub.submitter@example.com",
                Phone = "01234 567890",
                JobTitle = "Stub Job Title",
            },
        };

        return ReExResult<ReExAccreditationDto>.Success(fixture, 200);
    }

    public Task<ReExResult<LinkedDefraOrganisationResult>> GetLinkedDefraOrganisationAsync(
        string organisationId,
        CancellationToken cancellationToken = default
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubReExApiAdapter.GetLinkedDefraOrganisationAsync called for org={OrganisationId}",
                organisationId
            );
        }

        // Stub: the linked Defra organisation id echoes the ReEx org id so local
        // dev and integration runs are self-consistent.
        return Task.FromResult(
            ReExResult<LinkedDefraOrganisationResult>.Success(
                new LinkedDefraOrganisationResult
                {
                    OrganisationId = organisationId,
                    LinkedDefraOrganisationId = organisationId,
                },
                200
            )
        );
    }

    public Task<ReExResult<int?>> GetOrganisationNumberAsync(
        string organisationId,
        CancellationToken cancellationToken = default
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubReExApiAdapter.GetOrganisationNumberAsync called for org={OrganisationId}",
                organisationId
            );
        }

        return Task.FromResult(
            ReExResult<int?>.Success(StubOrganisationNumber(organisationId), 200)
        );
    }

    // The stub's orgId for an organisation, given by both GetOrganisationNumberAsync and GetAccreditationAsync, as the
    // real ReEx gives the same organisation document to both.
    private static int? StubOrganisationNumber(string organisationId)
    {
        // Stub: a numeric org id passes straight through so a locally-seeded
        // numeric organisation behaves exactly as the real ReEx would. Anything
        // else (the UUID a real ReEx organisation id actually is) reports "no
        // orgId recorded" rather than inventing one - the caller then falls back
        // to its own supplied value, which is what every existing local/dev
        // fixture relies on.
        // RA-000: an E2E test organisation gets a stable org number derived from its id, so
        // it behaves like a real ReEx organisation that has one recorded (e.g. Submit stamps
        // it as the application's OrgId). RA-690: accreditation-number no longer needs it -
        // that number is built from the registration reference or last year's number.
        if (TestOrganisationsConfig.IsTestOrganisation(organisationId))
            return TestOrganisationNumber(organisationId);

        return int.TryParse(
            organisationId,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsed
        )
            ? parsed
            : null;
    }

    // RA-697: a fixture org's name, as GetAccreditationAsync gives it. An E2E test organisation has no
    // fixture, so holds any registration, as GetAccreditationAsync assumes, and it is approved, as
    // GetRawRegistrationStatusAsync says. As elsewhere in the stub, the organisation's number is its id: a local
    // organisation is known by it throughout. RA-885: with the fixture registration's raw status.
    public async Task<ReExResult<RegistrationHolder>> GetRegistrationHolderAsync(
        string organisationId,
        string registrationId,
        CancellationToken cancellationToken = default
    )
    {
        if (TestOrganisationsConfig.IsTestOrganisation(organisationId))
            return ReExResult<RegistrationHolder>.Success(
                new RegistrationHolder(
                    $"E2E Organisation {organisationId}",
                    organisationId,
                    TestOrganisationNumber(organisationId),
                    "approved"
                ),
                200
            );

        var org = int.TryParse(organisationId, out var orgIdInt)
            ? await fakeOrgs.GetByOrgIdAsync(orgIdInt)
            : null;
        var registration = org?.Registrations?.FirstOrDefault(r => r.Id.ToString() == registrationId);
        if (registration is null)
            return ReExResult<RegistrationHolder>.Fail(
                new ReExError(
                    ReExErrorKind.NotFound,
                    $"Organisation {organisationId} does not hold registration {registrationId}"
                ),
                404
            );

        return ReExResult<RegistrationHolder>.Success(
            new RegistrationHolder(org!.CompanyDetails?.Name, organisationId, orgIdInt, registration.Status),
            200
        );
    }

    // RA-816: the fixture registration's raw status, as GetAccreditationAsync reads it: an organisation with no
    // fixture holds a made-up approved registration, and a fixture organisation's registration must be in its fixture.
    public async Task<ReExResult<string?>> GetRawRegistrationStatusAsync(
        string organisationId,
        string registrationId,
        CancellationToken cancellationToken = default
    )
    {
        if (int.TryParse(organisationId, out var orgIdInt))
        {
            var org = await fakeOrgs.GetByOrgIdAsync(orgIdInt);
            if (org is not null)
            {
                var registration = org.Registrations?.FirstOrDefault(r =>
                    r.Id.ToString() == registrationId
                );
                return registration is null
                    ? ReExResult<string?>.Fail(
                        new ReExError(
                            ReExErrorKind.NotFound,
                            $"Registration {registrationId} not found"
                        ),
                        404
                    )
                    : ReExResult<string?>.Success(registration.Status, 200);
            }
        }

        return ReExResult<string?>.Success("approved", 200);
    }

    // RA-925: the stub's registry has no registration numbers of its own: the seeds number a registration for the
    // year they run in, in the domain model. So the stub finds the number there, then answers as
    // GetRegistrationHolderAsync does, with the rest of the registration as the domain model holds it.
    public async Task<ReExResult<ReExRegistration>> GetRegistrationByNumberAsync(
        string organisationId,
        string registrationNumber,
        CancellationToken cancellationToken = default
    )
    {
        var current = registrations is null
            ? null
            : await registrations.FindCurrentByRegistrationNumberAsync(registrationNumber, cancellationToken);
        if (current?.ReExRegistrationId is not { } registrationId)
            return ReExResult<ReExRegistration>.Fail(
                new ReExError(ReExErrorKind.NotFound, $"Registration {registrationNumber} not found"),
                404
            );

        var holder = await GetRegistrationHolderAsync(organisationId, registrationId, cancellationToken);
        if (!holder.IsSuccess)
            return ReExResult<ReExRegistration>.Fail(holder.Error!, holder.StatusCode);

        return ReExResult<ReExRegistration>.Success(
            new ReExRegistration(
                holder.Value!,
                registrationId,
                registrationNumber,
                current.Material,
                current.GlassRecyclingProcess,
                RegistrationPageFields.IsExporter(current),
                RegistrationPageFields.SiteAddress(current)
            ),
            200
        );
    }

    public async Task<ReExResult<Nation>> GetNationAsync(
        string organisationId,
        string registrationId,
        CancellationToken cancellationToken = default
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubReExApiAdapter.GetNationAsync called for org={OrganisationId} reg={RegistrationId}",
                organisationId,
                registrationId
            );
        }

        // RA-553: resolve nation from the fixture's SubmittedToRegulator code, same as
        // HttpReExApiAdapter does from the real ReEx API's regulator field. Falls back to
        // England when the org can't be found or has no regulator code set - the same
        // default RegulatorNationMapper itself applies.
        string? submittedToRegulator = null;
        if (int.TryParse(organisationId, out var orgIdInt))
        {
            var org = await fakeOrgs.GetByOrgIdAsync(orgIdInt);
            submittedToRegulator = org?.SubmittedToRegulator;
        }

        RegulatorNationMapper.TryMap(submittedToRegulator, out var nation);
        return ReExResult<Nation>.Success(nation, 200);
    }

    // RA-763: like real ReEx, the accreditation's sequence always differs from the registration's,
    // so a renewal derived from the registration number instead is caught; a hash that lands on the
    // registration's sequence moves on by one. The year is in the hash, so each year's number differs
    // and a test can tell last year's number from ReEx apart from one this backend issued and holds.
    // Positions 11-14 are the sequence. The number's own year (positions 1-2) is the accreditation's,
    // not the registration's, which is fixed (RA-753).
    private static string DerivedAccreditationNumber(
        string registrationReference,
        string registrationId,
        int year
    )
    {
        var registrationSequence = int.Parse(
            registrationReference[11..15],
            System.Globalization.CultureInfo.InvariantCulture
        );
        var sequence = (int)(
            Fnv1a($"accreditation:{registrationId}:{year}") % RegistrationSequenceRange
        );
        if (sequence == registrationSequence)
        {
            sequence = (int)((sequence + 1) % RegistrationSequenceRange);
        }

        return $"A{year % 100:D2}{registrationReference[3..11]}{sequence:D4}{registrationReference[15..]}";
    }

    // RA-690: a valid 17-character registration reference, derived so it is the same every time
    // a given registration is seeded and differs between registrations - approval derives the
    // accreditation reference from it, so a malformed or shared one would fail approval (invalid
    // source, or a clash with another application's reference on repeated e2e runs). Uniqueness
    // is probabilistic: the 4-digit sequence is a hash, so two registrations of one organisation
    // collide about 1 time in 10,000 - fine for stub data, where each e2e organisation also has
    // its own org number.
    //
    // RA-753: the year in the reference is fixed, not the year asked for. A registration's number is
    // issued once (with DualWrite on, Seed would otherwise overwrite the domain model's issued number
    // each time a new year of the same registration is seeded). 2026 is the year the stub's documented
    // references carry, and the year a 2027 application is seeded for, so those are unchanged.
    private const int RegistrationReferenceYear = 2026;

    private static string DerivedRegistrationReference(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        GlassRecyclingProcess? glassRecyclingProcess,
        Nation nation,
        bool isExporter
    )
    {
        var format = RegulatoryNumberFormat.For(
            new RegulatoryNumberSpec
            {
                Nation = nation,
                IsExporter = isExporter,
                OrgId = ReferenceOrganisationNumber(organisationId),
                Material = materialType,
                // Real ReEx always reports a glass registration's recycling process; when the
                // stub's fixture has none (or an unrecognised one), "other" is the honest fallback.
                GlassRecyclingProcess =
                    materialType == MaterialType.Glass
                        ? glassRecyclingProcess ?? GlassRecyclingProcess.Other
                        : glassRecyclingProcess,
                Year = RegistrationReferenceYear,
            }
        );
        return format.RegistrationNumber((int)(Fnv1a(registrationId) % RegistrationSequenceRange));
    }

    // The stub's own organisation number when it has one that fits the 6-digit OrgId segment
    // (a test organisation's 900000-999999 number, or a numeric fixture id); otherwise a stable
    // hash of the id, e.g. for the UUID a real ReEx organisation id is.
    private static int ReferenceOrganisationNumber(string organisationId)
    {
        if (TestOrganisationsConfig.IsTestOrganisation(organisationId))
            return TestOrganisationNumber(organisationId);

        if (
            int.TryParse(
                organisationId,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var orgNumber
            )
            && orgNumber < ReferenceOrganisationNumberRange
        )
            return orgNumber;

        return (int)(Fnv1a(organisationId) % ReferenceOrganisationNumberRange);
    }

    internal static int TestOrganisationNumber(string organisationId) =>
        TestOrganisationNumberBase + (int)(Fnv1a(organisationId) % TestOrganisationNumberRange);

    // FNV-1a: deterministic across processes and restarts (unlike string.GetHashCode), so a
    // test organisation keeps the same number, and a registration the same reference, for its
    // whole life.
    private static uint Fnv1a(string value)
    {
        var hash = 2166136261u;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(value))
            hash = (hash ^ b) * 16777619u;
        return hash;
    }
}
