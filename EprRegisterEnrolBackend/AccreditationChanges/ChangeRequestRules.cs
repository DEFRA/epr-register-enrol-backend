using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Utils;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-492 rules for an add-overseas-site change request: which ORS fields are locked, what is
/// still missing (AC02), whether BES evidence is needed, and the charge (AC03/AC04). RA-682: the rules every item
/// shares (charging, submission grouping, the view); an update item's own are in <see cref="UpdateOverseasSiteRules"/>.
/// </summary>
public static class ChangeRequestRules
{
    /// <summary>RA-682: the key an update with nothing changed is reported under.</summary>
    public const string Changes = "changes";

    /// <summary>RA-682: the key an update is reported under when its ORS is no longer accredited.</summary>
    public const string Site = "site";

    public const string Country = "country";
    public const string Coordinates = "coordinates";
    public const string OperationCodes = "operationCodes";
    public const string ConditionsOfExport = "conditionsOfExport";
    public const string BesEvidence = "besEvidence";

    // RA-667: as the application journey, which re-accreditation requires.
    public const string BaselCodes = QueriedItemRules.BaselCodes;
    public const string RejectedLoadsArrangements = QueriedItemRules.RejectedLoadsArrangements;
    public const int MaxBaselCodes = 3;

    public static readonly IReadOnlyDictionary<string, string> MissingFieldMessages =
        new Dictionary<string, string>(NewOverseasSiteRules.MissingFieldMessages)
        {
            [Country] = "Enter the country of the overseas reprocessing site.",
            [Coordinates] = "Enter the coordinates of the overseas reprocessing site.",
            [OperationCodes] = "Select the recycling operation (R code) for the overseas reprocessing site.",
            [BaselCodes] = "Enter the Basel Convention or OECD code for the overseas reprocessing site.",
            [RejectedLoadsArrangements] =
                "Describe the arrangements for loads rejected by the overseas reprocessing site or returned to the UK.",
            [ConditionsOfExport] = "Confirm whether the conditions of export are met.",
            [BesEvidence] = "Upload evidence of broadly equivalent standards for the overseas reprocessing site.",
            [Changes] = "Change at least one detail of the overseas reprocessing site, or remove it from the request.",
            [Site] =
                "This overseas reprocessing site is no longer approved, so its details can't be changed. "
                + "Remove it from the request.",
            [WithdrawOverseasSiteRules.NotApproved] = WithdrawOverseasSiteRules.NotApprovedMessage,
        };

    /// <summary>
    /// The site's status on the accreditation, partitioned as RA-425's Manage overseas sites page does: selected is
    /// Approved; otherwise an existing site is Registered. Null for a site added on a reaccreditation application
    /// and never registered (<see cref="OverseasSiteModel.IsNewSite"/>), which is neither and cannot be added.
    /// RA-739: also null for an unselected site without an ORS id (pre-RA-507 data), since Case Management
    /// needs every added site's ORS id, as the registration-only view leaves out an ORS without one.
    /// </summary>
    public static SiteAccreditationStatus? AccreditationStatus(OverseasSiteModel site) =>
        site switch
        {
            { Selected: true } => SiteAccreditationStatus.Approved,
            { IsNewSite: true } => null,
            _ when string.IsNullOrWhiteSpace(site.OrsId) => null,
            _ => SiteAccreditationStatus.Registered,
        };

    /// <summary>
    /// The fields the ticket locks once the ORS holds a value for them (RA-667: and its Basel/OECD codes and
    /// rejected-loads arrangements); a field the ORS lacks is required and may be supplied on the request instead.
    /// </summary>
    public static List<string> LockedFields(OverseasSiteModel? site)
    {
        var locked = new List<string>();
        // RA-676 Q9: a withdrawn ORS is added again through the normal journey with its old answers pre-filled and
        // editable, so nothing is locked.
        if (site is null || IsWithdrawn(site))
            return locked;
        if (!string.IsNullOrWhiteSpace(site.Country))
            locked.Add(Country);
        if (!string.IsNullOrWhiteSpace(site.Coordinates))
            locked.Add(Coordinates);
        if (site.OperationCodes is { Count: > 0 })
            locked.Add(OperationCodes);
        if (HeldBaselCodes(site).Count > 0)
            locked.Add(BaselCodes);
        if (!string.IsNullOrWhiteSpace(site.RepatriatedLoads))
            locked.Add(RejectedLoadsArrangements);
        if (site.ConditionsOfExport is not null)
            locked.Add(ConditionsOfExport);
        return locked;
    }

