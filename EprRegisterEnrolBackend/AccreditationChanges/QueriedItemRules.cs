using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Utils;
using FluentValidation;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-698: which fields of a queried item the operator may change, how a change is applied to the item's answers, and
/// what changed since the query was raised. The ORS's editable fields are its name, address, contact and rejected
/// loads; each interim site's are its name, address and contact. Everything else, and every other item, is read-only.
/// </summary>
public static class QueriedItemRules
{
    public const string SiteName = "siteName";
    public const string AddressLine1 = "addressLine1";
    public const string AddressLine2 = "addressLine2";
    public const string TownOrCity = "townOrCity";
    public const string StateOrRegion = "stateOrRegion";
    public const string Postcode = "postcode";
    public const string ContactName = "contactName";
    public const string ContactEmail = "contactEmail";
    public const string ContactPhone = "contactPhone";
    public const string RejectedLoadsArrangements = "rejectedLoadsArrangements";
    public const string BaselCodes = "baselCodes";

    /// <summary>One editable field: how to read it from a PATCH body and the stored answers, and what it was before.</summary>
    internal sealed record Field<TAnswers, TBase>(
        string Key,
        Func<PatchQueriedSiteRequest, string?> FromBody,
        Func<TAnswers, string?> Get,
        Action<TAnswers, string?> Set,
        Func<TBase, string?> Base,
        bool Required
    );

    internal static readonly IReadOnlyList<Field<ChangeRequestSiteAnswers, OverseasSiteModel>> OrsFields =
    [
        new(SiteName, b => b.SiteName, a => a.SiteName, (a, v) => a.SiteName = v, s => s.SiteName, true),
        new(AddressLine1, b => b.AddressLine1, a => a.AddressLine1, (a, v) => a.AddressLine1 = v, s => s.AddressLine1, true),
        new(AddressLine2, b => b.AddressLine2, a => a.AddressLine2, (a, v) => a.AddressLine2 = v, s => s.AddressLine2, false),
        new(TownOrCity, b => b.TownOrCity, a => a.TownOrCity, (a, v) => a.TownOrCity = v, s => s.TownOrCity, true),
        new(StateOrRegion, b => b.StateOrRegion, a => a.StateOrRegion, (a, v) => a.StateOrRegion = v, _ => null, false),
        new(Postcode, b => b.Postcode, a => a.Postcode, (a, v) => a.Postcode = v, _ => null, false),
        new(ContactName, b => b.ContactName, a => a.ContactName, (a, v) => a.ContactName = v, s => s.ContactName, true),
        new(ContactEmail, b => b.ContactEmail, a => a.ContactEmail, (a, v) => a.ContactEmail = v, s => s.ContactEmail, true),
        new(ContactPhone, b => b.ContactPhone, a => a.ContactPhone, (a, v) => a.ContactPhone = v, s => s.ContactPhone, false),
        new(
            RejectedLoadsArrangements,
            b => b.RejectedLoadsArrangements,
            a => a.RejectedLoadsArrangements,
            (a, v) => a.RejectedLoadsArrangements = v,
            s => s.RepatriatedLoads,
            true
        ),
    ];

    // Read against IInterimSiteFields: an existing interim site's own values, or an added one's proposed details.
    internal static readonly IReadOnlyList<Field<ChangeRequestInterimSiteAnswers, IInterimSiteFields>> InterimFields =
    [
        new(SiteName, b => b.SiteName, a => a.SiteName, (a, v) => a.SiteName = v, s => s.SiteName, true),
        new(AddressLine1, b => b.AddressLine1, a => a.AddressLine1, (a, v) => a.AddressLine1 = v, s => s.AddressLine1, true),
        new(AddressLine2, b => b.AddressLine2, a => a.AddressLine2, (a, v) => a.AddressLine2 = v, s => s.AddressLine2, false),
        new(TownOrCity, b => b.TownOrCity, a => a.TownOrCity, (a, v) => a.TownOrCity = v, s => s.TownOrCity, true),
        new(StateOrRegion, b => b.StateOrRegion, a => a.StateOrRegion, (a, v) => a.StateOrRegion = v, s => s.StateOrRegion, false),
        new(Postcode, b => b.Postcode, a => a.Postcode, (a, v) => a.Postcode = v, s => s.Postcode, false),
        new(ContactName, b => b.ContactName, a => a.ContactName, (a, v) => a.ContactName = v, s => s.ContactName, true),
        new(ContactEmail, b => b.ContactEmail, a => a.ContactEmail, (a, v) => a.ContactEmail = v, s => s.ContactEmail, true),
        // The add-interim journey requires a phone, so a queried interim site's can't be blanked (the ORS's is optional).
        new(ContactPhone, b => b.ContactPhone, a => a.ContactPhone, (a, v) => a.ContactPhone = v, s => s.ContactPhone, true),
        // RA-856 AC02B: an interim site's country and recycling operations can be changed in a response. The codes are
        // held as one comma-joined, sorted value, so they compare, revert and are sent as any other field.
        new(
            ChangeRequestRules.Country,
            b => b.Country,
            a => a.Country,
            (a, v) => a.Country = v,
            s => s.Country,
            true
        ),
        new(
            ChangeRequestRules.OperationCodes,
            b => b.OperationCodes is { } codes ? JoinCodes(codes) : null,
            a => a.OperationCodes is { } codes ? JoinCodes(codes) : null,
            (a, v) => a.OperationCodes = v is null ? null : [.. v.Split(',', StringSplitOptions.RemoveEmptyEntries)],
            s => JoinCodes(s.OperationCodes),
            true
        ),
    ];

