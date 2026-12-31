using EprRegisterEnrolBackend.AdminApi.OperatorJourney;
using EprRegisterEnrolBackend.Auth;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.AdminApi.ModelComparison;

/// <summary>
/// RA-931: <c>GET /admin/operator-journey/model-comparisons</c>, a Legacy application's registration group compared
/// with the domain model on request, found by exactly one of <c>applicationId</c>, <c>registrationNumber</c>,
/// <c>accreditationNumber</c>, <c>organisationNumber</c> or <c>organisationId</c>. Mapped on the admin group, so it has
/// the admin client policy, access log and rate limit. The lookup's own queries carry the query time limit; the
/// comparisons themselves are bounded by the service's overall deadline and its limit of 50 applications. Read-only.
/// </summary>
public static class ModelComparisonEndpoints
{
    public const string Path = $"{OperatorJourneyEndpoints.PathPrefix}/model-comparisons";

    private const int MaxIdentifierLength = 100;

    private static readonly Dictionary<string, ModelComparisonLookupBy> s_identifiers = new(StringComparer.Ordinal)
    {
        ["applicationId"] = ModelComparisonLookupBy.ApplicationId,
        ["registrationNumber"] = ModelComparisonLookupBy.RegistrationNumber,
        ["accreditationNumber"] = ModelComparisonLookupBy.AccreditationNumber,
        ["organisationNumber"] = ModelComparisonLookupBy.OrganisationNumber,
        ["organisationId"] = ModelComparisonLookupBy.OrganisationId,
    };

    internal static void MapModelComparisonEndpoints(this RouteGroupBuilder admin) =>
        admin.MapGet(Path, CompareAsync).WithName("CompareLegacyApplicationsWithTheModel");

    // The service is registered with the domain-model collections (DomainModel:ExpandEnabled); without them there is
    // nothing to compare with, which the caller is told rather than given an empty answer.
    private static async Task<IResult> CompareAsync(
        HttpContext http,
        [FromServices] ModelComparisonService? service,
        CancellationToken cancellationToken
    )
    {
        if (Parse(http.Request.Query, out var lookup) is { } bad)
            return bad;
        if (service is null)
        {
            return new ServiceProblemResult(
                StatusCodes.Status404NotFound,
                "domain_model_off",
                "The domain model is not switched on in this environment, so there is nothing to compare with."
            );
        }

        return Results.Ok(await service.CompareAsync(lookup!, cancellationToken));
    }

    private static ServiceProblemResult? Parse(IQueryCollection query, out ModelComparisonLookup? lookup)
    {
        lookup = null;
        var names = string.Join(", ", s_identifiers.Keys);
        if (query.Keys.FirstOrDefault(key => !s_identifiers.ContainsKey(key)) is { } unknown)
            return AdminApiEndpoints.Bad("unknown_parameter", $"{unknown} is not a parameter here. It takes one of {names}.");
        if (query.Count != 1 || query.First().Value.Count != 1)
            return AdminApiEndpoints.Bad("one_identifier_required", $"Give exactly one of {names}, once.");

        var (name, values) = query.First();
        var value = values.ToString();
        var by = s_identifiers[name];
        if (value.Length == 0 || value.Length > MaxIdentifierLength)
            return AdminApiEndpoints.Bad(
                "invalid_identifier",
                $"{name} must be between 1 and {MaxIdentifierLength} characters."
            );
        if (by == ModelComparisonLookupBy.ApplicationId && !ObjectId.TryParse(value, out _))
            return AdminApiEndpoints.Bad(
                "invalid_id",
                "applicationId must be 24 hexadecimal characters, such as 6650f1c2a4b3d2e1f0a9b8c7."
            );
        if (by == ModelComparisonLookupBy.OrganisationNumber && !AdminApiEndpoints.TryParseWholeNumber(values, out _))
            return AdminApiEndpoints.Bad("invalid_organisation_number", "organisationNumber must be a whole number.");

        lookup = new ModelComparisonLookup(by, value);
        return null;
    }
}
