using System.Globalization;
using System.Security.Claims;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Auth;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.AccreditationApi;

/// <summary>
/// RA-778: the <c>/v2</c> fetch route, for a client that reads every record. It pages by cursor in a fixed
/// order, takes JSON:API's <c>filter</c> and <c>page</c> parameters, and takes no sort. <c>/v1</c> is unchanged.
/// </summary>
public static partial class AccreditationApiEndpoints
{
    private const string AccreditationsFetchRoute = "/v2/accreditations/fetch";

    // Fetch is for reading everything in as few requests as possible.
    private const int MaxFetchSize = MaxSearchLimit;

    private const string PageSizeParameter = "page[size]";
    private const string PageAfterParameter = "page[after]";
    private const string YearFilter = "filter[accreditationYear]";
    private const string OrganisationFilter = "filter[organisationNumber]";
    private const string RegistrationFilter = "filter[registrationNumber]";
    private const string StatusFilter = "filter[latestStatus.status]";

    private static readonly string[] AccreditationFilters =
    [
        YearFilter,
        OrganisationFilter,
        RegistrationFilter,
        StatusFilter,
    ];

    private static void MapFetchEndpoints(RouteGroupBuilder group)
    {
        group.MapGet(AccreditationsFetchRoute, FetchAccreditations).WithName("FetchAccreditations");
    }

    private static async Task<IResult> FetchAccreditations(
        HttpContext http,
        GrantedAccreditations accreditations,
        IServiceClientRegistry clients,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        var request = ReadFetchRequest(http, clients);
        if (request.Problem is not null)
            return request.Problem;

        var filter = ReadFetchFilter(request.Filters);
        if (filter.Problem is not null)
            return filter.Problem;

        ObjectId? after = null;
        if (request.Position is not null)
        {
            if (!ObjectId.TryParse(request.Position, out var id))
                return InvalidCursor();

            after = id;
        }

        var batch = await accreditations.FetchAsync(
            filter.Filter,
            after,
            request.Size,
            cancellationToken
        );

        return Results.Ok(
            ToFetchDocument(
                http,
                request,
                AccreditationApiMapper.ToSummaries(
                    batch.Items,
                    loggerFactory.CreateLogger("EprRegisterEnrolBackend.AccreditationApi")
                ),
                batch.Next?.ToString()
            )
        );
    }

    private sealed record FetchRequest(
        int Size,
        IReadOnlyList<KeyValuePair<string, string>> Filters,
        string? Position,
        string Secret,
        string Scope,
        IResult? Problem
    );

    private static FetchRequest ReadFetchRequest(
        HttpContext http,
        IServiceClientRegistry clients
    )
    {
        var query = http.Request.Query;

        // Anything else is refused, so a client that sends a /v1 parameter isn't answered as if it had filtered.
        foreach (var (name, values) in query)
        {
            if (name == "sort")
            {
                return Invalid(
                    "sort_not_supported",
                    "A fetch returns records in a fixed order and takes no sort."
                );
            }

            if (name is not (PageSizeParameter or PageAfterParameter) && !AccreditationFilters.Contains(name))
            {
                string[] accepted = [PageSizeParameter, PageAfterParameter, .. AccreditationFilters];
                return Invalid(
                    "unknown_parameter",
                    $"The query parameters of this route are {string.Join(", ", accepted)}."
                );
            }

            if (values.Count > 1)
            {
                return Invalid("repeated_parameter", $"Send {name} once.");
            }
        }

        var size = DefaultLimit;
        if (
            query.TryGetValue(PageSizeParameter, out var sizeValue)
            && (
                !int.TryParse(
                    sizeValue.ToString(),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out size
                )
                || size < 1
                || size > MaxFetchSize
            )
        )
        {
            return Invalid(
                "invalid_paging",
                $"{PageSizeParameter} must be a whole number from 1 to {MaxFetchSize}."
            );
        }

        var filters = AccreditationFilters
            .Where(query.ContainsKey)
            .Select(name => KeyValuePair.Create(name, query[name].ToString()))
            .ToList();

        // The route is only reachable by a registered client, so its secrets are always found.
        if (!clients.TryGet(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!, out var client))
            throw new InvalidOperationException("The authenticated service client is not registered.");

        var scope = $"{http.Request.Path.Value}?{ToQueryString(filters)}";
        string? position = null;
        if (query.TryGetValue(PageAfterParameter, out var cursor))
        {
            position = FetchCursor.Read(client.Secrets, scope, cursor.ToString());
            if (position is null)
                return new FetchRequest(0, [], null, "", "", InvalidCursor());
        }

        return new FetchRequest(size, filters, position, client.Secrets[0], scope, null);

        static FetchRequest Invalid(string code, string detail) =>
            new(
                0,
                [],
                null,
                "",
                "",
                new ServiceProblemResult(StatusCodes.Status400BadRequest, code, detail)
            );
    }

    private sealed record FetchFilter(GrantedAccreditationFilter Filter, IResult? Problem);

    private static FetchFilter ReadFetchFilter(IReadOnlyList<KeyValuePair<string, string>> filters)
    {
        var filter = new GrantedAccreditationFilter();
        foreach (var (name, value) in filters)
        {
            IResult? problem = null;
            switch (name)
            {
                case YearFilter:
                    problem = ParseYear(value, name, out var year);
                    filter = filter with { Year = year };
                    break;
                case OrganisationFilter:
                    problem = ParseOrganisationNumber(value, name, out var organisationNumber);
                    filter = filter with { OrganisationNumber = organisationNumber };
                    break;
                case RegistrationFilter:
                    problem = CheckRegistrationNumber(value, name);
                    filter = filter with { RegistrationNumber = value };
                    break;
                default:
                    // A comma-separated list matches any of its values. Only approved is served today.
                    var statuses = value.Split(',');
                    problem = statuses
                        .Select(status => CheckStatus(status, name))
                        .FirstOrDefault(p => p is not null);
                    filter = filter with
                    {
                        Status = statuses.Contains("approved") ? "approved" : statuses[0],
                    };
                    break;
            }

            if (problem is not null)
                return new FetchFilter(filter, problem);
        }

        return new FetchFilter(filter, null);
    }

    private static FetchDocumentDto<T> ToFetchDocument<T>(
        HttpContext http,
        FetchRequest request,
        IReadOnlyList<T> data,
        string? nextPosition
    )
    {
        var path = http.Request.Path.ToUriComponent();
        return new FetchDocumentDto<T>
        {
            Data = data,
            Links = new FetchLinksDto
            {
                Self = $"{path}{http.Request.QueryString.ToUriComponent()}",
                Next = nextPosition is null
                    ? null
                    : $"{path}?"
                        + ToQueryString(
                            [
                                .. request.Filters,
                                KeyValuePair.Create(
                                    PageSizeParameter,
                                    request.Size.ToString(CultureInfo.InvariantCulture)
                                ),
                                KeyValuePair.Create(
                                    PageAfterParameter,
                                    FetchCursor.Create(request.Secret, request.Scope, nextPosition)
                                ),
                            ]
                        ),
            },
            Meta = new FetchMetaDto { Page = new FetchPageDto { Size = request.Size } },
        };
    }

    // The names are ours and are left readable; the values came from the client and are escaped.
    private static string ToQueryString(IEnumerable<KeyValuePair<string, string>> parameters) =>
        string.Join('&', parameters.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));

    private static ServiceProblemResult InvalidCursor() =>
        new(
            StatusCodes.Status400BadRequest,
            "invalid_cursor",
            $"{PageAfterParameter} must come from a links.next, sent with the same filters. Start again without it."
        );
}