    /// <summary>The operation codes as one sorted, comma-joined value.</summary>
    internal static string JoinCodes(IEnumerable<string> codes) =>
        string.Join(',', codes.Select(c => c.Trim()).Order(StringComparer.Ordinal));

    public static readonly IReadOnlyList<string> EditableOrsFields =
    [
        .. OrsFields.Select(f => f.Key),
        ChangeRequestRules.BesEvidence,
    ];

    public static readonly IReadOnlyList<string> LockedOrsFields =
    [
        ChangeRequestRules.Country,
        ChangeRequestRules.Coordinates,
        ChangeRequestRules.OperationCodes,
        BaselCodes,
        ChangeRequestRules.ConditionsOfExport,
    ];

    public static readonly IReadOnlyList<string> EditableInterimFields = [.. InterimFields.Select(f => f.Key)];

    // An interim site's country and recycling operations stay as they are, except on a site the operator adds in the
    // response (RA-856 AC02B), which has none of its own yet.
    public static readonly IReadOnlyList<string> LockedInterimFields = [ChangeRequestRules.Country, ChangeRequestRules.OperationCodes];

    public static IReadOnlyList<string> LockedInterimFieldsFor(bool addedInResponse) => addedInResponse ? [] : LockedInterimFields;

    public static IReadOnlyList<string> EditableInterimFieldsFor(bool addedInResponse) =>
        addedInResponse ? EditableInterimFields : [.. EditableInterimFields.Except(LockedInterimFields)];

    /// <summary>The interim sites of the ORS that can be answered: the active ones, as the ORS summary lists them.</summary>
    public static IEnumerable<InterimSiteModel> ActiveInterimSites(OverseasSiteModel? site)
    {
        if (site is null)
            return [];
        IEnumerable<InterimSiteModel> sites = site.InterimSites;
        if (site.InterimSites.Count == 0 && site.InterimSite is not null)
            sites = [site.InterimSite];
        return sites.Where(s => s.RemovedAt is null);
    }

    /// <summary>
    /// RA-667: the ORS's interim sites a queried item can answer, each with the details its answers are over: the active
    /// ones the item does not remove, at the details the item proposes for one it changes (which the grant applies
    /// before the answers), otherwise at their own.
    /// </summary>
    public static IEnumerable<(InterimSiteModel Site, IInterimSiteFields Base)> AnswerableInterimSites(
        ChangeRequestSite item,
        OverseasSiteModel? site
    ) =>
        ActiveInterimSites(site)
            .Where(interim => !item.InterimSiteChanges.Any(c =>
                c.Action == InterimSiteChangeAction.Remove && c.InterimSiteId == interim.SiteId
            ))
            .Select(interim =>
                (
                    interim,
                    item.InterimSiteChanges.FirstOrDefault(c =>
                        c.Action == InterimSiteChangeAction.Change && c.InterimSiteId == interim.SiteId
                    )?.Proposed as IInterimSiteFields ?? interim
                )
            );

    /// <summary>
    /// RA-667: the interim sites the item adds that can be answered: every add change with details that the grant has
    /// not yet created. The rule is the item's, not its kind's, so it covers any queried item that adds interim sites.
    /// </summary>
    public static IEnumerable<InterimSiteChange> AddedInterimSites(ChangeRequestSite item) =>
        item.InterimSiteChanges.Where(c =>
            c.Action == InterimSiteChangeAction.Add && c.Proposed is not null && c.InterimSiteId is null
        );

    /// <summary>RA-667: the answers to the interim site an add change adds, or null when it has none.</summary>
    public static ChangeRequestInterimSiteAnswers? AnswersFor(ChangeRequestSiteAnswers answers, InterimSiteChange addition) =>
        answers.InterimSites.Find(a => a.ChangeId == addition.ChangeId);

    /// <summary>RA-667: an added interim site's proposed details with the operator's answers to a query over them.</summary>
    public static InterimSiteDetails Effective(InterimSiteDetails proposed, ChangeRequestInterimSiteAnswers? answers) =>
        answers is null
            ? proposed
            : proposed with
            {
                SiteName = answers.SiteName ?? proposed.SiteName,
                AddressLine1 = answers.AddressLine1 ?? proposed.AddressLine1,
                AddressLine2 = answers.AddressLine2 ?? proposed.AddressLine2,
                TownOrCity = answers.TownOrCity ?? proposed.TownOrCity,
                StateOrRegion = answers.StateOrRegion ?? proposed.StateOrRegion,
                Postcode = answers.Postcode ?? proposed.Postcode,
                ContactName = answers.ContactName ?? proposed.ContactName,
                ContactEmail = answers.ContactEmail ?? proposed.ContactEmail,
                ContactPhone = answers.ContactPhone ?? proposed.ContactPhone,
                Country = answers.Country ?? proposed.Country,
                OperationCodes = AnsweredCodes(answers.OperationCodes, proposed.OperationCodes),
            };

