using System.Security.Claims;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.AdminApi;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: <c>PUT /admin/registrations/{registrationNumber}/overseas-sites/ors-ids</c>, by which Re/Ex's backend
/// corrects a registration's ORS IDs on behalf of a Re/Ex admin user (<see cref="OrsIdAlignmentService"/>).
///
/// <para>
/// Mapped beside the <c>/admin</c> group, not in it: the group's policy is admin-client-only and read-only, and a
/// route's own policy is added to its group's, not used instead. Under the same prefix, so the admin API's error
/// format and log redaction still apply. Only <see cref="ServiceClientPolicies.ReExClientName"/> may call it, and only
/// for a user named in the signed user headers.
/// </para>
/// </summary>
public static class OrsIdAlignmentEndpoints
{
    public const string Path = AdminApiEndpoints.PathPrefix + "/registrations/{registrationNumber}/overseas-sites/ors-ids";

    public static IServiceCollection AddOrsIdAlignment(this IServiceCollection services)
    {
        services.AddSingleton<OrsIdAlignmentRecordStore>();
        services.AddSingleton(sp => new OrsIdRegistrationReader(
            sp.GetRequiredService<IAccreditationApplicationPersistence>(),
            sp.GetService<IChangeRequestPersistence>(),
            sp.GetRequiredService<RegistrationVersionStore>(),
            sp.GetRequiredService<OverseasSiteVersionStore>()
        ));
        services.AddSingleton(sp => new OrsIdAlignmentService(
            sp.GetRequiredService<OrsIdRegistrationReader>(),
            sp.GetRequiredService<IDualWriteUnitOfWork>(),
            new OrsIdAlignmentWriters(
                sp.GetRequiredService<IAccreditationApplicationPersistence>(),
                // Exists only with in-year changes on.
                sp.GetService<IChangeRequestPersistence>(),
                // Exists only with the domain model expanded; without it dual-write is off and the alignment is refused.
                sp.GetService<ApplicationGroupStores>() is { } stores ? new OrsIdModelWriter(stores) : null,
                sp.GetRequiredService<OrsIdAlignmentRecordStore>()
            ),
            sp.GetRequiredService<ICaseWorkingApiAdapter>(),
            sp.GetRequiredService<IOptions<DomainModelConfig>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<OrsIdAlignmentService>>()
        ));
        return services;
    }

    public static void UseOrsIdAlignmentEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPut(Path, AlignAsync)
            .RequireAuthorization(ServiceClientPolicies.OrsIdAlignment)
            .AddEndpointFilter<ServiceClientAccessLogFilter>()
            .AddEndpointFilter<ServiceClientRateLimitFilter>()
            // No ServiceClientQueryTimeoutFilter, unlike the /admin group: that filter answers a read that ran past its
            // MaxTime with a 503 to narrow the search. The alignment is a write in a transaction whose queries set no
            // MaxTime, so there is nothing for it to catch, and "narrow the search" would not apply.
            .WithTags("Admin")
            .WithName("AlignRegistrationOrsIds");

    private static async Task<IResult> AlignAsync(
        string registrationNumber,
        [FromQuery] bool? dryRun,
        [FromBody] OrsIdAlignmentRequest? request,
        HttpContext http,
        OrsIdAlignmentService service,
        CancellationToken cancellationToken
    )
    {
        var userId = http.User.FindFirstValue(ServiceClientAuthenticationHandler.UserIdClaimType);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return OrsIdAlignmentProblems.Response(
                StatusCodes.Status401Unauthorized,
                [
                    new OrsIdProblem(
                        OrsIdProblemKind.Invalid,
                        "user_required",
                        "Send the Re/Ex admin user the change is made for, in the signed x-cdp-user-id header.",
                        []
                    ),
                ]
            );
        }

        return await service.AlignAsync(
            registrationNumber,
            request ?? new OrsIdAlignmentRequest(null, null, null),
            new OrsIdAlignmentUser(userId, http.User.FindFirstValue(ServiceClientAuthenticationHandler.UserNameClaimType)),
            dryRun ?? false,
            cancellationToken
        );
    }
}