    /// <summary>RA-667: the Basel/OECD codes the ORS holds, in order (its Code1-3 that are given).</summary>
    public static List<string> HeldBaselCodes(OverseasSiteModel? site) =>
        BaselOecdCodes.FromSlots(site?.Code1, site?.Code2, site?.Code3);

    /// <summary>
    /// RA-676: an ORS withdrawn from the accreditation: no longer selected, with the date it was withdrawn. It keeps its
    /// answers, which are offered again, and editable, when it is added back.
    /// </summary>
    public static bool IsWithdrawn(OverseasSiteModel site) =>
        DomainModel.Migration.LegacyApplicationMapper.IsWithdrawn(site);

    // The ORS's own value wins once it holds one (it is locked), else the request's answer; a withdrawn ORS's own value
    // is only the default for an answer the operator hasn't given.
    private static T Resolve<T>(bool withdrawn, T held, bool holds, T answered)
    {
        if (withdrawn)
            return answered ?? held;
        return holds ? held : answered;
    }

    public static ChangeRequestSiteAnswers Effective(
        OverseasSiteModel? site,
        ChangeRequestSiteAnswers answers
    )
    {
        // A withdrawn ORS's own values are only defaults for the four fields below: what the operator answers wins.
        var withdrawn = site is not null && IsWithdrawn(site);
        return new()
        {
            Country = Resolve(withdrawn, site?.Country, !string.IsNullOrWhiteSpace(site?.Country), answers.Country),
            Coordinates = Resolve(
                withdrawn,
                site?.Coordinates,
                !string.IsNullOrWhiteSpace(site?.Coordinates),
                answers.Coordinates
            ),
            OperationCodes = Resolve(
                withdrawn,
                site?.OperationCodes,
                site?.OperationCodes is { Count: > 0 },
                answers.OperationCodes
            ),
            ConditionsOfExport = Resolve(
                withdrawn,
                site?.ConditionsOfExport,
                site?.ConditionsOfExport is not null,
                answers.ConditionsOfExport
            ),
            BaselCodes = BaselCodesOf(withdrawn, site, answers),
            // RA-698: the operator's changes win over the ORS's own values.
            SiteName = answers.SiteName ?? site?.SiteName,
            AddressLine1 = answers.AddressLine1 ?? site?.AddressLine1,
            AddressLine2 = answers.AddressLine2 ?? site?.AddressLine2,
            TownOrCity = answers.TownOrCity ?? site?.TownOrCity,
            StateOrRegion = answers.StateOrRegion,
            Postcode = answers.Postcode,
            ContactName = answers.ContactName ?? site?.ContactName,
            ContactEmail = answers.ContactEmail ?? site?.ContactEmail,
            ContactPhone = answers.ContactPhone ?? site?.ContactPhone,
            // RA-667: also an add's answer, which it can give only when the ORS holds none (locked).
            RejectedLoadsArrangements = answers.RejectedLoadsArrangements ?? site?.RepatriatedLoads,
            InterimSites = answers.InterimSites,
        };
    }

    // RA-667: locked like the four fields above once the ORS holds a code. Null when neither has any.
    private static List<string>? BaselCodesOf(bool withdrawn, OverseasSiteModel? site, ChangeRequestSiteAnswers answers)
    {
        var held = HeldBaselCodes(site);
        return Resolve(withdrawn, held.Count > 0 ? held : null, held.Count > 0, answers.BaselCodes);
    }

    public static List<string> SuppliedFields(ChangeRequestSiteAnswers answers)
    {
        var supplied = new List<string>();
        if (answers.Country is not null)
            supplied.Add(Country);
        if (answers.Coordinates is not null)
            supplied.Add(Coordinates);
        if (answers.OperationCodes is not null)
            supplied.Add(OperationCodes);
        if (answers.BaselCodes is not null)
            supplied.Add(BaselCodes);
        if (answers.RejectedLoadsArrangements is not null)
            supplied.Add(RejectedLoadsArrangements);
        if (answers.ConditionsOfExport is not null)
            supplied.Add(ConditionsOfExport);
        return supplied;
    }

