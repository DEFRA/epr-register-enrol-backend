using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>Who made an ORS ID alignment, and why, for the domain model's change records.</summary>
public sealed record OrsIdChangeContext(string? ChangedBy, string Reason);

/// <summary>
/// RA-867: writes an ORS ID alignment's new IDs to the domain model, inside the alignment's transaction and before the
/// dual-write sync, so the sync finds each corrected ORS by its new ID and creates nothing.
///
/// <list type="number">
///   <item>Each ORS is renumbered in place: a new version of the same entity, so every application's and
///   Accreditation's link to it stays valid.</item>
///   <item>Only one current ORS of a registration may hold an ID. A discarded ORS whose ID is needed is released
///   (cleared) first, and an ORS whose new ID another ORS in the change still holds is cleared on the way, so a swap
///   never holds the same ID twice.</item>
///   <item>Each Accreditation's copy of a corrected ID (<see cref="AccreditationOverseasSiteEntry.OrsId"/>) is updated:
///   the sync never rewrites an existing Accreditation.</item>
/// </list>
///
/// Every change is recorded with <see cref="ChangeReason.OrsIdCorrected"/>. An ID held by a model ORS outside the
/// change is refused (<c>ors_id_taken</c>); a model with no ORS holding an old ID is out of step with legacy, which is
/// a fault, so it throws and the whole alignment rolls back.
/// </summary>
public sealed class OrsIdModelWriter(ApplicationGroupStores stores)
{
    public async Task WriteAsync(
        string reExRegistrationId,
        IReadOnlyDictionary<string, string> newIdsByOldId,
        IReadOnlyList<DiscardedOrs> released,
        OrsIdChangeContext context,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var changes = newIdsByOldId.Where(kv => kv.Key != kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        if (changes.Count == 0 && released.Count == 0)
        {
            return;
        }

        var registration =
            await stores.Registrations.Versions.FindCurrentAsync(
                Builders<RegistrationEntity>.Filter.Eq(r => r.ReExRegistrationId, reExRegistrationId),
                session,
                cancellationToken
            ) ?? throw new InvalidOperationException("The domain model has no Registration for this registration.");

        var current = await stores.OverseasSites.Versions.FindAllCurrentAsync(
            Builders<OverseasSiteEntity>.Filter.Eq(o => o.RegistrationId, registration.EntityId),
            session,
            cancellationToken
        );
        var moving = MovingOrss(current, changes);
        // An ORS that is moving is renumbered, never also released.
        var releasedIds = released
            .Select(d => ObjectId.Parse(d.EntityId))
            .Where(id => moving.Values.All(o => o.EntityId != id))
            .ToHashSet();
        RefuseIdsHeldOutsideTheChange(current, changes, moving, releasedIds);

        foreach (var discarded in current.Where(o => releasedIds.Contains(o.EntityId) && o.OrsId is not null))
        {
            await SetOrsIdAsync(discarded, null, Change(context, discarded.OrsId!, ""), session, cancellationToken);
        }

        // Clear, first, every ORS whose new ID another moving ORS still holds, so no two hold one ID at once.
        var heldByAnotherMover = changes.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var (oldId, ors) in moving.ToList())
        {
            if (heldByAnotherMover.Contains(changes[oldId]))
            {
                moving[oldId] = await SetOrsIdAsync(ors, null, Change(context, oldId, ""), session, cancellationToken);
            }
        }

        foreach (var (oldId, ors) in moving)
        {
            await SetOrsIdAsync(ors, changes[oldId], Change(context, oldId, changes[oldId]), session, cancellationToken);
        }

        await CorrectAccreditationsAsync(
            registration.EntityId,
            moving.ToDictionary(kv => kv.Value.EntityId, kv => (From: kv.Key, To: changes[kv.Key])),
            context,
            session,
            cancellationToken
        );
    }

    private static Dictionary<string, OverseasSiteEntity> MovingOrss(
        List<OverseasSiteEntity> current,
        Dictionary<string, string> changes
    )
    {
        var moving = new Dictionary<string, OverseasSiteEntity>(StringComparer.Ordinal);
        foreach (var oldId in changes.Keys)
        {
            moving[oldId] =
                current.SingleOrDefault(o => o.OrsId == oldId)
                ?? throw new InvalidOperationException(
                    "The domain model has no current ORS holding an ID the alignment corrects."
                );
        }
        return moving;
    }

    private static void RefuseIdsHeldOutsideTheChange(
        List<OverseasSiteEntity> current,
        Dictionary<string, string> changes,
        Dictionary<string, OverseasSiteEntity> moving,
        HashSet<ObjectId> releasedIds
    )
    {
        var changing = moving.Values.Select(o => o.EntityId).Concat(releasedIds).ToHashSet();
        var taken = changes
            .Values.Where(newId => current.Any(o => o.OrsId == newId && !changing.Contains(o.EntityId)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (taken.Count > 0)
        {
            throw new OrsIdAlignmentRefusedException(
                StatusCodes.Status409Conflict,
                new OrsIdProblem(
                    OrsIdProblemKind.Conflict,
                    "ors_id_taken",
                    $"{string.Join(", ", taken.Select(t => $"'{t}'"))} is held by another ORS in the domain model.",
                    taken
                )
            );
        }
    }

    private async Task<OverseasSiteEntity> SetOrsIdAsync(
        OverseasSiteEntity ors,
        string? orsId,
        ChangeInfo change,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        ors.OrsId = orsId;
        var written = await stores.OverseasSites.Versions.UpdateAsync(ors, ors.Version, change, session, cancellationToken);
        return written.Entity;
    }

    private async Task CorrectAccreditationsAsync(
        ObjectId registrationEntityId,
        Dictionary<ObjectId, (string From, string To)> correctedByOrs,
        OrsIdChangeContext context,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var accreditations = await stores.Accreditations.Versions.FindAllCurrentAsync(
            Builders<AccreditationEntity>.Filter.Eq(a => a.RegistrationId, registrationEntityId),
            session,
            cancellationToken
        );
        foreach (var accreditation in accreditations)
        {
            var corrected = accreditation
                .AccreditationOverseasSites.Where(e => correctedByOrs.ContainsKey(e.OverseasSiteId))
                .ToList();
            if (corrected.Count == 0)
            {
                continue;
            }
            foreach (var entry in corrected)
            {
                entry.OrsId = correctedByOrs[entry.OverseasSiteId].To;
            }
            var first = correctedByOrs[corrected[0].OverseasSiteId];
            await stores.Accreditations.Versions.UpdateAsync(
                accreditation,
                accreditation.Version,
                Change(context, first.From, first.To),
                session,
                cancellationToken
            );
        }
    }

    private static ChangeInfo Change(OrsIdChangeContext context, string from, string to) =>
        new()
        {
            Reason = ChangeReason.OrsIdCorrected,
            ChangedBy = context.ChangedBy,
            Details = new Dictionary<string, string>
            {
                ["from"] = from,
                ["to"] = to,
                ["reason"] = context.Reason,
            },
        };
}
