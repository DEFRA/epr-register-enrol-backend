using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Organisation.Services;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.AccreditationApplication.Startup;

// RA-690: local manual testing only. Gives Delta Green Ltd (stub org 50003, Plastic) an approved
// 2026 accreditation held in this backend, so approving its 2027 "Re-Accreditation" application
// exercises the previous-accreditation path (see .tasks/ra-690-testing-guidelines.md in the
// parent repo). Registered only in Development with DevSeedData:Enabled, which the local compose
// stack sets. The test hosts also run as Development, so the flag keeps this out of them.
//
// The accreditation reference's sequence (0042) deliberately differs from the stub's registration
// sequence for this registration (6908), so the two possible sources derive different 2027
// references: A27ER0500030042PL (previous accreditation, correct) and A27ER0500036908PL
// (registration reference). RA-763: a previous accreditation held here also comes before last
// year's number from the stub ReEx, so this record still decides Delta Green's 2027 reference.
//
// Idempotent: a fixed id means it is inserted once and left alone after that, including any
// changes a tester makes to it.
public class DevAccreditationHistorySeedService(
    IAccreditationApplicationPersistence persistence,
    ILogger<DevAccreditationHistorySeedService> logger
) : DevSeedService(logger)
{
    public const string ConfigKey = "DevSeedData:Enabled";

    internal const string DeltaGreenOrganisationId = "50003";
    internal static readonly ObjectId DeltaGreen2026ApplicationId = ObjectId.Parse(
        "a26000000000000000050003"
    );
    internal const int DeltaGreen2026Year = 2026;

    // What StubReExApiAdapter returns for this registration in any year (RA-753: a registration's
    // number is fixed once issued), so what Seed stores for a 2026 application and for later ones.
    internal const string DeltaGreen2026RegistrationReference = "R26ER0500036908PL";
    internal const string DeltaGreen2026AccreditationReference = "A26ER0500030042PL";

    protected override async Task SeedCoreAsync(CancellationToken cancellationToken)
    {
        var existing = await persistence
            .GetByIdAsync(DeltaGreenOrganisationId, DeltaGreen2026ApplicationId.ToString())
            .WaitAsync(cancellationToken);
        if (existing is not null)
        {
            Logger.LogInformation(
                "DevAccreditationHistorySeedService: Delta Green 2026 accreditation already present"
            );
            return;
        }

        var created = await persistence
            .CreateAsync(DeltaGreen2026Accreditation())
            .WaitAsync(cancellationToken);
        if (created is null)
        {
            Logger.LogWarning(
                "DevAccreditationHistorySeedService: failed to seed the Delta Green 2026 accreditation"
            );
            return;
        }

        Logger.LogInformation(
            "DevAccreditationHistorySeedService: seeded Delta Green 2026 accreditation {AccreditationReference}",
            DeltaGreen2026AccreditationReference
        );
    }

    internal static AccreditationApplicationModel DeltaGreen2026Accreditation()
    {
        var approvedAt = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        return new AccreditationApplicationModel
        {
            Id = DeltaGreen2026ApplicationId,
            OrganisationId = DeltaGreenOrganisationId,
            OrgId = 50003,
            OrganisationName = "Delta Green Ltd",
            Year = DeltaGreen2026Year,
            RegistrationId = FakeOrganisationPersistence.Reg50003.ToString(),
            IsExporter = false,
            Nation = Nation.England,
            SiteAddress = "Green Works, Leeds, LS10 1AB",
            CompanyRegisterAddressPostcode = "LS10 1AB",
            CompanyRegisteredAddress = "Green Works, Leeds, LS10 1AB",
            CompaniesHouseNumber = "12345003",
            PermitNumbers = ["WML50003"],
            WasteProcessingType = "reprocessor",
            RegistrationReference = DeltaGreen2026RegistrationReference,
            AccreditationReference = DeltaGreen2026AccreditationReference,
            MaterialType = MaterialType.Plastic,
            ApplicationStatus = ApplicationStatus.Approved,
            SourceYear = DeltaGreen2026Year - 1,
            CreatedAt = approvedAt,
            UpdatedAt = approvedAt,
            DateLastEdited = approvedAt,
            // RA-497 AC18: a band, as every real accreditation has, so its tonnage band can be upgraded.
            Prns = new AccreditationApplicationPrns { PlannedTonnageBand = PlannedTonnageBand.UpTo10000 },
        };
    }
}