    /// <summary>
    /// RA-667 task 013, RA-856: an item with no accreditation to answer for: a new registered ORS, and an update of a
    /// registered ORS. It has no rejected loads, BES evidence or interim sites of its own to change in a response.
    /// </summary>
    public static bool HasNoAccreditationAnswers(ChangeRequestSite item) =>
        (item.IsNewSite && !NewOverseasSiteRules.IsSelected(item)) || item.IsRegisteredUpdate;

    /// <summary>
    /// RA-856: the ORS an update's answers are over. A response to an update's query is kept beside what the update
    /// proposed (<see cref="ChangeRequestSite.Answers"/>, not <see cref="ChangeRequestSite.Proposed"/>), so a value is
    /// "unchanged" when it is what the update proposes, not what the ORS holds today: the ORS with the update's proposed
    /// details laid over it, on a copy. Any other item is answered over its ORS as it is.
    /// </summary>
    public static OverseasSiteModel? BaseSite(ChangeRequestSite item, OverseasSiteModel? site)
    {
        if (site is null || !item.IsUpdate || item.Proposed is not { } proposed)
            return site;
        var overlaid = BsonSerializer.Deserialize<OverseasSiteModel>(site.ToBsonDocument());
        overlaid.SiteName = proposed.SiteName ?? overlaid.SiteName;
        overlaid.AddressLine1 = proposed.AddressLine1;
        overlaid.AddressLine2 = proposed.AddressLine2;
        overlaid.TownOrCity = proposed.TownOrCity;
        overlaid.ContactName = proposed.ContactName;
        overlaid.ContactEmail = proposed.ContactEmail;
        overlaid.ContactPhone = proposed.ContactPhone;
        overlaid.RepatriatedLoads = proposed.RepatriatedLoads;
        // A registered ORS's update may also propose these; an accredited one's are null and leave the ORS's.
        overlaid.StateOrRegion = proposed.StateOrRegion ?? overlaid.StateOrRegion;
        overlaid.Postcode = proposed.Postcode ?? overlaid.Postcode;
        overlaid.Country = proposed.Country ?? overlaid.Country;
        overlaid.Coordinates = proposed.Coordinates ?? overlaid.Coordinates;
        if (proposed.OperationCodes is { } codes)
            overlaid.OperationCodes = [.. codes];
        return overlaid;
    }

    /// <summary>
    /// RA-856: the grant's first step for an update that was queried: the operator's answers are written into what the
    /// update proposes (the ORS's details, and an existing interim site's), so the ORS is granted as the operator
    /// corrected it. Until then the answers sit beside <see cref="ChangeRequestSite.Proposed"/> and the caseworker
    /// sees both. An existing interim site the update does not change becomes a change to it, if the operator answered
    /// it. Idempotent: the answers win over the proposal every time.
    /// </summary>
    public static void FoldUpdateAnswers(ChangeRequestSite item, OverseasSiteModel? site)
    {
        if (!item.IsUpdate || item.Proposed is not { } proposed)
            return;
        var answers = item.Answers;
        item.Proposed = proposed with
        {
            SiteName = Answered(answers.SiteName, proposed.SiteName, optional: false),
            AddressLine1 = Answered(answers.AddressLine1, proposed.AddressLine1, optional: false),
            AddressLine2 = Answered(answers.AddressLine2, proposed.AddressLine2, optional: true),
            TownOrCity = Answered(answers.TownOrCity, proposed.TownOrCity, optional: false),
            ContactName = Answered(answers.ContactName, proposed.ContactName, optional: false),
            ContactEmail = Answered(answers.ContactEmail, proposed.ContactEmail, optional: false),
            ContactPhone = Answered(answers.ContactPhone, proposed.ContactPhone, optional: true),
            RepatriatedLoads = Answered(answers.RejectedLoadsArrangements, proposed.RepatriatedLoads, optional: false),
            StateOrRegion = Answered(answers.StateOrRegion, proposed.StateOrRegion, optional: true),
            Postcode = Answered(answers.Postcode, proposed.Postcode, optional: true),
        };

        foreach (var answered in answers.InterimSites.Where(a => a.SiteId is not null))
        {
            var change = item.InterimSiteChanges.Find(c =>
                c.Action == InterimSiteChangeAction.Change && c.InterimSiteId == answered.SiteId
            );
            if (change?.Proposed is { } changeProposed)
            {
                change.Proposed = Effective(changeProposed, answered);
                continue;
            }

            // Not one the update changes (and, as it cannot be answered, not one it removes).
            if (
                ActiveInterimSites(site).FirstOrDefault(i => i.SiteId == answered.SiteId) is not { } interim
                || item.InterimSiteChanges.Exists(c =>
                    c.Action == InterimSiteChangeAction.Remove && c.InterimSiteId == answered.SiteId
                )
            )
                continue;
            var before = InterimSiteDetails.From(interim);
            item.InterimSiteChanges.Add(
                new InterimSiteChange
                {
                    Action = InterimSiteChangeAction.Change,
                    InterimSiteId = answered.SiteId,
                    Previous = before,
                    Proposed = Effective(before, answered),
                }
            );
        }
    }

