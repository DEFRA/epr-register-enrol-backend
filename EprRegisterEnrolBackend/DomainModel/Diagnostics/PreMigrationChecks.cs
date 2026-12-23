using EprRegisterEnrolBackend.DomainModel.Migration;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Diagnostics;

/// <summary>
/// RA-929: read-only checks of <c>accreditationApplications</c> for data that can make the phase 4 migration fail,
/// skip an application, or give a result nobody expected. Nobody can read the production database, so the service
/// runs these at startup and logs the results (see <see cref="PreMigrationChecksService"/>).
/// Each check is an aggregation that finds the problem. Only aggregations run: nothing is written. Each is bounded
/// by <see cref="QueryTimeout"/> and a failing check is reported and does not stop the others.
/// </summary>
public static class PreMigrationChecks
{
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromMinutes(2);

    private const string RegistrationIdField = "$registrationId";
    private const string Present = """{ $nin: [null, ""] }""";

    private sealed record Check(string Ref, string Name, BsonDocument[] Pipeline, bool ReportIds = true);

    /// <summary>Runs every check, one at a time, so production is never asked for more than one query at once.</summary>
    public static async Task<IReadOnlyList<PreMigrationCheckResult>> RunAsync(
        IMongoCollection<BsonDocument> applications,
        CancellationToken cancellationToken
    )
    {
        var results = new List<PreMigrationCheckResult>();
        foreach (var check in All())
        {
            results.Add(await RunOneAsync(applications, check, cancellationToken));
        }

        return results;
    }

