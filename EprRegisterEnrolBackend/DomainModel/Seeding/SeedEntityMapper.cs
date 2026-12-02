using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.DomainModel.Seeding;

/// <summary>
/// Copies what a seed's ReEx response holds onto the domain model entities (design doc §6, phase 2). Each
/// <c>ApplyTo</c> writes only the fields ReEx sent, onto a new entity or the current version alike, so a
/// re-seed never clears data this service owns (an ORS's status, history, interim sites) or that enrichment added.
/// A Registration's status is ReEx's (RA-806, design doc §3.4) and always present, as GetAccreditationAsync fails without
/// it, so a seed always writes it. Other values ReEx did not send stay as they are: data is never invented.
/// </summary>
public static class SeedEntityMapper
{
    public static void ApplyTo(OrganisationEntity target, ReExAccreditationDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.OrganisationName))
        {
            target.Name = dto.OrganisationName;
        }

        if (!string.IsNullOrWhiteSpace(dto.CompaniesHouseNumber))
        {
            target.CompaniesHouseNumber = dto.CompaniesHouseNumber;
        }

        if (!string.IsNullOrWhiteSpace(dto.CompanyRegisteredAddress))
        {
            target.FormattedRegisteredAddress = dto.CompanyRegisteredAddress;
            target.IsUkRegisteredAddress = dto.IsUkRegisteredAddress;
            target.RegisteredAddress = new PostalAddress
            {
                Line1 = dto.CompanyAddress?.Line1,
                Line2 = dto.CompanyAddress?.Line2,
                TownOrCity = dto.CompanyAddress?.Town,
                Region = dto.CompanyAddress?.County,
                Country = dto.CompanyAddress?.Country,
                Postcode = dto.CompanyRegisterAddressPostcode,
            };
        }

        if (dto.SubmitterContactDetails is { } contact)
        {
            target.SubmitterContactDetails = new ContactPerson
            {
                FullName = contact.FullName,
                Email = contact.Email,
                Phone = contact.Phone,
                JobTitle = contact.JobTitle,
            };
        }

        target.FillOrganisationNumber(dto.OrganisationNumber);
        MarkFromReEx(target.Source);
    }

    public static void ApplyTo(
        RegistrationEntity target,
        ReExAccreditationDto dto,
        string reExRegistrationId,
        MaterialType material
    )
    {
        target.ReExRegistrationId = reExRegistrationId;
        target.Material = material;
        target.Nation = dto.Nation;
        // RA-765: the /manage and apply pages find a glass registration by its process, so one ReEx stops giving, or
        // gives a value we don't recognise for, is kept.
        if (dto.GlassRecyclingProcess is not null || material != MaterialType.Glass)
        {
            target.GlassRecyclingProcess = dto.GlassRecyclingProcess;
        }

        target.WasteProcessingType = dto.IsExporter
            ? WasteProcessingKind.Exporter
            : WasteProcessingKind.Reprocessor;
        ApplyNumber(target, dto.RegistrationReference);
        target.Status = dto.RegistrationStatus;
        ApplyAccreditationNumber(target, dto.Year, dto.AccreditationNumber);

        if (dto.PermitNumbers.Count > 0)
        {
            target.PermitNumbers = [.. dto.PermitNumbers];
        }

        if (!string.IsNullOrWhiteSpace(dto.SiteAddress))
        {
            target.Site ??= new RegistrationSite();
            target.Site.FormattedAddress = dto.SiteAddress;
        }

        MarkFromReEx(target.Source);
    }

    public static void ApplyTo(OverseasSiteEntity target, OverseasSiteModel site)
    {
        target.OrsId = site.OrsId;
        target.SiteName = site.SiteName;
        target.FormattedAddress = site.SiteAddress;
        target.Address = Address(site);
        target.Country = site.Country;
        target.IsEu = site.IsEu;
        target.IsOecd = site.IsOecd;
        target.Coordinates = site.Coordinates;
        if (SiteApprovalDate.Parse(site.ValidFrom) is { } approved)
        {
            target.RecordFirstApproval(approved, FirstApprovalSource.ReEx, site.ValidFrom);
        }

        target.BaselOecdCodes = new[] { site.Code1, site.Code2, site.Code3 }
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!)
            .ToList();
    }

    /// <summary>Whether the ORS already holds every field <see cref="ApplyTo(OverseasSiteEntity, OverseasSiteModel)"/> would write.</summary>
    public static bool HasSameDetails(OverseasSiteEntity current, OverseasSiteModel site)
    {
        var reEx = new OverseasSiteEntity();
        ApplyTo(reEx, site);
        return current.SiteName == reEx.SiteName
            && current.FormattedAddress == reEx.FormattedAddress
            && Equals(current.Address?.ToBsonDocument(), reEx.Address?.ToBsonDocument())
            && current.Country == reEx.Country
            && current.IsEu == reEx.IsEu
            && current.IsOecd == reEx.IsOecd
            && current.Coordinates == reEx.Coordinates
            && current.BaselOecdCodes.SequenceEqual(reEx.BaselOecdCodes);
    }

    /// <summary>A site from ReEx's ORS-A is already registered there, so it starts Active (§6.1 step 2).</summary>
    public static OverseasSiteEntity NewReExSite(ObjectId registrationId, OverseasSiteModel site)
    {
        var entity = new OverseasSiteEntity
        {
            RegistrationId = registrationId,
            Origin = SiteOrigin.ReEx,
            Status = OverseasSiteStatus.Active,
        };
        ApplyTo(entity, site);
        return entity;
    }

    // RA-763: a seed that finds no number keeps the one already held for the year. One it does find replaces a
    // different one, because ReEx masters it; SeedDualWriter records that as a conflict.
    private static void ApplyAccreditationNumber(
        RegistrationEntity target,
        int year,
        string? accreditationNumber
    )
    {
        if (!string.IsNullOrWhiteSpace(accreditationNumber))
        {
            target.SetAccreditationNumber(
                year,
                accreditationNumber,
                HeldAccreditationNumber.Replace
            );
        }
    }

    // ReEx masters the number until this service does registrations, so it can change one already issued. The old
    // number goes onto the previous numbers, and the current one is never among them.
    private static void ApplyNumber(RegistrationEntity target, string? number)
    {
        if (string.IsNullOrWhiteSpace(number) || number == target.RegistrationNumber)
        {
            return;
        }

        if (target.RegistrationNumber is { } old)
        {
            target.PreviousRegistrationNumbers.Add(old);
        }

        target.PreviousRegistrationNumbers.Remove(number);
        target.RegistrationNumber = number;
    }

    private static PostalAddress? Address(OverseasSiteModel site) =>
        site.AddressLine1 is null
        && site.AddressLine2 is null
        && site.TownOrCity is null
        && site.Country is null
            ? null
            : new PostalAddress
            {
                Line1 = site.AddressLine1,
                Line2 = site.AddressLine2,
                TownOrCity = site.TownOrCity,
                Country = site.Country,
            };

    private static void MarkFromReEx(EntitySource source)
    {
        source.System = SourceSystem.ReEx;
        source.EnrichmentPending = true;
    }
}
