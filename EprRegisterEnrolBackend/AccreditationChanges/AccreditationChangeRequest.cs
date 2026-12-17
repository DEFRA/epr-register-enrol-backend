using System.Linq.Expressions;
using System.Text.Json.Serialization;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using MongoDB.Bson;
using EprRegisterEnrolBackend.Utils;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson.Serialization.Attributes;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-492: an in-year change request against a granted (Approved) accreditation application: adding
/// existing registered overseas reprocessing sites and (RA-682) changing accredited ones' details. It references
/// the sites by their existing <see cref="OverseasSiteModel.SiteId"/> and ORS id and never
/// writes to the approved application, so the association stays pending until a regulator
/// decision exists.
/// RA-697: the request holds items, each decided on its own: one per site in <see cref="Sites"/>, or a
/// single <see cref="TonnageBandUpgrade"/> with no sites. The request's own <see cref="Status"/> is
/// only its draft/submitted lifecycle; screens read the items' statuses.
/// </summary>
public class AccreditationChangeRequest
{
    /// <summary>The type of an item adding a registered ORS (RA-492).</summary>
    public const string AddOverseasSiteChangeType = "add-overseas-site";
    public const string UpdateOverseasSiteChangeType = "update-overseas-site";

    /// <summary>
    /// RA-676: withdraws an approved ORS, with its interim sites, from the accreditation. This withdrawal type is not
    /// the "Withdrawn" item status, which means a cancelled item. "remove-overseas-site" is left for RA-683.
    /// </summary>
    public const string WithdrawOverseasSiteChangeType = "withdraw-overseas-site";
    public const string UpgradeTonnageBandChangeType = "upgrade-tonnage-band";

    /// <summary>
    /// RA-659: the type of an item adding a brand-new ORS to the registration (RA-681's typeId). Registration-only: it
    /// belongs to no accreditation.
    /// </summary>
    public const string AddNewOverseasSiteChangeType = "add-new-overseas-site";

    [BsonId]
    public string RequestId { get; set; } = Guid.NewGuid().ToString();

    public required string OrganisationId { get; set; }

    /// <summary>
    /// The Approved accreditation application this request's accreditation items change. RA-659: a request holds at
    /// most one, and it is null while the request holds no accreditation item (a registration-only request). Each
    /// item carries its own (<see cref="ChangeRequestItem.AccreditationApplicationId"/>), which is what Case
    /// Management is sent.
    /// </summary>
    public string? ApplicationId { get; set; }

    /// <summary>
    /// The ReEx registration id. RA-659: every request is scoped by organisation, registration and material, so one
    /// draft holds registration-only and accreditation items alike.
    /// </summary>
    public string? RegistrationId { get; set; }

    [BsonRepresentation(BsonType.String)]
    public required MaterialType MaterialType { get; set; }

    /// <summary>
    /// The year of the accreditation its accreditation items belong to (the current accreditation year). RA-659: not
    /// part of the request's scope, as a registration has no year.
    /// </summary>
    public required int Year { get; set; }

    public string? AccreditationReference { get; set; }

    [BsonRepresentation(BsonType.String)]
    public ChangeRequestStatus Status { get; set; } = ChangeRequestStatus.InProgress;

    public List<ChangeRequestSite> Sites { get; set; } = [];

    /// <summary>
    /// RA-659: the ORS ids of new ORSs removed from the draft after submit gave them one. ORS ids are never reused, so
    /// they stay used up (<see cref="AccreditationApplication.Services.RegistrationOrsIds"/>), and a draft holding any
    /// is kept when its last item is removed.
    /// </summary>
    public List<string> RetiredOrsIds { get; set; } = [];

    /// <summary>
    /// RA-659: removes a site item from the draft, retiring the ORS id a new ORS was given at submit. Returns whether
    /// the draft can now be deleted: it holds no item and no retired ORS id.
    /// </summary>
    public bool RemoveSite(ChangeRequestSite item)
    {
        Sites.Remove(item);
        if (item.IsNewSite && !string.IsNullOrWhiteSpace(item.OrsId))
            RetiredOrsIds.Add(item.OrsId);
        return IsEmpty && RetiredOrsIds.Count == 0;
    }

    /// <summary>
    /// RA-659: a request holding no item. A draft kept only for its <see cref="RetiredOrsIds"/> is one: outside
    /// storage it reads as no draft, and the next item added takes it up again.
    /// </summary>
    [BsonIgnore]
    [JsonIgnore]
    public bool IsEmpty => !Items.Any();

    /// <summary>A tonnage band upgrade request's single item; such a request has no sites.</summary>
    public TonnageBandUpgradeItem? TonnageBandUpgrade { get; set; }

    /// <summary>
    /// RA-497: a tonnage band upgrade request, which holds its one item and nothing else. Its kind is its own: it has a
    /// draft of its own beside the registration's ORS draft (the one-draft index is keyed by the tonnage item's change
    /// type, absent on an ORS request), and the ORS steps never take it up.
    /// </summary>
    [BsonIgnore]
    [JsonIgnore]
    public bool IsTonnageBandUpgrade => TonnageBandUpgrade is not null;