    // An answer over what the update proposes: none keeps the proposal; a blank optional one clears it.
    private static string? Answered(string? answer, string? proposed, bool optional)
    {
        if (answer is null)
        {
            return proposed;
        }

        return optional && string.IsNullOrWhiteSpace(answer) ? null : answer.Trim();
    }

    private static List<string> AnsweredCodes(List<string>? answer, List<string> proposed) =>
        answer is { } codes ? [.. codes] : proposed;

    /// <summary>
    /// RA-667: the grant's first step for an item that adds interim sites: each addition's answers to a query are
    /// written into its proposed details, so the site is created as the operator corrected it. Idempotent.
    /// </summary>
    public static void FoldAddedInterimAnswers(ChangeRequestSite item)
    {
        foreach (var addition in AddedInterimSites(item))
            addition.Proposed = Effective(addition.Proposed!, AnswersFor(item.Answers, addition));
    }

    /// <summary>
    /// Applies the body's non-null values to the ORS's answers. A value equal to the ORS's own is a revert, so the answer
    /// is dropped rather than kept as a "change" that changes nothing.
    /// </summary>
    internal static void Apply(ChangeRequestSiteAnswers answers, PatchQueriedSiteRequest body, OverseasSiteModel site) =>
        ApplyFields(OrsFields, answers, body, site);

    internal static void Apply(
        ChangeRequestInterimSiteAnswers answers,
        PatchQueriedSiteRequest body,
        IInterimSiteFields site
    ) => ApplyFields(InterimFields, answers, body, site);

    /// <summary>
    /// RA-667 task 013: applies the body's non-null values to a new ORS, whose answers are its details (there is no ORS
    /// to fall back to): each value trimmed, a blank optional one cleared. The name is the item's own too, as it is
    /// how the item is listed and what the grant names the ORS.
    /// </summary>
    internal static void ApplyToNewSite(ChangeRequestSite item, PatchQueriedSiteRequest body)
    {
        foreach (var field in OrsFields)
        {
            if (field.FromBody(body)?.Trim() is not { } value)
                continue;
            field.Set(item.Answers, value.Length == 0 && !field.Required ? null : value);
        }
        item.SiteName = item.Answers.SiteName ?? item.SiteName;
    }

    /// <summary>
    /// RA-935: the accreditation answers a response to a query on an update of an approved ORS may add because the ORS
    /// holds none of them, as the update itself may (<see cref="UpdateOverseasSiteRules.AddableFields(OverseasSiteModel?,
    /// ChangeRequestSite, MaterialType)"/>): its Basel/OECD codes, recycling operations and, for steel and aluminium,
    /// conditions of export. Judged against the ORS as it is, so an answer added (in the update or the response) stays
    /// editable. None for any other item.
    /// </summary>
    public static List<string> AddableOrsFields(ChangeRequestSite item, OverseasSiteModel? site, MaterialType material) =>
        item.IsUpdate ? UpdateOverseasSiteRules.AddableFields(site, item, material) : [];

    /// <summary>
    /// RA-935: every accreditation answer an item may add (<see cref="AddableOrsFields"/>), whether this one may or
    /// not: what a body's checks before the item is found leave for after.
    /// </summary>
    public static readonly IReadOnlyList<string> AccreditationAnswerFields =
    [
        ChangeRequestRules.OperationCodes,
        BaselCodes,
        ChangeRequestRules.ConditionsOfExport,
    ];

    /// <summary>
    /// RA-667 task 013: the ORS fields a queried item may change. A new registered ORS has no rejected loads or BES
    /// evidence; RA-856: nor does an update of a registered ORS. RA-935: plus those it may add
    /// (<see cref="AddableOrsFields"/>).
    /// </summary>
    public static IReadOnlyList<string> EditableOrsFieldsOf(ChangeRequestSite item, IReadOnlyCollection<string> addable)
    {
        IReadOnlyList<string> editable = HasNoAccreditationAnswers(item)
            ? [.. EditableOrsFields.Where(f => f is not (RejectedLoadsArrangements or ChangeRequestRules.BesEvidence))]
            : EditableOrsFields;
        return addable.Count > 0 ? [.. editable, .. addable] : editable;
    }

    /// <summary>
    /// RA-667 task 013: the ORS fields a queried item may not change (and a new registered ORS's rejected loads). RA-935:
    /// less those it may add (<see cref="AddableOrsFields"/>).
    /// </summary>
    public static IReadOnlyList<string> LockedOrsFieldsOf(ChangeRequestSite item, IReadOnlyCollection<string> addable)
    {
        IReadOnlyList<string> locked = HasNoAccreditationAnswers(item)
            ? [.. LockedOrsFields, RejectedLoadsArrangements]
            : LockedOrsFields;
        return addable.Count > 0 ? [.. locked.Where(f => !addable.Contains(f))] : locked;
    }

    private static void ApplyFields<TAnswers, TBase>(
        IReadOnlyList<Field<TAnswers, TBase>> fields,
        TAnswers answers,
        PatchQueriedSiteRequest body,
        TBase site
    )
    {
        foreach (var field in fields)
        {
            if (field.FromBody(body)?.Trim() is not { } value)
                continue;
            field.Set(answers, value == (field.Base(site) ?? string.Empty) ? null : value);
        }
    }

