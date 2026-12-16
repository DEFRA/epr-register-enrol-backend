using EprRegisterEnrolBackend.AccreditationApplication.Models;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationApplication.Services;

public enum OperatorSection
{
    Prns,
    BusinessPlan,
    SamplingPlan,
    OverseasSites,
    BesEvidence,
}

// Maps the Case Management service's closed six-key vocabulary onto the five operator sections
// (RA-311 §2), and centralises
// the SectionStatus read/write per section so both the inbound query endpoint, the new status
// gate, and the resubmit endpoint share one definition of "which section does this affect".
public static class AccreditationApplicationSections
{
    public const string AuthorityToIssueKey = "authority-to-issue";
    public const string PrnTonnageKey = "prn-tonnage";
    public const string BusinessPlanKey = "business-plan";
    public const string SamplingAndInspectionPlanKey = "sampling-and-inspection-plan";
    public const string BroadlyEquivalentStandardsKey = "broadly-equivalent-standards";
    public const string OverseasReprocessingSitesKey = "overseas-reprocessing-sites";

    public static readonly IReadOnlySet<string> AllCaseManagementSectionKeys = new HashSet<string>
    {
        AuthorityToIssueKey,
        PrnTonnageKey,
        BusinessPlanKey,
        SamplingAndInspectionPlanKey,
        BroadlyEquivalentStandardsKey,
        OverseasReprocessingSitesKey,
    };

    // BES evidence / overseas sites only exist for exporter applications (OverseasSites is only
    // ever created when IsExporter is true — see Seed). authority-to-issue/prn-tonnage (Prns)
    // apply to every application regardless of IsExporter.
    public static readonly IReadOnlySet<string> ExporterOnlyCaseManagementSectionKeys = new HashSet<string>
    {
        BroadlyEquivalentStandardsKey,
        OverseasReprocessingSitesKey,
    };

    public static bool TryMapCaseManagementKeyToSection(string caseManagementKey, out OperatorSection section)
    {
        switch (caseManagementKey)
        {
            case AuthorityToIssueKey:
            case PrnTonnageKey:
                section = OperatorSection.Prns;
                return true;
            case BusinessPlanKey:
                section = OperatorSection.BusinessPlan;
                return true;
            case SamplingAndInspectionPlanKey:
                section = OperatorSection.SamplingPlan;
                return true;
            case BroadlyEquivalentStandardsKey:
                section = OperatorSection.BesEvidence;
                return true;
            case OverseasReprocessingSitesKey:
                section = OperatorSection.OverseasSites;
                return true;
            default:
                section = default;
                return false;
        }
    }

    // Reverse of TryMapCaseManagementKeyToSection — Prns collapses two Case Management service
    // keys onto one section, so both are
    // reported back on resubmit since which one(s) were originally raised isn't tracked separately.
    public static IReadOnlyList<string> CaseManagementSectionKeysFor(OperatorSection section) =>
        section switch
        {
            OperatorSection.Prns => [AuthorityToIssueKey, PrnTonnageKey],
            OperatorSection.BusinessPlan => [BusinessPlanKey],
            OperatorSection.SamplingPlan => [SamplingAndInspectionPlanKey],
            OperatorSection.BesEvidence => [BroadlyEquivalentStandardsKey],
            OperatorSection.OverseasSites => [OverseasReprocessingSitesKey],
            _ => [],
        };

    public static SectionStatus GetSectionStatus(
        AccreditationApplicationModel application,
        OperatorSection section
    ) =>
        section switch
        {
            OperatorSection.Prns => application.Prns.SectionStatus,
            OperatorSection.BusinessPlan => application.BusinessPlan.SectionStatus,
            OperatorSection.SamplingPlan => application.SamplingPlan.SectionStatus,
            OperatorSection.OverseasSites =>
                application.OverseasSites?.SectionStatus ?? SectionStatus.NotStarted,
            OperatorSection.BesEvidence =>
                application.BesEvidence?.SectionStatus ?? SectionStatus.NotStarted,
            _ => SectionStatus.NotStarted,
        };

