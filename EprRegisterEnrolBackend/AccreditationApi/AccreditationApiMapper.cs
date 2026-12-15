using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Status;
using Microsoft.Extensions.Logging;

namespace EprRegisterEnrolBackend.AccreditationApi;

/// <summary>
/// Builds the accreditation API's v2 responses from a granted accreditation application, and a
/// registration's from its applications. This backend holds applications, not accreditations of
/// its own, so a granted application is the accreditation. Nothing is invented beyond the one-entry
/// histories the v2 mapping document prescribes for accreditations that predate effective-dated
/// history: what the application does not hold is left out.
/// </summary>
public static class AccreditationApiMapper
{
    private const string Approved = "approved";

    // RA-647: a record that cannot be addressed by its business references (organisation number,
    // registration number, accreditation number) cannot honour the contract, so it is dropped from
    // the response and logged, and the rest of the page is still served. The persistence query
    // already leaves such records out, so this is the second line of defence, and the log line is
    // how an operator learns that one exists.
    public static IReadOnlyList<AccreditationSearchItemDto> ToSummaries(
        IEnumerable<AccreditationApplicationModel> applications,
        ILogger logger
    )
    {
        var summaries = new List<AccreditationSearchItemDto>();
        foreach (var application in applications)
        {
            var problem = MalformedReason(application);
            if (problem is not null)
            {
                logger.LogWarning(
                    "Dropped a malformed accreditation from the response: applicationId={ApplicationId} reason={Reason}",
                    application.Id,
                    problem
                );
                continue;
            }

            summaries.Add(ToSearchItem(application));
        }

        return summaries;
    }

    // RA-802, RA-831, RA-886: the summary plus the status history, the timeline built from it and the
    // overseas sites, built by the code the single-accreditation response uses, so the two cannot
    // drift apart.
    private static AccreditationSearchItemDto ToSearchItem(
        AccreditationApplicationModel application
    )
    {
        var history = StatusHistory(application);
        var summary = Summary(application, history);
        return new AccreditationSearchItemDto
        {
            OrganisationNumber = summary.OrganisationNumber,
            RegistrationNumber = summary.RegistrationNumber,
            AccreditationNumber = summary.AccreditationNumber,
            AccreditationYear = summary.AccreditationYear,
            Material = summary.Material,
            GlassRecyclingProcess = summary.GlassRecyclingProcess,
            WasteProcessingType = summary.WasteProcessingType,
            LatestStatus = summary.LatestStatus,
            TonnageBand = summary.TonnageBand,
            StatusHistory = history,
            StatusTimeline = StatusTimelineBuilder.Build(history),
            OverseasSites = OverseasSitesFor(application),
        };
    }

    // Exporters only: the selected sites, ordered by ORS id. Null (left out) for a reprocessor.
    private static List<AccreditedOverseasSiteDto>? OverseasSitesFor(
        AccreditationApplicationModel application
    ) =>
        IsExporter(application)
            ? OrderedAccreditedSites(application)
                .Select(site => ToOverseasSite(application, site))
                .ToList()
            : null;

    private static string? MalformedReason(AccreditationApplicationModel application)
    {
        if (application.OrgId is null)
            return "no organisation number";
        if (string.IsNullOrWhiteSpace(application.RegistrationReference))
            return "no registration number";
        if (string.IsNullOrWhiteSpace(application.AccreditationReference))
            return "no accreditation number";
        return null;
    }

    // Only the sites included in the accreditation. A site the organisation registered but did
    // not select for it is not on the accreditation, so it is not served.
    public static IEnumerable<OverseasSiteModel> AccreditedSites(
        AccreditationApplicationModel application
    ) => (application.OverseasSites?.Sites ?? []).Where(site => site.Selected);

    // The accredited sites in ORS id then site id order: how the accreditation lists them.
    public static IEnumerable<OverseasSiteModel> OrderedAccreditedSites(
        AccreditationApplicationModel application
    ) =>
        AccreditedSites(application)
            .OrderBy(site => site.OrsId, StringComparer.Ordinal)
            .ThenBy(site => site.SiteId);

    /// <param name="modelVersions">
    /// RA-497 G3: every version of the accreditation's domain-model Accreditation, when the model holds it, for the
    /// tonnage band history; null otherwise.
    /// </param>
    public static AccreditationDto ToAccreditation(
        AccreditationApplicationModel application,
        IReadOnlyList<AccreditationEntity>? modelVersions = null
    )
    {
        var history = StatusHistory(application);
        var summary = Summary(application, history);

        return new AccreditationDto
        {
            OrganisationNumber = summary.OrganisationNumber,
            RegistrationNumber = summary.RegistrationNumber,
            AccreditationNumber = summary.AccreditationNumber,
            AccreditationYear = summary.AccreditationYear,
            Material = summary.Material,
            GlassRecyclingProcess = summary.GlassRecyclingProcess,
            WasteProcessingType = summary.WasteProcessingType,
            LatestStatus = summary.LatestStatus,
            TonnageBand = summary.TonnageBand,
            Signatories = application
                .Prns.Authorisers.Select(a => new SignatoryDto
                {
                    FullName = a.FullName,
                    Email = a.Email,
                })
                .ToList(),
            StatusHistory = history,
            StatusTimeline = StatusTimelineBuilder.Build(history),
            OverseasSites = OverseasSitesFor(application),
            TonnageBandHistory = TonnageBandHistory(application, summary.TonnageBand, modelVersions),
        };
    }