    private static bool SameCodes(IEnumerable<string> sent, IEnumerable<string>? stored) =>
        sent.ToHashSet(StringComparer.Ordinal).SetEquals(stored ?? []);

    /// <summary>
    /// The locked fields a body supplies, as validation errors keyed by field. Empty when it supplies none. RA-935: the
    /// ORS's accreditation answers that the item may add (<see cref="AddableOrsFields"/>) aren't locked.
    /// </summary>
    public static Dictionary<string, string[]> LockedViolations(
        PatchQueriedSiteRequest body,
        bool interim,
        IInterimSiteFields? interimBase = null,
        bool interimAddedInResponse = false,
        IReadOnlyCollection<string>? addable = null
    )
    {
        var supplied = new List<string>();
        bool Addable(string field) => !interim && addable?.Contains(field) == true;
        // RA-856 AC02B: only an interim site the operator adds in the response can have its country and recycling
        // operations set; an existing or submitted one's, and the ORS's, cannot change (sending them back as they
        // are is not a change).
        var detailsLocked = !(interim && interimAddedInResponse);
        if (detailsLocked && body.Country is not null && !string.Equals(body.Country, interimBase?.Country, StringComparison.OrdinalIgnoreCase))
            supplied.Add(ChangeRequestRules.Country);
        if (
            detailsLocked
            && !Addable(ChangeRequestRules.OperationCodes)
            && body.OperationCodes is not null
            && !SameCodes(body.OperationCodes, interimBase?.OperationCodes)
        )
            supplied.Add(ChangeRequestRules.OperationCodes);
        if (body.Coordinates is not null)
            supplied.Add(ChangeRequestRules.Coordinates);
        if (body.BaselCodes is not null && !Addable(BaselCodes))
            supplied.Add(BaselCodes);
        if (body.ConditionsOfExport is not null && !Addable(ChangeRequestRules.ConditionsOfExport))
            supplied.Add(ChangeRequestRules.ConditionsOfExport);
        // An interim site has no rejected loads of its own.
        if (interim && body.RejectedLoadsArrangements is not null)
            supplied.Add(RejectedLoadsArrangements);

        return supplied.ToDictionary(
            field => field,
            field => new[] { $"{field} cannot be changed in response to a query." }
        );
    }

    /// <summary>
    /// The answers' changed values as field keys ("siteName", "interimSites[12].contactName") to values. RA-935: with
    /// the accreditation answers an approved ORS's update added (<see cref="AddedAnswerValues"/>).
    /// </summary>
    public static Dictionary<string, string?> Values(ChangeRequestSiteAnswers answers)
    {
        var values = new Dictionary<string, string?>();
        foreach (var field in OrsFields)
        {
            if (field.Get(answers) is { } value)
                values[field.Key] = value;
        }
        foreach (var (key, value) in AddedAnswerValues(answers))
            values[key] = value;
        foreach (var interim in answers.InterimSites)
        {
            foreach (var field in InterimFields)
            {
                if (field.Get(interim) is { } value)
                    values[InterimKey(interim, field.Key)] = value;
            }
        }
        return values;
    }

    /// <summary>
    /// RA-935: the accreditation answers the item holds that an approved ORS's update may add
    /// (<see cref="AddableOrsFields"/>), each as one value: the Basel/OECD codes comma-joined in order, the recycling
    /// operations comma-joined and sorted (<see cref="JoinCodes"/>, as an interim site's), and conditions of export
    /// "true" or "false". Only an update's can change in a response (the field is locked otherwise), so on any other
    /// item they compare as unchanged.
    /// </summary>
    public static Dictionary<string, string> AddedAnswerValues(ChangeRequestSiteAnswers answers)
    {
        var values = new Dictionary<string, string>();
        if (answers.OperationCodes is { Count: > 0 } operations)
            values[ChangeRequestRules.OperationCodes] = JoinCodes(operations);
        if (answers.BaselCodes is { Count: > 0 } codes)
            values[BaselCodes] = string.Join(',', codes);
        if (answers.ConditionsOfExport is { } conditions)
            values[ChangeRequestRules.ConditionsOfExport] = conditions ? "true" : "false";
        return values;
    }

    public static string InterimKey(int siteId, string field) => $"interimSites[{siteId}].{field}";

    /// <summary>RA-667: an added interim site's field key, by its add change's id.</summary>
    public static string InterimKey(Guid changeId, string field) => $"interimSites[{changeId}].{field}";

    private static string InterimKey(ChangeRequestInterimSiteAnswers answers, string field) =>
        answers.ChangeId is { } changeId ? InterimKey(changeId, field) : InterimKey(answers.SiteId ?? 0, field);

    /// <summary>
    /// The fields whose answer differs from the answers when the query was raised. An answer undone since (back at the
    /// ORS's own value, so stored as none) is a change too: case management still holds the earlier answer.
    /// </summary>
    public static List<string> ChangedFields(ChangeRequestSiteAnswers current, ChangeRequestSiteAnswers? atQuery)
    {
        var before = Values(atQuery ?? new ChangeRequestSiteAnswers());
        var now = Values(current);
        return
        [
            .. now.Where(kv => !before.TryGetValue(kv.Key, out var old) || old != kv.Value).Select(kv => kv.Key),
            .. before.Keys.Where(key => !now.ContainsKey(key)),
        ];
    }

