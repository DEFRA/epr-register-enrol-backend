using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.OrsIdAlignment;

namespace EprRegisterEnrolBackend.AccreditationApplication.Adapters;

// Stub implementation — swapped for a real HTTP adapter once the Case Working Service contract is defined.
public class StubCaseWorkingApiAdapter(ILogger<StubCaseWorkingApiAdapter> logger)
    : ICaseWorkingApiAdapter
{
    // RA-492: mirrors ManagementBe's in-year change reference, IYC-{code}-{yyyy}-{seq:D4} (RA-497: four digits), where
    // the code names the change type. Unknown change types are rejected, as ManagementBe rejects
    // a work-item type it has not registered.
    // ManagementBe is the source of truth for these codes: each work-item type declares its own
    // InYearChangeCode (documented in its docs/work-items.md, "Application reference"). Adding
    // a change type means adding its code there and here.
    private static readonly Dictionary<string, string> s_changeTypeCodes = new()
    {
        [AccreditationChangeRequest.AddOverseasSiteChangeType] = "ORS",
        // RA-682: ORS updates share add-ORS's code, and so its reference series.
        [AccreditationChangeRequest.UpdateOverseasSiteChangeType] = "ORS",
        // RA-676: ORS withdrawals share it too. The real code is declared by ManagementBe's own work item type (RA-813).
        [AccreditationChangeRequest.WithdrawOverseasSiteChangeType] = "ORS",
        // RA-659 / RA-667: a new ORS (New registered or New approved ORS) is ManagementBe's add-new-overseas-site
        // type, an IYC-ORS reference too. Without it a sandbox stack (stub case working) can't submit one.
        [AccreditationChangeRequest.AddNewOverseasSiteChangeType] = "ORS",
        // RA-497: ManagementBe's upgrade-tonnage-band type has a series of its own.
        [AccreditationChangeRequest.UpgradeTonnageBandChangeType] = "TON",
    };

    // Stub only: ManagementBe owns the real sequences, one per change code per year for the
    // in-year change references and one per year for the submission references. These in-process
    // counters are thread-safe but restart at 1 with the app and are not shared between
    // instances. One adapter is registered as a singleton.
    private readonly ConcurrentDictionary<(string Code, int Year), long> _changeSequences = new();
    private readonly ConcurrentDictionary<int, long> _submissionSequences = new();

    // The in-year change sequence segment is always four digits (RA-497; five before). As ManagementBe
    // (RA-739), the counter keeps increasing from 1 and the reference cycles through 0001 to
    // 9999, so 9999 is followed by 0001 and 0000 is never shown.
    private const long MaxChangeSequence = 9_999;

    // ManagementBe accepts only a whole four-digit accreditation year.
    private const int MinChangeYear = 1000;
    private const int MaxChangeYear = 9999;

    // RA-318: mirrors ManagementBe's ApplicationReferenceGenerator format so local/dev
    // testing sees realistic references — there is no real ManagementBe to call here, so
    // the stub must fabricate one itself rather than leaving it to a downstream service.
    private static readonly HashSet<string> s_scotlandPrefixes = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "AB",
        "DD",
        "DG",
        "EH",
        "FK",
        "G",
        "HS",
        "IV",
        "KA",
        "KW",
        "KY",
        "ML",
        "PA",
        "PH",
        "TD",
        "ZE",
    };

    private static readonly HashSet<string> s_walesPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "CF",
        "CH",
        "LD",
        "LL",
        "NP",
        "SA",
        "SY",
    };

    private const string NiPrefix = "BT";

    public Task<CaseWorkingSubmissionResult> SubmitApplicationAsync(
        AccreditationApplicationModel application,
        CancellationToken cancellationToken = default
    )
    {
        var applicationReference = GenerateReference(application);
        var workItemId = Guid.NewGuid();

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubCaseWorkingApiAdapter.SubmitApplicationAsync called for applicationId={ApplicationId} generatedRef={ApplicationReference} workItemId={WorkItemId} org={OrganisationId}",
                application.Id,
                applicationReference,
                workItemId,
                application.OrganisationId
            );
        }

        return Task.FromResult(new CaseWorkingSubmissionResult(applicationReference, workItemId));
    }

    // RA-930: as SubmitApplicationAsync, a made-up reference and work item id, as there is no ManagementBe to ask.
    public Task<OffServiceCaseImportResult> ImportOffServiceAccreditationAsync(
        AccreditationApplicationModel application,
        OffServiceCaseImport import,
        CancellationToken cancellationToken = default
    )
    {
        var applicationReference = GenerateReference(application);
        var workItemId = Guid.NewGuid();
        logger.LogInformation(
            "StubCaseWorkingApiAdapter.ImportOffServiceAccreditationAsync called for applicationId={ApplicationId} accreditationNumber={AccreditationNumber} generatedRef={ApplicationReference} workItemId={WorkItemId}",
            application.Id,
            import.AccreditationNumber,
            applicationReference,
            workItemId
        );
        return Task.FromResult(OffServiceCaseImportResult.Imported(applicationReference, workItemId));
    }

    // RA-739: as ManagementBe, one work item per site, each with its own in-year change reference, and (RA-767) one
    // submission reference shared by every site of the request, whatever its change type.
    public Task<ChangeRequestSubmissionResult> SubmitChangeRequestAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestApplicant applicant,
        CancellationToken cancellationToken = default
    )
    {
        // RA-682: each site is coded by its own change type; an unknown one throws.
        var codes = changeRequest.Sites.Select(site => ChangeCodeFor(site.ChangeType)).ToList();
        RequireFourDigitYear(changeRequest);
        var year = changeRequest.Year;
        var submissionReference = FormatSubmissionReference(
            year,
            _submissionSequences.AddOrUpdate(year, 1, (_, current) => current + 1)
        );
        var sites = changeRequest
            .Sites.Select((site, index) => new SiteWorkItemResult(
                site.SiteId,
                NextChangeReference(codes[index], year),
                Guid.NewGuid()
            ))
            .ToList();

        // RA-497: a tonnage band upgrade is one work item of its own, coded TON.
        var tonnage = changeRequest.TonnageBandUpgrade is { } upgrade
            ? new WorkItemReferenceResult(NextChangeReference(ChangeCodeFor(upgrade.ChangeType), year), Guid.NewGuid())
            : null;

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubCaseWorkingApiAdapter.SubmitChangeRequestAsync called for requestId={RequestId} submissionReference={SubmissionReference} references={References} org={OrganisationId}",
                changeRequest.RequestId,
                submissionReference,
                string.Join(',', sites.Select(s => s.CaseReference).Append(tonnage?.CaseReference).OfType<string>()),
                changeRequest.OrganisationId
            );
        }

        return Task.FromResult(new ChangeRequestSubmissionResult(sites, [submissionReference], tonnage));
    }

    private string NextChangeReference(string code, int year) =>
        FormatChangeReference(code, year, _changeSequences.AddOrUpdate((code, year), 1, (_, current) => current + 1));

    public Task<NotificationStatusResult> GetNotificationStatusAsync(
        AccreditationApplicationModel application,
        CancellationToken cancellationToken = default
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubCaseWorkingApiAdapter.GetNotificationStatusAsync called for applicationId={ApplicationId} workItemId={WorkItemId}",
                application.Id,
                application.CaseManagementWorkItemId
            );
        }

        return Task.FromResult(new NotificationStatusResult(null, null));
    }

    public Task<ResumeFromQueryResult> ResumeFromQueryAsync(
        AccreditationApplicationModel application,
        QuerySubmitterContactDetails contactDetails,
        IReadOnlyList<string> sectionKeys,
        CancellationToken cancellationToken = default
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubCaseWorkingApiAdapter.ResumeFromQueryAsync called for applicationId={ApplicationId} workItemId={WorkItemId} sectionKeys={SectionKeys}",
                application.Id,
                application.CaseManagementWorkItemId,
                string.Join(',', sectionKeys)
            );
        }

        return Task.FromResult(ResumeFromQueryResult.Resumed);
    }

    public Task<ResumeFromQueryResult> ResumeChangeRequestItemFromQueryAsync(
        ChangeRequestSite item,
        QuerySubmitterContactDetails contactDetails,
        ChangeRequestQueryResponse response,
        CancellationToken cancellationToken = default
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubCaseWorkingApiAdapter.ResumeChangeRequestItemFromQueryAsync called for itemId={ItemId} workItemId={WorkItemId} changed={Changed}",
                item.ItemId,
                item.CaseManagementWorkItemId,
                response.Site.Count
                    + response.InterimSites.Sum(s => s.Changes.Count)
                    + response.NewBesFiles.Count
                    + (response.RemovedBesFileIds?.Count ?? 0)
            );
        }

        return Task.FromResult(ResumeFromQueryResult.Resumed);
    }

    public Task<WithdrawResult> WithdrawApplicationAsync(
        AccreditationApplicationModel application,
        QuerySubmitterContactDetails contactDetails,
        string reason,
        CancellationToken cancellationToken = default
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubCaseWorkingApiAdapter.WithdrawApplicationAsync called for applicationId={ApplicationId} workItemId={WorkItemId} reason={Reason} withdrawnBy={WithdrawnBy}",
                application.Id,
                application.CaseManagementWorkItemId,
                reason,
                contactDetails.Email
            );
        }

        return Task.FromResult(WithdrawResult.Succeeded);
    }

    // RA-867: the stub holds no work items, so every correction is applied.
    public Task<CaseManagementOrsIdResult> CorrectOrsIdsAsync(
        CaseManagementOrsIdCorrection correction,
        string userId,
        string? userName,
        CancellationToken cancellationToken = default
    )
    {
        logger.LogInformation(
            "Stub CaseWorkingApiAdapter: ORS IDs corrected on {Count} work items",
            correction.WorkItems.Count
        );
        return Task.FromResult(
            new CaseManagementOrsIdResult(true, [.. correction.WorkItems.Select(w => w.WorkItemId)], null)
        );
    }

    public Task<CaseManagementInterimSiteRenumberingResult> RenumberInterimSitesAsync(
        CaseManagementInterimSiteRenumbering renumbering,
        CancellationToken cancellationToken = default
    )
    {
        logger.LogInformation(
            "Stub CaseWorkingApiAdapter: interim sites renumbered on {Count} work items",
            renumbering.WorkItems.Count
        );
        return Task.FromResult(
            new CaseManagementInterimSiteRenumberingResult(
                true,
                [.. renumbering.WorkItems.Select(w => new CaseManagementInterimSiteOutcome(w.WorkItemId, "updated"))],
                null
            )
        );
    }

    public Task NotifySiteAddedAsync(
        AccreditationApplicationModel application,
        string siteType,
        string orsId,
        string? siteNumber,
        bool isNewSite,
        CancellationToken cancellationToken = default
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "StubCaseWorkingApiAdapter.NotifySiteAddedAsync called for applicationId={ApplicationId} siteType={SiteType} orsId={OrsId} siteNumber={SiteNumber} isNewSite={IsNewSite}",
                application.Id,
                siteType,
                orsId,
                siteNumber,
                isNewSite
            );
        }

        return Task.CompletedTask;
    }

    private static string ChangeCodeFor(string changeType) =>
        s_changeTypeCodes.TryGetValue(changeType, out var code)
            ? code
            : throw new InvalidOperationException($"No in-year change reference code for change type '{changeType}'.");

    private static void RequireFourDigitYear(AccreditationChangeRequest changeRequest)
    {
        // The accreditation year is always present on a change request (RA-492), so there is no
        // fallback. A year that is not four digits is refused with a 400, as ManagementBe
        // refuses it.
        if (changeRequest.Year is < MinChangeYear or > MaxChangeYear)
        {
            throw new HttpRequestException(
                $"ManagementBe work item submission failed: {(int)HttpStatusCode.BadRequest} (accreditation year {changeRequest.Year} is not a four-digit year)",
                null,
                HttpStatusCode.BadRequest
            );
        }
    }

    // sequence counts from 1.
    internal static string FormatChangeReference(string code, int year, long sequence) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"IYC-{code}-{year:D4}-{(sequence - 1) % MaxChangeSequence + 1:D4}"
        );

    // RA-739: as ManagementBe, SUB-{yyyy}-{seq} with at least four digits; it grows past 9999
    // rather than wrapping. sequence counts from 1.
    internal static string FormatSubmissionReference(int year, long sequence) =>
        string.Create(CultureInfo.InvariantCulture, $"SUB-{year:D4}-{sequence:D4}");

    // RA-503: mirrors the org segment fix applied to ManagementBe's real ApplicationReferenceGenerator
    // - uses the numeric, operator/regulator-safe OrgId (e.g. 500500) rather than OrganisationId
    // (ReEx's internal ObjectId), and no longer truncates to a fixed length, since the Application
    // ID is no longer used as a bank payment reference.
    private static string GenerateReference(AccreditationApplicationModel application)
    {
        var postcode = HttpCaseWorkingApiAdapter.ExtractPostcode(application.SiteAddress);
        // Two digits for a real accreditation year, as the real generator does. The E2E specs use
        // made-up years (3000-3999) on one organisation, registration and material, so outside the
        // 2000s the full year keeps their references apart.
        var year = application.Year is >= 2000 and < 2100
            ? application.Year % 100
            : application.Year;
        var agency = ResolveAgencyCode(postcode);
        var orgNumber = application.OrgId?.ToString("D6") ?? string.Empty;
        var postcodeSuffix = PostcodeSuffix(postcode);
        var materialPrefix = MaterialPrefix(application.MaterialType.ToString());

        return $"AP{year:D2}{agency}{orgNumber}{postcodeSuffix}{materialPrefix}".ToUpperInvariant();
    }

    private static string ResolveAgencyCode(string? postcode)
    {
        var area = ExtractAreaCode(postcode);
        if (area is null)
        {
            return "EA";
        }

        if (area.Equals(NiPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return "NI";
        }

        if (s_scotlandPrefixes.Contains(area))
        {
            return "SE";
        }

        if (s_walesPrefixes.Contains(area))
        {
            return "NR";
        }

        return "EA";
    }

    private static string? ExtractAreaCode(string? postcode)
    {
        if (string.IsNullOrWhiteSpace(postcode))
        {
            return null;
        }

        var trimmed = postcode.TrimStart();
        var length = 0;
        while (length < trimmed.Length && char.IsLetter(trimmed[length]))
        {
            length++;
        }

        return length == 0 ? null : trimmed[..length];
    }

    private static string PostcodeSuffix(string? postcode)
    {
        if (string.IsNullOrWhiteSpace(postcode))
        {
            return string.Empty;
        }

        var compact = postcode.Replace(" ", string.Empty);
        return compact.Length <= 3 ? compact : compact[^3..];
    }

    private static string MaterialPrefix(string? material)
    {
        if (string.IsNullOrWhiteSpace(material))
        {
            return string.Empty;
        }

        return material.Length <= 2 ? material : material[..2];
    }

    public Task<CardPaymentNoticeResult> RecordCardPaymentAsync(
        Guid workItemId,
        CardPaymentNotice payment,
        CancellationToken cancellationToken = default
    )
    {
        logger.LogInformation(
            "Stub CaseWorkingApiAdapter: card payment {GovUkPayPaymentId} recorded for workItemId={WorkItemId}",
            payment.GovUkPayPaymentId,
            workItemId
        );
        return Task.FromResult(CardPaymentNoticeResult.Recorded);
    }
}
