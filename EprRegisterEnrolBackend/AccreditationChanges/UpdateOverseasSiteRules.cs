using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Utils;
using FluentValidation.Results;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-682 rules for an update-overseas-site item, which changes an approved ORS's details and interim sites: what
/// is locked (AC02), how interim site changes are recorded (AC04), the rebase onto the ORS at submit (AC07), and
/// what an update can be missing. The rules every item shares (charging, grouping, BES evidence) stay in
/// <see cref="ChangeRequestRules"/>.
/// </summary>
public static class UpdateOverseasSiteRules
{
    /// <summary>
    /// RA-682: whether an update item changes anything: its ORS's details, an interim site, or new BES evidence.
    /// RA-935: or an accreditation answer its ORS lacked (<see cref="AddableFields"/>).
    /// </summary>
    public static bool HasChanges(ChangeRequestSite requestSite) =>
        requestSite.InterimSiteChanges.Count > 0
        || requestSite.Proposed != requestSite.Previous
        || requestSite.BesEvidence is { BesEvidenceUploads.Count: > 0 }
        || AddsAnswers(requestSite.Answers);

    private static bool AddsAnswers(ChangeRequestSiteAnswers answers) =>
        answers.BaselCodes is { Count: > 0 } || answers.OperationCodes is { Count: > 0 } || answers.ConditionsOfExport is not null;

    /// <summary>
    /// An update's details are validated as they are patched and its locked fields can't change, so it can only be
    /// missing a change, its ORS, if that is no longer approved, or a clean scan of new BES evidence. RA-935: and each
    /// required accreditation answer its ORS lacks (<see cref="AddableFields"/>) until the update adds it.
    /// </summary>
    public static List<string> MissingFields(OverseasSiteModel? site, ChangeRequestSite requestSite, MaterialType material)
    {
        // RA-683: a registered ORS's update is of a Registered ORS, which no field of it is locked on.
        var expected = requestSite.IsRegisteredUpdate
            ? SiteAccreditationStatus.Registered
            : SiteAccreditationStatus.Approved;
        if (site is null || ChangeRequestRules.AccreditationStatus(site) != expected)
            return [ChangeRequestRules.Site];
        var missing = new List<string>();
        if (!HasChanges(requestSite))
            missing.Add(ChangeRequestRules.Changes);
        missing.AddRange(MissingAnswers(site, requestSite, material));
        var uploadedEvidence = requestSite.BesEvidence is { BesEvidenceUploads.Count: > 0 };
        if (uploadedEvidence && !ChangeRequestRules.HasCleanBesEvidence(requestSite.BesEvidence))
            missing.Add(ChangeRequestRules.BesEvidence);
        return missing;
    }

    /// <summary>
    /// RA-935: the required accreditation answers the update may add (<see cref="AddableFields(OverseasSiteModel?,
    /// ChangeRequestSite, MaterialType)"/>) that it has not yet added, in the order the ORS's summary shows them.
    /// </summary>
    public static List<string> MissingAnswers(OverseasSiteModel? site, ChangeRequestSite requestSite, MaterialType material) =>
        [.. AddableFields(site, requestSite, material).Where(field => !Added(requestSite.Answers, field))];

    // RA-935: whether the update has added an answer for the field.
    private static bool Added(ChangeRequestSiteAnswers answers, string field) =>
        field switch
        {
            ChangeRequestRules.BaselCodes => answers.BaselCodes is { Count: > 0 },
            ChangeRequestRules.OperationCodes => answers.OperationCodes is { Count: > 0 },
            ChangeRequestRules.ConditionsOfExport => answers.ConditionsOfExport is not null,
            _ => false,
        };

    // RA-682 AC02: a locked value may be sent back as the form shows it, but not changed. A blank one matches a stored
    // value that is blank or missing, and both sides are trimmed: the form can't tell them apart.
    private static bool SameText(string? sent, string? stored) =>
        (sent?.Trim() ?? "") == (stored?.Trim() ?? "");