    /// <summary>
    /// RA-497: the registration's ORS draft, which the ORS steps work on: InProgress and not a tonnage band upgrade.
    /// The one definition, both as the store's filter and in memory (<see cref="IsOrsDraft"/>).
    /// </summary>
    internal static readonly Expression<Func<AccreditationChangeRequest, bool>> OrsDraft = r =>
        r.Status == ChangeRequestStatus.InProgress && r.TonnageBandUpgrade == null;

    private static readonly Func<AccreditationChangeRequest, bool> OrsDraftCheck = OrsDraft.Compile();

    /// <summary>RA-497: whether this is the registration's ORS draft (<see cref="OrsDraft"/>).</summary>
    [BsonIgnore]
    [JsonIgnore]
    public bool IsOrsDraft => OrsDraftCheck(this);

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? SubmittedAt { get; set; }

    public SubmittedByModel? SubmittedBy { get; set; }

    public string? PaymentReference { get; set; }

    /// <summary>The charge the operator confirmed, snapshotted at submit.</summary>
    public int? ChargePence { get; set; }

    /// <summary>
    /// RA-739: Case Management's <c>SUB-{yyyy}-{seq}</c> reference, shared by the work items one submission
    /// created. Shown to the operator on the change request and pay pages; each item also holds its own application
    /// reference.
    /// </summary>
    public string? SubmissionReference { get; set; }

    /// <summary>
    /// RA-682: the request's submission references, each once. Since RA-767 a request is sent to Case Management as
    /// one submission, so this holds one; it stays a list for requests stored before then. <see cref="SubmissionReference"/> is the first of them. Both
    /// are stored (a request submitted before RA-682 has only the one), so they are set together by
    /// <see cref="SetSubmissionReferences"/>.
    /// </summary>
    public List<string> SubmissionReferences { get; set; } = [];

    /// <summary>Sets the submission references and, from them, <see cref="SubmissionReference"/>: the first, or null.</summary>
    public void SetSubmissionReferences(IReadOnlyList<string> references)
    {
        SubmissionReferences = [.. references.Distinct()];
        SubmissionReference = references.Count > 0 ? references[0] : null;
    }

    /// <summary>
    /// RA-739: set when a submit was sent to Case Management but the request was reopened because no confirmed reply
    /// came back. Case Management may already hold the submission and replays a resubmit with the sites it first
    /// received, so from then on the request's sites can't be added or removed.
    /// </summary>
    public bool SentToCaseManagement { get; set; }

    /// <summary>
    /// RA-682: whether an item can still be changed. Not once Case Management may hold it: its replay would ignore the
    /// change. An item's own <see cref="ChangeRequestItem.CaseManagementMayHold"/> decides; one written before RA-682
    /// has none, and the request's <see cref="SentToCaseManagement"/> decides for it.
    /// </summary>
    public bool IsFixed(ChangeRequestItem item) => item.CaseManagementMayHold ?? SentToCaseManagement;

    /// <summary>Optimistic-concurrency token, bumped by every update.</summary>
    public long Version { get; set; }

    [BsonIgnore]
    [JsonIgnore]
    public IEnumerable<ChangeRequestItem> Items =>
        TonnageBandUpgrade is null ? Sites : Sites.Append<ChangeRequestItem>(TonnageBandUpgrade);

    /// <summary>
    /// RA-739: snapshots the charge at submit: the request's total and each item's own. RA-682 AC05: an update's own
    /// charge is 0. RA-497: a tonnage band upgrade is charged <paramref name="tonnage"/>'s total.
    /// </summary>
    public void SetCharge(ChargeView charge, TonnageUpgradeCharge? tonnage = null)
    {
        foreach (var site in Sites)
            site.ChargePence = ChangeRequestRules.IsChargeable(site) ? charge.ChargePerSitePence : 0;
        if (TonnageBandUpgrade is { } upgrade)
        {
            var upgradeCharge =
                tonnage ?? throw new ArgumentNullException(nameof(tonnage), "A tonnage band upgrade needs its charge.");
            upgrade.ChargePence = upgradeCharge.TotalPence;
            upgrade.AdminFeePence = upgradeCharge.AdminFeePence;
        }
        ChargePence = charge.TotalPence + (TonnageBandUpgrade?.ChargePence ?? 0);
    }

    /// <summary>Clears the total and every item's charge together, when a request is reopened.</summary>
    public void ClearCharge()
    {
        ChargePence = null;
        foreach (var item in Items)
            item.ChargePence = null;
        if (TonnageBandUpgrade is { } upgrade)
            upgrade.AdminFeePence = null;
    }

    /// <summary>
    /// RA-659: whether items of this type belong to an accreditation: adding a registered ORS to it, updating or
    /// withdrawing (RA-676) an approved ORS, and a tonnage band upgrade. Any other type (a new registered ORS) belongs
    /// to the registration only.
    /// </summary>
    public static bool IsAccreditationChangeType(string changeType) =>
        changeType
            is AddOverseasSiteChangeType
                or UpdateOverseasSiteChangeType
                or WithdrawOverseasSiteChangeType
                or UpgradeTonnageBandChangeType;