    /// <summary>
    /// 3bb.13: what the operator supplied on the item, as Case Management marks it: the answers above, and
    /// <see cref="BesEvidence"/> when the operator uploaded evidence on the request (sent as the site's BES evidence).
    /// </summary>
    public static List<string> SuppliedFields(ChangeRequestSite requestSite)
    {
        var supplied = SuppliedFields(requestSite.Answers);
        if (requestSite.BesEvidence is { BesEvidenceUploads.Count: > 0 })
            supplied.Add(BesEvidence);
        return supplied;
    }

    /// <summary>
    /// Same rule as the application's BES section (SectionStatusService.IsBesEvidenceComplete):
    /// evidence is needed for a site outside the EU and OECD unless conditions of export are met. RA-667: they can
    /// only be met for a material they apply to (<see cref="ConditionsOfExportRule"/>).
    /// </summary>
    public static bool IsBesEvidenceRequired(
        OverseasSiteModel? site,
        ChangeRequestSiteAnswers effective,
        MaterialType material
    ) =>
        site is not null
        && !IsInEuOrOecd(site, effective)
        && !ConditionsOfExportRule.IsMet(material, effective.ConditionsOfExport);

    // RA-676: a withdrawn ORS added again may change its country, and the grant then reclassifies it, so the rule
    // classifies the country the request will leave it in. A country that is the ORS's own keeps its stored flags.
    private static bool IsInEuOrOecd(OverseasSiteModel site, ChangeRequestSiteAnswers effective) =>
        string.IsNullOrWhiteSpace(effective.Country)
        || string.Equals(effective.Country, site.Country, StringComparison.OrdinalIgnoreCase)
            ? site.IsEu || site.IsOecd
            : EprRegisterEnrolBackend.Utils.CountryClassifications.IsEu(effective.Country)
                || EprRegisterEnrolBackend.Utils.CountryClassifications.IsOecd(effective.Country);

    public static bool HasCleanBesEvidence(BesEvidenceModel? evidence)
    {
        var uploads = evidence?.BesEvidenceUploads ?? [];
        return uploads.Count > 0 && uploads.All(u => u.ScanStatus == "Clean");
    }

    /// <summary>
    /// 3bb.38: the BES evidence the site would hold once the item is granted: the site's own files on the
    /// accreditation application, then the request's that it does not already hold (as <c>ChangeRequestGrant</c>
    /// adds them). The request's upload applies the application's per-site file cap to this.
    /// </summary>
    public static BesEvidenceModel GrantedBesEvidence(OverseasSiteModel? site, BesEvidenceModel? requested)
    {
        var held = site?.BesEvidence?.BesEvidenceUploads ?? [];
        var heldIds = held.Select(f => f.FileId).ToHashSet();
        return new BesEvidenceModel
        {
            BesEvidenceUploads =
            [
                .. held,
                .. (requested?.BesEvidenceUploads ?? []).Where(f => !heldIds.Contains(f.FileId)),
            ],
        };
    }

    /// <summary>
    /// RA-682 AC05: whether an item is charged. Only adding an ORS to the accreditation is: a registered ORS (RA-492)
    /// or, RA-667, a new ORS the operator adds to it (selected, a "New approved ORS"). A new registered ORS is free.
    /// The charge, the payment reference and what Case Management is sent all follow this one rule. RA-497: a tonnage
    /// band upgrade is always charged.
    /// </summary>
    public static bool IsChargeable(ChangeRequestItem item) =>
        item.ChangeType
            is AccreditationChangeRequest.AddOverseasSiteChangeType
                or AccreditationChangeRequest.UpgradeTonnageBandChangeType
        || item is ChangeRequestSite { IsNewSite: true, Selected: true };

    /// <summary>RA-682 AC05: how many of the request's items are charged.</summary>
    public static int ChargeableSites(AccreditationChangeRequest request) => request.Sites.Count(IsChargeable);

    /// <summary>
    /// RA-767: the type of a submission holding these sites. Any add of a registered ORS to the accreditation makes it
    /// an add-ORS submission. Otherwise, RA-659: only new ORSs is a new-ORS submission, RA-667: whether or not any is
    /// to be approved; RA-676: only withdrawals is a withdrawal; any other mix of updates, withdrawals and new ORSs is
    /// an update. Each site names its own type and carries its own charge, so the submission's type decides neither.
    /// </summary>
    public static string SitesChangeType(IReadOnlyCollection<ChangeRequestSite> sites)
    {
        if (sites.Any(s => s.Kind == SiteChangeKind.AddToAccreditation))
            return AccreditationChangeRequest.AddOverseasSiteChangeType;
        if (sites.Count > 0 && sites.All(s => s.IsNewSite))
            return AccreditationChangeRequest.AddNewOverseasSiteChangeType;
        return sites.All(s => s.IsWithdrawal)
            ? AccreditationChangeRequest.WithdrawOverseasSiteChangeType
            : AccreditationChangeRequest.UpdateOverseasSiteChangeType;
    }

