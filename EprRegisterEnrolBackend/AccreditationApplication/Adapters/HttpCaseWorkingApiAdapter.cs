using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.Utils;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.AccreditationApplication.Adapters;

public class HttpCaseWorkingApiAdapter(
    IHttpClientFactory httpClientFactory,
    IOptions<CaseWorkingApiConfig> config,
    ILogger<HttpCaseWorkingApiAdapter> logger
) : ICaseWorkingApiAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly CaseWorkingApiConfig _config = config.Value;

    // Named HttpClient registered in Program.cs (carries the explicit 15s timeout).
    private const string DefaultHttpClientName = "DefaultClient";
    private const string FailedToReachManagementBe = "Failed to reach ManagementBe at {Endpoint}";

    // The response body is attached via BeginScope under a dotted key, not interpolated into
    // the message template: CDP's OpenSearch ingestion pipeline only recognises the specific
    // slash-nested ECS paths on its allow-list (for http/response it's only body/bytes size
    // fields, never body content), so a literally-dotted key like "http.response.body" is
    // guaranteed to be dropped before it reaches OpenSearch, while still landing in the raw
    // S3-stored logs for troubleshooting. Interpolating the body into the message string
    // instead would defeat that filtering entirely, since `message` is unconditionally on the
    // allow-list regardless of content — and this adapter carries the full accreditation
    // application, so a validation error can echo submitted applicant data back verbatim.
    private void LogManagementBeError(LogLevel level, int status, string endpoint, string body)
    {
        if (!logger.IsEnabled(level))
        {
            return;
        }

        using var _ = logger.BeginScope(
            new Dictionary<string, object?> { ["http.response.body"] = body }
        );
        logger.Log(level, "ManagementBe returned {Status} from {Endpoint}", status, endpoint);
    }

    public async Task<CaseWorkingSubmissionResult> SubmitApplicationAsync(
        AccreditationApplicationModel application,
        CancellationToken cancellationToken = default
    )
    {
        var url = RequireUrl("work item");

        // RA-318: ManagementBe owns applicationReference generation — it is never
        // supplied by the caller (ManagementBe ignores any value sent here) and is
        // read back from its response below rather than generated locally.
        var body = new CreateWorkItemRequest
        {
            TypeId = "re-accreditation",
            Source = "operator-fe",
            Payload = BuildPayload(application),
        };

        var endpoint = $"{url.TrimEnd('/')}/work-items";
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Submitting work item to ManagementBe at {Endpoint} for applicationId={ApplicationId} org={OrganisationId}",
                endpoint,
                application.ApplicationId,
                application.OrganisationId
            );
        }

        return await CreateWorkItemAsync(
            endpoint,
            body,
            application.SubmittedBy?.Email ?? application.OrganisationId,
            application.SubmittedBy?.FullName,
            cancellationToken
        );
    }

    private string RequireUrl(string submission)
    {
        var url = _config.Url;
        if (!string.IsNullOrWhiteSpace(url))
            return url;
        logger.LogError("CaseWorking API URL is not configured. Cannot submit {Submission}.", submission);
        throw new CaseWorkingNotConfiguredException();
    }

    // RA-492: an in-year change request. Only called when FeatureFlags:InYearChangesEnabled is on, and
    // ManagementBe must register each work-item type the request holds (add-overseas-site, RA-682's
    // update-overseas-site, RA-676's withdraw-overseas-site) before that flag is switched on.
    // RA-739: ManagementBe splits a submission into one work item per site, in one transaction, and answers
    // { submissionReference, workItems: [{ siteId, id, applicationReference }] }: each site's in-year change reference
    // (format: see "Application reference" in ManagementBe's docs/work-items.md) and the SUB reference they share.
    // RA-767 AC2: the whole request is one POST, adds and updates together, so ManagementBe creates all of its work
    // items or none of them.
    public async Task<ChangeRequestSubmissionResult> SubmitChangeRequestAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestApplicant applicant,
        CancellationToken cancellationToken = default
    )
    {
        var url = RequireUrl("change request");
        var endpoint = $"{url.TrimEnd('/')}/work-items";
        // RA-497: a tonnage band upgrade is a request of its own, with no sites.
        if (changeRequest.TonnageBandUpgrade is { } upgrade)
            return await SubmitTonnageBandUpgradeAsync(changeRequest, upgrade, applicant, endpoint, cancellationToken);
        var sites = SubmissionOrder(changeRequest);
        if (sites.Count == 0)
            throw new InvalidOperationException($"Change request {changeRequest.RequestId} has no sites to submit.");

        var body = new CreateWorkItemRequest
        {
            TypeId = SubmissionTypeId(changeRequest),
            Source = "operator-fe",
            Payload = BuildCheckedChangeRequestPayload(changeRequest, applicant, sites),
        };

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Submitting change request {RequestId} as {TypeId} to ManagementBe at {Endpoint} org={OrganisationId}",
                changeRequest.RequestId,
                body.TypeId,
                endpoint,
                changeRequest.OrganisationId
            );
        }

        using var response = await PostWorkItemAsync(
            endpoint,
            body,
            changeRequest.SubmittedBy?.Email ?? changeRequest.OrganisationId,
            changeRequest.SubmittedBy?.FullName,
            cancellationToken
        );

        AddOverseasSiteResponseDto? result;
        try
        {
            result = await response.Content.ReadFromJsonAsync<AddOverseasSiteResponseDto>(
                JsonOptions,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to parse ManagementBe add-overseas-site response from {Endpoint}; cannot obtain the sites' references",
                endpoint
            );
            throw new HttpRequestException(
                $"Failed to parse ManagementBe work item response from {endpoint}.",
                ex
            );
        }

        return ToSubmissionResult(changeRequest, result, endpoint);
    }

    // Every submitted site must come back with its own reference: the operator is shown it, and a
    // site without one would be a site the regulator may never have received.
    private ChangeRequestSubmissionResult ToSubmissionResult(
        AccreditationChangeRequest changeRequest,
        AddOverseasSiteResponseDto? response,
        string endpoint
    )
    {
        if (string.IsNullOrWhiteSpace(response?.SubmissionReference))
        {
            logger.LogError(
                "ManagementBe response from {Endpoint} did not include a submission reference",
                endpoint
            );
            throw new HttpRequestException(
                $"ManagementBe work item response from {endpoint} did not include a submission reference."
            );
        }

        var bySite = new Dictionary<int, AddOverseasSiteWorkItemDto>();
        foreach (var workItem in response.WorkItems ?? [])
        {
            if (
                TryReadSiteId(workItem.SiteId, out var siteId)
                && !string.IsNullOrWhiteSpace(workItem.ApplicationReference)
            )
                bySite.TryAdd(siteId, workItem);
        }

        var sites = new List<SiteWorkItemResult>(changeRequest.Sites.Count);
        foreach (var site in changeRequest.Sites)
        {
            if (!bySite.TryGetValue(site.SiteId, out var workItem))
            {
                logger.LogError(
                    "ManagementBe response from {Endpoint} did not include a reference for site {SiteId} of change request {RequestId}",
                    endpoint,
                    site.SiteId,
                    changeRequest.RequestId
                );
                throw new HttpRequestException(
                    $"ManagementBe work item response from {endpoint} did not include a reference for site {site.SiteId}."
                );
            }
            sites.Add(
                new SiteWorkItemResult(
                    site.SiteId,
                    workItem.ApplicationReference!,
                    workItem.Id is { } id && id != Guid.Empty ? id : null
                )
            );
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Change request {RequestId} submitted as {SubmissionReference}: {References}",
                changeRequest.RequestId,
                response.SubmissionReference,
                string.Join(',', sites.Select(s => s.CaseReference))
            );
        }

        return new ChangeRequestSubmissionResult(sites, [response.SubmissionReference]);
    }

    // RA-497: ManagementBe's upgrade-tonnage-band type is not split per site: the request is one work item, and the
    // 201 (or idempotent replay on operatorRequestId) is that work item, its SUB and IYC-TON references in its payload
    // (management-be docs/work-items.md, "Tonnage band upgrade").
    private async Task<ChangeRequestSubmissionResult> SubmitTonnageBandUpgradeAsync(
        AccreditationChangeRequest changeRequest,
        TonnageBandUpgradeItem upgrade,
        ChangeRequestApplicant applicant,
        string endpoint,
        CancellationToken cancellationToken
    )
    {
        // RA-497 AC7: never sent with ORS changes; Submit refuses such a request before it gets here.
        if (changeRequest.Sites.Count > 0)
            throw new InvalidOperationException(
                $"Change request {changeRequest.RequestId} holds a tonnage band upgrade and sites."
            );
        var body = new CreateWorkItemRequest
        {
            TypeId = AccreditationChangeRequest.UpgradeTonnageBandChangeType,
            Source = "operator-fe",
            Payload = BuildTonnageBandUpgradePayload(changeRequest, upgrade, applicant),
        };

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Submitting change request {RequestId} as {TypeId} to ManagementBe at {Endpoint} org={OrganisationId}",
                changeRequest.RequestId,
                body.TypeId,
                endpoint,
                changeRequest.OrganisationId
            );
        }

        using var response = await PostWorkItemAsync(
            endpoint,
            body,
            changeRequest.SubmittedBy?.Email ?? changeRequest.OrganisationId,
            changeRequest.SubmittedBy?.FullName,
            cancellationToken
        );

        WorkItemResponseDto? result;
        try
        {
            result = await response.Content.ReadFromJsonAsync<WorkItemResponseDto>(JsonOptions, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to parse ManagementBe upgrade-tonnage-band response from {Endpoint}; cannot obtain its references",
                endpoint
            );
            throw new HttpRequestException($"Failed to parse ManagementBe work item response from {endpoint}.", ex);
        }

        var submissionReference = PayloadString(result, "submissionReference");
        var applicationReference = PayloadString(result, "applicationReference");
        if (string.IsNullOrWhiteSpace(submissionReference) || string.IsNullOrWhiteSpace(applicationReference))
        {
            logger.LogError(
                "ManagementBe response from {Endpoint} did not include the references of change request {RequestId}",
                endpoint,
                changeRequest.RequestId
            );
            throw new HttpRequestException(
                $"ManagementBe work item response from {endpoint} did not include a submission and application reference."
            );
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Change request {RequestId} submitted as {SubmissionReference}: {Reference}",
                changeRequest.RequestId,
                submissionReference,
                applicationReference
            );
        }

        return new ChangeRequestSubmissionResult(
            [],
            [submissionReference],
            new WorkItemReferenceResult(applicationReference, result!.Id == Guid.Empty ? null : result.Id)
        );
    }

    private static string? PayloadString(WorkItemResponseDto? workItem, string name) =>
        workItem?.Payload is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // RA-497: T2's contract. The charge (band fee difference plus admin fee) and payment reference are top level, as
    // there is no site to carry them; the rest is what BuildChangeRequestPayload sends for an ORS change, so the card,
    // header, filters, routing and audit read it the same way.
    internal static object BuildTonnageBandUpgradePayload(
        AccreditationChangeRequest changeRequest,
        TonnageBandUpgradeItem upgrade,
        ChangeRequestApplicant applicant
    ) =>
        new
        {
            operatorRequestId = changeRequest.RequestId,
            operatorOrganisationId = changeRequest.OrganisationId,
            accreditationApplicationId = changeRequest.AccreditationApplicationIdOf(upgrade),
            organisationName = applicant.OrganisationName,
            registrationId = changeRequest.RegistrationId,
            registrationReference = applicant.RegistrationReference,
            accreditationReference = changeRequest.AccreditationReference,
            material = changeRequest.MaterialType.ToString(),
            accreditationYear = changeRequest.Year,
            nation = applicant.Nation?.ToString(),
            wasteProcessingType = applicant.WasteProcessingType,
            operatorOrgNumber = applicant.OrgNumber,
            chargePence = upgrade.ChargePence ?? 0,
            submittedBy = changeRequest.SubmittedBy,
            paymentReference = changeRequest.PaymentReference,
            tonnageBand = new
            {
                fromBand = (
                    upgrade.FromBand
                    ?? throw new InvalidOperationException(
                        $"Tonnage band upgrade {upgrade.ItemId} has no current band to send."
                    )
                ).ToString(),
                toBand = upgrade.RequestedBand.ToString(),
            },
        };

    // ManagementBe echoes siteId as the operator sent it: a number, or a string if it was one.
    private static bool TryReadSiteId(JsonElement value, out int siteId)
    {
        siteId = 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out siteId),
            JsonValueKind.String => int.TryParse(
                value.GetString(),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out siteId
            ),
            _ => false,
        };
    }

    /// <summary>
    /// RA-767: the order a request's sites are sent in, adds first and otherwise as the request holds them, so a
    /// resubmit sends the same body.
    /// </summary>
    internal static List<ChangeRequestSite> SubmissionOrder(AccreditationChangeRequest changeRequest) =>
        [.. changeRequest.Sites.OrderBy(site => ChangeRequestRules.IsChargeable(site) ? 0 : 1)];

    /// <summary>
    /// RA-767: the submission's work item type, from its sites as <see cref="ChangeRequestRules.SitesChangeType"/>
    /// works it out. Each site names its own type in the payload.
    /// </summary>
    internal static string SubmissionTypeId(AccreditationChangeRequest changeRequest) =>
        ChangeRequestRules.SitesChangeType(changeRequest.Sites);

    // RA-683: a registered ORS update with no previous details is a broken draft; sending blanks in their place would
    // show Case Management every detail as changed.
    private object BuildCheckedChangeRequestPayload(
        AccreditationChangeRequest changeRequest,
        ChangeRequestApplicant applicant,
        IReadOnlyList<ChangeRequestSite> sites
    )
    {
        if (sites.FirstOrDefault(s => s.IsRegisteredUpdate && s.Previous is null) is { } broken)
        {
            logger.LogError(
                "Registered ORS update has no previous details. ChangeRequestId={ChangeRequestId} ItemId={ItemId}",
                changeRequest.RequestId,
                broken.ItemId
            );
            throw new InvalidOperationException(
                $"Change request {changeRequest.RequestId} item {broken.ItemId} has no previous details."
            );
        }
        return BuildChangeRequestPayload(changeRequest, applicant, sites);
    }

    // RA-767: the whole request as one submission. ManagementBe sets its size and replays it on operatorRequestId.
    // RA-682 AC05: only adds are charged, so the charge and payment reference are sent only when the request holds one.
    // RA-659: the applicant's details come from the request's accreditation, or its registration when it holds none.
    // A request may mix accreditation and registration-only items, so each site names its own accreditation
    // application. The request's is still sent at the top when it has one: Case Management before RA-659 reads only
    // that, so either service can deploy first.
    internal static object BuildChangeRequestPayload(
        AccreditationChangeRequest changeRequest,
        ChangeRequestApplicant applicant,
        IReadOnlyList<ChangeRequestSite> sites
    )
    {
        var charged = sites.Any(ChangeRequestRules.IsChargeable);
        return new
        {
            operatorRequestId = changeRequest.RequestId,
            operatorOrganisationId = changeRequest.OrganisationId,
            accreditationApplicationId = changeRequest.ApplicationId,
            organisationName = applicant.OrganisationName,
            registrationId = changeRequest.RegistrationId,
            registrationReference = applicant.RegistrationReference,
            accreditationReference = changeRequest.AccreditationReference,
            material = changeRequest.MaterialType.ToString(),
            accreditationYear = changeRequest.Year,
            nation = applicant.Nation?.ToString(),
            // management-fe reads these two from every work item's payload, whatever its type:
            // wasteProcessingType for the worklist's applicant type (absent reads as
            // "Reprocessor") and operatorOrgNumber for the Org ID on the card, case header and
            // audit log. ManagementBe's in-year change reference uses only typeId and accreditationYear.
            wasteProcessingType = applicant.WasteProcessingType,
            operatorOrgNumber = applicant.OrgNumber,
            chargePence = charged ? changeRequest.ChargePence : 0,
            submittedBy = changeRequest.SubmittedBy,
            paymentReference = charged ? changeRequest.PaymentReference : null,
            // RA-739: each site in re-accreditation's shape, with the values in force for this request (the
            // operator's answer where the ORS had none), the request's own BES evidence and the site's own charge.
            // RA-767: each site names its own work item type.
            sites = sites.Select(site => new ChangeRequestCaseManagementSite(
                SiteForCaseManagement(applicant.Accreditation, site),
                changeRequest.AccreditationApplicationIdOf(site)
            )),
        };
    }

    private static CaseManagementSite SiteForCaseManagement(
        AccreditationApplicationModel? accreditation,
        ChangeRequestSite site
    )
    {
        var ors = accreditation is null ? null : ChangeRequestRules.FindSite(accreditation, site.SiteId);
        return site.Kind switch
        {
            SiteChangeKind.Withdrawal => WithdrawalForCaseManagement(ors, site),
            SiteChangeKind.Update when site.IsRegisteredUpdate => RegisteredUpdateForCaseManagement(site),
            SiteChangeKind.Update => UpdateForCaseManagement(ors, site),
            SiteChangeKind.NewSite => NewOrsForCaseManagement(site),
            _ => AddForCaseManagement(ors, site),
        };
    }

    // RA-676: a withdrawal is sent as the ORS stands, with its interim sites, and nothing else: it has no answers,
    // evidence or charge (ChargePence is 0, as for every item that isn't an add). RA-681: it sends the ORS's
    // selected flag, as adds and updates do; only an approved ORS can be withdrawn, so it is true.
    private static CaseManagementSite WithdrawalForCaseManagement(OverseasSiteModel? ors, ChangeRequestSite site)
    {
        var withdrawn =
            ors
            ?? throw new InvalidOperationException(
                $"Withdrawal item for site {site.SiteId} has no ORS on the accreditation."
            );
        return CaseManagementSiteFrom(withdrawn) with
        {
            TypeId = site.ChangeType,
            SiteId = site.SiteId,
            OrsId = site.OrsId,
            SiteName = site.SiteName,
            ChargePence = site.ChargePence ?? 0,
            Selected = withdrawn.Selected,
        };
    }

    // RA-682: an update is sent as the ORS stands, with its details as they were and as proposed, its interim site
    // changes and any BES evidence the operator added. Its locked values and BES evidence are the ORS's own. Submit
    // refuses an update whose ORS isn't accredited, so a missing one here is a defect, not something to send.
    private static CaseManagementSite UpdateForCaseManagement(OverseasSiteModel? ors, ChangeRequestSite site) =>
        CaseManagementSiteFrom(
            ors
                ?? throw new InvalidOperationException(
                    $"Update item for site {site.SiteId} has no ORS on the accreditation."
                )
        ) with
        {
            TypeId = site.ChangeType,
            SiteId = site.SiteId,
            // RA-681: Case Management names the ORS "approved" or "registered" from this.
            Selected = ors.Selected,
            OrsId = site.OrsId,
            SiteName = site.SiteName,
            Previous = site.Previous,
            Proposed = ProposedForCaseManagement(site.Proposed, UpdateOverseasSiteRules.AnswersToGrant(ors, site.Answers)),
            InterimSiteChanges = site.InterimSiteChanges,
            AddedBesEvidence = site.BesEvidence is { BesEvidenceUploads.Count: > 0 }
                ? BesEvidenceFiles(site.BesEvidence)
                : null,
            ChargePence = site.ChargePence,
        };

    /// <summary>
    /// RA-935: an approved ORS's update's proposed details, with the accreditation answers it adds to the ORS because
    /// it holds none (<see cref="UpdateOverseasSiteRules.AnswersToGrant"/>) under the keys Case Management holds them
    /// by on a site: <c>code1</c> to <c>code3</c> in order, <c>operationCodes</c> as a list and
    /// <c>conditionsOfExport</c> as a flag. The previous details and the ORS's own hold none of them, so management-fe
    /// shows each as changed from blank, and ManagementBe reads a later query response's "from" from them. Sent as
    /// they are when the update adds none.
    /// </summary>
    private static CaseManagementProposedDetails? ProposedForCaseManagement(
        OverseasSiteDetails? proposed,
        ChangeRequestSiteAnswers added
    )
    {
        if (added is { BaselCodes: null, OperationCodes: null, ConditionsOfExport: null })
            return CaseManagementProposedDetails.From(proposed);
        var (code1, code2, code3) = BaselOecdCodes.ToSlots(added.BaselCodes);
        return CaseManagementProposedDetails.From(proposed ?? new OverseasSiteDetails()) with
        {
            Code1 = code1,
            Code2 = code2,
            Code3 = code3,
            OperationCodes = added.OperationCodes is { } operations ? [.. operations] : proposed?.OperationCodes,
            ConditionsOfExport = added.ConditionsOfExport,
        };
    }

    private static CaseManagementSite AddForCaseManagement(OverseasSiteModel? ors, ChangeRequestSite site)
    {
        var effective = ChangeRequestRules.Effective(ors, site.Answers);
        var (code1, code2, code3) = BaselOecdCodes.ToSlots(effective.BaselCodes);
        // A request site is one of the accreditation's ORS; should it not be found, only the request's
        // own values are sent.
        var projected = ors is null
            ? new CaseManagementSite
            {
                SiteId = site.SiteId,
                SiteName = site.SiteName,
                InterimSites = [],
                BesEvidence = BesEvidenceFiles(null),
            }
            : CaseManagementSiteFrom(ors);
        return projected with
        {
            TypeId = site.ChangeType,
            SiteId = site.SiteId,
            // RA-681: an add's ORS is registered, and isn't approved until the add is granted.
            Selected = false,
            OrsId = site.OrsId,
            SiteName = site.SiteName,
            Country = effective.Country,
            Coordinates = effective.Coordinates,
            OperationCodes = effective.OperationCodes,
            // RA-667: the Basel/OECD codes and rejected-loads arrangements, the ORS's own or supplied on the request.
            Code1 = code1,
            Code2 = code2,
            Code3 = code3,
            RepatriatedLoads = effective.RejectedLoadsArrangements,
            ConditionsOfExport = effective.ConditionsOfExport,
            BesEvidence = BesEvidenceFiles(site.BesEvidence),
            SuppliedFields = ChangeRequestRules.SuppliedFields(site),
            ChargePence = site.ChargePence,
            // RA-667: what the add does to the ORS's interim sites, as an update sends it. Null when nothing.
            InterimSiteChanges = site.InterimSiteChanges.Count > 0 ? site.InterimSiteChanges : null,
        };
    }

    // RA-683: a registered ORS's update is sent as the ORS stood when it was started (its Previous details), with its
    // proposed details. It is not selected, has no interim site changes or BES evidence and costs nothing.
    private static CaseManagementSite RegisteredUpdateForCaseManagement(ChangeRequestSite site)
    {
        var before =
            site.Previous
            ?? throw new InvalidOperationException($"Registered ORS update item {site.ItemId} has no previous details.");
        return new CaseManagementSite
        {
            TypeId = site.ChangeType,
            SiteId = site.SiteId,
            Selected = false,
            OrsId = site.OrsId,
            SiteName = site.SiteName,
            SiteAddress = OverseasSiteAddress.Format(before.AddressLine1, before.TownOrCity, before.Country),
            AddressLine1 = before.AddressLine1,
            AddressLine2 = before.AddressLine2,
            TownOrCity = before.TownOrCity,
            StateOrRegion = before.StateOrRegion,
            Postcode = before.Postcode,
            Country = before.Country,
            Coordinates = before.Coordinates,
            ContactName = before.ContactName,
            ContactEmail = before.ContactEmail,
            ContactPhone = before.ContactPhone,
            OperationCodes = before.OperationCodes,
            InterimSites = [],
            BesEvidence = BesEvidenceFiles(null),
            Previous = site.Previous,
            Proposed = CaseManagementProposedDetails.From(site.Proposed),
            InterimSiteChanges = [],
            ChargePence = 0,
        };
    }

    // RA-659: a new ORS is on no accreditation or registration yet, so it is sent with the details the operator gave,
    // registered (not selected) and free. RA-667: one the operator adds to the accreditation ("New approved ORS") is
    // sent selected, with its accreditation answers in re-accreditation's shape, its BES evidence and its own charge.
    // Task 012: and its interim site changes (adds only), as an add sends them. Null when none.
    private static CaseManagementSite NewOrsForCaseManagement(ChangeRequestSite site)
    {
        var answers = site.Answers;
        var selected = NewOverseasSiteRules.IsSelected(site);
        var (code1, code2, code3) = BaselOecdCodes.ToSlots(selected ? answers.BaselCodes : null);
        return new CaseManagementSite
        {
            TypeId = site.ChangeType,
            SiteId = site.SiteId,
            Selected = selected,
            OrsId = site.OrsId,
            SiteName = site.SiteName,
            SiteAddress = OverseasSiteAddress.Format(answers.AddressLine1, answers.TownOrCity, answers.Country),
            AddressLine1 = answers.AddressLine1,
            AddressLine2 = answers.AddressLine2,
            TownOrCity = answers.TownOrCity,
            StateOrRegion = answers.StateOrRegion,
            Postcode = answers.Postcode,
            Country = answers.Country,
            Coordinates = answers.Coordinates,
            ContactName = answers.ContactName,
            ContactEmail = answers.ContactEmail,
            ContactPhone = answers.ContactPhone,
            OperationCodes = answers.OperationCodes,
            Code1 = code1,
            Code2 = code2,
            Code3 = code3,
            RepatriatedLoads = selected ? answers.RejectedLoadsArrangements : null,
            ConditionsOfExport = selected ? answers.ConditionsOfExport : null,
            InterimSites = [],
            BesEvidence = BesEvidenceFiles(selected ? site.BesEvidence : null),
            InterimSiteChanges = selected && site.InterimSiteChanges.Count > 0 ? site.InterimSiteChanges : null,
            ChargePence = site.ChargePence ?? 0,
        };
    }

    private async Task<CaseWorkingSubmissionResult> CreateWorkItemAsync(
        string endpoint,
        CreateWorkItemRequest body,
        string userId,
        string? userName,
        CancellationToken cancellationToken
    )
    {
        using var response = await PostWorkItemAsync(
            endpoint,
            body,
            userId,
            userName,
            cancellationToken
        );

        WorkItemResponseDto? result;
        try
        {
            result = await response.Content.ReadFromJsonAsync<WorkItemResponseDto>(
                JsonOptions,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            // Unlike workItemId below, applicationReference has no local fallback — it is
            // ManagementBe-generated, so a response we can't parse means we have no valid
            // reference to persist and the submission must fail rather than proceed silently.
            logger.LogError(
                ex,
                "Failed to parse ManagementBe work item response from {Endpoint}; cannot obtain application reference",
                endpoint
            );
            throw new HttpRequestException(
                $"Failed to parse ManagementBe work item response from {endpoint}.",
                ex
            );
        }

        if (string.IsNullOrWhiteSpace(result?.ApplicationReference))
        {
            logger.LogError(
                "ManagementBe response from {Endpoint} did not include an application reference",
                endpoint
            );
            throw new HttpRequestException(
                $"ManagementBe work item response from {endpoint} did not include an application reference."
            );
        }

        // Guid.Empty means the "id" field was absent from the response body (not a parse
        // failure — System.Text.Json leaves missing value-type properties at their default).
        // Unlike applicationReference, workItemId is only ever an optional correlation aid,
        // so a missing id must not fail the submission.
        Guid? workItemId = result.Id == Guid.Empty ? null : result.Id;

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Work item created: workItemId={WorkItemId} applicationReference={ApplicationReference}",
                workItemId,
                result.ApplicationReference
            );
        }

        return new CaseWorkingSubmissionResult(result.ApplicationReference, workItemId);
    }

    // Sends a POST /work-items and returns ManagementBe's 2xx response for the caller to parse.
    // A timeout throws CaseWorkingApiTimeoutException and any other status HttpRequestException.
    private async Task<HttpResponseMessage> PostWorkItemAsync(
        string endpoint,
        CreateWorkItemRequest body,
        string userId,
        string? userName,
        CancellationToken cancellationToken
    )
    {
        using var request = BuildRequest(HttpMethod.Post, endpoint, body, userId, userName);
        var client = httpClientFactory.CreateClient(DefaultHttpClientName);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, cancellationToken);
        }
        // The "DefaultClient" HttpClient carries an explicit 15s Timeout (Program.cs) so this
        // call fails fast rather than hanging up to .NET's 100s default. HttpClient reports its
        // own timeout as a TaskCanceledException indistinguishable by type from a caller-driven
        // cancellation — the `when` clause is what tells them apart (mirrors ReExClient's same
        // distinction). Surfaced as a dedicated exception type so the Submit endpoint can return
        // a clear, distinguishable response instead of a generic unhandled-exception 500 (RA-311).
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                ex,
                "Timed out waiting for ManagementBe at {Endpoint} (client timeout exceeded)",
                endpoint
            );
            throw new CaseWorkingApiTimeoutException(
                $"Timed out waiting for ManagementBe at {endpoint}.",
                ex
            );
        }
        catch (Exception ex)
        {
            logger.LogError(ex, FailedToReachManagementBe, endpoint);
            throw;
        }

        if (response.IsSuccessStatusCode)
            return response;

        using (response)
        {
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            LogManagementBeError(LogLevel.Error, (int)response.StatusCode, endpoint, responseBody);
            throw new HttpRequestException(
                $"ManagementBe work item submission failed: {(int)response.StatusCode}",
                null,
                response.StatusCode
            );
        }
    }

    private static readonly NotificationStatusResult s_emptyNotificationStatus = new(null, null);

    public async Task<NotificationStatusResult> GetNotificationStatusAsync(
        AccreditationApplicationModel application,
        CancellationToken cancellationToken = default
    )
    {
        if (application.CaseManagementWorkItemId is not { } workItemId)
        {
            return s_emptyNotificationStatus;
        }

        var url = _config.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogWarning(
                "CaseWorking API URL is not configured. Cannot look up notification status for workItemId={WorkItemId}.",
                workItemId
            );
            return s_emptyNotificationStatus;
        }

        var endpoint = $"{url.TrimEnd('/')}/work-items/{workItemId}";

        try
        {
            var userId = application.SubmittedBy?.Email ?? application.OrganisationId;
            var userName = application.SubmittedBy?.FullName;
            using var request = BuildRequest(
                HttpMethod.Get,
                endpoint,
                userId: userId,
                userName: userName
            );
            var client = httpClientFactory.CreateClient(DefaultHttpClientName);

            var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "ManagementBe returned {Status} from {Endpoint}; notification status will not be captured",
                    (int)response.StatusCode,
                    endpoint
                );
                return s_emptyNotificationStatus;
            }

            var detail = await response.Content.ReadFromJsonAsync<WorkItemDetailResponseDto>(
                JsonOptions,
                cancellationToken
            );
            return new NotificationStatusResult(
                NotificationStatusResolver.Resolve(detail?.AuditLog),
                detail?.SlaDueDate
            );
        }
        catch (Exception ex)
        {
            // Must never fail the caller's GetById response — the work item id is only ever
            // an optional correlation aid, not something the operator's own data depends on.
            logger.LogWarning(
                ex,
                "Failed to look up notification status from ManagementBe at {Endpoint}",
                endpoint
            );
            return s_emptyNotificationStatus;
        }
    }

    public async Task<ResumeFromQueryResult> ResumeFromQueryAsync(
        AccreditationApplicationModel application,
        QuerySubmitterContactDetails contactDetails,
        IReadOnlyList<string> sectionKeys,
        CancellationToken cancellationToken = default
    )
    {
        if (application.CaseManagementWorkItemId is not { } workItemId)
        {
            logger.LogError(
                "Cannot resume-from-query: applicationId={ApplicationId} has no CaseManagementWorkItemId.",
                application.ApplicationId
            );
            return ResumeFromQueryResult.Failed;
        }

        var url = _config.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogError(
                "CaseWorking API URL is not configured. Cannot resume-from-query for workItemId={WorkItemId}.",
                workItemId
            );
            return ResumeFromQueryResult.Failed;
        }

        var body = new ResumeFromQueryRequest
        {
            ResponderContactDetails = new
            {
                fullName = contactDetails.FullName,
                email = contactDetails.Email,
                role = contactDetails.Role,
            },
            SectionKeys = sectionKeys,
            Sections = BuildSectionsPayload(application, sectionKeys),
            // RA-316: recomputed from the application as it stands now, not frozen at submit.
            // Answering a query can change the planned tonnage band or the overseas-site count,
            // and duly making happens after the query is answered — so a charge frozen at the
            // original submit would put a stale number in front of the regulator at exactly the
            // moment they act on it. Sent unconditionally (rather than only when it differs from
            // last time) because this adapter holds no memory of what it last sent; resending an
            // unchanged value is idempotent on the consumer.
            //
            // These are siblings of sectionKeys/sections, NOT entries in the sections dictionary:
            // the sections dictionary is keyed by section name and its projections must stay
            // identical to BuildPayload's (RA-292 AC04), so a pseudo-section here would break
            // that contract. The charge is a whole-application value, not a section.
            ChargeAmountPence = AccreditationChargeCalculator.CalculateChargePence(application),
            // RA-503: the operator's real bank payment reference (see BuildPayload), persisted on
            // the model since the original Submit and still available here. Falls back to
            // ApplicationReference (unlike at initial Submit, already populated by the time a
            // resume-from-query round trip happens) for an application submitted before this
            // field existed - PaymentReference is a brand-new field with no backfill, so without
            // this fallback a pre-existing application would silently regress from sending its
            // ApplicationReference (the old behaviour) to sending nothing at all.
            PaymentReference = application.PaymentReference ?? application.ApplicationReference,
        };

        var endpoint =
            $"{url.TrimEnd('/')}/work-items/re-accreditation/{workItemId}/resume-from-query";

        try
        {
            var userId = contactDetails.Email;
            var userName = contactDetails.FullName;
            using var request = BuildRequest(HttpMethod.Post, endpoint, body, userId, userName);
            var client = httpClientFactory.CreateClient(DefaultHttpClientName);

            var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                LogManagementBeError(
                    LogLevel.Error,
                    (int)response.StatusCode,
                    endpoint,
                    responseBody
                );
                return Refusal(response.StatusCode);
            }

            return ResumeFromQueryResult.Resumed;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, FailedToReachManagementBe, endpoint);
            return ResumeFromQueryResult.Failed;
        }
    }

    public async Task<ResumeFromQueryResult> ResumeChangeRequestItemFromQueryAsync(
        ChangeRequestSite item,
        QuerySubmitterContactDetails contactDetails,
        ChangeRequestQueryResponse response,
        CancellationToken cancellationToken = default
    )
    {
        if (item.CaseManagementWorkItemId is not { } workItemId)
        {
            logger.LogError(
                "Cannot resume-from-query: change request item {ItemId} has no CaseManagementWorkItemId.",
                item.ItemId
            );
            return ResumeFromQueryResult.Failed;
        }

        var url = _config.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogError(
                "CaseWorking API URL is not configured. Cannot resume-from-query for workItemId={WorkItemId}.",
                workItemId
            );
            return ResumeFromQueryResult.Failed;
        }

        var body = new ResumeItemFromQueryBody
        {
            ResponderContactDetails = new
            {
                fullName = contactDetails.FullName,
                email = contactDetails.Email,
                role = contactDetails.Role,
            },
            SubmittedAt = response.SubmittedAt,
            Site = response.Site,
            InterimSites = response.InterimSites.Select(s => new
            {
                siteId = s.SiteId,
                siteNumber = s.SiteNumber,
                changeId = s.ChangeId,
                changes = s.Changes,
            }),
            NewBesEvidenceFiles = response.NewBesFiles.Select(f => new
            {
                fileId = f.FileId,
                filename = f.Filename,
                contentType = f.ContentType,
                s3Key = f.S3Key,
                s3Bucket = f.S3Bucket,
                besEvidenceValidFromDate = f.BesEvidenceValidFromDate,
                besEvidenceExpiryDate = f.BesEvidenceExpiryDate,
            }),
            // Absent (null is dropped by JsonOptions) unless there is something to remove, as before this field existed.
            RemovedBesFileIds = response.RemovedBesFileIds is { Count: > 0 } removed ? removed : null,
            // RA-856 AC02B: absent unless the operator added or removed an interim site in the response.
            AddedInterimSites = response.AddedInterimSites is { Count: > 0 } added
                ? added.Select(a => new { changeId = a.ChangeId, details = a.Details })
                : null,
            RemovedInterimSites = response.RemovedInterimSites is { Count: > 0 } removedSites
                ? removedSites.Select(r => new
                {
                    siteId = r.SiteId,
                    siteNumber = r.SiteNumber,
                    changeId = r.ChangeId,
                })
                : null,
        };

        // RA-667 task 013, RA-856: routed by type: a new ORS and an ORS update (each approved or registered) are answered
        // on their own type's route, so a response never lands on add-ORS's.
        var typeId = item.ChangeType switch
        {
            AccreditationChangeRequest.AddNewOverseasSiteChangeType => AccreditationChangeRequest.AddNewOverseasSiteChangeType,
            AccreditationChangeRequest.UpdateOverseasSiteChangeType => AccreditationChangeRequest.UpdateOverseasSiteChangeType,
            _ => AccreditationChangeRequest.AddOverseasSiteChangeType,
        };
        var endpoint = $"{url.TrimEnd('/')}/work-items/{typeId}/{workItemId}/resume-from-query";

        try
        {
            using var request = BuildRequest(
                HttpMethod.Post,
                endpoint,
                body,
                contactDetails.Email,
                contactDetails.FullName
            );
            var client = httpClientFactory.CreateClient(DefaultHttpClientName);

            var result = await client.SendAsync(request, cancellationToken);
            if (!result.IsSuccessStatusCode)
            {
                var responseBody = await result.Content.ReadAsStringAsync(cancellationToken);
                LogManagementBeError(LogLevel.Error, (int)result.StatusCode, endpoint, responseBody);
                return Refusal(result.StatusCode);
            }

            return ResumeFromQueryResult.Resumed;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, FailedToReachManagementBe, endpoint);
            return ResumeFromQueryResult.Failed;
        }
    }

    // RA-884: ManagementBe's 409 on a resume means the item is no longer queried there (a determination is closing or
    // has closed the query) or another write raced it; the caller checks its own state to tell which.
    private static ResumeFromQueryResult Refusal(HttpStatusCode status) =>
        status == HttpStatusCode.Conflict ? ResumeFromQueryResult.Refused : ResumeFromQueryResult.Failed;

    public async Task<CardPaymentNoticeResult> RecordCardPaymentAsync(
        Guid workItemId,
        CardPaymentNotice payment,
        CancellationToken cancellationToken = default
    )
    {
        var url = _config.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogError(
                "CaseWorking API URL is not configured. Cannot record a card payment for workItemId={WorkItemId}.",
                workItemId
            );
            return CardPaymentNoticeResult.Retry;
        }

        var endpoint = $"{url.TrimEnd('/')}/work-items/{workItemId}/card-payment";
        var body = new
        {
            amountPence = payment.AmountPence,
            totalPaidPence = payment.TotalPaidPence,
            paymentReference = payment.PaymentReference,
            paidAt = payment.PaidAt,
            govUkPayPaymentId = payment.GovUkPayPaymentId,
        };
        try
        {
            using var request = BuildRequest(HttpMethod.Post, endpoint, body, "gov-uk-pay", "GOV.UK Pay");
            var client = httpClientFactory.CreateClient(DefaultHttpClientName);
            var result = await client.SendAsync(request, cancellationToken);
            if (result.IsSuccessStatusCode)
                return CardPaymentNoticeResult.Recorded;

            // A 400 (the amount doesn't match the charge, or the body is incomplete) won't change on a retry, so the
            // caller stops trying and logs it once at Error. Anything else is retried on the next read. Either way
            // this is a Warning, so a retried failure doesn't log an Error on every read.
            var responseBody = await result.Content.ReadAsStringAsync(cancellationToken);
            LogManagementBeError(LogLevel.Warning, (int)result.StatusCode, endpoint, responseBody);
            return result.StatusCode == HttpStatusCode.BadRequest
                ? CardPaymentNoticeResult.Rejected
                : CardPaymentNoticeResult.Retry;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, FailedToReachManagementBe, endpoint);
            return CardPaymentNoticeResult.Retry;
        }
    }

    public async Task<WithdrawResult> WithdrawApplicationAsync(
        AccreditationApplicationModel application,
        QuerySubmitterContactDetails contactDetails,
        string reason,
        CancellationToken cancellationToken = default
    )
    {
        if (application.CaseManagementWorkItemId is not { } workItemId)
        {
            logger.LogError(
                "Cannot withdraw: applicationId={ApplicationId} has no CaseManagementWorkItemId.",
                application.ApplicationId
            );
            return WithdrawResult.Failed;
        }

        var url = _config.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogError(
                "CaseWorking API URL is not configured. Cannot withdraw workItemId={WorkItemId}.",
                workItemId
            );
            return WithdrawResult.Failed;
        }

        var body = new WithdrawWorkItemRequest { Reason = reason };

        var endpoint = $"{url.TrimEnd('/')}/work-items/re-accreditation/{workItemId}/withdraw";

        try
        {
            var userId = contactDetails.Email;
            var userName = contactDetails.FullName;
            using var request = BuildRequest(HttpMethod.Post, endpoint, body, userId, userName);
            var client = httpClientFactory.CreateClient(DefaultHttpClientName);

            var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // RA-690: 409 means ManagementBe has no withdraw transition because a decision
                // is already recorded. That's an expected refusal, not a fault.
                var refused = response.StatusCode == HttpStatusCode.Conflict;
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                LogManagementBeError(
                    refused ? LogLevel.Warning : LogLevel.Error,
                    (int)response.StatusCode,
                    endpoint,
                    responseBody
                );
                return refused ? WithdrawResult.Refused : WithdrawResult.Failed;
            }

            return WithdrawResult.Succeeded;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, FailedToReachManagementBe, endpoint);
            return WithdrawResult.Failed;
        }
    }

    // Body must always carry an explicit "siteNumber": null for ORS sites rather than omitting
    // the key — ManagementBe's contract distinguishes "absent" from "not applicable" (RA-294
    // AC05 / RA-297 AC04) — so this uses its own options without the shared JsonOptions'
    // WhenWritingNull behaviour.
    private static readonly JsonSerializerOptions SiteAddedJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public async Task<CaseManagementOrsIdResult> CorrectOrsIdsAsync(
        CaseManagementOrsIdCorrection correction,
        string userId,
        string? userName,
        CancellationToken cancellationToken = default
    )
    {
        var url = _config.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogError("CaseWorking API URL is not configured. Cannot correct ORS IDs.");
            return CaseManagementOrsIdResult.NotApplied("The Case Management URL is not configured.");
        }

        var endpoint = $"{url.TrimEnd('/')}/work-items/ors-ids";
        var body = new
        {
            reason = correction.Reason,
            source = correction.Source,
            requestId = correction.RequestId,
            reversalOf = correction.ReversalOf,
            workItems = correction.WorkItems.Select(w => new
            {
                workItemId = w.WorkItemId,
                sites = w.Sites.Select(s => new
                {
                    siteId = s.SiteId,
                    fromOrsId = s.FromOrsId,
                    toOrsId = s.ToOrsId,
                }),
            }),
        };
        try
        {
            using var request = BuildRequest(HttpMethod.Put, endpoint, body, userId, userName);
            var client = httpClientFactory.CreateClient(DefaultHttpClientName);
            using var response = await client.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var updated = UpdatedWorkItems(responseBody);
            if (response.IsSuccessStatusCode)
            {
                return new CaseManagementOrsIdResult(true, updated, null);
            }

            LogManagementBeError(LogLevel.Warning, (int)response.StatusCode, endpoint, responseBody);
            return new CaseManagementOrsIdResult(
                false,
                updated,
                $"Case Management answered {(int)response.StatusCode}."
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, FailedToReachManagementBe, endpoint);
            return CaseManagementOrsIdResult.NotApplied("Case Management could not be reached.");
        }
    }

    /// <summary>RA-872: who Case Management's audit entry names for a renumbering: the migration, not a person.</summary>
    public const string MigrationUserId = "domain-model-migration";

    public const string MigrationUserName = "Domain model migration";

    public async Task<CaseManagementInterimSiteRenumberingResult> RenumberInterimSitesAsync(
        CaseManagementInterimSiteRenumbering renumbering,
        CancellationToken cancellationToken = default
    )
    {
        var url = _config.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogError("CaseWorking API URL is not configured. Cannot renumber interim sites.");
            return CaseManagementInterimSiteRenumberingResult.NotReached("The Case Management URL is not configured.");
        }

        var endpoint = $"{url.TrimEnd('/')}/work-items/interim-site-numbers";
        var body = new
        {
            reason = renumbering.Reason,
            source = renumbering.Source,
            requestId = renumbering.RequestId,
            workItems = renumbering.WorkItems.Select(w => new
            {
                workItemId = w.WorkItemId,
                sites = w.Sites.Select(s => new
                {
                    siteId = s.SiteId,
                    fromSiteNumber = s.FromSiteNumber,
                    toSiteNumber = s.ToSiteNumber,
                }),
            }),
        };
        try
        {
            using var request = BuildRequest(HttpMethod.Put, endpoint, body, MigrationUserId, MigrationUserName);
            var client = httpClientFactory.CreateClient(DefaultHttpClientName);
            using var response = await client.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            // 200: every work item settled; 409: some did not. Either way ManagementBe says what became of each.
            if (
                response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict
                && RenumberingOutcomes(responseBody) is { } outcomes
            )
            {
                return new CaseManagementInterimSiteRenumberingResult(true, outcomes, null);
            }

            LogManagementBeError(LogLevel.Warning, (int)response.StatusCode, endpoint, responseBody);
            return CaseManagementInterimSiteRenumberingResult.NotReached(
                $"Case Management answered {(int)response.StatusCode}."
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, FailedToReachManagementBe, endpoint);
            return CaseManagementInterimSiteRenumberingResult.NotReached("Case Management could not be reached.");
        }
    }

    // The interim site ids a work item did not hold, which ManagementBe left alone; none when the answer has no list.
    private static List<string> NotHeldSiteIds(JsonNode item) =>
        item["notHeldSiteIds"] is JsonArray ids
            ? [.. ids.OfType<JsonValue>().Select(id => id.TryGetValue<string>(out var value) ? value : null).OfType<string>()]
            : [];

    // Each work item's outcome from the answer's workItems list; null when the body holds no such list, or an entry
    // without a work item id and outcome, as then nothing can be told about any of them.
    private static List<CaseManagementInterimSiteOutcome>? RenumberingOutcomes(string responseBody)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(responseBody);
        }
        catch (JsonException)
        {
            return null;
        }
        if (parsed?["workItems"] is not JsonArray items)
        {
            return null;
        }

        var outcomes = new List<CaseManagementInterimSiteOutcome>();
        foreach (var item in items)
        {
            if (
                item?["workItemId"] is not JsonValue idValue
                || !idValue.TryGetValue<string>(out var id)
                || !Guid.TryParse(id, out var workItemId)
                || item["outcome"] is not JsonValue outcomeValue
                || !outcomeValue.TryGetValue<string>(out var outcome)
            )
            {
                return null;
            }
            outcomes.Add(
                new CaseManagementInterimSiteOutcome(workItemId, outcome) { NotHeldSiteIds = NotHeldSiteIds(item) }
            );
        }
        return outcomes;
    }

    // RA-930: who the off-service import acts as. ManagementBe needs a user for every mutation; no person runs the import.
    public const string OffServiceImportUserId = "ra930-off-service-import";
    public const string OffServiceImportUserName = "RA-930 off-service import";

    public async Task<OffServiceCaseImportResult> ImportOffServiceAccreditationAsync(
        AccreditationApplicationModel application,
        OffServiceCaseImport import,
        CancellationToken cancellationToken = default
    )
    {
        var url = _config.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogError("CaseWorking API URL is not configured. Cannot import an off-service accreditation.");
            return OffServiceCaseImportResult.NotImported("The Case Management URL is not configured.");
        }

        var endpoint = $"{url.TrimEnd('/')}/work-items/re-accreditation/off-service-imports";
        // The application as any re-accreditation is submitted, so the case reads like every other one, but with no
        // charge: none was taken through the service.
        var payload = JsonSerializer.SerializeToNode(BuildPayload(application), JsonOptions)!.AsObject();
        payload.Remove("chargeAmountPence");
        var body = new
        {
            accreditationNumber = import.AccreditationNumber,
            accreditationStartDate = import.AccreditationStartDate.ToString(
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture
            ),
            reason = import.Reason,
            source = import.Source,
            payload,
        };
        try
        {
            using var request = BuildRequest(
                HttpMethod.Post,
                endpoint,
                body,
                OffServiceImportUserId,
                OffServiceImportUserName
            );
            var client = httpClientFactory.CreateClient(DefaultHttpClientName);
            using var response = await client.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return ImportedCase(responseBody, endpoint);
            }

            LogManagementBeError(LogLevel.Warning, (int)response.StatusCode, endpoint, responseBody);
            return OffServiceCaseImportResult.NotImported($"Case Management answered {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, FailedToReachManagementBe, endpoint);
            return OffServiceCaseImportResult.NotImported("Case Management could not be reached.");
        }
    }

    // RA-930: the case from ManagementBe's 200 or 201 { workItemId, applicationReference, outcome }. Both are needed:
    // without the reference there is nothing to show, and without the work item id the application can't be linked
    // to its case, so a re-run would post it again. Either missing is not imported.
    private OffServiceCaseImportResult ImportedCase(string responseBody, string endpoint)
    {
        try
        {
            var answer = JsonNode.Parse(responseBody);
            var reference = answer?["applicationReference"]?.GetValue<string>();
            var workItemId = Guid.TryParse(answer?["workItemId"]?.GetValue<string>(), out var id) ? id : Guid.Empty;
            if (!string.IsNullOrWhiteSpace(reference) && workItemId != Guid.Empty)
            {
                return OffServiceCaseImportResult.Imported(reference, workItemId);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            logger.LogWarning(ex, "ManagementBe's answer from {Endpoint} could not be read", endpoint);
        }

        logger.LogError(
            "ManagementBe's answer from {Endpoint} did not include an application reference and a work item id",
            endpoint
        );
        return OffServiceCaseImportResult.NotImported(
            "Case Management's answer had no application reference or no work item id."
        );
    }

    // The work items ManagementBe answered "updated" for, from a 200 or a 409's workItems list; none when the body has
    // no such list.
    private static List<Guid> UpdatedWorkItems(string responseBody)
    {
        try
        {
            return JsonNode.Parse(responseBody)?["workItems"] is JsonArray items
                ? [
                    .. items
                        .Where(i => i?["outcome"]?.GetValue<string>() == "updated")
                        .Select(i => Guid.Parse(i!["workItemId"]!.GetValue<string>())),
                ]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task NotifySiteAddedAsync(
        AccreditationApplicationModel application,
        string siteType,
        string orsId,
        string? siteNumber,
        bool isNewSite,
        CancellationToken cancellationToken = default
    )
    {
        if (application.CaseManagementWorkItemId is not { } workItemId)
        {
            return;
        }

        var url = _config.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogWarning(
                "CaseWorking API URL is not configured. Cannot notify site-added for workItemId={WorkItemId}.",
                workItemId
            );
            return;
        }

        var endpoint = $"{url.TrimEnd('/')}/work-items/re-accreditation/{workItemId}/site-added";
        var body = new SiteAddedRequest
        {
            SiteType = siteType,
            OrsId = orsId,
            SiteNumber = siteNumber,
            IsNewSite = isNewSite,
        };

        try
        {
            var userId = application.SubmittedBy?.Email ?? application.OrganisationId;
            var userName = application.SubmittedBy?.FullName;
            using var request = BuildRequest(
                HttpMethod.Post,
                endpoint,
                body,
                userId,
                userName,
                SiteAddedJsonOptions
            );
            var client = httpClientFactory.CreateClient(DefaultHttpClientName);

            var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                LogManagementBeError(
                    LogLevel.Warning,
                    (int)response.StatusCode,
                    endpoint,
                    responseBody
                );
            }
        }
        catch (Exception ex)
        {
            // Courtesy notification only, not part of the save transaction — must never fail
            // the caller, mirroring GetNotificationStatusAsync's "must never fail the caller"
            // convention (RA102-j7s).
            logger.LogWarning(
                ex,
                "Failed to notify ManagementBe of site-added at {Endpoint}",
                endpoint
            );
        }
    }

    private static Dictionary<string, object?> BuildSectionsPayload(
        AccreditationApplicationModel application,
        IReadOnlyList<string> sectionKeys
    )
    {
        var payload = new Dictionary<string, object?>();
        var sections = sectionKeys
            .Select(key =>
                AccreditationApplicationSections.TryMapCaseManagementKeyToSection(
                    key,
                    out var section
                )
                    ? section
                    : (OperatorSection?)null
            )
            .Where(section => section is not null)
            .Select(section => section!.Value)
            .Distinct();

        foreach (var section in sections)
        {
            payload[section.ToString()] = section switch
            {
                OperatorSection.Prns => BuildPrnsSection(application),
                OperatorSection.BusinessPlan => new
                {
                    newInfrastructurePercent = application.BusinessPlan.NewInfrastructurePercent,
                    priceSupportPercent = application.BusinessPlan.PriceSupportPercent,
                    businessCollectionsPercent = application
                        .BusinessPlan
                        .BusinessCollectionsPercent,
                    communicationsPercent = application.BusinessPlan.CommunicationsPercent,
                    newMarketsPercent = application.BusinessPlan.NewMarketsPercent,
                    newUsesPercent = application.BusinessPlan.NewUsesPercent,
                    otherPercent = application.BusinessPlan.OtherPercent,
                    newInfrastructureDetail = application.BusinessPlan.NewInfrastructureDetail,
                    priceSupportDetail = application.BusinessPlan.PriceSupportDetail,
                    businessCollectionsDetail = application.BusinessPlan.BusinessCollectionsDetail,
                    communicationsDetail = application.BusinessPlan.CommunicationsDetail,
                    newMarketsDetail = application.BusinessPlan.NewMarketsDetail,
                    newUsesDetail = application.BusinessPlan.NewUsesDetail,
                    otherDetail = application.BusinessPlan.OtherDetail,
                },
                OperatorSection.SamplingPlan => new
                {
                    files = application
                        .SamplingPlan.Files.Select(f => new
                        {
                            fileId = f.FileId,
                            filename = f.Filename,
                            contentType = f.ContentType,
                            uploadedAt = f.UploadedAt,
                            scanStatus = f.ScanStatus.ToString(),
                            s3Key = f.S3Key,
                            s3Bucket = f.S3Bucket,
                        })
                        .ToArray(),
                },
                // RA-292 AC04: must be the identical projection BuildPayload sends. This used to
                // be a weaker copy that dropped orsId, isNewSite and the whole interimSite, so a
                // resubmit after a query silently destroyed the interim site data ManagementBe
                // already held.
                OperatorSection.OverseasSites => BuildOverseasSitesSection(application),
                // RA-570 follow-up: BES evidence files live per-site
                // (OverseasSiteModel.BesEvidence.BesEvidenceUploads), not on this section - a
                // BES-only query's resubmit used to send only sectionStatus here, so a regulator
                // who queried "Broadly Equivalent Standards" without also querying "Overseas
                // Reprocessing Site" never received the operator's updated/added/deleted evidence
                // files, since the site array (and its nested besEvidence.files) was only ever
                // projected by the OverseasSites case above. Send the same site projection here
                // too - identical shape to BuildOverseasSitesSection - so ManagementBe can merge it
                // into the one field the regulator's work-item view actually reads regardless of
                // which of the two query keys triggered the resubmit.
                OperatorSection.BesEvidence => new
                {
                    sectionStatus = application.BesEvidence?.SectionStatus.ToString(),
                    sites = BuildOverseasSitesArray(application),
                },
                _ => null,
            };
        }

        return payload;
    }

    private static object BuildPayload(AccreditationApplicationModel application)
    {
        return new
        {
            organisationName = application.OrganisationName,
            registrationNumber = application.RegistrationReference,
            materialsHandled = new[] { application.MaterialType.ToString().ToLowerInvariant() },
            glassRecyclingProcess = application.GlassRecyclingProcess,
            material = application.MaterialType.ToString().ToLowerInvariant(),
            accreditationYear = application.Year,
            previousAccreditationYear = application.Year - 1,
            complianceIssuesReported = 0,
            siteAddress = application.SiteAddress,
            siteAddressPostcode = ExtractPostcode(application.SiteAddress),
            // RA-526: derived at Seed time from the registration's own regulator (see
            // RegulatorNationMapper) - the reliable replacement for ManagementBe's own
            // postcode-derived nation routing (ReAccreditationNationRoutingHook). Null when
            // this application predates that derivation; JsonOptions' WhenWritingNull drops it
            // entirely rather than sending an explicit null, so ManagementBe's own
            // default-to-England fallback applies exactly as it does for any other absent field.
            nation = application.Nation?.ToString(),
            companyRegisterAddressPostcode = application.CompanyRegisterAddressPostcode,
            companyRegisteredAddress = application.CompanyRegisteredAddress,
            companiesHouseNumber = application.CompaniesHouseNumber,
            permitNumbers = application.PermitNumbers,
            wasteProcessingType = application.WasteProcessingType,
            operatorApplicationId = application.ApplicationId,
            // RA-503: operatorOrganisationId is ReEx's internal ObjectId - kept unchanged here for
            // any existing consumer, but it must never be treated as the operator/regulator-facing
            // organisation number. operatorOrgNumber (below) is the new field carrying that value.
            operatorOrganisationId = application.OrganisationId,
            operatorOrgNumber = application.OrgId,
            // RA-763: last year's accreditation number ({ year, accreditationNumber } under
            // JsonOptions' camel case), so the case records the number its own accreditation number
            // is derived from. Null (ReEx gave none) is dropped by JsonOptions' WhenWritingNull.
            lastYearsAccreditationNumber = application.LastYearsAccreditationNumber,
            operatorRegistrationId = application.RegistrationId,
            operatorEmail = application.SubmittedBy?.Email,
            // RA-316: the charge the operator was shown on the payment-details page, echoed so
            // Case Management's duly-making page displays that same number instead of recomputing
            // it and drifting. Null (band unset) is dropped entirely by JsonOptions'
            // WhenWritingNull, and ManagementBe renders a blank rather than rejecting.
            chargeAmountPence = AccreditationChargeCalculator.CalculateChargePence(application),
            // RA-503: the operator's real, nation-specific bank payment reference (built by
            // buildPaymentReference in epr-register-enrol-frontend, e.g. PR/PK/REP/500500) - the
            // exact string shown to the operator on their submit-confirmation and
            // view-payment-details pages, captured from SubmitRequest into
            // application.PaymentReference at Submit time. Null (a caller that predates this)
            // is dropped by JsonOptions' WhenWritingNull; ManagementBe falls back to its own
            // generated applicationReference when the field is absent (see WorkItemService.
            // SubmitAsync) rather than rejecting the submission.
            paymentReference = application.PaymentReference,
            submittedBy = application.SubmittedBy is null
                ? null
                : new
                {
                    fullName = application.SubmittedBy.FullName,
                    jobTitle = application.SubmittedBy.JobTitle,
                    email = application.SubmittedBy.Email,
                },
            submitterContactDetails = application.SubmitterContactDetails is null
                ? null
                : new
                {
                    fullName = application.SubmitterContactDetails.FullName,
                    email = application.SubmitterContactDetails.Email,
                    phone = application.SubmitterContactDetails.Phone,
                    jobTitle = application.SubmitterContactDetails.JobTitle,
                },
            prns = BuildPrnsSection(application),
            businessPlan = new
            {
                newInfrastructurePercent = application.BusinessPlan.NewInfrastructurePercent,
                priceSupportPercent = application.BusinessPlan.PriceSupportPercent,
                businessCollectionsPercent = application.BusinessPlan.BusinessCollectionsPercent,
                communicationsPercent = application.BusinessPlan.CommunicationsPercent,
                newMarketsPercent = application.BusinessPlan.NewMarketsPercent,
                newUsesPercent = application.BusinessPlan.NewUsesPercent,
                otherPercent = application.BusinessPlan.OtherPercent,
                newInfrastructureDetail = application.BusinessPlan.NewInfrastructureDetail,
                priceSupportDetail = application.BusinessPlan.PriceSupportDetail,
                businessCollectionsDetail = application.BusinessPlan.BusinessCollectionsDetail,
                communicationsDetail = application.BusinessPlan.CommunicationsDetail,
                newMarketsDetail = application.BusinessPlan.NewMarketsDetail,
                newUsesDetail = application.BusinessPlan.NewUsesDetail,
                otherDetail = application.BusinessPlan.OtherDetail,
            },
            samplingPlan = new
            {
                files = application
                    .SamplingPlan.Files.Select(f => new
                    {
                        fileId = f.FileId,
                        filename = f.Filename,
                        contentType = f.ContentType,
                        uploadedAt = f.UploadedAt,
                        scanStatus = f.ScanStatus.ToString(),
                        s3Key = f.S3Key,
                        s3Bucket = f.S3Bucket,
                    })
                    .ToArray(),
            },
            overseasSites = BuildOverseasSitesSection(application),
        };
    }

    // Single source of truth for the overseas-sites projection, shared by BuildPayload (initial
    // submit) and BuildSectionsPayload (resubmit after query) so the two can never drift.
    //
    // RA-292 AC01/AC02/AC04: carries the full ORS detail the regulator reviews, the isNewSite
    // flags behind the "new" markers, and the nested interim site. Every field added here is
    // optional on the consumer side — work items created before RA-292 simply do not have them,
    // and null-valued fields are dropped entirely by JsonOptions' WhenWritingNull.
    //
    // RA-483 AC01: the operator's "remove" journey deselects rather than deletes, so a removed ORS
    // stays in the application record with Selected = false. Filtering it out here is what keeps
    // it off the regulator's work-item screen. `selected` is still projected onto the sites that
    // do survive the filter so consumers can defend independently — the cross-repo contract is
    // "absent or true => visible, explicit false => removed", so this only ever emits true today
    // but pins the field name for management-fe and management-be.
    private static object BuildOverseasSitesSection(AccreditationApplicationModel application) =>
        new { sites = BuildOverseasSitesArray(application) };

    // Extracted from BuildOverseasSitesSection so the BesEvidence case above can send the
    // identical per-site projection (including nested besEvidence.files) without duplicating it -
    // same "single source of truth" reasoning as the comment on BuildOverseasSitesSection itself.
    // RA-603: one projection, used for both the singular mirror and the list, so the two can
    // never describe the same interim site differently.
    private static object? BuildInterimSite(InterimSiteModel? interimSite) =>
        interimSite is null
            ? null
            : new
            {
                siteId = interimSite.SiteId,
                siteNumber = interimSite.SiteNumber,
                isNewSite = interimSite.IsNewSite,
                country = interimSite.Country,
                siteName = interimSite.SiteName,
                addressLine1 = interimSite.AddressLine1,
                addressLine2 = interimSite.AddressLine2,
                townOrCity = interimSite.TownOrCity,
                stateOrRegion = interimSite.StateOrRegion,
                postcode = interimSite.Postcode,
                contactName = interimSite.ContactName,
                contactEmail = interimSite.ContactEmail,
                contactPhone = interimSite.ContactPhone,
                operationCodes = interimSite.OperationCodes,
                createdAt = interimSite.CreatedAt,
                removedAt = interimSite.RemovedAt,
            };

    private static object[] BuildOverseasSitesArray(AccreditationApplicationModel application) =>
        (application.OverseasSites?.Sites ?? [])
            .Where(s => s.Selected)
            .Select(s =>
                (object)(
                    CaseManagementSiteFrom(s) with
                    {
                        Selected = s.Selected,
                        IsNewSite = s.IsNewSite,
                        RegisteredNowAccredited = s.RegisteredNowAccredited,
                        // RA-603: derived rather than read straight off the model, so a stale stored
                        // mirror can never advertise a site the operator has withdrawn.
                        InterimSite = BuildInterimSite(InterimSiteSync.Active(s).FirstOrDefault()),
                    }
                )
            )
            .ToArray();

    // RA-739: the one site projection Case Management gets, for a re-accreditation's overseas sites and for each
    // site an in-year add-ORS request adds, so both case types share field names and shapes. Each caller fills in
    // its own extras (see CaseManagementSite).
    // RA-603 AC09: every interim site, withdrawn ones included. AC05 keeps those for reporting and this service
    // is where the reporting happens, so they go over the wire carrying their dates and the regulator's own view
    // decides what to show.
    private static CaseManagementSite CaseManagementSiteFrom(OverseasSiteModel s) =>
        new()
        {
            SiteId = s.SiteId,
            OrsId = s.OrsId,
            SiteName = s.SiteName,
            SiteAddress = s.SiteAddress,
            AddressLine1 = s.AddressLine1,
            AddressLine2 = s.AddressLine2,
            TownOrCity = s.TownOrCity,
            Country = s.Country,
            Coordinates = s.Coordinates,
            ContactName = s.ContactName,
            ContactEmail = s.ContactEmail,
            ContactPhone = s.ContactPhone,
            OperationCodes = s.OperationCodes,
            Code1 = s.Code1,
            Code2 = s.Code2,
            Code3 = s.Code3,
            RepatriatedLoads = s.RepatriatedLoads,
            ConditionsOfExport = s.ConditionsOfExport,
            IsEu = s.IsEu,
            IsOecd = s.IsOecd,
            InterimSites = InterimSiteSync.All(s).Select(i => BuildInterimSite(i)).ToArray(),
            BesEvidence = BesEvidenceFiles(s.BesEvidence),
        };

    private static object BesEvidenceFiles(BesEvidenceModel? evidence) =>
        new
        {
            files = (evidence?.BesEvidenceUploads ?? [])
                .Select(f => new
                {
                    fileId = f.FileId,
                    filename = f.Filename,
                    contentType = f.ContentType,
                    uploadedAt = f.UploadedAt,
                    scanStatus = f.ScanStatus,
                    besEvidenceValidFromDate = f.BesEvidenceValidFromDate,
                    besEvidenceExpiryDate = f.BesEvidenceExpiryDate,
                    s3Key = f.S3Key,
                    s3Bucket = f.S3Bucket,
                })
                .ToArray(),
        };

    // Serialised in declaration order, which re-accreditation's payload has always had; nulls are dropped by
    // JsonOptions, so a field one case type leaves unset is not sent at all.
    // Selected is sent for every case type that has one: re-accreditation, and adds, updates and withdrawals of an ORS
    // (RA-681: on an ORS update it sets Case Management's "approved"/"registered" label).
    // Re-accreditation only: IsNewSite, RegisteredNowAccredited and the InterimSite mirror.
    // Add-ORS only: SuppliedFields and ChargePence (the site's own charge).
    private record CaseManagementSite
    {
        // RA-767: a change request site's own work item type (add-, update- or withdraw-overseas-site). Absent for
        // re-accreditation.
        public string? TypeId { get; init; }

        public required int SiteId { get; init; }
        public bool? Selected { get; init; }
        public string? OrsId { get; init; }
        public required string SiteName { get; init; }
        public string? SiteAddress { get; init; }
        public string? AddressLine1 { get; init; }
        public string? AddressLine2 { get; init; }
        public string? TownOrCity { get; init; }

        // RA-659: a new ORS's own, which the operator may give.
        public string? StateOrRegion { get; init; }
        public string? Postcode { get; init; }

        public string? Country { get; init; }
        public string? Coordinates { get; init; }
        public string? ContactName { get; init; }
        public string? ContactEmail { get; init; }
        public string? ContactPhone { get; init; }
        public List<string>? OperationCodes { get; init; }
        public string? Code1 { get; init; }
        public string? Code2 { get; init; }
        public string? Code3 { get; init; }
        public string? RepatriatedLoads { get; init; }
        public bool? ConditionsOfExport { get; init; }
        public bool? IsEu { get; init; }
        public bool? IsOecd { get; init; }
        public bool? IsNewSite { get; init; }
        public bool? RegisteredNowAccredited { get; init; }
        public object? InterimSite { get; init; }
        public required object?[] InterimSites { get; init; }
        public required object BesEvidence { get; init; }
        public List<string>? SuppliedFields { get; init; }
        public int? ChargePence { get; init; }

        // RA-682: an update's details as they were and as proposed, and its interim site changes.
        public OverseasSiteDetails? Previous { get; init; }
        // RA-935: an approved ORS's update's proposed details also carry the answers it adds (ProposedForCaseManagement).
        public CaseManagementProposedDetails? Proposed { get; init; }
        public List<InterimSiteChange>? InterimSiteChanges { get; init; }

        // RA-682 AC02: the BES evidence files an update adds to the ORS's own (BesEvidence). Absent when it adds none.
        public object? AddedBesEvidence { get; init; }
    }

    /// <summary>
    /// RA-935: an update's proposed details as Case Management takes them: <see cref="OverseasSiteDetails"/>, in its
    /// order, and the accreditation answers the update adds to an approved ORS that holds none, under the keys Case
    /// Management holds them by on a site (<see cref="ProposedForCaseManagement"/>). Nulls are dropped by JsonOptions,
    /// so an update that adds none sends its details alone.
    /// </summary>
    private sealed record CaseManagementProposedDetails
    {
        public string? SiteName { get; init; }
        public string? AddressLine1 { get; init; }
        public string? AddressLine2 { get; init; }
        public string? TownOrCity { get; init; }
        public string? ContactName { get; init; }
        public string? ContactEmail { get; init; }
        public string? ContactPhone { get; init; }
        public string? RepatriatedLoads { get; init; }
        public string? StateOrRegion { get; init; }
        public string? Postcode { get; init; }
        public string? Country { get; init; }
        public string? Coordinates { get; init; }
        public List<string>? OperationCodes { get; init; }
        public string? Code1 { get; init; }
        public string? Code2 { get; init; }
        public string? Code3 { get; init; }
        public bool? ConditionsOfExport { get; init; }

        [return: NotNullIfNotNull(nameof(details))]
        public static CaseManagementProposedDetails? From(OverseasSiteDetails? details) =>
            details is null
                ? null
                : new()
                {
                    SiteName = details.SiteName,
                    AddressLine1 = details.AddressLine1,
                    AddressLine2 = details.AddressLine2,
                    TownOrCity = details.TownOrCity,
                    ContactName = details.ContactName,
                    ContactEmail = details.ContactEmail,
                    ContactPhone = details.ContactPhone,
                    RepatriatedLoads = details.RepatriatedLoads,
                    StateOrRegion = details.StateOrRegion,
                    Postcode = details.Postcode,
                    Country = details.Country,
                    Coordinates = details.Coordinates,
                    OperationCodes = details.OperationCodes,
                };
    }

    // RA-659: a change request site names the accreditation application its item belongs to, null for a
    // registration-only item. The key is always sent: Case Management reads a missing one as "the work item's own",
    // which would put a registration-only item under the request's accreditation. Re-accreditation sends none, its
    // work item naming its application at the top.
    private sealed record ChangeRequestCaseManagementSite : CaseManagementSite
    {
        [SetsRequiredMembers]
        public ChangeRequestCaseManagementSite(CaseManagementSite site, string? accreditationApplicationId)
            : base(site) => AccreditationApplicationId = accreditationApplicationId;

        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? AccreditationApplicationId { get; init; }
    }

    // Shared by BuildPayload and BuildSectionsPayload, as above.
    //
    // RA-292 AC03: isNew marks an authority-to-issue contact introduced during this application.
    // It is derived server-side by PrnsAuthoriserMerge when the section is written, never taken
    // from the client, so what ships here is always the server's own view.
    private static object BuildPrnsSection(AccreditationApplicationModel application) =>
        new
        {
            plannedTonnageBand = application.Prns.PlannedTonnageBand?.ToString(),
            authorisers = application
                .Prns.Authorisers.Select(a => new
                {
                    fullName = a.FullName,
                    email = a.Email,
                    isNew = a.IsNew,
                })
                .ToArray(),
        };

    internal static string? ExtractPostcode(string? siteAddress)
    {
        if (string.IsNullOrWhiteSpace(siteAddress))
            return null;

        var match = System.Text.RegularExpressions.Regex.Match(
            siteAddress,
            @"[A-Z]{1,2}\d[A-Z\d]?\s*\d[A-Z]{2}",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
                | System.Text.RegularExpressions.RegexOptions.RightToLeft,
            TimeSpan.FromMilliseconds(100)
        );
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    private HttpRequestMessage BuildRequest(
        HttpMethod method,
        string url,
        object? body = null,
        string? userId = null,
        string? userName = null,
        JsonSerializerOptions? contentOptions = null
    )
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: contentOptions ?? JsonOptions);
        }

        request.Headers.Add("x-cdp-client-id", _config.ClientId);

        if (!string.IsNullOrEmpty(userId))
            request.Headers.Add("x-cdp-user-id", userId);
        if (!string.IsNullOrEmpty(userName))
            request.Headers.Add("x-cdp-user-name", userName);

        if (!string.IsNullOrEmpty(_config.SharedSecret))
        {
            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var signature = ComputeSignature(
                _config.SharedSecret,
                _config.ClientId,
                userId,
                userName,
                timestamp,
                nonce
            );

            request.Headers.Add("x-cdp-auth-signature", signature);
            request.Headers.Add("x-cdp-auth-timestamp", timestamp);
            request.Headers.Add("x-cdp-auth-nonce", nonce);
        }

        return request;
    }

    // Port of ManagementBe's ClientIdAuthenticationHandler.ComputeSignature
    // (v3 canonical payload — see ManagementBe ADR-0005). Must stay in sync —
    // any change is a breaking change requiring a coordinated deploy.
    internal static string ComputeSignature(
        string sharedSecret,
        string clientId,
        string? userId,
        string? userName,
        string timestamp,
        string nonce
    )
    {
        var payload = string.Join(
            '\n',
            "v3",
            clientId,
            userId ?? string.Empty,
            userName ?? string.Empty,
            timestamp,
            nonce
        );
        var keyBytes = Encoding.UTF8.GetBytes(sharedSecret);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var mac = HMACSHA256.HashData(keyBytes, payloadBytes);
        return Convert.ToBase64String(mac);
    }

    #region Internal DTOs

    internal sealed class CreateWorkItemRequest
    {
        public required string TypeId { get; init; }
        public required object Payload { get; init; }
        public string? Source { get; init; }
    }

    internal sealed class WorkItemResponseDto
    {
        public Guid Id { get; init; }
        public string? TypeId { get; init; }
        public string? StateId { get; init; }
        public JsonElement Payload { get; init; }
        public string? ApplicationReference { get; init; }
    }

    // RA-739: ManagementBe's 201 (or idempotent replay) for an add-overseas-site submission.
    internal sealed class AddOverseasSiteResponseDto
    {
        public string? SubmissionReference { get; init; }
        public List<AddOverseasSiteWorkItemDto>? WorkItems { get; init; }
    }

    internal sealed class AddOverseasSiteWorkItemDto
    {
        // Echoed as sent, so a number or a string; read with TryReadSiteId.
        public JsonElement SiteId { get; init; }
        public Guid? Id { get; init; }
        public string? ApplicationReference { get; init; }
    }

    internal sealed class ResumeFromQueryRequest
    {
        public required object ResponderContactDetails { get; init; }
        public required IReadOnlyList<string> SectionKeys { get; init; }
        public required Dictionary<string, object?> Sections { get; init; }

        // RA-316. Both optional on the consumer; nulls are dropped by JsonOptions.
        public int? ChargeAmountPence { get; init; }
        public string? PaymentReference { get; init; }
    }

    // RA-698: the contract with ManagementBe's add-ORS resume-from-query action.
    internal sealed class ResumeItemFromQueryBody
    {
        public required object ResponderContactDetails { get; init; }
        public required DateTime SubmittedAt { get; init; }
        public required IReadOnlyDictionary<string, string?> Site { get; init; }
        public required IEnumerable<object> InterimSites { get; init; }
        [JsonPropertyName("besEvidenceFiles")]
        public required IEnumerable<object> NewBesEvidenceFiles { get; init; }

        // Optional on the consumer: the fileIds sent earlier that the operator has since deleted.
        public IReadOnlyList<string>? RemovedBesFileIds { get; init; }

        public IEnumerable<object>? AddedInterimSites { get; init; }

        public IEnumerable<object>? RemovedInterimSites { get; init; }
    }

    internal sealed class WithdrawWorkItemRequest
    {
        public required string Reason { get; init; }
    }

    internal sealed class SiteAddedRequest
    {
        public required string SiteType { get; init; }
        public required string OrsId { get; init; }
        public string? SiteNumber { get; init; }
        public required bool IsNewSite { get; init; }
    }

    #endregion
}