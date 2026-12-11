using EprRegisterEnrolBackend.AccreditationApi;
using EprRegisterEnrolBackend.Auth;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.AdminApi.OperatorJourney;

/// <summary>
/// RA-753: the Operator journey search, one endpoint per record type over the domain-model collections,
/// beside the Legacy search (<c>GET /admin/accreditation-applications</c>) and following it: <c>q</c> with
/// <c>searchFields</c>, repeatable filters, <c>pageNumber</c> and <c>limit</c>, most recently changed
/// first, the same page envelope and errors. RA-754 adds, under each type, the read of one stored document by
/// <c>_id</c> and, for the versioned types, the list of a record's versions. Mapped on the admin group, so it has
/// the admin client policy, access log, rate limit and query time limit.
/// </summary>
public static class OperatorJourneyEndpoints
{
    public const string PathPrefix = "/operator-journey";

    private const string QueryParameter = "q";
    private const string SearchFieldsParameter = "searchFields";
    private const string PageNumberParameter = "pageNumber";
    private const string LimitParameter = "limit";

    private static readonly string[] CommonParameters =
    [
        QueryParameter,
        SearchFieldsParameter,
        PageNumberParameter,
        LimitParameter,
    ];

    internal static void MapOperatorJourneyEndpoints(this RouteGroupBuilder admin)
    {
        foreach (var recordType in OperatorJourneyRecordTypes.All)
        {
            admin
                .MapGet(
                    $"{PathPrefix}/{recordType.Path}",
                    (
                        HttpContext http,
                        OperatorJourneyStore store,
                        ILoggerFactory loggerFactory,
                        CancellationToken cancellationToken
                    ) => Search(recordType, http, store, loggerFactory, cancellationToken)
                )
                .WithName(recordType.EndpointName);
        }

        // RA-754: one stored document by its _id, for every type, and every version of a record. A literal
        // segment such as overseas-site-countries is never an {id}: the router prefers it.
        foreach (var recordType in OperatorJourneyRecordTypes.All)
        {
            var name = string.Concat(recordType.Path.Split('-').Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
            admin
                .MapGet(
                    $"{PathPrefix}/{recordType.Path}/{{id}}",
                    (
                        string id,
                        HttpContext http,
                        OperatorJourneyStore store,
                        ILoggerFactory loggerFactory,
                        CancellationToken cancellationToken
                    ) => Read(recordType, id, http, store, loggerFactory, cancellationToken)
                )
                .WithName($"GetOperatorJourney{name}");
            admin
                .MapGet(
                    $"{PathPrefix}/{recordType.Path}/{{entityId}}/versions",
                    (
                        string entityId,
                        HttpContext http,
                        OperatorJourneyStore store,
                        ILoggerFactory loggerFactory,
                        CancellationToken cancellationToken
                    ) => Versions(recordType, entityId, http, store, loggerFactory, cancellationToken)
                )
                .WithName($"ListOperatorJourney{name}Versions");
        }

        admin
            .MapGet($"{PathPrefix}/overseas-site-countries", GetOverseasSiteCountries)
            .WithName("GetOperatorJourneyOverseasSiteCountries");
    }

    private static async Task<IResult> Search(
        IOperatorJourneyRecordType recordType,
        HttpContext http,
        OperatorJourneyStore store,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        var query = http.Request.Query;
        if (ParseParameterNames(query, [.. CommonParameters, .. recordType.Filters.Select(f => f.Name)]) is { } unknown)
            return unknown;
        if (AdminApiEndpoints.ParseText(query, out var text) is { } badText)
            return badText;
        if (ParseSearchFields(query, recordType, out var fields) is { } badFields)
            return badFields;
        if (ParseFilters(query, recordType, loggerFactory, out var filters) is { } badFilter)
            return badFilter;
        if (AdminApiEndpoints.ParsePaging(query, out var pageNumber, out var limit) is { } badPaging)
            return badPaging;

        var search = new OperatorJourneySearch(text, fields, filters);
        if (recordType.CheckCombination(search) is { } refused)
        {
            LogRefused(
                loggerFactory,
                recordType,
                refused.Code,
                string.Join(", ", filters.Values.SelectMany(values => values).Select(value => value.Length)),
                "search"
            );
            return AdminApiEndpoints.Bad(refused.Code, refused.Detail);
        }

        try
        {
            var (items, total) = await recordType.SearchAsync(
                search,
                store,
                (long)(pageNumber - 1) * limit,
                limit,
                cancellationToken
            );
            return Results.Ok(
                new PageDto<object>
                {
                    PageNumber = pageNumber,
                    Limit = limit,
                    TotalItems = (int)total,
                    Items = items,
                }
            );
        }
        catch (OperatorJourneyLinkMissingException ex)
        {
            loggerFactory
                .CreateLogger(typeof(OperatorJourneyEndpoints).FullName!)
                .LogError(
                    ex,
                    "Admin Operator journey search ({RecordTypePath}): {RecordType} {RecordId} links to {Link} {LinkedId}, which does not exist",
                    recordType.Path,
                    ex.RecordType,
                    ex.RecordId.ToString(),
                    ex.Link,
                    ex.LinkedId
                );
            return new ServiceProblemResult(
                StatusCodes.Status500InternalServerError,
                "invalid_stored_record",
                $"A {ex.RecordType} in the results links to a {ex.Link} that does not exist. Quote the traceId to the delivery team."
            );
        }
    }

    /// <summary>
    /// RA-754: one document of the type's collection by <c>_id</c>, as stored (relaxed extended JSON), as the
    /// Legacy read returns one. A malformed id, or a query parameter, is refused and logged at Warning.
    /// </summary>
    private static async Task<IResult> Read(
        IOperatorJourneyRecordType recordType,
        string id,
        HttpContext http,
        OperatorJourneyStore store,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        if (ParseNoParameters(http, recordType, loggerFactory) is { } unknown)
            return unknown;
        if (ParseId(id, "id", recordType, loggerFactory, out var documentId) is { } badId)
            return badId;

        var stored = await store.DocumentAsync(recordType, documentId, cancellationToken);
        return stored is null ? RecordNotFound(recordType) : AdminApiEndpoints.RelaxedJson(stored);
    }

    /// <summary>
    /// RA-754: every version of a record, newest first. A record with none is not found, and an unversioned
    /// type has none to list. A stored version the list can't be built from fails the request, logged at Error.
    /// </summary>
    private static async Task<IResult> Versions(
        IOperatorJourneyRecordType recordType,
        string entityId,
        HttpContext http,
        OperatorJourneyStore store,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        if (ParseNoParameters(http, recordType, loggerFactory) is { } unknown)
            return unknown;
        if (!recordType.IsVersioned)
        {
            return new ServiceProblemResult(
                StatusCodes.Status404NotFound,
                "not_versioned",
                $"{recordType.Path} are not versioned, so they have no versions to list."
            );
        }

        if (ParseId(entityId, "entityId", recordType, loggerFactory, out var id) is { } badId)
            return badId;

        var documents = await store.VersionDocumentsAsync(recordType, id, cancellationToken);
        if (documents.Count == 0)
            return RecordNotFound(recordType);

        try
        {
            return Results.Ok(OperatorJourneyVersionReader.Read(id, documents));
        }
        catch (OperatorJourneyVersionUnreadableException ex)
        {
            loggerFactory
                .CreateLogger(typeof(OperatorJourneyEndpoints).FullName!)
                .LogError(
                    ex,
                    "Admin Operator journey versions ({RecordTypePath}): record {EntityId} version {VersionId} can't be listed: {Problem}",
                    recordType.Path,
                    ex.EntityId.ToString(),
                    ex.VersionId?.ToString(),
                    ex.Problem
                );
            return new ServiceProblemResult(
                StatusCodes.Status500InternalServerError,
                "invalid_stored_record",
                $"The stored versions of this {recordType.Path} record can't be listed. Quote the traceId to the delivery team."
            );
        }
    }

    private static ServiceProblemResult RecordNotFound(IOperatorJourneyRecordType recordType) =>
        new(
            StatusCodes.Status404NotFound,
            "record_not_found",
            $"No {recordType.Path} record has that id."
        );

    // These paths take no query parameters. A refusal is the caller's mistake, such as a mistyped id, so it is logged
    // at Warning, as a trail but not an alert (the 5xx and Errors alert fires on any error-level line), as a refused
    // search filter is (RA-755); the other admin 400s are not logged at all.
    private static ServiceProblemResult? ParseNoParameters(
        HttpContext http,
        IOperatorJourneyRecordType recordType,
        ILoggerFactory loggerFactory
    )
    {
        if (ParseParameterNames(http.Request.Query, []) is not { } unknown)
            return null;
        LogRefused(loggerFactory, recordType, "unknown_parameter", string.Join(", ", http.Request.Query.Keys.Select(k => k.Length)));
        return unknown;
    }

    // Exactly 24 hex characters, as an ObjectId parses them: no trimming, so padding the caller sent is refused.
    private static ServiceProblemResult? ParseId(
        string value,
        string name,
        IOperatorJourneyRecordType recordType,
        ILoggerFactory loggerFactory,
        out ObjectId id
    )
    {
        if (ObjectId.TryParse(value, out id))
            return null;
        LogRefused(loggerFactory, recordType, "invalid_id", value.Length.ToString());
        return AdminApiEndpoints.Bad("invalid_id", $"{name} must be 24 hexadecimal characters, such as 6650f1c2a4b3d2e1f0a9b8c7.");
    }

    // Only the lengths of what was sent are logged: the values are the caller's, not ours to put in a log line.
    private static void LogRefused(
        ILoggerFactory loggerFactory,
        IOperatorJourneyRecordType recordType,
        string code,
        string lengths,
        string action = "read"
    ) =>
        loggerFactory
            .CreateLogger(typeof(OperatorJourneyEndpoints).FullName!)
            .LogWarning(
                "Admin Operator journey {Action} ({RecordTypePath}) refused with {Code}: length(s) of what was sent {Lengths}",
                action,
                recordType.Path,
                code,
                lengths
            );

    // Only the countries the country filter accepts are choices: a stored country it would refuse (blank,
    // all spaces, too long, or with a control character) can't be searched for, and one such site must not
    // take the whole list away. Each one left out is bad stored data, so it is logged at Error.
    private static async Task<IResult> GetOverseasSiteCountries(
        HttpContext http,
        OperatorJourneyStore store,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        if (ParseParameterNames(http.Request.Query, []) is { } unknown)
            return unknown;
        var countries = await store.OverseasSiteCountriesAsync(cancellationToken);
        var refused = countries.Where(country => !SearchFilter.IsExactText(country)).ToList();
        if (refused.Count > 0)
        {
            loggerFactory
                .CreateLogger(typeof(OperatorJourneyEndpoints).FullName!)
                .LogError(
                    "Admin Operator journey overseas site countries: left out {Count} stored countries the country filter refuses: {Countries}",
                    refused.Count,
                    refused
                );
        }

        return Results.Ok(new OverseasSiteCountriesDto(countries.Except(refused).ToList()));
    }

    // A parameter the endpoint doesn't take is refused, not ignored, so a filter is never silently dropped.
    private static ServiceProblemResult? ParseParameterNames(IQueryCollection query, IReadOnlyCollection<string> allowed)
    {
        var unknown = query.Keys.FirstOrDefault(key => !allowed.Contains(key, StringComparer.Ordinal));
        if (unknown is null)
            return null;
        return AdminApiEndpoints.Bad(
            "unknown_parameter",
            allowed.Count == 0
                ? $"{unknown} is not a parameter here: this endpoint takes none."
                : $"{unknown} is not a parameter of this search. It takes {string.Join(", ", allowed)}."
        );
    }

    private static ServiceProblemResult? ParseSearchFields(
        IQueryCollection query,
        IOperatorJourneyRecordType recordType,
        out List<string> fields
    )
    {
        fields = [];
        foreach (var value in query[SearchFieldsParameter])
        {
            if (value is null || !recordType.SearchFields.Contains(value, StringComparer.Ordinal))
            {
                return AdminApiEndpoints.Bad(
                    "invalid_search_fields",
                    $"searchFields must each be one of {string.Join(", ", recordType.SearchFields)}."
                );
            }

            fields.Add(value);
        }

        return null;
    }

    // A refused filter value is logged at Warning, as a refused read is (RA-755): the id filters are set from ids
    // the Admin UI read in a stored document, so a refusal there points at bad stored data or a caller defect.
    private static ServiceProblemResult? ParseFilters(
        IQueryCollection query,
        IOperatorJourneyRecordType recordType,
        ILoggerFactory loggerFactory,
        out Dictionary<string, IReadOnlyList<string>> filters
    )
    {
        filters = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var filter in recordType.Filters)
        {
            var values = query[filter.Name];
            if (values.Count == 0)
                continue;
            if (values.Any(value => value is null || !filter.Accepts(value)))
            {
                LogRefused(
                    loggerFactory,
                    recordType,
                    filter.ErrorCode,
                    string.Join(", ", values.Select(value => value?.Length ?? 0)),
                    "search"
                );
                return AdminApiEndpoints.Bad(filter.ErrorCode, filter.Rule);
            }

            filters[filter.Name] = values.Select(value => value!).ToList();
        }

        return null;
    }
}