    /// <summary>
    /// The required details the item does not have yet. RA-667 po9.19: <paramref name="accreditationQuestionApplies"/>
    /// says the registration has a current-year approved accreditation, so a new ORS must say whether it joins it.
    /// </summary>
    public static List<string> MissingFields(
        OverseasSiteModel? site,
        ChangeRequestSite requestSite,
        MaterialType material,
        bool accreditationQuestionApplies = false
    ) =>
        requestSite.Kind switch
        {
            SiteChangeKind.Update => UpdateOverseasSiteRules.MissingFields(site, requestSite, material),
            SiteChangeKind.NewSite => NewOverseasSiteRules.MissingFields(
                requestSite,
                material,
                accreditationQuestionApplies
            ),
            SiteChangeKind.Withdrawal => WithdrawOverseasSiteRules.MissingFields(site),
            _ => AddToAccreditationMissingFields(site, requestSite, material),
        };

    private static List<string> AddToAccreditationMissingFields(
        OverseasSiteModel? site,
        ChangeRequestSite requestSite,
        MaterialType material
    )
    {
        var effective = Effective(site, requestSite.Answers);
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(effective.Country))
            missing.Add(Country);
        if (string.IsNullOrWhiteSpace(effective.Coordinates))
            missing.Add(Coordinates);
        if (effective.OperationCodes is not { Count: > 0 })
            missing.Add(OperationCodes);
        // RA-667: as re-accreditation requires.
        if (effective.BaselCodes is not { Count: > 0 })
            missing.Add(BaselCodes);
        if (string.IsNullOrWhiteSpace(effective.RejectedLoadsArrangements))
            missing.Add(RejectedLoadsArrangements);
        // RA-667: only asked of steel and aluminium.
        if (ConditionsOfExportRule.AppliesTo(material) && effective.ConditionsOfExport is null)
            missing.Add(ConditionsOfExport);
        if (IsBesEvidenceRequired(site, effective, material) && !HasCleanBesEvidence(requestSite.BesEvidence))
            missing.Add(BesEvidence);
        return missing;
    }

    /// <summary>
    /// RA-717: the charge per overseas site added, from <see cref="InYearChargesConfig"/> at startup; the long-standing
    /// £328 until then (and in tests).
    /// </summary>
    public static int OverseasSiteChargePence { get; set; } = AccreditationChargeCalculator.OverseasSiteFeePencePerSite;

    public static ChargeView Charge(int chargeableSites) =>
        new(chargeableSites, OverseasSiteChargePence, OverseasSiteChargePence * chargeableSites);

    /// <summary>
    /// The request's charge: as stored when it was submitted, so a later price change never alters what an operator
    /// was asked to pay; worked out at today's price while it is a draft.
    /// </summary>
    public static ChargeView ChargeFor(AccreditationChangeRequest request)
    {
        // RA-497: a tonnage band upgrade request holds no sites; its charge is its one item's.
        if (request.TonnageBandUpgrade is { } upgrade)
            return new(0, 0, TonnageChargeOf(request, upgrade)?.TotalPence ?? 0);
        var stored = request.Sites.Where(s => IsChargeable(s) && s.ChargePence is not null).ToList();
        if (request.Status == ChangeRequestStatus.InProgress || stored.Count == 0)
            return Charge(ChargeableSites(request));
        var perSite = stored.Select(s => s.ChargePence!.Value).FirstOrDefault(p => p > 0);
        return new(stored.Count, perSite, stored.Sum(s => s.ChargePence!.Value));
    }

    /// <summary>
    /// RA-875: an item's own charge, as <see cref="ChargeFor"/> counts it: as stored when the request was submitted, at
    /// today's price while it is a draft (or if none was stored); 0 for an item that isn't charged.
    /// </summary>
    public static int ChargeOf(AccreditationChangeRequest request, ChangeRequestItem item)
    {
        if (!IsChargeable(item))
            return 0;
        // RA-497: a tonnage band upgrade costs its band fee difference plus the admin fee, not the per-site fee.
        if (item is TonnageBandUpgradeItem upgrade)
            return TonnageChargeOf(request, upgrade)?.TotalPence ?? 0;
        return request.Status != ChangeRequestStatus.InProgress && item.ChargePence is { } stored
            ? stored
            : OverseasSiteChargePence;
    }

    /// <summary>
    /// RA-497: a tonnage band upgrade's charge in its parts: as stored when the request was submitted (its total and
    /// admin fee), at today's fees while it is a draft. Null when it can't be worked out: a draft whose bands aren't an
    /// upgrade, or an item stored before RA-497 with no current band.
    /// </summary>
    public static TonnageUpgradeCharge? TonnageChargeOf(AccreditationChangeRequest request, TonnageBandUpgradeItem item)
    {
        if (request.Status != ChangeRequestStatus.InProgress && item.ChargePence is { } total)
        {
            var adminFee = item.AdminFeePence ?? TonnageUpgradeCharges.AdminFeePence;
            return new TonnageUpgradeCharge(total - adminFee, adminFee);
        }
        return item.FromBand is { } from && TonnageUpgradeCharges.IsUpgrade(from, item.RequestedBand)
            ? TonnageUpgradeCharges.Charge(from, item.RequestedBand)
            : null;
    }

    public static OverseasSiteModel? FindSite(AccreditationApplicationModel accreditation, int siteId) =>
        accreditation.OverseasSites?.Sites.FirstOrDefault(s => s.SiteId == siteId);

    /// <summary>
    /// RA-697: a registration-only item's SiteId is its ORS id's integer value, which need not be the
    /// accreditation's key for the same ORS, so the ORS id is the match whenever the item and the site both have one.
    /// </summary>
    public static bool IsForSite(ChangeRequestSite item, OverseasSiteModel site) =>
        item.OrsId is not null && site.OrsId is not null ? item.OrsId == site.OrsId : item.SiteId == site.SiteId;

    /// <summary>
    /// RA-698: the query on the item, and while it is open what the operator may change: the editable and locked
    /// fields, the BES files held before the query, and each interim site's effective values with its own
    /// editable and locked fields. Null for an item that was never queried. RA-935: an approved ORS's update may add the
    /// accreditation answers the ORS lacks (<see cref="QueriedItemRules.AddableOrsFields"/>).
    /// </summary>
    private static QueryDetailsView? QueryDetails(ChangeRequestSite item, OverseasSiteModel? site, MaterialType material)
    {
        if (item.Query is not { } query)
            return null;
        var open = item.Status == ChangeItemStatus.Queried;
        var addable = open ? QueriedItemRules.AddableOrsFields(item, site, material) : [];
        var interimSites = open
            ? QueriedItemRules
                .AnswerableInterimSites(item, site)
                .Select(answerable => new InterimSiteEditView(
                    answerable.Site.SiteId,
                    answerable.Site.SiteNumber,
                    answerable.Base.Country,
                    answerable.Base.OperationCodes,
                    InterimValues(
                        answerable.Base,
                        item.Answers.InterimSites.Find(a => a.SiteId == answerable.Site.SiteId)
                    ),
                    QueriedItemRules.EditableInterimFieldsFor(false),
                    QueriedItemRules.LockedInterimFieldsFor(false)
                ))
                // RA-667: then the interim sites the item adds, answered the same way.
                .Concat(
                    QueriedItemRules
                        .AddedInterimSites(item)
                        .Select(addition => new InterimSiteEditView(
                            null,
                            null,
                            addition.Proposed!.Country,
                            addition.Proposed.OperationCodes,
                            InterimValues(addition.Proposed, QueriedItemRules.AnswersFor(item.Answers, addition)),
                            QueriedItemRules.EditableInterimFieldsFor(addition.InQueryResponse),
                            QueriedItemRules.LockedInterimFieldsFor(addition.InQueryResponse),
                            addition.ChangeId,
                            addition.InQueryResponse
                        ))
                )
                .ToList()
            : [];
        // RA-856 AC02B: what the operator removed in this response, each with the id that undoes it.
        var removedInterimSites = open
            ? QueriedItemRules
                .ResponseRemovals(item)
                .Select(c => new RemovedInterimSiteView(
                    c.ChangeId,
                    c.InterimSiteId,
                    QueriedItemRules.InterimSiteNumber(site!, c.InterimSiteId),
                    c.Previous?.SiteName
                ))
                .Concat(
                    QueriedItemRules
                        .ResponseRemovedAdditions(item)
                        .Select(c => new RemovedInterimSiteView(c.ChangeId, null, null, c.Proposed?.SiteName))
                )
                .ToList()
            : [];
        return new QueryDetailsView(
            query.QueryNote,
            query.RaisedAt,
            query.QuerySubmissions,
            open ? QueriedItemRules.EditableOrsFieldsOf(item, addable) : [],
            open ? QueriedItemRules.LockedOrsFieldsOf(item, addable) : [],
            query.BesFileIdsAtQuery,
            interimSites,
            removedInterimSites
        );
    }

    // An interim site's editable values: the operator's answer over its own (or its proposed) value.
    private static Dictionary<string, string?> InterimValues(
        IInterimSiteFields interim,
        ChangeRequestInterimSiteAnswers? answers
    ) =>
        QueriedItemRules.InterimFields.ToDictionary(
            f => f.Key,
            f => (answers is null ? null : f.Get(answers)) ?? f.Base(interim)
        );

    /// <summary>
    /// RA-659: whether the item's ORS is approved (selected) or only registered, which its RA-681 label follows: a new
    /// ORS's own flag, an update's ORS's, and false for adding a registered ORS to an accreditation.
    /// </summary>
    public static bool Selected(ChangeRequestSite item, OverseasSiteModel? site) =>
        item.Selected ?? (item.IsUpdate && site?.Selected == true);

    /// <summary>
    /// Whether the item's site takes BES evidence: never for a withdrawal; RA-667: for a new ORS, by its own answers
    /// (<see cref="NewOverseasSiteRules.IsBesEvidenceRequired"/>); otherwise by its ORS's.
    /// </summary>
    public static bool BesEvidenceRequired(
        OverseasSiteModel? site,
        ChangeRequestSite item,
        ChangeRequestSiteAnswers effective,
        MaterialType material
    ) =>
        item.Kind switch
        {
            SiteChangeKind.Withdrawal => false,
            SiteChangeKind.NewSite => NewOverseasSiteRules.IsBesEvidenceRequired(item, material),
            _ => IsBesEvidenceRequired(site, effective, material),
        };

    /// <summary>
    /// RA-902: whether the item takes BES evidence files whether or not the rule requires them: an add to the
    /// accreditation, or a new ORS answered Yes. Optional where <see cref="BesEvidenceRequired"/> is false. An update
    /// (RA-682 AC02) and a withdrawal (RA-676) are unchanged.
    /// </summary>
    public static bool BesEvidenceOffered(ChangeRequestSite item) =>
        item.Kind == SiteChangeKind.AddToAccreditation || (item.Kind == SiteChangeKind.NewSite && item.Selected == true);

    public static ChangeRequestView ToView(
        AccreditationChangeRequest request,
        AccreditationApplicationModel accreditation
    ) => ToView(request, accreditation.OverseasSites?.Sites ?? []);

    /// <summary>
    /// RA-697: against a registration's sites, for a registration-only request. RA-667 po9.19: with
    /// <paramref name="accreditationQuestionApplies"/>, a new ORS that hasn't said whether it joins the registration's
    /// approved accreditation is incomplete.
    /// </summary>
    public static ChangeRequestView ToView(
        AccreditationChangeRequest request,
        IReadOnlyList<OverseasSiteModel> orsSites,
        bool accreditationQuestionApplies = false
    )
    {
        var sites = request
            .Sites.Select(requestSite =>
            {
                var site = orsSites.FirstOrDefault(s => IsForSite(requestSite, s));
                // RA-856: a queried update's effective values are the operator's answers over what the update proposes.
                var effective = Effective(
                    requestSite.Query is null ? site : QueriedItemRules.BaseSite(requestSite, site),
                    requestSite.Answers
                );
                var missing = MissingFields(site, requestSite, request.MaterialType, accreditationQuestionApplies);
                var besRequired = BesEvidenceRequired(site, requestSite, effective, request.MaterialType);
                return new ChangeRequestSiteView(
                    requestSite.SiteId,
                    requestSite.OrsId,
                    requestSite.SiteName,
                    requestSite.Answers,
                    effective,
                    // RA-682 AC02: an update never needs new BES evidence, though it may add some.
                    !requestSite.IsUpdate && besRequired,
                    requestSite.BesEvidence,
                    missing,
                    missing.Count == 0,
                    requestSite.ItemId,
                    requestSite.ChangeType,
                    requestSite.Status,
                    requestSite.ValidFrom,
                    requestSite.WithdrawnAt,
                    requestSite.CaseManagementReference,
                    requestSite.Previous,
                    requestSite.Proposed,
                    requestSite.InterimSiteChanges,
                    besRequired && !request.IsFixed(requestSite),
                    QueryDetails(requestSite, site, request.MaterialType),
                    request.AccreditationApplicationIdOf(requestSite),
                    Selected(requestSite, site),
                    NewOverseasSiteRules.IsAnswered(requestSite),
                    requestSite.ValidTo,
                    ChargeOf(request, requestSite),
                    BesEvidenceOffered(requestSite) && !request.IsFixed(requestSite)
                );
            })
            .ToList();

        return new ChangeRequestView(
            request.RequestId,
            request.Status,
            request.CreatedAt,
            request.UpdatedAt,
            request.SubmittedAt,
            request.SubmittedBy,
            sites,
            sites.Count > 0 && sites.All(s => s.IsComplete),
            ChargeFor(request),
            request.TonnageBandUpgrade is { } tonnage ? TonnageBandUpgradeView.From(request, tonnage) : null,
            request.SubmissionReference
        );
    }
}