    /// <summary>
    /// RA-659: the accreditation application an item belongs to: its own, or for an accreditation item stored before
    /// items carried one, the request's (it then held nothing else). Null for a registration-only item. RA-697's
    /// registration-only ORS updates are of an accreditation type but carry none; they are only ever seeded, and
    /// submitted, so their request never takes an accreditation to be misread as theirs.
    /// </summary>
    public string? AccreditationApplicationIdOf(ChangeRequestItem item) =>
        item.AccreditationApplicationId
        ?? (IsAccreditationChangeType(item.ChangeType) && item is not ChangeRequestSite { IsRegisteredUpdate: true }
            ? ApplicationId
            : null);

    /// <summary>
    /// RA-659: makes the request the accreditation's, when it holds none yet. False if it already holds another
    /// accreditation: a request holds at most one.
    /// </summary>
    public bool TryHoldAccreditation(string applicationId, string? accreditationReference, int year)
    {
        if (ApplicationId is not null)
            return ApplicationId == applicationId;
        ApplicationId = applicationId;
        AccreditationReference = accreditationReference;
        Year = year;
        return true;
    }

    /// <summary>RA-659: lets go of the request's accreditation once none of its items belongs to it.</summary>
    public void ReleaseAccreditationIfUnused()
    {
        if (Items.Any(item => AccreditationApplicationIdOf(item) is not null))
            return;
        ApplicationId = null;
        AccreditationReference = null;
    }

    /// <summary>Moves every item with the request: to Submitted on submit, back to InProgress on reopen.</summary>
    public void SetItemStatuses(ChangeItemStatus status)
    {
        foreach (var item in Items)
            item.Status = status;
    }
}

/// <summary>RA-697: one change within a request, with its own identity, type and status.</summary>
public abstract class ChangeRequestItem
{
    [BsonGuidRepresentation(GuidRepresentation.Standard)]
    public Guid ItemId { get; set; } = Guid.NewGuid();

    /// <summary>
    /// One of the change-type constants on <see cref="AccreditationChangeRequest"/>, fixed once the item is made. A
    /// string, not an enum, because the stored and API values are those constants' kebab-case strings.
    /// </summary>
    public string ChangeType { get; init; }

    protected ChangeRequestItem(string changeType) => ChangeType = changeType;

    [BsonRepresentation(BsonType.String)]
    public ChangeItemStatus Status { get; set; } = ChangeItemStatus.InProgress;

    /// <summary>
    /// RA-659: the Approved accreditation application an accreditation item belongs to, sent to Case Management with
    /// the item. Null on a registration-only item, and on an accreditation item stored before RA-659: read it through
    /// <see cref="AccreditationChangeRequest.AccreditationApplicationIdOf"/>.
    /// </summary>
    public string? AccreditationApplicationId { get; set; }

    /// <summary>When a granted change took effect.</summary>
    public DateTime? ValidFrom { get; set; }

    public DateTime? WithdrawnAt { get; set; }

    /// <summary>
    /// RA-739: the application reference of this item's own Case Management work item, such as an add-ORS
    /// item's <c>IYC-ORS-{yyyy}-{seq}</c>. Null until submitted.
    /// </summary>
    public string? CaseManagementReference { get; set; }

    [BsonGuidRepresentation(GuidRepresentation.Standard)]
    public Guid? CaseManagementWorkItemId { get; set; }

    /// <summary>
    /// RA-495: the <c>occurredAt</c> of the last Case Management status push applied to this item, its ordering
    /// watermark: a push at or before it is a duplicate or out of order and changes nothing.
    /// </summary>
    public DateTime? CaseManagementStatusUpdatedAt { get; set; }

    /// <summary>
    /// RA-682: set when a submit failed, to whether Case Management may hold this item's submission.
    /// </summary>
    public bool? CaseManagementMayHold { get; set; }

    /// <summary>
    /// RA-739: this item's own charge, snapshotted at submit beside the request's total
    /// <see cref="AccreditationChangeRequest.ChargePence"/> and cleared with it when the request is reopened: a
    /// site's per-site in-year ORS fee, or (RA-497) a tonnage band upgrade's band fee difference plus admin fee. Stored
    /// under the same <c>chargePence</c> element it had when only sites held it, so stored sites read back unchanged.
    /// </summary>
    public int? ChargePence { get; set; }
}

public class TonnageBandUpgradeItem : ChangeRequestItem
{
    public TonnageBandUpgradeItem()
        : base(AccreditationChangeRequest.UpgradeTonnageBandChangeType) { }

    /// <summary>
    /// RA-497: the accreditation's band when the upgrade was asked for, and again at submit, which the charge and
    /// Case Management's <c>tonnageBand.fromBand</c> are worked out from. Null only on an item stored before RA-497.
    /// </summary>
    [BsonRepresentation(BsonType.String)]
    public PlannedTonnageBand? FromBand { get; set; }