    // RA-903: queries raised before RA-698 set only one of the overseas sites and BES evidence
    // sections to Queried. The two are answered together, so either being Queried makes both
    // behave as Queried wherever editability is decided.
    public static bool IsOrsBesPairQueried(AccreditationApplicationModel application) =>
        application.OverseasSites?.SectionStatus == SectionStatus.Queried
        || application.BesEvidence?.SectionStatus == SectionStatus.Queried;

    public static SectionStatus GetEditabilitySectionStatus(
        AccreditationApplicationModel application,
        OperatorSection section
    ) =>
        section is OperatorSection.OverseasSites or OperatorSection.BesEvidence
        && IsOrsBesPairQueried(application)
            ? SectionStatus.Queried
            : GetSectionStatus(application, section);

    public static List<string> WithOrsBesPair(IReadOnlyList<string> sectionKeys)
    {
        var keys = new List<string>();
        foreach (var key in sectionKeys)
        {
            if (!keys.Contains(key))
                keys.Add(key);
            var partner = key switch
            {
                OverseasReprocessingSitesKey => BroadlyEquivalentStandardsKey,
                BroadlyEquivalentStandardsKey => OverseasReprocessingSitesKey,
                _ => null,
            };
            if (partner is not null && !keys.Contains(partner))
                keys.Add(partner);
        }
        return keys;
    }

    public static void SetSectionStatus(
        AccreditationApplicationModel application,
        OperatorSection section,
        SectionStatus status
    )
    {
        switch (section)
        {
            case OperatorSection.Prns:
                application.Prns.SectionStatus = status;
                break;
            case OperatorSection.BusinessPlan:
                application.BusinessPlan.SectionStatus = status;
                break;
            case OperatorSection.SamplingPlan:
                application.SamplingPlan.SectionStatus = status;
                break;
            case OperatorSection.OverseasSites:
                application.OverseasSites ??= new AccreditationApplicationOverseasSites();
                application.OverseasSites.SectionStatus = status;
                break;
            case OperatorSection.BesEvidence:
                application.BesEvidence ??= new AccreditationApplicationBesEvidence();
                application.BesEvidence.SectionStatus = status;
                break;
        }
    }

    // What the section's status would naturally compute to right now, ignoring any Queried
    // override — used by the resubmit endpoint to reset sections the operator never touched
    // back to a real value instead of leaving them stuck at Queried. Mirrors the same
    // computations each Patch endpoint already applies (SectionStatusService for Prns/
    // BusinessPlan/SamplingPlan, the inline Any(Selected) check for OverseasSites). BesEvidence
    // mirrors the same completeness rule PatchBesEvidenceSection already enforces via
    // SectionStatusService.IsBesEvidenceComplete, so resubmit/withdraw agree with manual-patch on
    // when BES is "done" instead of always forcing NotStarted regardless of real evidence state
    // (RA-583).
    public static SectionStatus ComputeCurrentStatus(
        AccreditationApplicationModel application,
        OperatorSection section
    ) =>
        section switch
        {
            OperatorSection.Prns => SectionStatusService.ComputePrns(application.Prns),
            OperatorSection.BusinessPlan => SectionStatusService.ComputeBusinessPlan(
                application.BusinessPlan
            ),
            OperatorSection.SamplingPlan => SectionStatusService.ComputeSamplingPlan(
                application.SamplingPlan
            ),
            OperatorSection.OverseasSites => (application.OverseasSites?.Sites ?? []).Any(s =>
                s.Selected
            )
                ? SectionStatus.Completed
                : SectionStatus.NotStarted,
            OperatorSection.BesEvidence => SectionStatusService.IsBesEvidenceComplete(
                application.OverseasSites
            )
                ? SectionStatus.Completed
                : SectionStatus.InProgress,
            _ => SectionStatus.NotStarted,
        };

