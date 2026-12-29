using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;

namespace EprRegisterEnrolBackend.AccreditationApplication.Services;

/// <summary>
/// An application built from the accreditation ReEx holds: what a seed copies into a new application (the
/// organisation, registration, sites, PRNs and business plan), as Saved. RA-930: shared by the seed and the off-service
/// import, which approves what it builds.
/// </summary>
public static class SeededApplication
{
    public static AccreditationApplicationModel Build(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int year,
        ReExAccreditationDto reEx,
        GlassRecyclingProcess? glassRecyclingProcess
    )
    {
        // RA-928: the year of the accreditation copied, which a re-accreditation may find earlier than last year.
        var sourceYear = reEx.Year;
        var application = new AccreditationApplicationModel
        {
            OrganisationId = organisationId,
            // From the same ReEx call, and passed on to the domain model's Organisation, which will be the only copy
            // once the legacy application goes. Null when ReEx holds none; Submit's lookup then tries again.
            OrgId = reEx.OrganisationNumber,
            OrganisationName = reEx.OrganisationName,
            Year = year,
            RegistrationId = registrationId,
            IsExporter = reEx.IsExporter,
            Nation = reEx.Nation,
            SiteAddress = reEx.SiteAddress,
            CompanyRegisterAddressPostcode = reEx.CompanyRegisterAddressPostcode,
            CompanyRegisteredAddress = reEx.CompanyRegisteredAddress,
            IsUkRegisteredAddress = reEx.IsUkRegisteredAddress,
            CompaniesHouseNumber = reEx.CompaniesHouseNumber,
            PermitNumbers = reEx.PermitNumbers,
            SubmitterContactDetails = reEx.SubmitterContactDetails is { } submitterContact
                ? new SubmitterContactDetailsModel
                {
                    FullName = submitterContact.FullName,
                    Email = submitterContact.Email,
                    Phone = submitterContact.Phone,
                    JobTitle = submitterContact.JobTitle,
                }
                : null,
            WasteProcessingType = reEx.WasteProcessingType,
            RegistrationReference = reEx.RegistrationReference,
            MaterialType = materialType,
            GlassRecyclingProcess = glassRecyclingProcess,
            ApplicationStatus = ApplicationStatus.Saved,
            SourceReExAccreditationId = reEx.AccreditationId,
            SourceYear = sourceYear,
            // RA-765/RA-928: named for the usual case; it's the number of the accreditation copied,
            // for its year. AccreditationNumberIssuer renews the later of it and the approval held
            // here, and uses it only when it is last year's.
            LastYearsAccreditationNumber = string.IsNullOrWhiteSpace(reEx.AccreditationNumber)
                ? null
                : new AccreditationNumberForYearModel
                {
                    Year = sourceYear,
                    AccreditationNumber = reEx.AccreditationNumber,
                },
            OverseasSites = reEx.IsExporter
                ? new AccreditationApplicationOverseasSites { Sites = reEx.OverseasSites }
                : null,
        };

        if (reEx.Prns != null)
        {
            application.Prns = new AccreditationApplicationPrns
            {
                PlannedTonnageBand = reEx.Prns.PlannedTonnageBand,
                // RA-292 AC03: prior-year contacts carried over from ReEx existed before this
                // application, so they are never flagged new to the regulator.
                Authorisers = PrnsAuthoriserMerge.MarkAsExisting(reEx.Prns.Authorisers),
                SectionStatus = SectionStatus.NotStarted,
            };
        }

        if (reEx.BusinessPlan != null)
        {
            application.BusinessPlan = new AccreditationApplicationBusinessPlan
            {
                NewInfrastructurePercent = reEx.BusinessPlan.NewInfrastructurePercent,
                PriceSupportPercent = reEx.BusinessPlan.PriceSupportPercent,
                BusinessCollectionsPercent = reEx.BusinessPlan.BusinessCollectionsPercent,
                CommunicationsPercent = reEx.BusinessPlan.CommunicationsPercent,
                NewMarketsPercent = reEx.BusinessPlan.NewMarketsPercent,
                NewUsesPercent = reEx.BusinessPlan.NewUsesPercent,
                // RA-456: ReEx already sends this category ("Activities or investment not covered
                // by the other categories") and HttpReExApiAdapter already maps it into
                // ReExBusinessPlanDto.OtherPercent — this copy was the missing link that silently
                // dropped it before it ever reached the domain model.
                OtherPercent = reEx.BusinessPlan.OtherPercent,
                SectionStatus = SectionStatus.NotStarted,
            };
        }

        application.DateLastEdited = application.CreatedAt;
        return application;
    }
}