public sealed record ChargeView(int ChargeableSites, int ChargePerSitePence, int TotalPence);

public sealed record ChangeRequestSiteView(
    int SiteId,
    string? OrsId,
    string SiteName,
    ChangeRequestSiteAnswers Answers,
    ChangeRequestSiteAnswers Effective,
    bool BesEvidenceRequired,
    BesEvidenceModel? BesEvidence,
    List<string> MissingFields,
    bool IsComplete,
    Guid ItemId,
    string ChangeType,
    ChangeItemStatus Status,
    DateTime? ValidFrom,
    DateTime? WithdrawnAt,
    string? CaseManagementReference,
    // RA-682: an update's details as they were and as proposed, and its interim site changes. Null and empty on an add.
    OverseasSiteDetails? Previous = null,
    OverseasSiteDetails? Proposed = null,
    List<InterimSiteChange>? InterimSiteChanges = null,
    // RA-682: whether BES evidence files can be uploaded to the item now: its ORS takes BES evidence (outside the EU
    // and OECD, conditions of export not met) and Case Management can't hold the item. On an add or an update.
    // RA-902: an add also takes optional files where this is false; see BesEvidenceOffered.
    bool BesEvidenceUploadAllowed = false,
    QueryDetailsView? Query = null,
    // RA-659: the accreditation application the item belongs to; null for a registration-only item.
    string? AccreditationApplicationId = null,
    // RA-659: whether the item's ORS is (to be) approved rather than only registered: RA-681's labels follow it.
    bool Selected = false,
    // RA-667 po9.19: whether a new ORS has answered "add it to an existing accreditation?", so Selected false is a No.
    bool AccreditationAnswered = false,
    // RA-812: the date a granted withdrawal is valid to, that day included (review BE F8). Null on any other item.
    DateTime? ValidTo = null,
    // RA-875: the item's own charge (ChangeRequestRules.ChargeOf): as submitted, or today's while a draft. 0 when it
    // isn't charged.
    int ChargePence = 0,
    // RA-902: whether the item takes BES evidence files, required or optional (BesEvidenceRequired says which): an add
    // to the accreditation or a new ORS answered Yes that Case Management can't hold. False on an update or withdrawal.
    bool BesEvidenceOffered = false
);