    private static async Task<PreMigrationCheckResult> RunOneAsync(
        IMongoCollection<BsonDocument> applications,
        Check check,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var options = new AggregateOptions { AllowDiskUse = true, MaxTime = QueryTimeout };

            var counting = await applications.AggregateAsync(
                ToPipeline(check.Pipeline.Append(Doc("""{ $count: "n" }"""))),
                options,
                cancellationToken
            );
            var counted = await counting.FirstOrDefaultAsync(cancellationToken);
            var count = counted is null ? 0 : counted["n"].ToInt64();
            if (count == 0 || !check.ReportIds)
            {
                return new PreMigrationCheckResult(check.Ref, check.Name, count, []);
            }

            // Every id, not a sample: nobody can read the production database, so a second look is not possible.
            var finding = await applications.AggregateAsync(ToPipeline(check.Pipeline), options, cancellationToken);
            var found = await finding.ToListAsync(cancellationToken);
            var ids = found
                .SelectMany(d => d["ids"].AsBsonArray)
                .Select(i => i.ToString()!)
                .Distinct()
                .ToList();
            return new PreMigrationCheckResult(check.Ref, check.Name, count, ids);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PreMigrationCheckResult(check.Ref, check.Name, 0, [], ex.GetType().Name);
        }
    }

    private static IEnumerable<Check> All()
    {
        // The unique indexes and limits of the domain model: a group that breaks one fails to migrate.
        yield return new Check(
            "A",
            "registration number used by 2+ registrations",
            Shared($$"""{ registrationReference: {{Present}}, registrationId: {{Present}} }""", "$registrationReference", RegistrationIdField)
        );
        yield return new Check(
            "B",
            "organisation number used by 2+ organisations",
            Shared($$"""{ orgId: { $nin: [null, "", 0] }, organisationId: {{Present}} }""", "$orgId", "$organisationId")
        );
        yield return new Check(
            "C",
            "registration held under 2+ organisations",
            Shared($$"""{ registrationId: {{Present}}, organisationId: {{Present}} }""", RegistrationIdField, "$organisationId")
        );
        yield return new Check(
            "D",
            "2+ Approved applications for one registration and year",
            Over(
                $$"""{ applicationStatus: "Approved", registrationId: {{Present}} }""",
                "{ r: '$registrationId', y: '$year' }",
                1
            )
        );
        yield return new Check(
            "E",
            "duplicate application reference",
            Over($$"""{ applicationReference: {{Present}} }""", "'$applicationReference'", 1)
        );
        yield return new Check(
            "F",
            $"registration with more than {ApplicationGroupMigrator.MaxGroupSize} applications",
            Over(
                $$"""{ registrationId: {{Present}} }""",
                "{ o: '$organisationId', r: '$registrationId' }",
                ApplicationGroupMigrator.MaxGroupSize
            )
        );

        // Applications the migration cannot group, or skips.
        yield return new Check(
            "G",
            "no organisationId or registrationId",
            Documents("""{ $or: [{ organisationId: { $in: [null, ""] } }, { registrationId: { $in: [null, ""] } }] }""")
        );
        // The id is not an ObjectId, so it is not an id to report either.
        yield return new Check(
            "H",
            "_id is not an ObjectId (skipped by the migration)",
            Documents("""{ _id: { $not: { $type: "objectId" } } }"""),
            ReportIds: false
        );
        yield return new Check(
            "I",
            "registration with 2+ materials",
            Shared($$"""{ registrationId: {{Present}}, materialType: {{Present}} }""", RegistrationIdField, "$materialType")
        );

        // RA-905: the model stores these once per organisation or registration, so where the applications disagree,
        // or only some hold a value, the model serves a value an application did not have.
        foreach (var field in new[] { "orgId", "companiesHouseNumber", "companyRegisteredAddress", "companyRegisterAddressPostcode" })
        {
            yield return new Check(
                "J",
                $"organisation: {field} differs or is partly blank",
                DiffersOrPartlyBlank("$organisationId", field)
            );
        }

        foreach (
            var field in new[]
            {
                "registrationReference",
                "permitNumbers",
                "wasteProcessingType",
                "nation",
                "glassRecyclingProcess",
                "submitterContactDetails",
            }
        )
        {
            yield return new Check(
                "J",
                $"registration: {field} differs or is partly blank",
                DiffersOrPartlyBlank(RegistrationIdField, field)
            );
        }

        // Conflicts the migration records, and numbers it changes.
        yield return new Check(
            "K",
            "site with no ORS ID",
            Documents("""{ "overseasSites.sites": { $elemMatch: { orsId: { $in: [null, ""] } } } }""")
        );
        yield return new Check(
            "L",
            "Approved with no accreditation reference",
            Documents("""{ applicationStatus: "Approved", accreditationReference: { $in: [null, ""] } }""")
        );
        // RA-872: the migration renumbers an interim site whose number is not three digits.
        yield return new Check(
            "M1",
            "interim site number that is not three digits (renumbered)",
            Documents(
                """
                { "overseasSites.sites": { $elemMatch: { $or: [
                    { interimSites: { $elemMatch: { siteNumber: { $type: "string", $not: { $regex: "^[0-9]{3}$" } } } } },
                    { "interimSite.siteNumber": { $type: "string", $not: { $regex: "^[0-9]{3}$" } } }
                ] } } }
                """
            )
        );
        // ... and one whose number another ORS of the registration already holds. A site's interim sites are its list,
        // or the older singular one when the list is empty (InterimSiteSync.All, which the migrator reads). A site with
        // a null ORS id (only null: the migrator groups every "" site of a registration as one ORS) is its own ORS in each application (the migrator keys it by application and site id).
        yield return new Check(
            "M2",
            "interim site number held by 2+ ORSs of a registration (renumbered)",
            [
                Doc($$"""{ $match: { organisationId: {{Present}}, registrationId: {{Present}} } }"""),
                Doc("""{ $unwind: "$overseasSites.sites" }"""),
                Doc(
                    """
                    { $addFields: { interims: { $cond: [
                        { $gt: [{ $size: { $ifNull: ["$overseasSites.sites.interimSites", []] } }, 0] },
                        "$overseasSites.sites.interimSites",
                        { $cond: [
                            { $eq: [{ $type: "$overseasSites.sites.interimSite" }, "object"] },
                            ["$overseasSites.sites.interimSite"],
                            [] ] } ] } } }
                    """
                ),
                Doc("""{ $unwind: "$interims" }"""),
                Doc($$"""{ $match: { "interims.siteNumber": {{Present}} } }"""),
                Doc(
                    """
                    { $group: {
                        _id: { o: "$organisationId", r: "$registrationId", n: "$interims.siteNumber" },
                        values: { $addToSet: { $cond: [
                            { $eq: [{ $ifNull: ["$overseasSites.sites.orsId", null] }, null] },
                            { $concat: [{ $toString: "$_id" }, ":", { $toString: { $ifNull: ["$overseasSites.sites.siteId", ""] } }] },
                            "$overseasSites.sites.orsId"] } },
                        ids: { $addToSet: "$_id" } } }
                    """
                ),
                Doc("""{ $match: { $expr: { $gt: [{ $size: "$values" }, 1] } } }"""),
                Doc($$"""{ $project: { ids: 1 } }"""),
            ]
        );
        // RA-869: the model must carry the withdrawal cause of these.
        yield return new Check(
            "N",
            "ORS with a withdrawn interim site list",
            Documents("""{ "overseasSites.sites.withdrawnInterimSiteIds.0": { $exists: true } }""")
        );
    }

    // Groups where `key` is shared by more than one distinct `value`.
    private static BsonDocument[] Shared(string match, string key, string value) =>
        [
            Doc($$"""{ $match: {{match}} }"""),
            Doc($$"""{ $group: { _id: "{{key}}", values: { $addToSet: "{{value}}" }, ids: { $push: "$_id" } } }"""),
            Doc("""{ $match: { $expr: { $gt: [{ $size: "$values" }, 1] } } }"""),
            Doc($$"""{ $project: { ids: 1 } }"""),
        ];

    // Groups holding more than `max` applications.
    private static BsonDocument[] Over(string match, string key, int max) =>
        [
            Doc($$"""{ $match: {{match}} }"""),
            Doc($$"""{ $group: { _id: {{key}}, n: { $sum: 1 }, ids: { $push: "$_id" } } }"""),
            Doc($$"""{ $match: { n: { $gt: {{max}} } } }"""),
            Doc($$"""{ $project: { ids: 1 } }"""),
        ];

    // Groups whose applications hold more than one value of `field`, counting null, "" and [] as blank.
    private static BsonDocument[] DiffersOrPartlyBlank(string groupBy, string field) =>
        [
            Doc($$"""{ $match: { {{groupBy.TrimStart('$')}}: {{Present}} } }"""),
            Doc(
                $$"""
                { $group: { _id: "{{groupBy}}",
                    values: { $addToSet: { $cond: [{ $in: [{ $ifNull: ["${{field}}", null] }, [null, "", []]] }, null, "${{field}}"] } },
                    ids: { $push: "$_id" } } }
                """
            ),
            Doc("""{ $match: { $expr: { $gt: [{ $size: "$values" }, 1] } } }"""),
            Doc($$"""{ $project: { ids: 1 } }"""),
        ];

    // One result per matching document.
    private static BsonDocument[] Documents(string match) =>
        [Doc($$"""{ $match: {{match}} }"""), Doc("""{ $project: { ids: ["$_id"] } }""")];

    private static PipelineDefinition<BsonDocument, BsonDocument> ToPipeline(IEnumerable<BsonDocument> stages) =>
        PipelineDefinition<BsonDocument, BsonDocument>.Create(stages);

    private static BsonDocument Doc(string json) => BsonDocument.Parse(json);
}