    // Appends a version snapshot of the section's current values — called on Submit (version 1,
    // all 5 sections) and on each resubmit-after-query (the resubmitted sections only). The Case
    // Management service's "latest data" need is served by the resubmit push itself; nothing
    // else reads Versions back.
    public static void SnapshotSection(
        AccreditationApplicationModel application,
        OperatorSection section,
        DateTime versionedAt
    )
    {
        switch (section)
        {
            case OperatorSection.Prns:
                application.Prns.Versions.Add(
                    new PrnsSnapshot
                    {
                        PlannedTonnageBand = application.Prns.PlannedTonnageBand,
                        Authorisers = [.. application.Prns.Authorisers],
                        VersionedAt = versionedAt,
                    }
                );
                break;
            case OperatorSection.BusinessPlan:
                var bp = application.BusinessPlan;
                bp.Versions.Add(
                    new BusinessPlanSnapshot
                    {
                        NewInfrastructurePercent = bp.NewInfrastructurePercent,
                        PriceSupportPercent = bp.PriceSupportPercent,
                        BusinessCollectionsPercent = bp.BusinessCollectionsPercent,
                        CommunicationsPercent = bp.CommunicationsPercent,
                        NewMarketsPercent = bp.NewMarketsPercent,
                        NewUsesPercent = bp.NewUsesPercent,
                        OtherPercent = bp.OtherPercent,
                        NewInfrastructureDetail = bp.NewInfrastructureDetail,
                        PriceSupportDetail = bp.PriceSupportDetail,
                        BusinessCollectionsDetail = bp.BusinessCollectionsDetail,
                        CommunicationsDetail = bp.CommunicationsDetail,
                        NewMarketsDetail = bp.NewMarketsDetail,
                        NewUsesDetail = bp.NewUsesDetail,
                        OtherDetail = bp.OtherDetail,
                        VersionedAt = versionedAt,
                    }
                );
                break;
            case OperatorSection.SamplingPlan:
                application.SamplingPlan.Versions.Add(
                    new SamplingPlanSnapshot
                    {
                        Files = [.. application.SamplingPlan.Files],
                        VersionedAt = versionedAt,
                    }
                );
                break;
            case OperatorSection.OverseasSites:
                application.OverseasSites ??= new AccreditationApplicationOverseasSites();
                application.OverseasSites.Versions.Add(
                    new OverseasSitesSnapshot
                    {
                        Sites = [.. application.OverseasSites.Sites],
                        VersionedAt = versionedAt,
                    }
                );
                break;
            case OperatorSection.BesEvidence:
                application.BesEvidence ??= new AccreditationApplicationBesEvidence();
                application.BesEvidence.Versions.Add(
                    new BesEvidenceSnapshot { VersionedAt = versionedAt }
                );
                break;
        }
    }

    // RA-884 AC20: puts a queried section's content back to what was last sent to the Case Management
    // service, its newest snapshot (Submit and each resubmit snapshot exactly what they send), dropping
    // the operator's unsent changes when a determination closes the query. False, with nothing changed,
    // when there is no copy to go back to:
    // - an application submitted before snapshots were kept;
    // - BES evidence resubmitted on its own after the newest copy of the sites. BES evidence is sent as
    //   the sites' evidence, but BesEvidenceSnapshot holds no content, so what was sent then is not known.
    // The overseas sites' copy also holds their BES evidence; while that is out of date (as above) each
    // site keeps the evidence it has. A site's domain model FK is server-owned and kept from the live site.
    public static bool RestoreLastSent(AccreditationApplicationModel application, OperatorSection section)
    {
        switch (section)
        {
            case OperatorSection.Prns:
                if (Newest(application.Prns.Versions, v => v.VersionedAt) is not { } prns)
                    return false;
                application.Prns.PlannedTonnageBand = prns.PlannedTonnageBand;
                application.Prns.Authorisers = [.. prns.Authorisers.Select(Copy)];
                return true;
            case OperatorSection.BusinessPlan:
                if (Newest(application.BusinessPlan.Versions, v => v.VersionedAt) is not { } plan)
                    return false;
                RestoreBusinessPlan(application.BusinessPlan, plan);
                return true;
            case OperatorSection.SamplingPlan:
                if (Newest(application.SamplingPlan.Versions, v => v.VersionedAt) is not { } sampling)
                    return false;
                application.SamplingPlan.Files = [.. sampling.Files.Select(Copy)];
                return true;
            case OperatorSection.OverseasSites:
                return RestoreOverseasSites(application);
            case OperatorSection.BesEvidence:
                return RestoreBesEvidence(application);
            default:
                return false;
        }
    }