/// <summary>
/// RA-698: the regulator's query on an item. <see cref="EditableFields"/>, <see cref="LockedFields"/> and
/// <see cref="InterimSites"/> are empty once the query is answered.
/// </summary>
public sealed record QueryDetailsView(
    string QueryNote,
    DateTime RaisedAt,
    List<QuerySubmission> QuerySubmissions,
    IReadOnlyList<string> EditableFields,
    IReadOnlyList<string> LockedFields,
    List<string> PreQueryBesFileIds,
    List<InterimSiteEditView> InterimSites,
    // RA-856 AC02B: the interim sites the operator removed in this response, which can each be undone.
    List<RemovedInterimSiteView>? RemovedInterimSites = null
);

/// <summary>
/// RA-856 AC02B: an interim site the operator removed in their response: <see cref="ChangeId"/> undoes it. An existing
/// interim site has its <see cref="SiteId"/> and <see cref="SiteNumber"/>; one the item was submitted with, only the
/// <see cref="ChangeId"/> of its add.
/// </summary>
public sealed record RemovedInterimSiteView(Guid ChangeId, int? SiteId, string? SiteNumber, string? SiteName);

/// <summary>
/// RA-698: an interim site of a queried ORS: its effective values by field, and what may be changed. RA-667: one the
/// item adds has no <see cref="SiteId"/> or <see cref="SiteNumber"/> yet, only the <see cref="ChangeId"/> of its add.
/// </summary>
public sealed record InterimSiteEditView(
    int? SiteId,
    string? SiteNumber,
    string Country,
    List<string> OperationCodes,
    Dictionary<string, string?> Values,
    IReadOnlyList<string> EditableFields,
    IReadOnlyList<string> LockedFields,
    Guid? ChangeId = null,
    // RA-856 AC02B: added by the operator in this response, so it can be deleted again (undone).
    bool InResponse = false
);