    private static bool SameCodes(IEnumerable<string>? sent, IEnumerable<string>? stored) =>
        (sent ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(stored ?? []);

    private static readonly string[] s_lockedOrsFields =
    [
        ChangeRequestRules.Country,
        ChangeRequestRules.Coordinates,
        ChangeRequestRules.OperationCodes,
        ChangeRequestRules.ConditionsOfExport,
        ChangeRequestRules.BaselCodes,
        ChangeRequestRules.RejectedLoadsArrangements,
    ];

    /// <summary>
    /// RA-935: the accreditation answers an update of an approved ORS may add because the ORS holds none, as RA-492's
    /// add may (<see cref="ChangeRequestRules.LockedFields"/>): its Basel/OECD codes, recycling operations and, for
    /// steel and aluminium only, conditions of export. Each is required, so each is also missing until it is added
    /// (<see cref="MissingFields"/>). Judged against the ORS, not the item, so an added value stays editable. None on a
    /// registered ORS's update (RA-683), which locks nothing, or on an ORS that is not approved.
    /// </summary>
    public static List<string> AddableFields(OverseasSiteModel? site, ChangeRequestSite requestSite, MaterialType material) =>
        requestSite.IsRegisteredUpdate ? [] : AddableFields(site, material);

    /// <summary>RA-935: the answers an update of the ORS may add (as above), before any update of it is started.</summary>
    public static List<string> AddableFields(OverseasSiteModel? site, MaterialType material)
    {
        if (site is null || ChangeRequestRules.AccreditationStatus(site) != SiteAccreditationStatus.Approved)
            return [];
        // In the order the ORS's summary shows them.
        var addable = new List<string>();
        if (site.OperationCodes is not { Count: > 0 })
            addable.Add(ChangeRequestRules.OperationCodes);
        if (ChangeRequestRules.HeldBaselCodes(site).Count == 0)
            addable.Add(ChangeRequestRules.BaselCodes);
        if (ConditionsOfExportRule.AppliesTo(material) && site.ConditionsOfExport is null)
            addable.Add(ChangeRequestRules.ConditionsOfExport);
        return addable;
    }

    /// <summary>
    /// RA-935: the update's added accreditation answers (<see cref="AddableFields"/>) that the ORS still holds none of,
    /// which its grant writes onto it as an add's supplied answers are (<see cref="ChangeRequestGrant"/>). One the ORS
    /// has come to hold since is left out, so a held value is never overwritten and a grant run again adds nothing.
    /// </summary>
    public static ChangeRequestSiteAnswers AnswersToGrant(OverseasSiteModel site, ChangeRequestSiteAnswers answers) =>
        new()
        {
            BaselCodes =
                ChangeRequestRules.HeldBaselCodes(site).Count == 0 && answers.BaselCodes is { Count: > 0 } codes
                    ? [.. codes]
                    : null,
            OperationCodes =
                site.OperationCodes is not { Count: > 0 } && answers.OperationCodes is { Count: > 0 } operations
                    ? [.. operations]
                    : null,
            ConditionsOfExport = site.ConditionsOfExport is null ? answers.ConditionsOfExport : null,
        };

    /// <summary>
    /// RA-935: the answers a PATCH adds to an update, for the fields it may add (<see cref="AddableFields"/>): Basel
    /// codes normalised as an add's are. A field not sent keeps the item's answer.
    /// </summary>
    public static void ApplyAddedAnswers(
        ChangeRequestSiteAnswers answers,
        PatchChangeRequestSiteRequest body,
        IReadOnlyCollection<string> addable
    ) =>
        ApplyAddedAnswers(answers, (body.BaselCodes, body.OperationCodes, body.ConditionsOfExport), addable);

    /// <summary>RA-935: as above, for a response to a query on the update (<see cref="QueriedItemRules.AddableOrsFields"/>).</summary>
    public static void ApplyAddedAnswers(
        ChangeRequestSiteAnswers answers,
        PatchQueriedSiteRequest body,
        IReadOnlyCollection<string> addable
    ) =>
        ApplyAddedAnswers(answers, (body.BaselCodes, body.OperationCodes, body.ConditionsOfExport), addable);

    private static void ApplyAddedAnswers(
        ChangeRequestSiteAnswers answers,
        (List<string>? BaselCodes, List<string>? OperationCodes, bool? ConditionsOfExport) sent,
        IReadOnlyCollection<string> addable
    )
    {
        if (addable.Contains(ChangeRequestRules.BaselCodes) && sent.BaselCodes is not null)
            answers.BaselCodes = BaselOecdCodes.Normalise(sent.BaselCodes);
        if (addable.Contains(ChangeRequestRules.OperationCodes) && sent.OperationCodes is not null)
            answers.OperationCodes = [.. sent.OperationCodes];
        if (addable.Contains(ChangeRequestRules.ConditionsOfExport) && sent.ConditionsOfExport is not null)
            answers.ConditionsOfExport = sent.ConditionsOfExport;
    }

    // RA-682's AC02 locks the ORS's own fields; locking an interim site's as well is still to be confirmed with product.
    private static readonly string[] s_lockedInterimFields =
    [
        nameof(AddInterimSiteRequest.Country),
        nameof(AddInterimSiteRequest.OperationCodes),
    ];

    private const string LockedOrsFieldMessage = "can't be changed for an approved overseas site.";

    /// <summary>
    /// RA-682 AC02: validation errors with those on an update's locked ORS fields left out. The form echoes the locked
    /// values back from read-only inputs, blank when the ORS has none, so they are checked against the ORS instead
    /// (<see cref="ChangedLockedOrsFields"/>). RA-935: a field the update may add (<see cref="AddableFields"/>) is a new
    /// value, so its errors stay.
    /// </summary>
    public static Dictionary<string, string[]> WithoutLockedOrsFieldErrors(
        ValidationResult validation,
        IReadOnlyCollection<string>? addable = null
    ) => WithoutErrorsOn(validation, [.. s_lockedOrsFields.Where(f => addable?.Contains(f) != true)]);

    /// <summary>
    /// RA-682 AC04: validation errors with those on a changed interim site's country and recycling operations left
    /// out. They stay as they are (<see cref="ChangedLockedInterimFields"/>), so the create rules don't apply: an
    /// interim site from before RA-486 has no recycling operations, which the create rules would refuse.
    /// </summary>
    public static Dictionary<string, string[]> WithoutLockedInterimFieldErrors(ValidationResult validation) =>
        WithoutErrorsOn(validation, s_lockedInterimFields);

    // A list's rules report each element as "Field[0]", so a field's errors are matched on its name or that prefix.
    private static Dictionary<string, string[]> WithoutErrorsOn(ValidationResult validation, string[] fields) =>
        validation
            .Errors.Where(e =>
                !fields.Any(f =>
                    e.PropertyName.Equals(f, StringComparison.OrdinalIgnoreCase)
                    || e.PropertyName.StartsWith(f + "[", StringComparison.OrdinalIgnoreCase)
                )
            )
            .GroupBy(e => e.PropertyName)
            .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray());