    [BsonRepresentation(BsonType.String)]
    public required PlannedTonnageBand RequestedBand { get; set; }

    /// <summary>
    /// RA-497: the admin fee within <see cref="ChangeRequestItem.ChargePence"/>, snapshotted with it at submit so the
    /// charge's parts still add up if the fee is changed later. Null while a draft.
    /// </summary>
    public int? AdminFeePence { get; set; }

    /// <summary>
    /// RA-497 T6 (RA-838 AC04): once granted, the accreditation's end date, 31 December of its year, as a date (00:00
    /// UTC): the new band holds from <see cref="ChangeRequestItem.ValidFrom"/> to the end of the accreditation, both days
    /// included (review BE F8, <see cref="ChangeItemValidity"/>).
    /// Null until granted.
    /// </summary>
    public DateTime? ValidTo { get; set; }
}

public class ChangeRequestSite : ChangeRequestItem
{
    public ChangeRequestSite()
        : base(AccreditationChangeRequest.AddOverseasSiteChangeType) { }

    public required int SiteId { get; set; }
    public string? OrsId { get; set; }
    public required string SiteName { get; set; }

    /// <summary>Only the values the operator supplied because the ORS had none.</summary>
    public ChangeRequestSiteAnswers Answers { get; set; } = new();

    public BesEvidenceModel? BesEvidence { get; set; }

    /// <summary>
    /// RA-698: the regulator's query on this item, answered by the operator's resubmit. At most one is open at a time
    /// (the item is <see cref="ChangeItemStatus.Queried"/>); a later query replaces the note and keeps the earlier
    /// <see cref="ItemQuery.QuerySubmissions"/>.
    /// </summary>
    public ItemQuery? Query { get; set; }

    /// <summary>
    /// RA-659: what the item does, from its <see cref="ChangeRequestItem.ChangeType"/>: the one place a site's change
    /// type maps to a kind, which the rules, the grant and the Case Management payload switch on.
    /// </summary>
    [BsonIgnore]
    [JsonIgnore]
    public SiteChangeKind Kind =>
        ChangeType switch
        {
            AccreditationChangeRequest.AddOverseasSiteChangeType => SiteChangeKind.AddToAccreditation,
            AccreditationChangeRequest.UpdateOverseasSiteChangeType => SiteChangeKind.Update,
            AccreditationChangeRequest.WithdrawOverseasSiteChangeType => SiteChangeKind.Withdrawal,
            AccreditationChangeRequest.AddNewOverseasSiteChangeType => SiteChangeKind.NewSite,
            _ => SiteChangeKind.Unknown,
        };

    /// <summary>RA-682: an update-overseas-site item changes an accredited ORS's details rather than adding it.</summary>
    [BsonIgnore]
    [JsonIgnore]
    public bool IsUpdate => Kind == SiteChangeKind.Update;

    /// <summary>
    /// RA-683: an update of a registered (not approved) ORS's details. It is on the registration draft, belongs to no
    /// accreditation, and is never charged. Marked by <see cref="Selected"/> being false, which an accredited update
    /// never has.
    /// </summary>
    [BsonIgnore]
    [JsonIgnore]
    public bool IsRegisteredUpdate => IsUpdate && Selected == false;

    /// <summary>RA-659: an add-new-overseas-site item adds a brand-new ORS, whose details are all in <see cref="Answers"/>.</summary>
    [BsonIgnore]
    [JsonIgnore]
    public bool IsNewSite => Kind == SiteChangeKind.NewSite;

    /// <summary>RA-676: a withdraw-overseas-site item withdraws an approved ORS. It has no answers, evidence or charge.</summary>
    [BsonIgnore]
    [JsonIgnore]
    public bool IsWithdrawal => Kind == SiteChangeKind.Withdrawal;

    /// <summary>
    /// RA-659: whether a new ORS is to be approved (on an accreditation) or only registered, which its "New approved
    /// ORS" / "New registered ORS" label follows (RA-681). RA-667: false when a new ORS is started, then the operator's
    /// answer to "add it to an existing accreditation?"; a draft never answered stays registered only. Null on other
    /// types, which take theirs from the ORS.
    /// </summary>
    public bool? Selected { get; set; }

    /// <summary>
    /// RA-667 po9.19: whether a new ORS's operator has answered "add it to an existing accreditation?", Yes or No, so
    /// an unanswered one isn't taken for No. Drafts stored before it was kept read false: one already
    /// <see cref="Selected"/> counts as answered Yes (<see cref="NewOverseasSiteRules.IsAnswered"/>).
    /// </summary>
    public bool AccreditationAnswered { get; set; }

    /// <summary>
    /// RA-812: the date a granted withdrawal took its ORS off the accreditation, which the ORS is valid to. Null on
    /// any other item. It is the caseworker's date as entered, as a date (00:00 UTC). Review BE F8: it is inclusive
    /// (<see cref="ChangeItemValidity"/>): the ORS is still accredited on that day and not on the day after.
    /// </summary>
    public DateTime? ValidTo { get; set; }