    // RA-497 G3: from the domain model's Accreditation versions when it holds the accreditation, so an in-year upgrade
    // shows the band before it (from the approval) and after it (from the upgrade's approval date). Otherwise, or when
    // no version has a band, the one entry the v2 mapping document prescribes: the legacy band since the approval.
    private static IReadOnlyList<TonnageBandHistoryEntryDto> TonnageBandHistory(
        AccreditationApplicationModel application,
        string? legacyBand,
        IReadOnlyList<AccreditationEntity>? modelVersions
    )
    {
        var approvedAt = Approval(application);
        if (
            modelVersions is { Count: > 0 }
            && TonnageBandHistoryProjection.ForAccreditation(modelVersions, approvedAt) is { Count: > 0 } fromModel
        )
            return fromModel;

        return legacyBand is null
            ? []
            : [new TonnageBandHistoryEntryDto { TonnageBand = legacyBand, RecordedAt = approvedAt }];
    }

    public static AccreditedOverseasSiteDto ToOverseasSite(
        AccreditationApplicationModel application,
        OverseasSiteModel site
    )
    {
        var history = StatusHistory(application);

        return new AccreditedOverseasSiteDto
        {
            SiteId = site.SiteId,
            OrsId = site.OrsId,
            SiteName = site.SiteName,
            FormattedAddress = Blank(site.SiteAddress),
            Address = ToOverseasAddress(site),
            Coordinates = Blank(site.Coordinates),
            Contact = ToContact(site.ContactName, site.ContactEmail, site.ContactPhone),
            OperationCodes = site.OperationCodes,
            RepatriatedLoads = Blank(site.RepatriatedLoads),
            ConditionsOfExport = site.ConditionsOfExport,
            IsEu = site.IsEu,
            IsOecd = site.IsOecd,
            LatestStatus = StatusHistoryBuilder.Latest(history),
            StatusHistory = history,
            StatusTimeline = StatusTimelineBuilder.Build(history),
            InterimSites = site
                .InterimSites.OrderBy(interim => interim.SiteId)
                .Select(interim => ToInterimSite(application, interim))
                .ToList(),
        };
    }

    public static RegistrationDto ToRegistration(
        int organisationNumber,
        string registrationNumber,
        IEnumerable<AccreditationApplicationModel> applications
    ) =>
        new()
        {
            OrganisationNumber = organisationNumber,
            RegistrationNumber = registrationNumber,
            Applications = applications.Select(ToRegistrationApplication).ToList(),
        };

    private static RegistrationApplicationDto ToRegistrationApplication(
        AccreditationApplicationModel application
    ) =>
        new()
        {
            Year = application.Year,
            ApplicationReference = Blank(application.ApplicationReference),
            ApplicationStatus = application.ApplicationStatus.ToString(),
            CreatedAt = AsUtc(application.CreatedAt),
            AccreditationNumber = Blank(application.AccreditationReference),
            OverseasSites = (application.OverseasSites?.Sites ?? [])
                .OrderBy(site => site.OrsId, StringComparer.Ordinal)
                .ThenBy(site => site.SiteId)
                .Select(ToRegistrationOverseasSite)
                .ToList(),
        };

    private static RegistrationOverseasSiteDto ToRegistrationOverseasSite(OverseasSiteModel site) =>
        new()
        {
            SiteId = site.SiteId,
            OrsId = site.OrsId,
            SiteName = site.SiteName,
            FormattedAddress = Blank(site.SiteAddress),
            Address = ToOverseasAddress(site),
            Coordinates = Blank(site.Coordinates),
            Selected = site.Selected,
        };

    private static AccreditationSummaryDto Summary(
        AccreditationApplicationModel application,
        IReadOnlyList<StatusHistoryEntryDto> history
    ) =>
        new()
        {
            OrganisationNumber = application.OrgId!.Value,
            RegistrationNumber = application.RegistrationReference!,
            AccreditationNumber = application.AccreditationReference!,
            AccreditationYear = application.Year,
            Material = application.MaterialType.ToString(),
            GlassRecyclingProcess =
                application.MaterialType == MaterialType.Glass
                    ? application.GlassRecyclingProcess switch
                    {
                        GlassRecyclingProcess.Remelt => "glass_re_melt",
                        GlassRecyclingProcess.Other => "glass_other",
                        _ => null,
                    }
                    : null,
            WasteProcessingType = IsExporter(application) ? "exporter" : "reprocessor",
            LatestStatus = StatusHistoryBuilder.Latest(history),
            TonnageBand = application.Prns.PlannedTonnageBand switch
            {
                PlannedTonnageBand.UpTo500 => "up_to_500",
                PlannedTonnageBand.UpTo5000 => "up_to_5000",
                PlannedTonnageBand.UpTo10000 => "up_to_10000",
                PlannedTonnageBand.Over10000 => "over_10000",
                _ => null,
            },
        };