    /// <summary>
    /// RA-682 AC02: the locked fields an update's PATCH would change on the approved ORS, as validation errors. RA-667:
    /// Basel codes and rejected loads, which the body takes for an add, are locked too. BES isn't in the body at all.
    /// RA-935: a field the update may add (<see cref="AddableFields"/>) isn't locked.
    /// </summary>
    public static Dictionary<string, string[]> ChangedLockedOrsFields(
        OverseasSiteModel site,
        PatchChangeRequestSiteRequest body,
        IReadOnlyCollection<string>? addable = null
    )
    {
        var changed = new Dictionary<string, string[]>();
        void Locked(string field, bool isChanged)
        {
            if (isChanged && addable?.Contains(field) != true)
                changed[field] = [$"{field} {LockedOrsFieldMessage}"];
        }
        Locked(ChangeRequestRules.Country, body.Country is not null && !SameText(body.Country, site.Country));
        Locked(
            ChangeRequestRules.Coordinates,
            // RA-914: the body arrives trimmed to 10 d.p., so a held value with more is compared trimmed too.
            body.Coordinates is not null
                && !SameText(body.Coordinates, CoordinatesValidation.TrimToMaxDecimalPlaces(site.Coordinates))
        );
        Locked(
            ChangeRequestRules.OperationCodes,
            body.OperationCodes is not null && !SameCodes(body.OperationCodes, site.OperationCodes)
        );
        Locked(
            ChangeRequestRules.ConditionsOfExport,
            body.ConditionsOfExport is { } conditions && conditions != site.ConditionsOfExport
        );
        Locked(
            ChangeRequestRules.BaselCodes,
            body.BaselCodes is not null
                && !SameCodes(
                    BaselOecdCodes.Normalise(body.BaselCodes),
                    BaselOecdCodes.Normalise(ChangeRequestRules.HeldBaselCodes(site))
                )
        );
        Locked(
            ChangeRequestRules.RejectedLoadsArrangements,
            body.RejectedLoadsArrangements is not null
                && !SameText(body.RejectedLoadsArrangements, site.RepatriatedLoads)
        );
        return changed;
    }