    /// <summary>
    /// RA-682: an update's snapshot of the ORS's editable details when the change was started, so the operator,
    /// the regulator and AC07's history can see what changed. Null on an add item.
    /// </summary>
    public OverseasSiteDetails? Previous { get; set; }

    /// <summary>RA-682: an update's proposed details, starting as <see cref="Previous"/>. Null on an add item.</summary>
    public OverseasSiteDetails? Proposed { get; set; }

    /// <summary>RA-682 AC04: an update's interim site changes: changed, added and removed interim sites.</summary>
    public List<InterimSiteChange> InterimSiteChanges { get; set; } = [];
}

/// <summary>
/// RA-682: the ORS details an operator may change in year. An accredited ORS's country, coordinates, recycling
/// operations, Basel codes, conditions of export and BES are locked (AC02), so they are null here. RA-683: a
/// registered ORS's update changes every one but the last three, so it holds the state or region, postcode,
/// country, coordinates and recycling operations too.
/// </summary>
public sealed record OverseasSiteDetails : IOverseasSiteDetailsFields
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

    /// <summary>RA-683: null for an accredited update, which cannot change them.</summary>
    public List<string>? OperationCodes { get; init; }

    // A record compares lists by reference; two sets of details are the same when their codes are, in any order.
    public bool Equals(OverseasSiteDetails? other) =>
        other is not null
        && (SiteName, AddressLine1, AddressLine2, TownOrCity, ContactName, ContactEmail, ContactPhone, RepatriatedLoads)
            == (other.SiteName, other.AddressLine1, other.AddressLine2, other.TownOrCity, other.ContactName, other.ContactEmail, other.ContactPhone, other.RepatriatedLoads)
        && (StateOrRegion, Postcode, Country, Coordinates)
            == (other.StateOrRegion, other.Postcode, other.Country, other.Coordinates)
        && SameCodes(OperationCodes, other.OperationCodes);

    public override int GetHashCode() => HashCode.Combine(SiteName, AddressLine1, TownOrCity, ContactEmail);

    internal OverseasSiteDetails WithCodes(List<string>? codes) => this with { OperationCodes = codes };

    internal static bool SameCodes(IEnumerable<string>? a, IEnumerable<string>? b) =>
        a is null || b is null ? a is null && b is null : a.ToHashSet(StringComparer.Ordinal).SetEquals(b);

    /// <summary>RA-683: every detail of a registered ORS, which an update of it can change.</summary>
    public static OverseasSiteDetails FromRegistered(OverseasSiteModel site) =>
        From(site) with
        {
            StateOrRegion = site.StateOrRegion,
            Postcode = site.Postcode,
            Country = site.Country,
            Coordinates = site.Coordinates,
            OperationCodes = [.. site.OperationCodes],
        };

    /// <summary>The details as an ORS, a PATCH body or another set of details holds them.</summary>
    public static OverseasSiteDetails From(IOverseasSiteDetailsFields fields) =>
        new()
        {
            SiteName = fields.SiteName,
            AddressLine1 = fields.AddressLine1,
            AddressLine2 = fields.AddressLine2,
            TownOrCity = fields.TownOrCity,
            ContactName = fields.ContactName,
            ContactEmail = fields.ContactEmail,
            ContactPhone = fields.ContactPhone,
            RepatriatedLoads = fields.RepatriatedLoads,
        };

    /// <summary>
    /// Each detail with how to read and set it, so the rules that work detail by detail (applying a PATCH, rebasing on
    /// the ORS) don't each list them. An optional detail (address line 2, phone) is cleared with a blank value.
    /// </summary>
    internal static IReadOnlyList<DetailField> Fields { get; } =
    [
        new(nameof(OverseasSiteDetails.SiteName), d => d.SiteName, (d, v) => d with { SiteName = v }),
        new(nameof(OverseasSiteDetails.AddressLine1), d => d.AddressLine1, (d, v) => d with { AddressLine1 = v }),
        new(nameof(OverseasSiteDetails.AddressLine2), d => d.AddressLine2, (d, v) => d with { AddressLine2 = v }, Optional: true),
        new(nameof(OverseasSiteDetails.TownOrCity), d => d.TownOrCity, (d, v) => d with { TownOrCity = v }),
        new(nameof(OverseasSiteDetails.ContactName), d => d.ContactName, (d, v) => d with { ContactName = v }),
        new(nameof(OverseasSiteDetails.ContactEmail), d => d.ContactEmail, (d, v) => d with { ContactEmail = v }),
        new(nameof(OverseasSiteDetails.ContactPhone), d => d.ContactPhone, (d, v) => d with { ContactPhone = v }, Optional: true),
        new(nameof(OverseasSiteDetails.RepatriatedLoads), d => d.RepatriatedLoads, (d, v) => d with { RepatriatedLoads = v }),
        // RA-683: only a registered ORS's update holds these; an accredited one's are null, so they never change.
        new(nameof(OverseasSiteDetails.StateOrRegion), d => d.StateOrRegion, (d, v) => d with { StateOrRegion = v }, Optional: true),
        new(nameof(OverseasSiteDetails.Postcode), d => d.Postcode, (d, v) => d with { Postcode = v }, Optional: true),
        new(nameof(OverseasSiteDetails.Country), d => d.Country, (d, v) => d with { Country = v }),
        new(nameof(OverseasSiteDetails.Coordinates), d => d.Coordinates, (d, v) => d with { Coordinates = v }),
    ];

    internal sealed record DetailField(
        string Name,
        Func<OverseasSiteDetails, string?> Get,
        Func<OverseasSiteDetails, string?, OverseasSiteDetails> Set,
        bool Optional = false
    )
    {
        /// <summary>A sent value as it is kept: trimmed, and a blank optional one cleared.</summary>
        public string? Clean(string value) => Optional && string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>
/// RA-659: what a site item does, read from its stored change type (<see cref="ChangeRequestSite.Kind"/>). Never
/// stored or sent: the change type is.
/// </summary>
public enum SiteChangeKind
{
    /// <summary>A change type this service doesn't know, which has no rules or grant.</summary>
    Unknown,

    /// <summary>RA-492: adds a registered ORS to the accreditation. The only charged kind.</summary>
    AddToAccreditation,

    /// <summary>RA-682: changes an accredited ORS's details.</summary>
    Update,

    /// <summary>RA-676: withdraws an approved ORS from the accreditation.</summary>
    Withdrawal,

    /// <summary>RA-659: adds a brand-new ORS to the registration.</summary>
    NewSite,
}

/// <summary>
/// RA-682 AC04: what an interim site change does. Stored and sent as <c>change</c>, <c>add</c> or <c>remove</c>,
/// the strings it was before it was an enum.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<InterimSiteChangeAction>))]
public enum InterimSiteChangeAction
{
    [JsonStringEnumMemberName("change")]
    Change,

    [JsonStringEnumMemberName("add")]
    Add,

    [JsonStringEnumMemberName("remove")]
    Remove,
}

/// <summary>RA-682 AC04: one interim site change within an ORS update.</summary>
public class InterimSiteChange
{
    [BsonGuidRepresentation(GuidRepresentation.Standard)]
    public Guid ChangeId { get; set; } = Guid.NewGuid();

    [BsonSerializer(typeof(JsonNamedEnumSerializer<InterimSiteChangeAction>))]
    public required InterimSiteChangeAction Action { get; set; }

    /// <summary>
    /// The existing interim site changed or removed. Null for an add until it is granted; RA-782: the grant then records
    /// the id it allocated, so the grant run again finds the interim site rather than adding it twice.
    /// </summary>
    public int? InterimSiteId { get; set; }

    /// <summary>
    /// The number the grant gave the interim site an add created. Kept on the item, not only read off the ORS, so the
    /// status push's response (the item) carries it to Case Management on a repeated push too.
    /// </summary>
    public string? InterimSiteNumber { get; set; }

    /// <summary>The interim site as it was, for a change or remove.</summary>
    public InterimSiteDetails? Previous { get; set; }

    /// <summary>
    /// The interim site as proposed, for a change or add. RA-856 AC02B: on a removal the operator made in a query
    /// response, the change to that interim site it replaced (if any), so undoing the removal brings it back.
    /// </summary>
    public InterimSiteDetails? Proposed { get; set; }

    /// <summary>
    /// RA-856 AC02B: made by the operator in the response to the open query: an addition, or a removal. Reset when the
    /// item is queried again, so only this round's can be undone.
    /// </summary>
    public bool InQueryResponse { get; set; }
}

/// <summary>RA-682: an interim site's details, as <see cref="InterimSiteModel"/> holds them, without its ids.</summary>
public sealed record InterimSiteDetails : IInterimSiteFields
{
    public required string Country { get; init; }
    public required string SiteName { get; init; }
    public required string AddressLine1 { get; init; }
    public string? AddressLine2 { get; init; }
    public required string TownOrCity { get; init; }
    public string? StateOrRegion { get; init; }
    public string? Postcode { get; init; }
    public required string ContactName { get; init; }
    public required string ContactEmail { get; init; }
    public required string ContactPhone { get; init; }
    public List<string> OperationCodes { get; init; } = [];

    // A record compares lists by reference; two interim sites' details are the same when their codes are.
    public bool Equals(InterimSiteDetails? other) =>
        other is not null
        && (Country, SiteName, AddressLine1, AddressLine2, TownOrCity, StateOrRegion, Postcode)
            == (other.Country, other.SiteName, other.AddressLine1, other.AddressLine2, other.TownOrCity, other.StateOrRegion, other.Postcode)
        && (ContactName, ContactEmail, ContactPhone) == (other.ContactName, other.ContactEmail, other.ContactPhone)
        && OperationCodes.SequenceEqual(other.OperationCodes);

    public override int GetHashCode() => HashCode.Combine(SiteName, AddressLine1, TownOrCity, ContactEmail);

    /// <summary>A stored interim site's details, or a request's for one.</summary>
    public static InterimSiteDetails From(IInterimSiteFields interim) =>
        new()
        {
            Country = interim.Country,
            SiteName = interim.SiteName,
            AddressLine1 = interim.AddressLine1,
            AddressLine2 = interim.AddressLine2,
            TownOrCity = interim.TownOrCity,
            StateOrRegion = interim.StateOrRegion,
            Postcode = interim.Postcode,
            ContactName = interim.ContactName,
            ContactEmail = interim.ContactEmail,
            ContactPhone = interim.ContactPhone,
            OperationCodes = [.. interim.OperationCodes],
        };
}

public class ChangeRequestSiteAnswers
{
    public string? Country { get; set; }
    public string? Coordinates { get; set; }
    public List<string>? OperationCodes { get; set; }
    public bool? ConditionsOfExport { get; set; }

    /// <summary>
    /// RA-667: the Basel Convention/OECD codes (one to three) for an ORS that holds none. Locked, like the four above,
    /// once the ORS holds one; granted as its Code1-3.
    /// </summary>
    public List<string>? BaselCodes { get; set; }

    // RA-698: the values an operator changes while answering a query. Unlike the four above these override the ORS's
    // own values, which are not locked.
    public string? SiteName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? TownOrCity { get; set; }
    public string? StateOrRegion { get; set; }
    public string? Postcode { get; set; }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }

    // RA-667: also an add's answer for an ORS that holds no arrangements, locked once it holds some.
    public string? RejectedLoadsArrangements { get; set; }

    /// <summary>RA-698: the queried ORS's interim sites the operator changed, keyed by the interim site's SiteId.</summary>
    public List<ChangeRequestInterimSiteAnswers> InterimSites { get; set; } = [];
}

