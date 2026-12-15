using System.Globalization;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: writes an ORS ID alignment's new IDs to the legacy applications.
///
/// <para>
/// In each application, every site holding an old ID gets its new one, and so does every copy of it in the site's
/// undo stack (<c>previousSites</c>), because a revert puts that copy back as the live site. Each site's
/// <c>SiteId</c> is left alone: in-year change requests find an accredited site by it. Submission snapshots
/// (<c>overseasSites.versions</c>) are history and are not touched.
/// </para>
///
/// <para>
/// Withdrawn and rejected applications are written too, though nothing else in an alignment counts them. The domain
/// model holds one ORS per ID for the registration, and the sync creates one for an ID it does not find, so a copy left
/// on its old ID would put the two stores out of step.
/// </para>
///
/// <para>
/// One update per application, guarded on the version the alignment read, so a concurrent change refuses the write
/// (<see cref="OrsIdAlignmentRefusedException.ConcurrentChange"/>) instead of overwriting it. The caller's
/// transaction then rolls back the applications already written.
/// </para>
/// </summary>
public static class OrsIdLegacyWriter
{
    public static async Task WriteAsync(
        IAccreditationApplicationPersistence persistence,
        IReadOnlyList<AccreditationApplicationModel> applications,
        IReadOnlyDictionary<string, string> newIdsByOldId,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        foreach (var application in applications)
        {
            var updates = Updates(application, newIdsByOldId);
            if (updates.Count == 0)
            {
                continue;
            }

            var written = await persistence.UpdateFieldsAsync(
                application.Id!.Value,
                // Matches a document stored before it had a version field when the version read is 0.
                AccreditationApplicationPersistence.VersionFilter(application.Version),
                Builders<AccreditationApplicationModel>.Update.Combine(updates),
                session,
                cancellationToken
            );
            if (written is null)
            {
                throw OrsIdAlignmentRefusedException.ConcurrentChange(
                    $"The {application.Year} application {application.Id} changed while its ORS IDs were being corrected."
                );
            }
        }
    }

    private static List<UpdateDefinition<AccreditationApplicationModel>> Updates(
        AccreditationApplicationModel application,
        IReadOnlyDictionary<string, string> newIdsByOldId
    )
    {
        var updates = new List<UpdateDefinition<AccreditationApplicationModel>>();
        var sites = application.OverseasSites?.Sites ?? [];
        for (var i = 0; i < sites.Count; i++)
        {
            var sitePath = $"overseasSites.sites.{i.ToString(CultureInfo.InvariantCulture)}";
            AddIfChanged(updates, $"{sitePath}.orsId", sites[i].OrsId, newIdsByOldId);
            for (var j = 0; j < sites[i].PreviousSites.Count; j++)
            {
                AddIfChanged(
                    updates,
                    $"{sitePath}.previousSites.{j.ToString(CultureInfo.InvariantCulture)}.orsId",
                    sites[i].PreviousSites[j].OrsId,
                    newIdsByOldId
                );
            }
        }
        return updates;
    }

    private static void AddIfChanged(
        List<UpdateDefinition<AccreditationApplicationModel>> updates,
        string path,
        string? orsId,
        IReadOnlyDictionary<string, string> newIdsByOldId
    )
    {
        if (orsId is not null && newIdsByOldId.TryGetValue(orsId, out var newId) && newId != orsId)
        {
            updates.Add(Builders<AccreditationApplicationModel>.Update.Set(path, newId));
        }
    }
}