/// <summary>
/// RA-739: each item carries its own Case Management reference. RA-600: <see cref="SubmissionReference"/> is the
/// reference the items share, which the operator is shown for a batch (agreed at the 2 Dec 2026 review), and null
/// until Case Management has answered.
/// </summary>
public sealed record ChangeRequestView(
    string RequestId,
    ChangeRequestStatus Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? SubmittedAt,
    SubmittedByModel? SubmittedBy,
    List<ChangeRequestSiteView> Sites,
    bool IsComplete,
    ChargeView Charge,
    TonnageBandUpgradeView? TonnageBandUpgrade,
    string? SubmissionReference
);

/// <summary>
/// RA-697: the API's shape for a tonnage band upgrade item, kept apart from the stored model. RA-497: with the band it
/// moves from and its charge in parts (band fee difference, admin fee, total), for the review and pay pages.
/// </summary>
public sealed record TonnageBandUpgradeView(
    Guid ItemId,
    string ChangeType,
    ChangeItemStatus Status,
    DateTime? ValidFrom,
    DateTime? WithdrawnAt,
    PlannedTonnageBand RequestedBand,
    string? CaseManagementReference,
    PlannedTonnageBand? FromBand = null,
    TonnageUpgradeCharge? Charge = null,
    // RA-497 T6: once granted, the accreditation's end date, which the new band holds to (ValidFrom to ValidTo, both
    // days included: review BE F8).
    DateTime? ValidTo = null
)
{
    public static TonnageBandUpgradeView From(AccreditationChangeRequest request, TonnageBandUpgradeItem item) =>
        new(
            item.ItemId,
            item.ChangeType,
            item.Status,
            item.ValidFrom,
            item.WithdrawnAt,
            item.RequestedBand,
            item.CaseManagementReference,
            item.FromBand,
            ChangeRequestRules.TonnageChargeOf(request, item),
            item.ValidTo
        );
}