/// <summary>
/// RA-698: what the operator changed on one interim site of the queried ORS. Null means unchanged.
/// RA-667: either an existing interim site, by its <see cref="SiteId"/>, or one the request adds, by the
/// <see cref="ChangeId"/> of its add change, whose proposed details these override (folded in at the grant).
/// </summary>
public class ChangeRequestInterimSiteAnswers
{
    public int? SiteId { get; set; }

    [BsonGuidRepresentation(GuidRepresentation.Standard)]
    public Guid? ChangeId { get; set; }

    public string? SiteName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? TownOrCity { get; set; }
    public string? StateOrRegion { get; set; }
    public string? Postcode { get; set; }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }

    // RA-856 AC02B: an interim site's country and recycling operations can be changed in a response.
    public string? Country { get; set; }
    public List<string>? OperationCodes { get; set; }
}

/// <summary>RA-698: a regulator's query on an item.</summary>
public class ItemQuery
{
    public required string QueryNote { get; set; }
    public DateTime RaisedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The BES files the item held when the query was raised, which the operator cannot remove: only files they add
    /// in response can be.
    /// </summary>
    public List<string> BesFileIdsAtQuery { get; set; } = [];

    /// <summary>The item's answers when the query was raised, so a response records only what it changed.</summary>
    public ChangeRequestSiteAnswers AnswersAtQuery { get; set; } = new();