    private static void RestoreBusinessPlan(
        AccreditationApplicationBusinessPlan bp,
        BusinessPlanSnapshot sent
    )
    {
        bp.NewInfrastructurePercent = sent.NewInfrastructurePercent;
        bp.PriceSupportPercent = sent.PriceSupportPercent;
        bp.BusinessCollectionsPercent = sent.BusinessCollectionsPercent;
        bp.CommunicationsPercent = sent.CommunicationsPercent;
        bp.NewMarketsPercent = sent.NewMarketsPercent;
        bp.NewUsesPercent = sent.NewUsesPercent;
        bp.OtherPercent = sent.OtherPercent;
        bp.NewInfrastructureDetail = sent.NewInfrastructureDetail;
        bp.PriceSupportDetail = sent.PriceSupportDetail;
        bp.BusinessCollectionsDetail = sent.BusinessCollectionsDetail;
        bp.CommunicationsDetail = sent.CommunicationsDetail;
        bp.NewMarketsDetail = sent.NewMarketsDetail;
        bp.NewUsesDetail = sent.NewUsesDetail;
        bp.OtherDetail = sent.OtherDetail;
    }

    private static bool RestoreOverseasSites(AccreditationApplicationModel application)
    {
        if (
            application.OverseasSites is not { } overseasSites
            || Newest(overseasSites.Versions, v => v.VersionedAt) is not { } sent
        )
            return false;

        var besEvidenceCurrent = SitesCopyHoldsSentBesEvidence(application, sent);
        var live = SitesById(overseasSites.Sites);
        var restored = sent.Sites.Select(Copy).ToList();
        foreach (var site in restored)
        {
            if (!live.TryGetValue(site.SiteId, out var liveSite))
                continue;
            site.OverseasSiteEntityId = liveSite.OverseasSiteEntityId ?? site.OverseasSiteEntityId;
            if (!besEvidenceCurrent)
                site.BesEvidence = liveSite.BesEvidence;
        }
        overseasSites.Sites = restored;
        return true;
    }

    private static bool RestoreBesEvidence(AccreditationApplicationModel application)
    {
        if (
            application.OverseasSites is not { } overseasSites
            || Newest(overseasSites.Versions, v => v.VersionedAt) is not { } sent
            || !SitesCopyHoldsSentBesEvidence(application, sent)
        )
            return false;

        var sentSites = SitesById(sent.Sites);
        foreach (var site in overseasSites.Sites)
        {
            if (sentSites.TryGetValue(site.SiteId, out var sentSite))
                site.BesEvidence = sentSite.BesEvidence is null ? null : Copy(sentSite.BesEvidence);
        }
        return true;
    }

    // The sites' copy holds the BES evidence last sent unless BES evidence was resubmitted after it.
    private static bool SitesCopyHoldsSentBesEvidence(
        AccreditationApplicationModel application,
        OverseasSitesSnapshot sitesCopy
    ) =>
        Newest(application.BesEvidence?.Versions ?? [], v => v.VersionedAt) is not { } bes
        || bes.VersionedAt <= sitesCopy.VersionedAt;

    // By SiteId, the first of any repeated id.
    private static Dictionary<int, OverseasSiteModel> SitesById(IEnumerable<OverseasSiteModel> sites) =>
        sites.GroupBy(s => s.SiteId).ToDictionary(g => g.Key, g => g.First());

    private static T? Newest<T>(IEnumerable<T> versions, Func<T, DateTime> versionedAt)
        where T : class => versions.MaxBy(versionedAt);

    // A deep copy, so the restored content never shares an instance with the snapshot it came from.
    private static T Copy<T>(T value) =>
        BsonSerializer.Deserialize<T>(value.ToBsonDocument());