    // No status changes are held yet, so an accreditation, or one of its sites, has the single
    // `approved` entry the v2 mapping document prescribes for records that predate them. It is
    // recorded when the application was approved (the last case management status push, else the
    // last edit). The dates follow from that: see StatusHistoryBuilder.
    private static List<StatusHistoryEntryDto> StatusHistory(
        AccreditationApplicationModel application
    ) =>
        StatusHistoryBuilder.Build(
            [(Approved, Approval(application))],
            application.Year,
            application.AccreditedFrom
        );

    private static DateTime Approval(AccreditationApplicationModel application) =>
        AsUtc(application.CaseManagementStatusUpdatedAt ?? application.DateLastEdited);

    private static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();

    // RA-781: an interim site is not approved as such. It is approved from when its overseas site was
    // approved (not CreatedAt: it takes effect with the application that adds it), withdrawn from each
    // withdrawal and approved again from each restore. The changes come from the stored history; a
    // site with none stored is approved, then withdrawn from RemovedAt if it is withdrawn now. A change
    // recorded before the approval applies from the approval, as the site cannot be withdrawn before it
    // is in the accreditation. Their dates follow StatusHistoryBuilder's rules, as an accreditation's do.
    private static List<StatusHistoryEntryDto> InterimStatusHistory(
        AccreditationApplicationModel application,
        InterimSiteModel interim
    )
    {
        var approval = Approval(application);
        var changes = new List<(string Status, DateTime RecordedAt)> { (Approved, approval) };
        if (interim.StatusHistory.Count > 0)
        {
            // The first stored entry is the site being added: it is the approval itself.
            changes.AddRange(
                interim.StatusHistory.Skip(1).Select(change => (change.Status, AsUtc(change.RecordedAt)))
            );
        }
        else if (interim.RemovedAt is { } removed)
        {
            changes.Add((InterimSiteStatusHistory.Withdrawn, AsUtc(removed)));
        }

        changes = changes
            .Select(change => (change.Status, change.RecordedAt < approval ? approval : change.RecordedAt))
            .ToList();

        return StatusHistoryBuilder.Build(changes, application.Year, application.AccreditedFrom);
    }

    private static InterimSiteDto ToInterimSite(
        AccreditationApplicationModel application,
        InterimSiteModel interim
    )
    {
        var history = InterimStatusHistory(application, interim);
        return new InterimSiteDto
        {
            SiteId = interim.SiteId,
            SiteNumber = interim.SiteNumber,
            SiteName = interim.SiteName,
            Address = new AddressDto
            {
                Line1 = interim.AddressLine1,
                Line2 = Blank(interim.AddressLine2),
                Town = interim.TownOrCity,
                Country = interim.Country,
                Postcode = Blank(interim.Postcode),
                Region = Blank(interim.StateOrRegion),
            },
            Contact = new ContactDetailsDto
            {
                FullName = interim.ContactName,
                Email = interim.ContactEmail,
                Phone = interim.ContactPhone,
            },
            OperationCodes = interim.OperationCodes,
            CreatedAt = interim.CreatedAt is { } created ? AsUtc(created) : null,
            LatestStatus = StatusHistoryBuilder.Latest(history),
            StatusHistory = history,
            StatusTimeline = StatusTimelineBuilder.Build(history),
        };
    }

    private static AddressDto? ToOverseasAddress(OverseasSiteModel site)
    {
        var address = new AddressDto
        {
            Line1 = Blank(site.AddressLine1),
            Line2 = Blank(site.AddressLine2),
            Town = Blank(site.TownOrCity),
            Country = Blank(site.Country),
        };

        return
            address.Line1 is null
            && address.Line2 is null
            && address.Town is null
            && address.Country is null
            ? null
            : address;
    }

    private static ContactDetailsDto? ToContact(string? name, string? email, string? phone)
    {
        var contact = new ContactDetailsDto
        {
            FullName = Blank(name),
            Email = Blank(email),
            Phone = Blank(phone),
        };

        return contact.FullName is null && contact.Email is null && contact.Phone is null
            ? null
            : contact;
    }

    internal static bool IsExporter(AccreditationApplicationModel application) =>
        string.IsNullOrWhiteSpace(application.WasteProcessingType)
            ? application.IsExporter
            : string.Equals(
                application.WasteProcessingType,
                "exporter",
                StringComparison.OrdinalIgnoreCase
            );

    // The empty-string-to-null rule for an optional text field. Shared with the Case Management
    // accreditation summary (RA-769), so the two mappings of an accredited site treat blanks alike.
    internal static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
