using System.Text.RegularExpressions;
using EprRegisterEnrolBackend.AccreditationApplication.Services;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: decides what an ORS ID alignment request does to a registration, with no I/O.
///
/// <para>
/// A pair names an overseas reprocessing site (ORS) by the ID it holds now (<c>from</c>) and applies
/// to every year's record of it, so an ORS keeps one ID across years. IDs are registration-wide:
/// two different ORSs may not share one, whatever the years.
/// </para>
///
/// <list type="number">
///   <item><b>Each pair</b> must have a <c>from</c>, a <c>to</c> that is blank or <c>001</c> to
///   <c>999</c>, a <c>from</c> listed once, held by an ORS now (else <c>stale_ors_id</c>) and by
///   only one site in any year (else <c>ambiguous_ors_id</c>). One site can be on several applications of a year, and
///   then changes on each: see <see cref="AreOneSite"/>.</item>
///   <item><b>Clashes</b>, checked once every pair passes: two pairs may not end on the same ID
///   (<c>duplicate_ors_id</c>), and a <c>to</c> may not be held by an ORS outside the request or a
///   new ORS on an open change request (<c>ors_id_taken</c>).</item>
///   <item><b>New IDs</b> for blank <c>to</c>s, in pair order: one above the highest ID held after
///   the change (<see cref="OrsIdGenerator"/>). Pending change-request ORSs count; discarded ones do
///   not, and a discarded ORS whose ID is taken is released.</item>
/// </list>
///
/// Every error found is returned, not just the first. Problems on ORSs the request does not touch
/// (no ID, a malformed ID, two sites sharing one in a year) are warnings and do not stop it.
/// </summary>
public static partial class OrsIdAlignmentPlanner
{
    [GeneratedRegex("^(?!000)[0-9]{3}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex ValidOrsIdPattern();

    /// <summary>Whether <paramref name="orsId"/> is a valid ORS ID: three digits, <c>001</c> to <c>999</c>.</summary>
    public static bool IsValidOrsId(string? orsId) => orsId is not null && ValidOrsIdPattern().IsMatch(orsId);

    public static OrsIdAlignmentResult Plan(OrsIdHoldings holdings, IReadOnlyList<OrsIdPair> pairs)
    {
        ArgumentNullException.ThrowIfNull(holdings);
        ArgumentNullException.ThrowIfNull(pairs);

        var recordsById = holdings
            .Sites.Where(s => !string.IsNullOrWhiteSpace(s.OrsId))
            .GroupBy(s => s.OrsId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var errors = CheckPairs(pairs, recordsById);
        if (errors.Count > 0)
        {
            return new OrsIdAlignmentResult(null, errors);
        }

        var touched = pairs.Select(p => p.From!).ToHashSet(StringComparer.Ordinal);
        var untouchedIds = recordsById.Keys.Where(id => !touched.Contains(id)).ToHashSet(StringComparer.Ordinal);
        var explicitIds = pairs
            .Where(p => !IsBlank(p.To))
            .ToDictionary(p => p.From!, p => p.To!, StringComparer.Ordinal);

        errors = CheckClashes(explicitIds, untouchedIds, holdings.Pending);
        if (errors.Count > 0)
        {
            return new OrsIdAlignmentResult(null, errors);
        }

        var held = untouchedIds.Concat(explicitIds.Values).Concat(holdings.Pending.Select(p => p.OrsId)).ToList();
        var (generatedIds, capacityError) = Generate(pairs, held);
        if (capacityError is not null)
        {
            return new OrsIdAlignmentResult(null, [capacityError]);
        }

        var newIds = explicitIds.Concat(generatedIds).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        return new OrsIdAlignmentResult(BuildPlan(holdings, pairs, recordsById, untouchedIds, newIds), []);
    }

    private static List<OrsIdProblem> CheckPairs(
        IReadOnlyList<OrsIdPair> pairs,
        Dictionary<string, List<OrsSiteRecord>> recordsById
    )
    {
        var errors = new List<OrsIdProblem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var listedTwice = new List<string>();

        foreach (var pair in pairs)
        {
            if (IsBlank(pair.From))
            {
                errors.Add(new(OrsIdProblemKind.Invalid, "from_required", "Every pair needs the ORS ID it changes (from).", []));
                continue;
            }
            var from = pair.From!;
            if (!seen.Add(from) && !listedTwice.Contains(from, StringComparer.Ordinal))
            {
                listedTwice.Add(from);
            }
            if (!IsBlank(pair.To) && !IsValidOrsId(pair.To))
            {
                errors.Add(new(OrsIdProblemKind.Invalid, "invalid_ors_id", $"'{pair.To}' is not an ORS ID: it must be 001 to 999.", [pair.To!]));
            }
            if (!recordsById.TryGetValue(from, out var records))
            {
                errors.Add(new(OrsIdProblemKind.Conflict, "stale_ors_id", $"No ORS on this registration holds '{from}' now.", [from]));
            }
            else if (IsAmbiguous(records))
            {
                errors.Add(
                    new(OrsIdProblemKind.Conflict, "ambiguous_ors_id", $"More than one record in the same year holds '{from}', and they cannot be shown to be one site. Fix it by hand.", [from])
                );
            }
        }

        errors.AddRange(
            listedTwice.Select(from =>
                new OrsIdProblem(OrsIdProblemKind.Unprocessable, "duplicate_from", $"'{from}' is listed more than once.", [from])
            )
        );
        return errors;
    }

    private static List<OrsIdProblem> CheckClashes(
        Dictionary<string, string> explicitIds,
        HashSet<string> untouchedIds,
        IReadOnlyList<PendingOrs> pending
    )
    {
        var errors = new List<OrsIdProblem>();

        foreach (var sameTo in explicitIds.GroupBy(kv => kv.Value, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var froms = sameTo.Select(kv => kv.Key).ToList();
            errors.Add(
                new(
                    OrsIdProblemKind.Conflict,
                    "duplicate_ors_id",
                    $"{string.Join(" and ", froms.Select(f => $"'{f}'"))} would all end on '{sameTo.Key}'.",
                    [sameTo.Key, .. froms]
                )
            );
        }

        foreach (var (from, to) in explicitIds.Where(kv => kv.Key != kv.Value))
        {
            if (untouchedIds.Contains(to))
            {
                errors.Add(
                    new(OrsIdProblemKind.Conflict, "ors_id_taken", $"'{to}' is held by an ORS that is not in this request.", [to])
                );
            }
            var pendingHolders = pending.Where(p => p.OrsId == to).Select(p => p.ChangeRequestReference).ToList();
            if (pendingHolders.Count > 0)
            {
                errors.Add(
                    new(
                        OrsIdProblemKind.Conflict,
                        "ors_id_taken",
                        $"'{to}' is held by a new ORS on an open change request ({string.Join(", ", pendingHolders)}), so '{from}' cannot have it.",
                        [to, .. pendingHolders]
                    )
                );
            }
        }
        return errors;
    }

    private static (Dictionary<string, string> Generated, OrsIdProblem? CapacityError) Generate(
        IReadOnlyList<OrsIdPair> pairs,
        List<string> held
    )
    {
        var generated = new Dictionary<string, string>(StringComparer.Ordinal);
        var noRoom = new List<string>();
        foreach (var pair in pairs.Where(p => IsBlank(p.To)))
        {
            var next = OrsIdGenerator.GenerateNext(held);
            if (next.CapacityExceeded)
            {
                noRoom.Add(pair.From!);
                continue;
            }
            generated[pair.From!] = next.OrsId!;
            held.Add(next.OrsId!);
        }

        return noRoom.Count == 0
            ? (generated, null)
            : (
                generated,
                new OrsIdProblem(OrsIdProblemKind.Unprocessable, "ors_id_capacity_exceeded", "There is no room for new ORS IDs above 999.", noRoom)
            );
    }

    private static OrsIdAlignmentPlan BuildPlan(
        OrsIdHoldings holdings,
        IReadOnlyList<OrsIdPair> pairs,
        Dictionary<string, List<OrsSiteRecord>> recordsById,
        HashSet<string> untouchedIds,
        Dictionary<string, string> newIds
    )
    {
        var pairResults = new List<OrsIdPairResult>();
        var siteChanges = new List<OrsSiteRecordChange>();
        foreach (var pair in pairs)
        {
            var from = pair.From!;
            var to = newIds[from];
            var records = recordsById[from];
            var latest = records.OrderBy(r => r.Year).Last();
            var outcome = OutcomeOf(pair, from, to);

            pairResults.Add(
                new(from, to, outcome, latest.SiteName, latest.Country, records.Select(r => r.Year).Distinct().Order().ToList())
            );
            if (to != from)
            {
                siteChanges.AddRange(records.Select(r => new OrsSiteRecordChange(r, to)));
            }
        }

        var takenIds = siteChanges.Select(c => c.NewOrsId).ToHashSet(StringComparer.Ordinal);
        // A discarded ORS that legacy still holds under a "from" is being moved, not released.
        var movingIds = siteChanges.Select(c => c.Site.OrsId!).ToHashSet(StringComparer.Ordinal);
        var released = holdings
            .Discarded.Where(d => takenIds.Contains(d.OrsId) && !movingIds.Contains(d.OrsId))
            .ToList();

        return new OrsIdAlignmentPlan(pairResults, siteChanges, released, Warnings(holdings.Sites, recordsById, untouchedIds));
    }

    private static List<OrsIdProblem> Warnings(
        IReadOnlyList<OrsSiteRecord> sites,
        Dictionary<string, List<OrsSiteRecord>> recordsById,
        HashSet<string> untouchedIds
    )
    {
        var warnings = sites
            .Where(s => string.IsNullOrWhiteSpace(s.OrsId))
            .Select(s =>
                new OrsIdProblem(
                    OrsIdProblemKind.Unprocessable,
                    "ors_id_missing",
                    $"Site {s.SiteId} on the {s.Year} application {s.ApplicationId} has no ORS ID.",
                    []
                )
            )
            .ToList();

        foreach (var id in untouchedIds.Order(StringComparer.Ordinal))
        {
            if (!IsValidOrsId(id))
            {
                warnings.Add(new(OrsIdProblemKind.Unprocessable, "ors_id_malformed", $"'{id}' is not a valid ORS ID.", [id]));
            }
            if (IsAmbiguous(recordsById[id]))
            {
                warnings.Add(new(OrsIdProblemKind.Conflict, "ambiguous_ors_id", $"More than one record in the same year holds '{id}', and they cannot be shown to be one site.", [id]));
            }
        }
        return warnings;
    }

    private static bool IsAmbiguous(List<OrsSiteRecord> recordsOfOneId) =>
        recordsOfOneId.GroupBy(r => r.Year).Any(year => !AreOneSite([.. year]));

    /// <summary>
    /// Whether one year's records of an ORS ID are one site: each on its own application, as when an operator withdraws
    /// an application and starts again, and all with the same name, address and country now. A record lacking any of
    /// those is not shown to be the same site as another.
    /// </summary>
    /// <remarks>
    /// The ORS ID is no proof by itself: Re/Ex and this service both give them out. Nor are the details a record was
    /// seeded with, because an operator can edit a site into a different one and it keeps its ID.
    /// </remarks>
    private static bool AreOneSite(List<OrsSiteRecord> records) =>
        records.Count == 1
        || (
            records.DistinctBy(r => r.ApplicationId).Count() == records.Count
            && records.TrueForAll(r => !IsBlank(r.SiteName) && !IsBlank(r.Address) && !IsBlank(r.Country))
            && records.DistinctBy(r => (Normalise(r.SiteName), Normalise(r.Address), Normalise(r.Country))).Count() == 1
        );

    private static string Normalise(string? value) => (value ?? "").Trim().ToUpperInvariant();

    private static OrsIdChangeOutcome OutcomeOf(OrsIdPair pair, string from, string to)
    {
        if (IsBlank(pair.To))
        {
            return OrsIdChangeOutcome.Generated;
        }
        return to == from ? OrsIdChangeOutcome.Unchanged : OrsIdChangeOutcome.Corrected;
    }

    private static bool IsBlank(string? value) => string.IsNullOrWhiteSpace(value);
}