    // RA-519: UpdateDefinition-returning counterpart to SetSectionStatus, for callers migrating
    // off the whole-document-replace UpdateAsync onto the targeted UpdateFieldsAsync (Resubmit,
    // Withdraw - see AccreditationApplicationEndpoints). A dotted-path Set requires the parent
    // subdocument to already exist in Mongo, so OverseasSites/BesEvidence - both nullable,
    // lazily-created subdocuments - fall back to setting the whole subdocument when
    // `application.OverseasSites`/`BesEvidence` is still null at the time this is called (mirrors
    // the `??=` SetSectionStatus does above). Because the overseas sites and BES evidence
    // sections are answered as a pair (RA-903), a null one can be resubmitted alongside its
    // Queried partner; Resubmit uses BuildSnapshotAndStatusUpdate for that case, because this
    // branch and BuildSnapshotUpdate's equivalent branch would otherwise both Set the same field.
    public static UpdateDefinition<AccreditationApplicationModel> BuildSectionStatusUpdate(
        AccreditationApplicationModel application,
        OperatorSection section,
        SectionStatus status
    )
    {
        var update = Builders<AccreditationApplicationModel>.Update;
        return section switch
        {
            OperatorSection.Prns => update.Set(a => a.Prns.SectionStatus, status),
            OperatorSection.BusinessPlan => update.Set(a => a.BusinessPlan.SectionStatus, status),
            OperatorSection.SamplingPlan => update.Set(a => a.SamplingPlan.SectionStatus, status),
            OperatorSection.OverseasSites => application.OverseasSites is null
                ? update.Set(
                    a => a.OverseasSites,
                    new AccreditationApplicationOverseasSites { SectionStatus = status }
                )
                : update.Set(a => a.OverseasSites!.SectionStatus, status),
            OperatorSection.BesEvidence => application.BesEvidence is null
                ? update.Set(
                    a => a.BesEvidence,
                    new AccreditationApplicationBesEvidence { SectionStatus = status }
                )
                : update.Set(a => a.BesEvidence!.SectionStatus, status),
            _ => update.Combine(),
        };
    }

    // RA-519: UpdateDefinition-returning counterpart to SnapshotSection, for the same
    // UpdateFieldsAsync migration described on BuildSectionStatusUpdate above - field-for-field
    // mirror of SnapshotSection's switch, appending (Push) the same snapshot shape instead of
    // mutating the in-memory list. Same null-subdocument fallback for OverseasSites/BesEvidence:
    // a dotted-path Push also requires the parent to already exist, so a still-null subdocument
    // gets Set wholesale with a single-entry Versions list instead.
    // RA-884 D3: `sent`, when given, is the copy Case Management was actually sent - the snapshot
    // holds its content, while `application` (the document as it stands now) still decides the
    // null-subdocument fallback, so an edit made after sending is neither snapshotted nor overwritten.
    public static UpdateDefinition<AccreditationApplicationModel> BuildSnapshotUpdate(
        AccreditationApplicationModel application,
        OperatorSection section,
        DateTime versionedAt,
        AccreditationApplicationModel? sent = null
    )
    {
        var content = sent ?? application;
        var update = Builders<AccreditationApplicationModel>.Update;
        switch (section)
        {
            case OperatorSection.Prns:
                var prnsSnapshot = new PrnsSnapshot
                {
                    PlannedTonnageBand = content.Prns.PlannedTonnageBand,
                    Authorisers = [.. content.Prns.Authorisers],
                    VersionedAt = versionedAt,
                };
                return update.Push(a => a.Prns.Versions, prnsSnapshot);
            case OperatorSection.BusinessPlan:
                var bp = content.BusinessPlan;
                var businessPlanSnapshot = new BusinessPlanSnapshot
                {
                    NewInfrastructurePercent = bp.NewInfrastructurePercent,
                    PriceSupportPercent = bp.PriceSupportPercent,
                    BusinessCollectionsPercent = bp.BusinessCollectionsPercent,
                    CommunicationsPercent = bp.CommunicationsPercent,
                    NewMarketsPercent = bp.NewMarketsPercent,
                    NewUsesPercent = bp.NewUsesPercent,
                    OtherPercent = bp.OtherPercent,
                    NewInfrastructureDetail = bp.NewInfrastructureDetail,
                    PriceSupportDetail = bp.PriceSupportDetail,
                    BusinessCollectionsDetail = bp.BusinessCollectionsDetail,
                    CommunicationsDetail = bp.CommunicationsDetail,
                    NewMarketsDetail = bp.NewMarketsDetail,
                    NewUsesDetail = bp.NewUsesDetail,
                    OtherDetail = bp.OtherDetail,
                    VersionedAt = versionedAt,
                };
                return update.Push(a => a.BusinessPlan.Versions, businessPlanSnapshot);
            case OperatorSection.SamplingPlan:
                var samplingPlanSnapshot = new SamplingPlanSnapshot
                {
                    Files = [.. content.SamplingPlan.Files],
                    VersionedAt = versionedAt,
                };
                return update.Push(a => a.SamplingPlan.Versions, samplingPlanSnapshot);
            case OperatorSection.OverseasSites:
                var overseasSitesSnapshot = new OverseasSitesSnapshot
                {
                    Sites = [.. content.OverseasSites?.Sites ?? []],
                    VersionedAt = versionedAt,
                };
                return application.OverseasSites is null
                    ? update.Set(
                        a => a.OverseasSites,
                        new AccreditationApplicationOverseasSites
                        {
                            Versions = [overseasSitesSnapshot],
                        }
                    )
                    : update.Push(a => a.OverseasSites!.Versions, overseasSitesSnapshot);
            case OperatorSection.BesEvidence:
                var besEvidenceSnapshot = new BesEvidenceSnapshot { VersionedAt = versionedAt };
                return application.BesEvidence is null
                    ? update.Set(
                        a => a.BesEvidence,
                        new AccreditationApplicationBesEvidence
                        {
                            Versions = [besEvidenceSnapshot],
                        }
                    )
                    : update.Push(a => a.BesEvidence!.Versions, besEvidenceSnapshot);
            default:
                return update.Combine();
        }
    }

