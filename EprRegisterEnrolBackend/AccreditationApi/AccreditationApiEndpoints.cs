using System.Globalization;
using System.Text.RegularExpressions;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.DomainModel.ReadModel;

namespace EprRegisterEnrolBackend.AccreditationApi;

/// <summary>
/// The read-only accreditation API for service clients such as ReEx: an accreditation for an
/// organisation's registration in a year and the overseas sites on it, and a registration with the
/// overseas sites on every application for it. Reachable only with the
/// <see cref="ServiceClientPolicies.Read"/> policy (client-id plus HMAC auth, one credential per
/// client). Paths follow the draft OpenAPI spec (docs/openapi), under <c>/v1</c>.
/// </summary>
public static partial class AccreditationApiEndpoints
{
    private const string RegistrationRoute =
        "/v1/organisations/{organisationNumber}/registrations/{registrationNumber}";

    private const string AccreditationRoute = $"{RegistrationRoute}/accreditations/{{year}}";

    private const int DefaultLimit = 20;
    private const int MaxLimit = 100;

    // RA-820: search takes bigger pages, so a client reading every accreditation, as ReEx does for its
    // reports, makes fewer requests. A page is built in memory: performance test before raising this.
    private const int MaxSearchLimit = 500;
    private const int MinSearchYear = 2000;

    // The statuses an accreditation can have. Only approved is served until case management can send
    // the others, but asking for them is valid, and finds none.
    private static readonly string[] SearchStatuses = ["approved", "suspended", "cancelled", "withdrawn"];

    public static void UseAccreditationApiEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(string.Empty)
            .RequireAuthorization(ServiceClientPolicies.Read)
            .AddEndpointFilter<ServiceClientAccessLogFilter>()
            .AddEndpointFilter<ServiceClientRateLimitFilter>()
            .AddEndpointFilter<ServiceClientQueryTimeoutFilter>()
            .WithTags("Service clients");

        group.MapGet("/v1/accreditations", SearchAccreditations).WithName("SearchAccreditations");
        group.MapGet(RegistrationRoute, GetRegistration).WithName("GetRegistration");
        group.MapGet(AccreditationRoute, GetAccreditation).WithName("GetAccreditation");
        group
            .MapGet($"{AccreditationRoute}/overseas-sites", ListOverseasSites)
            .WithName("ListAccreditedOverseasSites");
        group
            .MapGet($"{AccreditationRoute}/overseas-sites/{{orsId}}", GetOverseasSite)
            .WithName("GetAccreditedOverseasSite");