    /// <summary>
    /// What case management received when a resubmit was sent but its save was refused as a concurrent edit (the item
    /// stays Queried): the answers as sent, and the new BES files sent. A later resubmit compares against these as well as
    /// <see cref="AnswersAtQuery"/>, so undoing a sent answer counts as a change and is sent. Null otherwise.
    /// </summary>
    public ChangeRequestSiteAnswers? AnswersSent { get; set; }

    public List<string> BesFileIdsSent { get; set; } = [];

    /// <summary>
    /// RA-884: a close by determination discards the operator's unsent query edits. With <see cref="AnswersSent"/>, the
    /// ids of the interim site changes that send carried (interim sites added and removed in the response, submitted
    /// additions removed), so a determination's close keeps them.
    /// </summary>
    [BsonGuidRepresentation(GuidRepresentation.Standard)]
    public List<Guid> InterimChangeIdsSent { get; set; } = [];

    /// <summary>
    /// RA-856 AC02B: interim sites the item added when it was submitted that the operator has removed in response to
    /// this query. Taken out of the item's interim site changes (so no grant adds them); undoing the removal puts them
    /// back. Cleared when the item is queried again.
    /// </summary>
    public List<InterimSiteChange> RemovedAdditions { get; set; } = [];

    /// <summary>One per resubmit, oldest first.</summary>
    public List<QuerySubmission> QuerySubmissions { get; set; } = [];
}