    public static UpdateDefinition<AccreditationApplicationModel> BuildSnapshotAndStatusUpdate(
        AccreditationApplicationModel application,
        OperatorSection section,
        DateTime versionedAt,
        SectionStatus status,
        AccreditationApplicationModel? sent = null
    )
    {
        var update = Builders<AccreditationApplicationModel>.Update;
        switch (section)
        {
            case OperatorSection.OverseasSites when application.OverseasSites is null:
                return update.Set(
                    a => a.OverseasSites,
                    new AccreditationApplicationOverseasSites
                    {
                        SectionStatus = status,
                        Versions = [new OverseasSitesSnapshot { VersionedAt = versionedAt }],
                    }
                );
            case OperatorSection.BesEvidence when application.BesEvidence is null:
                return update.Set(
                    a => a.BesEvidence,
                    new AccreditationApplicationBesEvidence
                    {
                        SectionStatus = status,
                        Versions = [new BesEvidenceSnapshot { VersionedAt = versionedAt }],
                    }
                );
            default:
                return update.Combine(
                    BuildSnapshotUpdate(application, section, versionedAt, sent),
                    BuildSectionStatusUpdate(application, section, status)
                );
        }
    }

    // RA-311 introduced the Queried restriction; RA-481 extends the same rule to every other
    // "locked" status an application can be in once it's been submitted: Submitted, DulyMade,
    // Updated and AwaitingDecision. Across all of these locked statuses (Queried included), only
    // the section the Case Management service actually queried (SectionStatus.Queried) may still
    // be edited — every other section is read-only until the Case Management service raises a
    // query against it or resolves the application.
    // Saved/Started are unaffected and stay fully editable throughout. Approved/Rejected/Withdrawn
    // no longer reach this check at all: AccreditationApplicationEndpoints.RejectIfTerminal
    // rejects writes to those three statuses up front (RA-415, closing the RA-311 §9 follow-up),
    // so this method only ever sees a non-terminal status.
    private static readonly IReadOnlySet<ApplicationStatus> LockedStatuses =
        new HashSet<ApplicationStatus>
        {
            ApplicationStatus.Queried,
            ApplicationStatus.Submitted,
            ApplicationStatus.DulyMade,
            ApplicationStatus.Updated,
            ApplicationStatus.AwaitingDecision,
        };

    public static bool IsSectionEditable(ApplicationStatus appStatus, SectionStatus sectionStatus) =>
        !LockedStatuses.Contains(appStatus) || sectionStatus == SectionStatus.Queried;

    // Endpoints should use this rather than passing a section's own status, so the RA-903 pair
    // rule is applied in one place.
    public static bool IsSectionEditable(
        AccreditationApplicationModel application,
        OperatorSection section
    ) =>
        IsSectionEditable(
            application.ApplicationStatus,
            GetEditabilitySectionStatus(application, section)
        );
}