    /// <summary>
    /// The fields a resubmit sends: those that differ from the answers at the query and, when an earlier send was not
    /// recorded as a submission (its save was refused), those that differ from what case management received then.
    /// </summary>
    public static List<string> ChangedFields(ChangeRequestSite item)
    {
        var changed = ChangedFields(item.Answers, item.Query!.AnswersAtQuery);
        if (item.Query.AnswersSent is { } sent)
            changed.AddRange(ChangedFields(item.Answers, sent).Where(key => !changed.Contains(key)));
        changed.AddRange(InterimStructureChanges(item));
        return changed;
    }

    public const string InterimAddedKey = "interimSiteAdded";
    public const string InterimRemovedKey = "interimSiteRemoved";

    /// <summary>
    /// RA-856 AC02B: the interim sites the operator added or removed in response to the query, as keys
    /// ("interimSiteAdded[changeId]", "interimSiteRemoved[siteId or changeId]"), so a response that only adds or removes
    /// one is a change, and the item's audit records it.
    /// </summary>
    public static List<string> InterimStructureChanges(ChangeRequestSite item) =>
    [
        .. ResponseAdditions(item).Select(c => $"{InterimAddedKey}[{c.ChangeId}]"),
        .. ResponseRemovals(item).Select(c => $"{InterimRemovedKey}[{c.InterimSiteId}]"),
        .. ResponseRemovedAdditions(item).Select(c => $"{InterimRemovedKey}[{c.ChangeId}]"),
    ];

    /// <summary>RA-856 AC02B: the interim sites the operator added in the response.</summary>
    public static IEnumerable<InterimSiteChange> ResponseAdditions(ChangeRequestSite item) =>
        item.InterimSiteChanges.Where(c => c.InQueryResponse && c.Action == InterimSiteChangeAction.Add);

    /// <summary>RA-856 AC02B: the existing interim sites the operator removed in the response.</summary>
    public static IEnumerable<InterimSiteChange> ResponseRemovals(ChangeRequestSite item) =>
        item.InterimSiteChanges.Where(c => c.InQueryResponse && c.Action == InterimSiteChangeAction.Remove);

    /// <summary>RA-856 AC02B: the submitted additions the operator removed in the response.</summary>
    public static IEnumerable<InterimSiteChange> ResponseRemovedAdditions(ChangeRequestSite item) =>
        item.Query?.RemovedAdditions ?? [];

    /// <summary>RA-856 AC02B: the number of an existing interim site of the ORS, if it is still on it.</summary>
    public static string? InterimSiteNumber(OverseasSiteModel site, int? interimSiteId) =>
        InterimSiteSync.All(site).FirstOrDefault(i => i.SiteId == interimSiteId)?.SiteNumber;

    /// <summary>
    /// RA-856 AC02B: the operator removes an existing interim site in their response. It replaces the item's change to
    /// that interim site (kept on the removal, so undoing it brings the change back). Not for a site already removed.
    /// </summary>
    public static void RemoveInterimSite(ChangeRequestSite item, InterimSiteModel interim)
    {
        var replaced = item.InterimSiteChanges.Find(c =>
            c.Action == InterimSiteChangeAction.Change && c.InterimSiteId == interim.SiteId
        );
        item.InterimSiteChanges.RemoveAll(c => c.InterimSiteId == interim.SiteId);
        item.InterimSiteChanges.Add(
            new InterimSiteChange
            {
                Action = InterimSiteChangeAction.Remove,
                InterimSiteId = interim.SiteId,
                Previous = InterimSiteDetails.From(interim),
                Proposed = replaced?.Proposed,
                InQueryResponse = true,
            }
        );
    }

    /// <summary>
    /// RA-856 AC02B: takes back, by the id of its change, what the operator did in their response: deletes an interim
    /// site they added, undoes a removal they made (restoring the change it replaced), or restores a removed addition.
    /// Removes, instead, an addition the item was submitted with (it moves to the query's removed additions, which no
    /// grant adds). False when nothing matches.
    /// </summary>
    public static bool RemoveOrUndo(ChangeRequestSite item, Guid changeId)
    {
        var query = item.Query!;
        var restored = query.RemovedAdditions.Find(c => c.ChangeId == changeId);
        if (restored is not null)
        {
            query.RemovedAdditions.Remove(restored);
            item.InterimSiteChanges.Add(restored);
            return true;
        }

        var change = item.InterimSiteChanges.Find(c => c.ChangeId == changeId);
        if (change is null)
            return false;
        if (change.Action == InterimSiteChangeAction.Remove)
        {
            if (!change.InQueryResponse)
                return false;
            item.InterimSiteChanges.Remove(change);
            // The change the removal replaced comes back.
            if (change.Proposed is not null)
                item.InterimSiteChanges.Add(
                    new InterimSiteChange
                    {
                        Action = InterimSiteChangeAction.Change,
                        InterimSiteId = change.InterimSiteId,
                        Previous = change.Previous,
                        Proposed = change.Proposed,
                    }
                );
            return true;
        }
        if (change.Action != InterimSiteChangeAction.Add)
            return false;

        item.InterimSiteChanges.Remove(change);
        if (change.InQueryResponse)
            item.Answers.InterimSites.RemoveAll(a => a.ChangeId == changeId);
        else
            query.RemovedAdditions.Add(change);
        return true;
    }