/// <summary>RA-698: one response to a query: when, by whom, and what changed.</summary>
public class QuerySubmission
{
    public DateTime SubmittedAt { get; set; } = DateTime.UtcNow;
    public required string FullName { get; set; }
    public required string JobTitle { get; set; }
    public List<string> ChangedFields { get; set; } = [];
    public List<string> NewBesFileIds { get; set; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ChangeRequestStatus
{
    InProgress,
    Submitted,
}

/// <summary>
/// RA-697: an item's status, named as the application statuses are so their labels and tags apply.
/// Only the dev seed writes anything beyond Submitted until Case Management decides items.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ChangeItemStatus
{
    InProgress,
    Submitted,
    Queried,
    Updated,
    DulyMade,
    Approved,
    Rejected,
    Withdrawn,
}

public static class ChangeItemStatusExtensions
{
    /// <summary>In flight: not yet granted (Approved), refused (Rejected) or withdrawn.</summary>
    public static bool IsActive(this ChangeItemStatus status) =>
        status
            is ChangeItemStatus.InProgress
                or ChangeItemStatus.Submitted
                or ChangeItemStatus.Queried
                or ChangeItemStatus.Updated
                or ChangeItemStatus.DulyMade;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SiteAccreditationStatus
{
    // RA-667: a selected ORS is Approved, an unselected one Registered; never "Accredited".
    Approved,
    Registered,
}

public class AddChangeRequestSiteRequest
{
    public required int SiteId { get; set; }

    /// <summary>
    /// RA-682: <c>add-overseas-site</c> (the default, RA-492's) to add a registered ORS, or
    /// <c>update-overseas-site</c> to change an approved ORS's details, or (RA-676) <c>withdraw-overseas-site</c> to withdraw it.
    /// </summary>
    public string? ChangeType { get; set; }
}

/// <summary>
/// RA-698: PATCH body for a queried item's editable fields, and for an interim site its own subset. A null property
/// leaves the stored answer unchanged. The locked fields are here only so the validator can refuse them with a 422
/// rather than silently ignore them.
/// </summary>
public class PatchQueriedSiteRequest
{
    public string? SiteName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? TownOrCity { get; set; }
    public string? StateOrRegion { get; set; }
    public string? Postcode { get; set; }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }
    public string? RejectedLoadsArrangements { get; set; }

    // Locked: any value is refused.
    public string? Country { get; set; }
    public string? Coordinates { get; set; }
    public List<string>? OperationCodes { get; set; }
    public List<string>? BaselCodes { get; set; }
    public bool? ConditionsOfExport { get; set; }
}

/// <summary>
/// RA-659: a new ORS's details, as each step of the operator's journey sends them: POST starts the ORS with its name,
/// and PATCH sends a step's fields. A null property leaves the stored answer unchanged; an optional one sent blank is
/// cleared.
/// </summary>
public class NewOverseasSiteRequest
{
    public string? SiteName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? TownOrCity { get; set; }
    public string? StateOrRegion { get; set; }
    public string? Postcode { get; set; }
    public string? Country { get; set; }
    // RA-914: trimmed to 10 d.p. as it arrives, so validation and the saved value both see the trimmed one.
    public string? Coordinates
    {
        get;
        set => field = CoordinatesValidation.TrimToMaxDecimalPlaces(value);
    }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }
    public List<string>? OperationCodes { get; set; }

    /// <summary>
    /// RA-667: the answer to "add this site to an existing accreditation?": true to approve it on the registration's
    /// current-year approved accreditation, false to only register it. Null leaves the answer unchanged.
    /// </summary>
    public bool? Selected { get; set; }

    // RA-667: the accreditation answers a selected (new approved) ORS needs, with RA-492's rules.
    public List<string>? BaselCodes { get; set; }
    public string? RejectedLoadsArrangements { get; set; }
    public bool? ConditionsOfExport { get; set; }

    /// <summary>RA-667: whether the body sends any accreditation answer.</summary>
    internal bool HasAccreditationAnswers =>
        BaselCodes is not null || RejectedLoadsArrangements is not null || ConditionsOfExport is not null;
}

/// <summary>RA-698: Case Management's query on an item, pushed by ManagementBe.</summary>
public class QueryFromCaseManagementRequest
{
    public required string Note { get; set; }
    public DateTime? RaisedAt { get; set; }
}

/// <summary>RA-698: the declaration that resubmits a queried item.</summary>
public class ResubmitItemRequest
{
    public required string FullName { get; set; }
    public required string JobTitle { get; set; }
    public string? Email { get; set; }
}

/// <summary>
/// PATCH body: a null property leaves the stored answer unchanged. RA-682: an update item's details are flat fields
/// here, as the frontend sends them; <see cref="OverseasSiteDetails.From"/> reads them.
/// </summary>
public class PatchChangeRequestSiteRequest : IOverseasSiteDetailsFields
{
    public string? Country { get; set; }
    // RA-914: trimmed to 10 d.p. as it arrives, so validation and the saved value both see the trimmed one.
    public string? Coordinates
    {
        get;
        set => field = CoordinatesValidation.TrimToMaxDecimalPlaces(value);
    }
    public List<string>? OperationCodes { get; set; }
    public bool? ConditionsOfExport { get; set; }

    // RA-667: an add's Basel/OECD codes and rejected-loads arrangements, for an ORS that holds none. An update's
    // arrangements are its RepatriatedLoads detail below.
    public List<string>? BaselCodes { get; set; }
    public string? RejectedLoadsArrangements { get; set; }

    // RA-682: an update item's editable details. Absent means unchanged.
    public string? SiteName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? TownOrCity { get; set; }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }
    public string? RepatriatedLoads { get; set; }

    internal bool HasDetails => OverseasSiteDetails.From(this) != new OverseasSiteDetails();
}
