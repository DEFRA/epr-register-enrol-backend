using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Registrations;
using MongoDB.Bson;
using System.Globalization;

namespace EprRegisterEnrolBackend.DevSeed;

internal static class RegistrationVersionDevSeed
{
    /// <summary>
    /// An Approved registration (English unless <paramref name="nation"/> says otherwise), as imported from ReEx, for the stub ReEx registry's org
    /// <paramref name="orgId"/>.
    /// </summary>
    internal static RegistrationEntity ApprovedRegistration(
        int orgId,
        ObjectId reExRegistrationId,
        string registrationNumber,
        WasteProcessingKind wasteProcessingType,
        MaterialType material,
        Nation nation = Nation.England
    ) =>
        new()
        {
            // Fixed, from the org id, so the seeded version is recognisable.
            EntityId = ObjectId.Parse($"0e{orgId:D22}"),
            OrganisationId = ObjectId.Parse($"0d{orgId:D22}"),
            ReExRegistrationId = reExRegistrationId.ToString(),
            RegistrationNumber = registrationNumber,
            Status = RegistrationStatus.Approved,
            WasteProcessingType = wasteProcessingType,
            Material = material,
            Nation = nation,
            Source = new EntitySource { System = SourceSystem.ReEx },
        };

    /// <summary>
    /// RA-968: writes the organisation <paramref name="registration"/> links to, unless it is already held. Called
    /// whether or not the registration was inserted, so a database seeded without organisations gets them.
    /// </summary>
    internal static Task SeedOrganisationAsync(
        this OrganisationPersistence organisations,
        RegistrationEntity registration,
        int orgId,
        string name,
        CancellationToken cancellationToken,
        string? tradingName = null,
        string? registeredAddress = null
    ) =>
        organisations.InsertIfAbsentAsync(
            new OrganisationEntity
            {
                Id = registration.OrganisationId,
                ReExOrganisationId = orgId.ToString(CultureInfo.InvariantCulture),
                OrganisationNumber = orgId,
                Name = name,
                TradingName = tradingName,
                FormattedRegisteredAddress = registeredAddress,
                Source = new EntitySource { System = SourceSystem.ReEx },
                UpdatedAt = DateTime.UtcNow,
            },
            cancellationToken
        );

    /// <summary>
    /// Inserts <paramref name="registration"/> as a new registration unless its ReEx registration already has a
    /// current version (seeded earlier, written by the seed dual-write, or changed by a tester), which is left
    /// alone. Returns whether it inserted.
    /// </summary>
    internal static async Task<bool> SeedIfAbsentAsync(
        this RegistrationVersionStore store,
        RegistrationEntity registration,
        CancellationToken cancellationToken
    )
    {
        var existing = await store.FindCurrentByReExRegistrationIdAsync(
            registration.ReExRegistrationId
                ?? throw new ArgumentException("A seeded registration needs its ReEx id."),
            cancellationToken
        );
        if (existing is not null)
        {
            return false;
        }

        await store.Versions.InsertAsync(
            registration,
            new ChangeInfo { Reason = ChangeReason.ReExImport, ChangedBy = "dev-seed" },
            cancellationToken: cancellationToken
        );
        return true;
    }
}