public sealed record AccreditationChangeSiteView(
    int SiteId,
    string? OrsId,
    SiteAccreditationStatus AccreditationStatus,
    string? PendingRequestId,
    ChangeRequestStatus? PendingRequestStatus,
    List<string> LockedFields,
    OverseasSiteModel Site,
    // RA-935: on an approved ORS, the accreditation answers an update may add because the ORS holds none
    // (UpdateOverseasSiteRules.AddableFields), each required until added; empty on any other ORS.
    List<string>? AddableFields = null,
    // RA-935: the Basel/OECD codes the ORS holds, in order (its Code1-3 that are given).
    List<string>? HeldBaselCodes = null
);

/// <summary>RA-697: <see cref="ApplicationId"/> and <see cref="AccreditationReference"/> are null for a registration-only view.</summary>
public sealed record AccreditationChangesView(
    string OrganisationId,
    string? ApplicationId,
    string? OrganisationName,
    string? RegistrationId,
    MaterialType MaterialType,
    int Year,
    string? AccreditationReference,
    string? RegistrationReference,
    List<AccreditationChangeSiteView> Sites,
    ChangeRequestView? ActiveRequest,
    List<ChangeRequestView> Requests,
    List<string> PendingOrsIds,
    bool HasOpenQuery = false
);