        MapFetchEndpoints(group);
    }

    private static async Task<IResult> SearchAccreditations(
        HttpContext http,
        GrantedAccreditations accreditations,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        var query = http.Request.Query;
        var paging = ParsePaging(query["pageNumber"], query["limit"], MaxSearchLimit);
        if (paging.Problem is not null)
            return paging.Problem;

        int? year = null;
        if (query.TryGetValue("year", out var yearValue))
        {
            var problem = ParseYear(yearValue.ToString(), "year", out year);
            if (problem is not null)
                return problem;
        }

        int? organisationNumber = null;
        if (query.TryGetValue("organisationNumber", out var organisationValue))
        {
            var problem = ParseOrganisationNumber(
                organisationValue.ToString(),
                "organisationNumber",
                out organisationNumber
            );
            if (problem is not null)
                return problem;
        }

        string? registrationNumber = null;
        if (query.TryGetValue("registrationNumber", out var registrationValue))
        {
            registrationNumber = registrationValue.ToString();
            var problem = CheckRegistrationNumber(registrationNumber, "registrationNumber");
            if (problem is not null)
                return problem;
        }

        string? status = null;
        if (query.TryGetValue("status", out var statusValue))
        {
            status = statusValue.ToString();
            var problem = CheckStatus(status, "status");
            if (problem is not null)
                return problem;
        }

        var (items, total) = await accreditations.SearchAsync(
            new GrantedAccreditationFilter(
                year,
                organisationNumber,
                registrationNumber,
                status is null ? null : [status]
            ),
            (paging.PageNumber - 1) * paging.Limit,
            paging.Limit,
            cancellationToken
        );

        return Results.Ok(
            new PageDto<AccreditationSearchItemDto>
            {
                PageNumber = paging.PageNumber,
                Limit = paging.Limit,
                // After the migration the model holds every granted accreditation, so the two agree.
                TotalItems = (int)total,
                Items = AccreditationApiMapper.ToSummaries(
                    items,
                    loggerFactory.CreateLogger("EprRegisterEnrolBackend.AccreditationApi")
                ),
            }
        );
    }

    // The filter checks that /v1 search and /v2 fetch share; each names the parameter its client sent.
    private static IResult? ParseYear(string value, string parameter, out int? year)
    {
        year = null;
        if (
            !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed < MinSearchYear
        )
        {
            return new ServiceProblemResult(
                StatusCodes.Status400BadRequest,
                "invalid_year",
                $"{parameter} must be a whole number from {MinSearchYear}, for example 2027."
            );
        }

        year = parsed;
        return null;
    }

    private static IResult? ParseOrganisationNumber(
        string value,
        string parameter,
        out int? organisationNumber
    )
    {
        organisationNumber = null;
        if (
            !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 1
        )
        {
            return new ServiceProblemResult(
                StatusCodes.Status400BadRequest,
                "invalid_organisation_number",
                $"{parameter} must be a whole number, for example 500027."
            );
        }

        organisationNumber = parsed;
        return null;
    }

    private static IResult? CheckRegistrationNumber(string value, string parameter) =>
        RegistrationNumberPattern().IsMatch(value)
            ? null
            : new ServiceProblemResult(
                StatusCodes.Status400BadRequest,
                "invalid_registration_number",
                $"{parameter} must be letters, digits, hyphens or underscores, up to 40 characters."
            );

    private static IResult? CheckStatus(string value, string parameter) =>
        SearchStatuses.Contains(value, StringComparer.Ordinal)
            ? null
            : new ServiceProblemResult(
                StatusCodes.Status400BadRequest,
                "invalid_status",
                $"{parameter} must be one of {string.Join(", ", SearchStatuses)}."
            );

    private static async Task<IResult> GetRegistration(
        string organisationNumber,
        string registrationNumber,
        RegistrationApplications registrations,
        CancellationToken cancellationToken
    )
    {
        var path = ParseRegistrationPath(organisationNumber, registrationNumber);
        if (path.Problem is not null)
            return path.Problem;

        var applications = await registrations.FindAsync(
            path.OrgId,
            registrationNumber,
            cancellationToken
        );

        return applications.Count == 0
            ? new ServiceProblemResult(
                StatusCodes.Status404NotFound,
                "registration_not_found",
                $"No registration was found for organisation {path.OrgId}, registration {registrationNumber}."
            )
            : Results.Ok(
                AccreditationApiMapper.ToRegistration(path.OrgId, registrationNumber, applications)
            );
    }

    private static async Task<IResult> GetAccreditation(
        string organisationNumber,
        string registrationNumber,
        string year,
        GrantedAccreditations accreditations,
        ModelAccreditations model,
        CancellationToken cancellationToken
    )
    {
        var lookup = await Resolve(
            organisationNumber,
            registrationNumber,
            year,
            accreditations,
            cancellationToken
        );
        if (lookup.Problem is not null)
            return lookup.Problem;

        // RA-497 G3: the tonnage band history comes from the domain model's Accreditation versions when it holds them.
        var application = lookup.Application!;
        var versions = application.Id is { } id ? await model.FindVersionsAsync(id, cancellationToken) : null;
        return Results.Ok(AccreditationApiMapper.ToAccreditation(application, versions));
    }

    private static async Task<IResult> ListOverseasSites(
        string organisationNumber,
        string registrationNumber,
        string year,
        HttpContext http,
        GrantedAccreditations accreditations,
        CancellationToken cancellationToken
    )
    {
        var query = http.Request.Query;
        var paging = ParsePaging(query["pageNumber"], query["limit"], MaxLimit);
        if (paging.Problem is not null)
            return paging.Problem;

        var lookup = await Resolve(
            organisationNumber,
            registrationNumber,
            year,
            accreditations,
            cancellationToken
        );
        if (lookup.Problem is not null)
            return lookup.Problem;

        var application = lookup.Application!;
        var sites = AccreditationApiMapper
            .AccreditedSites(application)
            .OrderBy(site => site.OrsId, StringComparer.Ordinal)
            .ThenBy(site => site.SiteId)
            .ToList();

        return Results.Ok(
            new PageDto<AccreditedOverseasSiteDto>
            {
                PageNumber = paging.PageNumber,
                Limit = paging.Limit,
                TotalItems = sites.Count,
                Items = sites
                    .Skip((paging.PageNumber - 1) * paging.Limit)
                    .Take(paging.Limit)
                    .Select(site => AccreditationApiMapper.ToOverseasSite(application, site))
                    .ToList(),
            }
        );
    }

    private static async Task<IResult> GetOverseasSite(
        string organisationNumber,
        string registrationNumber,
        string year,
        string orsId,
        GrantedAccreditations accreditations,
        CancellationToken cancellationToken
    )
    {
        if (!OrsIdPattern().IsMatch(orsId))
        {
            return new ServiceProblemResult(
                StatusCodes.Status400BadRequest,
                "invalid_ors_id",
                "orsId must be three digits, for example 001."
            );
        }

        var lookup = await Resolve(
            organisationNumber,
            registrationNumber,
            year,
            accreditations,
            cancellationToken
        );
        if (lookup.Problem is not null)
            return lookup.Problem;

        var application = lookup.Application!;
        var site = AccreditationApiMapper.AccreditedSites(application).FirstOrDefault(s =>
            string.Equals(s.OrsId, orsId, StringComparison.Ordinal)
        );

        return site is null
            ? new ServiceProblemResult(
                StatusCodes.Status404NotFound,
                "overseas_site_not_found",
                $"No overseas site {orsId} was found on the {year} accreditation of registration {registrationNumber}."
            )
            : Results.Ok(AccreditationApiMapper.ToOverseasSite(application, site));
    }

    private sealed record Lookup(AccreditationApplicationModel? Application, IResult? Problem);

    // Validates the path, then finds the granted accreditation. Anything that does not identify
    // one (an organisation, registration or year with none granted) is the same 404: the
    // accreditation does not exist as far as a service client is concerned.
    private static async Task<Lookup> Resolve(
        string organisationNumber,
        string registrationNumber,
        string year,
        GrantedAccreditations accreditations,
        CancellationToken cancellationToken
    )
    {
        var registration = ParseRegistrationPath(organisationNumber, registrationNumber);
        if (registration.Problem is not null)
            return new Lookup(null, registration.Problem);
        var orgId = registration.OrgId;

        if (
            year.Length != 4
            || !int.TryParse(
                year,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var accreditationYear
            )
        )
        {
            return Bad("invalid_year", "year must be a four digit year, for example 2027.");
        }

        var served = await accreditations.FindAsync(
            orgId,
            registrationNumber,
            accreditationYear,
            cancellationToken
        );

        return served is null
            ? new Lookup(
                null,
                new ServiceProblemResult(
                    StatusCodes.Status404NotFound,
                    "accreditation_not_found",
                    $"No granted accreditation was found for organisation {orgId}, registration {registrationNumber} in {accreditationYear}."
                )
            )
            : new Lookup(served, null);
    }

    private sealed record RegistrationPath(int OrgId, IResult? Problem);

    private static RegistrationPath ParseRegistrationPath(
        string organisationNumber,
        string registrationNumber
    )
    {
        if (
            !int.TryParse(
                organisationNumber,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var orgId
            )
        )
        {
            return Invalid(
                "invalid_organisation_number",
                "organisationNumber must be a whole number, for example 500027."
            );
        }

        return RegistrationNumberPattern().IsMatch(registrationNumber)
            ? new RegistrationPath(orgId, null)
            : Invalid(
                "invalid_registration_number",
                "registrationNumber must be letters, digits, hyphens or underscores, up to 40 characters."
            );

        static RegistrationPath Invalid(string code, string detail) =>
            new(0, new ServiceProblemResult(StatusCodes.Status400BadRequest, code, detail));
    }

    private static Lookup Bad(string code, string detail) =>
        new(null, new ServiceProblemResult(StatusCodes.Status400BadRequest, code, detail));

    private sealed record Paging(int PageNumber, int Limit, IResult? Problem);

    private static Paging ParsePaging(string? pageNumber, string? limit, int maxLimit)
    {
        var page = 1;
        var size = DefaultLimit;

        if (
            !string.IsNullOrEmpty(pageNumber)
            && (
                !int.TryParse(pageNumber, NumberStyles.None, CultureInfo.InvariantCulture, out page)
                || page < 1
            )
        )
        {
            return Invalid("pageNumber must be a whole number from 1.");
        }

        if (
            !string.IsNullOrEmpty(limit)
            && (
                !int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out size)
                || size < 1
                || size > maxLimit
            )
        )
        {
            return Invalid($"limit must be a whole number from 1 to {maxLimit}.");
        }

        return new Paging(page, size, null);

        static Paging Invalid(string detail) =>
            new(
                0,
                0,
                new ServiceProblemResult(StatusCodes.Status400BadRequest, "invalid_paging", detail)
            );
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")]
    private static partial Regex RegistrationNumberPattern();

    [GeneratedRegex(@"^\d{3}$")]
    private static partial Regex OrsIdPattern();
}