    /// <summary>
    /// RA-884: the query was closed by a determination, so the response the operator was making to it was never
    /// sent and the regulator never saw it. The item goes back to what case management last received: the answers when
    /// the query was raised (or, after a resubmit whose save was refused, the answers it sent), the interim sites added
    /// and removed and the submitted additions removed in that send (none without one), and no BES file added since
    /// the query that was not sent. A BES file the operator could not remove (one held at the query) is kept. What was
    /// sent and has since gone from the item (another tab, after a refused save) has no copy left to put back, so it
    /// is returned for the caller to report.
    /// </summary>
    public static SentResponseNotRestored DiscardUnsentResponse(ChangeRequestSite item)
    {
        if (item.Query is not { } query)
            return new([], []);

        var sentChangeIds = query.InterimChangeIdsSent.ToHashSet();
        foreach (var change in item.InterimSiteChanges.Where(c => c.InQueryResponse && !sentChangeIds.Contains(c.ChangeId)).ToList())
            RemoveOrUndo(item, change.ChangeId);
        foreach (var removed in query.RemovedAdditions.Where(c => !sentChangeIds.Contains(c.ChangeId)).ToList())
            RemoveOrUndo(item, removed.ChangeId);
        // A submitted addition the send removed and that has been restored since is removed again.
        foreach (var restored in item.InterimSiteChanges.Where(c => !c.InQueryResponse && sentChangeIds.Contains(c.ChangeId)).ToList())
            RemoveOrUndo(item, restored.ChangeId);
        var held = item.InterimSiteChanges.Concat(query.RemovedAdditions).Select(c => c.ChangeId).ToHashSet();

        item.Answers = Clone(query.AnswersSent ?? query.AnswersAtQuery);
        // RA-667: a new ORS is listed by the name its answers give it.
        if (item.IsNewSite && item.Answers.SiteName is { } siteName)
            item.SiteName = siteName;

        var sentFilesGone = SentBesFilesRemoved(item);
        var sentFileIds = query.BesFileIdsAtQuery.Concat(query.BesFileIdsSent).ToHashSet(StringComparer.Ordinal);
        item.BesEvidence?.BesEvidenceUploads.RemoveAll(f => !sentFileIds.Contains(f.FileId));

        return new(sentFilesGone, [.. query.InterimChangeIdsSent.Where(id => !held.Contains(id))]);
    }

    /// <summary>
    /// RA-884: what case management received in a refused save's send that a discard could not put back on the
    /// item, because it has gone from it since: BES files, and interim site changes by their change id.
    /// </summary>
    public sealed record SentResponseNotRestored(List<string> BesFileIds, List<Guid> InterimChangeIds)
    {
        public bool IsEmpty => BesFileIds.Count == 0 && InterimChangeIds.Count == 0;
    }

    /// <summary>Clears what the previous query's response did, when the item is queried again.</summary>
    public static void StartNewRound(ChangeRequestSite item)
    {
        foreach (var change in item.InterimSiteChanges)
            change.InQueryResponse = false;
    }

    /// <summary>
    /// BES files already sent to case management (recorded when a resubmit was refused as a concurrent edit) that are
    /// no longer on the item (removed by another tab). The next resubmit is not "Nothing has changed" for them, and
    /// sends their ids so case management removes them too.
    /// </summary>
    public static List<string> SentBesFilesRemoved(ChangeRequestSite item)
    {
        var held = (item.BesEvidence?.BesEvidenceUploads ?? []).Select(f => f.FileId).ToHashSet();
        return [.. (item.Query?.BesFileIdsSent ?? []).Where(id => !held.Contains(id))];
    }

    /// <summary>BES files on the item that were not there when the query was raised.</summary>
    public static List<BesEvidenceFileModel> NewBesFiles(ChangeRequestSite item) =>
    [
        .. (item.BesEvidence?.BesEvidenceUploads ?? []).Where(f =>
            item.Query is null || !item.Query.BesFileIdsAtQuery.Contains(f.FileId)
        ),
    ];

    public static ChangeRequestSiteAnswers Clone(ChangeRequestSiteAnswers answers) =>
        JsonSerializer.Deserialize<ChangeRequestSiteAnswers>(JsonSerializer.Serialize(answers))!;
}

/// <summary>
/// RA-698: format rules for a queried item's editable values: the required ones cannot be blanked, and the length and
/// email rules are the ORS journey's. Whether a field may be supplied at all (the locked ones may not) is the
/// endpoint's check, which answers 422.
/// </summary>
public class PatchQueriedSiteRequestValidator : AbstractValidator<PatchQueriedSiteRequest>
{
    // The add-ORS journey's limits (OverseasSiteRequestValidatorBase), so what that journey accepts is accepted here.
    private const int MaxLength = 200;
    private const int MaxTownLength = 100;
    private const int MaxEmailLength = 254;
    private const int MaxPhoneLength = 30;
    private const int MaxRejectedLoadsLength = 5000;
    private const int MaxCountryLength = 100;