    /// <summary>
    /// RA-683: a registered ORS update's proposed details with what a question page sent applied: each value
    /// trimmed, a blank optional one cleared and anything not sent unchanged, as a new ORS's steps keep theirs.
    /// </summary>
    public static OverseasSiteDetails ApplyRegisteredDetails(OverseasSiteDetails proposed, NewOverseasSiteRequest sent)
    {
        var details = proposed with
        {
            OperationCodes = sent.OperationCodes is null ? proposed.OperationCodes : [.. sent.OperationCodes],
        };
        var values = new Dictionary<string, string?>
        {
            [nameof(OverseasSiteDetails.SiteName)] = sent.SiteName,
            [nameof(OverseasSiteDetails.AddressLine1)] = sent.AddressLine1,
            [nameof(OverseasSiteDetails.AddressLine2)] = sent.AddressLine2,
            [nameof(OverseasSiteDetails.TownOrCity)] = sent.TownOrCity,
            [nameof(OverseasSiteDetails.StateOrRegion)] = sent.StateOrRegion,
            [nameof(OverseasSiteDetails.Postcode)] = sent.Postcode,
            [nameof(OverseasSiteDetails.Country)] = sent.Country,
            [nameof(OverseasSiteDetails.Coordinates)] = sent.Coordinates,
            [nameof(OverseasSiteDetails.ContactName)] = sent.ContactName,
            [nameof(OverseasSiteDetails.ContactEmail)] = sent.ContactEmail,
            [nameof(OverseasSiteDetails.ContactPhone)] = sent.ContactPhone,
        };
        return OverseasSiteDetails.Fields.Aggregate(
            details,
            (current, field) =>
                values.TryGetValue(field.Name, out var value) && value is not null
                    ? field.Set(current, field.Clean(value))
                    : current
        );
    }

    /// <summary>
    /// RA-682: an update's proposed details with the details a PATCH sent applied. Absent means unchanged; an optional
    /// line (address line 2, phone) is cleared with a blank value.
    /// </summary>
    public static OverseasSiteDetails ApplyDetails(OverseasSiteDetails proposed, OverseasSiteDetails sent) =>
        OverseasSiteDetails.Fields.Aggregate(
            proposed,
            (details, field) => field.Get(sent) is { } value ? field.Set(details, field.Clean(value)) : details
        );

    /// <summary>
    /// RA-682: the locked fields a change to an interim site would change: its country and recycling operations stay
    /// as they are, as the ORS's own do (AC02).
    /// </summary>
    public static Dictionary<string, string[]> ChangedLockedInterimFields(
        InterimSiteModel interim,
        AddInterimSiteRequest body
    )
    {
        var changed = new Dictionary<string, string[]>();
        if (!SameText(body.Country, interim.Country))
            changed[nameof(AddInterimSiteRequest.Country)] = ["An interim site's country can't be changed."];
        if (!SameCodes(body.OperationCodes, interim.OperationCodes))
            changed[nameof(AddInterimSiteRequest.OperationCodes)] =
            [
                "An interim site's recycling operations can't be changed.",
            ];
        return changed;
    }

    /// <summary>
    /// RA-682 AC04: the update's change to one existing interim site. There is at most one per interim site: a change
    /// replaces a removal, and a change back to what the site holds drops it. The interim site keeps its own country
    /// and recycling operations, whatever the form sent back for them.
    /// </summary>
    public static void SetInterimChange(ChangeRequestSite item, InterimSiteModel interim, InterimSiteDetails changed)
    {
        item.InterimSiteChanges.RemoveAll(c => c.InterimSiteId == interim.SiteId);
        var previous = InterimSiteDetails.From(interim);
        var proposed = changed with { Country = previous.Country, OperationCodes = previous.OperationCodes };
        if (proposed != previous)
            item.InterimSiteChanges.Add(
                new InterimSiteChange
                {
                    Action = InterimSiteChangeAction.Change,
                    InterimSiteId = interim.SiteId,
                    Previous = previous,
                    Proposed = proposed,
                }
            );
    }

    /// <summary>RA-682 AC04: the update removes one existing interim site, in place of any change to it.</summary>
    public static void SetInterimRemoval(ChangeRequestSite item, InterimSiteModel interim)
    {
        item.InterimSiteChanges.RemoveAll(c => c.InterimSiteId == interim.SiteId);
        item.InterimSiteChanges.Add(
            new InterimSiteChange
            {
                Action = InterimSiteChangeAction.Remove,
                InterimSiteId = interim.SiteId,
                Previous = InterimSiteDetails.From(interim),
            }
        );
    }

    /// <summary>The ORS's interim site by id, active, whether it is in the list or only in the pre-RA-603 mirror.</summary>
    public static InterimSiteModel? ActiveInterimSite(OverseasSiteModel site, int interimSiteId) =>
        InterimSiteSync.Active(site).FirstOrDefault(i => i.SiteId == interimSiteId);

