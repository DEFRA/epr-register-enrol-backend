using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using FluentValidation;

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
    ];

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

    public static readonly IReadOnlyList<string> LockedInterimFields =
    [
        ChangeRequestRules.Country,
        ChangeRequestRules.OperationCodes,
    ];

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
            };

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
    /// RA-667 task 013: the ORS fields a queried item may change. A new registered ORS has no rejected loads or BES
    /// evidence.
    /// </summary>
    public static IReadOnlyList<string> EditableOrsFieldsOf(ChangeRequestSite item) =>
        item.IsNewSite && !NewOverseasSiteRules.IsSelected(item)
            ? [.. EditableOrsFields.Where(f => f is not (RejectedLoadsArrangements or ChangeRequestRules.BesEvidence))]
            : EditableOrsFields;

    /// <summary>RA-667 task 013: the ORS fields a queried item may not change (and a new registered ORS's rejected loads).</summary>
    public static IReadOnlyList<string> LockedOrsFieldsOf(ChangeRequestSite item) =>
        item.IsNewSite && !NewOverseasSiteRules.IsSelected(item)
            ? [.. LockedOrsFields, RejectedLoadsArrangements]
            : LockedOrsFields;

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

    /// <summary>The locked fields a body supplies, as validation errors keyed by field. Empty when it supplies none.</summary>
    public static Dictionary<string, string[]> LockedViolations(PatchQueriedSiteRequest body, bool interim)
    {
        var supplied = new List<string>();
        if (body.Country is not null)
            supplied.Add(ChangeRequestRules.Country);
        if (body.OperationCodes is not null)
            supplied.Add(ChangeRequestRules.OperationCodes);
        if (body.Coordinates is not null)
            supplied.Add(ChangeRequestRules.Coordinates);
        if (body.BaselCodes is not null)
            supplied.Add(BaselCodes);
        if (body.ConditionsOfExport is not null)
            supplied.Add(ChangeRequestRules.ConditionsOfExport);
        // An interim site has no rejected loads of its own.
        if (interim && body.RejectedLoadsArrangements is not null)
            supplied.Add(RejectedLoadsArrangements);

        return supplied.ToDictionary(
            field => field,
            field => new[] { $"{field} cannot be changed in response to a query." }
        );
    }

    /// <summary>The answers' changed values as field keys ("siteName", "interimSites[12].contactName") to values.</summary>
    public static Dictionary<string, string?> Values(ChangeRequestSiteAnswers answers)
    {
        var values = new Dictionary<string, string?>();
        foreach (var field in OrsFields)
        {
            if (field.Get(answers) is { } value)
                values[field.Key] = value;
        }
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
        return changed;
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

    private static int LimitOf(string key) =>
        key switch
        {
            QueriedItemRules.TownOrCity => MaxTownLength,
            QueriedItemRules.ContactEmail => MaxEmailLength,
            QueriedItemRules.ContactPhone => MaxPhoneLength,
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

    public PatchQueriedSiteRequestValidator()
    {
        AddRules(QueriedItemRules.OrsFields.Select(f => (f.Key, f.FromBody, f.Required)), interim: false);
        AddRules(QueriedItemRules.InterimFields.Select(f => (f.Key, f.FromBody, f.Required)), interim: true);

        RuleFor(r => r.ContactEmail)
            .EmailAddress()
            .When(r => !string.IsNullOrWhiteSpace(r.ContactEmail))
            .OverridePropertyName(QueriedItemRules.ContactEmail);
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