    private static int LimitOf(string key) =>
        key switch
        {
            QueriedItemRules.TownOrCity => MaxTownLength,
            QueriedItemRules.ContactEmail => MaxEmailLength,
            QueriedItemRules.ContactPhone => MaxPhoneLength,
            ChangeRequestRules.Country => MaxCountryLength,
            QueriedItemRules.RejectedLoadsArrangements => MaxRejectedLoadsLength,
            _ => MaxLength,
        };

    /// <summary>
    /// Set in the validation context's root data to validate an interim site's answers: its required-ness comes from
    /// <see cref="QueriedItemRules.InterimFields"/>, not <see cref="QueriedItemRules.OrsFields"/>.
    /// </summary>
    internal const string InterimContextKey = "interim";

    private static bool IsInterim(ValidationContext<PatchQueriedSiteRequest> context) =>
        context.RootContextData.TryGetValue(InterimContextKey, out var value) && value is true;

    /// <summary>
    /// RA-935: set in the validation context's root data to the ORS fields the queried item may add
    /// (<see cref="QueriedItemRules.AddableOrsFields"/>); only those are held to an add's rules.
    /// </summary>
    internal const string AddableContextKey = "addable";

    private static bool IsAddable(ValidationContext<PatchQueriedSiteRequest> context, string field) =>
        context.RootContextData.TryGetValue(AddableContextKey, out var value)
        && value is IReadOnlyCollection<string> addable
        && addable.Contains(field);

    public PatchQueriedSiteRequestValidator()
    {
        AddRules(QueriedItemRules.OrsFields.Select(f => (f.Key, f.FromBody, f.Required)), interim: false);
        AddRules(QueriedItemRules.InterimFields.Select(f => (f.Key, f.FromBody, f.Required)), interim: true);

        RuleFor(r => r.ContactEmail)
            .EmailAddress()
            .When(r => !string.IsNullOrWhiteSpace(r.ContactEmail))
            .OverridePropertyName(QueriedItemRules.ContactEmail);

        // RA-856 AC02B: an interim site's recycling operations, as the add-interim journey checks them.
        RuleFor(r => r.OperationCodes)
            .Must(codes => codes!.TrueForAll(RecyclingOperationCodes.AllCodes.Contains))
            .WithMessage($"operationCodes must each be one of: {string.Join(", ", RecyclingOperationCodes.AllCodes)}.")
            .Must(codes => RecyclingOperationCodes.HasMandatoryInterimCode(codes!))
            .WithMessage(
                $"operationCodes must include at least one of: {string.Join(", ", RecyclingOperationCodes.InterimCodes)}."
            )
            .When((r, ctx) => IsInterim(ctx) && r.OperationCodes is { Count: > 0 })
            .OverridePropertyName(ChangeRequestRules.OperationCodes);

        // RA-935: the ORS's recycling operations and Basel/OECD codes, which an approved ORS's update may add while the
        // ORS holds none (the endpoint refuses them otherwise), with an add's rules
        // (PatchChangeRequestSiteRequestValidator). Only those the item may add are checked: recycling operations it
        // may not, sent back as the ORS holds them (or empty), are no change, and the endpoint refuses its other ones.
        RuleFor(r => r.OperationCodes)
            .ChangeRequestOperationCodes()
            .When(
                (r, ctx) =>
                    !IsInterim(ctx) && IsAddable(ctx, ChangeRequestRules.OperationCodes) && r.OperationCodes is not null
            )
            .OverridePropertyName(ChangeRequestRules.OperationCodes);
        RuleFor(r => r.BaselCodes)
            .ChangeRequestBaselCodes()
            .When(
                (r, ctx) =>
                    !IsInterim(ctx) && IsAddable(ctx, ChangeRequestRules.BaselCodes) && r.BaselCodes is not null
            )
            .OverridePropertyName(ChangeRequestRules.BaselCodes);
    }

    private void AddRules(
        IEnumerable<(string Key, Func<PatchQueriedSiteRequest, string?> FromBody, bool Required)> fields,
        bool interim
    )
    {
        foreach (var (key, fromBody, required) in fields)
        {
            RuleFor(r => fromBody(r))
                .NotEmpty()
                .WithMessage($"{key} must not be blank.")
                .When((r, ctx) => required && IsInterim(ctx) == interim && fromBody(r) is not null)
                .OverridePropertyName(key);
            RuleFor(r => fromBody(r))
                .MaximumLength(LimitOf(key))
                .When((r, ctx) => IsInterim(ctx) == interim && fromBody(r) is not null)
                .OverridePropertyName(key);
        }
    }
}

public class ResubmitItemRequestValidator : AbstractValidator<ResubmitItemRequest>
{
    public ResubmitItemRequestValidator()
    {
        RuleFor(r => r.FullName).NotEmpty().MaximumLength(MaxLength);
        RuleFor(r => r.JobTitle).NotEmpty().MaximumLength(MaxLength);
    }

    private const int MaxLength = 200;
}

public class QueryFromCaseManagementRequestValidator : AbstractValidator<QueryFromCaseManagementRequest>
{
    public QueryFromCaseManagementRequestValidator() =>
        RuleFor(r => r.Note).NotEmpty().MaximumLength(5000);
}