    // A detail the operator didn't change follows the ORS; one they did keeps their value.
    private static string? Follow(string? mine, string? was, string? now) => mine == was ? now : mine;

    private static List<string>? FollowCodes(List<string>? mine, List<string>? was, List<string>? now) =>
        OverseasSiteDetails.SameCodes(mine, was) ? now : mine;

    /// <summary>
    /// RA-782: the ORS's details once an approved update is granted on them: each detail the update changed takes its
    /// proposed value, and every other keeps the ORS's own, so a change made to it since the update was submitted
    /// is not undone.
    /// </summary>
    public static OverseasSiteDetails GrantedDetails(OverseasSiteDetails current, ChangeRequestSite item)
    {
        var previous = item.Previous ?? current;
        var proposed = item.Proposed ?? previous;
        return OverseasSiteDetails
            .Fields.Aggregate(
                current,
                (details, field) =>
                    field.Set(details, Follow(field.Get(proposed), field.Get(previous), field.Get(details)))
            )
            .WithCodes(FollowCodes(proposed.OperationCodes, previous.OperationCodes, current.OperationCodes));
    }

    /// <summary>
    /// RA-682 AC07: takes an update's previous details from the ORS as it stands at submit, so the history and Case
    /// Management see the values the change replaces. A detail the operator didn't change follows the ORS; one they did
    /// keeps their value. A change to an interim site is rebased the same way, and dropped if it no longer changes
    /// anything. Only for an item Case Management can't already hold: a held one would be replayed as first sent.
    /// </summary>
    public static void RebaseOnCurrent(ChangeRequestSite item, OverseasSiteModel site)
    {
        var current = item.IsRegisteredUpdate ? OverseasSiteDetails.FromRegistered(site) : OverseasSiteDetails.From(site);
        var before = item.Previous ?? current;
        var proposed = item.Proposed ?? before;
        item.Proposed = OverseasSiteDetails
            .Fields.Aggregate(
                proposed,
                (details, field) =>
                    field.Set(details, Follow(field.Get(proposed), field.Get(before), field.Get(current)))
            )
            .WithCodes(FollowCodes(proposed.OperationCodes, before.OperationCodes, current.OperationCodes));
        item.Previous = current;
        RebaseInterimChanges(item, site);
    }

    /// <summary>
    /// The item's changes to existing interim sites rebased on them as they are now: a detail the operator didn't
    /// change follows the site, and a change that no longer changes anything is dropped. RA-667: an add's too.
    /// </summary>
    public static void RebaseInterimChanges(ChangeRequestSite item, OverseasSiteModel site)
    {
        foreach (var change in item.InterimSiteChanges.Where(c => c.InterimSiteId is not null).ToList())
        {
            if (ActiveInterimSite(site, change.InterimSiteId!.Value) is { } interim && RebaseInterimChange(change, interim))
                item.InterimSiteChanges.Remove(change);
        }
    }

    // Rebases one interim site change on the interim site as it is now; true when it no longer changes anything.
    private static bool RebaseInterimChange(InterimSiteChange change, InterimSiteModel interim)
    {
        var was = change.Previous;
        var now = InterimSiteDetails.From(interim);
        change.Previous = now;
        if (change.Action != InterimSiteChangeAction.Change || was is null || change.Proposed is not { } mine)
            return false;
        change.Proposed = mine with
        {
            SiteName = Follow(mine.SiteName, was.SiteName, now.SiteName)!,
            AddressLine1 = Follow(mine.AddressLine1, was.AddressLine1, now.AddressLine1)!,
            AddressLine2 = Follow(mine.AddressLine2, was.AddressLine2, now.AddressLine2),
            TownOrCity = Follow(mine.TownOrCity, was.TownOrCity, now.TownOrCity)!,
            StateOrRegion = Follow(mine.StateOrRegion, was.StateOrRegion, now.StateOrRegion),
            Postcode = Follow(mine.Postcode, was.Postcode, now.Postcode),
            ContactName = Follow(mine.ContactName, was.ContactName, now.ContactName)!,
            ContactEmail = Follow(mine.ContactEmail, was.ContactEmail, now.ContactEmail)!,
            ContactPhone = Follow(mine.ContactPhone, was.ContactPhone, now.ContactPhone)!,
            Country = now.Country,
            OperationCodes = now.OperationCodes,
        };
        return change.Proposed == now;
    }
}
