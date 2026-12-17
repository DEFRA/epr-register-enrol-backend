using System.Globalization;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Utils;
using Microsoft.AspNetCore.Authorization;

namespace EprRegisterEnrolBackend.Registrations;

/// <summary>
/// The current status of a registration, as the operator journey's material dashboard pages show it. RA-697: with
/// the organisation name, material, exporter flag and site address, from which a registration-only operator's
/// pages are built.
/// </summary>
public sealed record RegistrationStatusResponse(
    string RegistrationId,
    string? RegistrationNumber,
    RegistrationStatus Status,
    string? OrganisationName,
    MaterialType MaterialType,
    GlassRecyclingProcess? GlassRecyclingProcess,
    bool IsExporter,
    string? SiteAddress,
    string? ReExOrganisationId = null
);

/// <summary>
/// RA-425: the registration status read by the frontend's material dashboard pages, from the domain model's
/// current registration version. RA-885: the status itself is ReEx's, through
/// <see cref="RegistrationStatusSource"/>. Kept out of the accreditation-application endpoints, which RA-644 is
/// rewriting.
/// </summary>
public static class RegistrationStatusEndpoints
{
    public static void UseRegistrationStatusEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("api/v1/registrations/{registrationId}/status", GetStatus)
            .RequireAuthorization(FrontendOnly);
        app.MapGet("api/v1/registrations/by-number/{registrationNumber}/status", GetStatusByNumber)
            .RequireAuthorization(FrontendOnly);
    }

    private static void FrontendOnly(AuthorizationPolicyBuilder policy) =>
        policy
            .AddAuthenticationSchemes(FrontendAuthenticationHandler.SchemeName)
            .RequireAuthenticatedUser();

    // registrationId is the ReEx registration id. RA-697: organisationId is the ReEx organisation id, and required.
    // ReEx names it, and must say it holds the registration: a registration-only page has no accreditation to tie
    // the two together.
    private static async Task<IResult> GetStatus(
        string registrationId,
        string? organisationId,
        RegistrationVersionStore store,
        IReExApiAdapter reEx,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(organisationId))
            return Results.BadRequest("organisationId is required.");

        var current = await store.FindCurrentByReExRegistrationIdAsync(
            registrationId,
            cancellationToken
        );
        return await StatusAsync(current, organisationId, reEx, Logger(loggerFactory), cancellationToken);
    }

    // RA-739: the frontend's manage page URLs carry the registration number, not the ReEx registration id. The
    // registration is found by it in ReEx, under the URL's organisation, and everything returned is ReEx's: a
    // registration with no accreditation was never imported, so the domain model may have no record of it.
    //
    // The URL's organisationId is the organisation's number, never ReEx's id. It is 404 unless it is a number, and
    // unless it is the number of the organisation ReEx finds holding the registration; the same when ReEx records no
    // number or id for that organisation, as there is then nothing to resolve. The response carries ReEx's id for
    // the organisation, for the frontend's other calls. It is 503 when ReEx cannot answer: without the organisation
    // there is neither the id nor the check that the pair belongs together. RA-885: the status is ReEx's, through
    // RegistrationStatusSource (500 when ReEx's status is missing or unrecognised), and so is a 500 for a material
    // that is missing or isn't one of ours, without which no page can be built.
    private static async Task<IResult> GetStatusByNumber(
        string registrationNumber,
        string? organisationId,
        IReExApiAdapter reEx,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(organisationId))
            return Results.BadRequest("organisationId is required.");
        if (
            !int.TryParse(
                organisationId,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var organisationNumber
            )
        )
            return Results.NotFound();

        var found = await reEx.GetRegistrationByNumberAsync(organisationId, registrationNumber, cancellationToken);
        if (found.IsNotFound)
            return Results.NotFound();
        var logger = Logger(loggerFactory);
        if (!found.IsSuccess)
        {
            logger.LogError(
                "ReEx could not say who holds registration {RegistrationNumber} under organisation number "
                    + "{OrganisationNumber} ({ErrorKind})",
                registrationNumber,
                organisationNumber,
                found.Error?.Kind
            );
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var registration = found.Value!;
        var organisation = registration.Holder;
        if (organisation.OrganisationNumber != organisationNumber || organisation.ReExOrganisationId is null)
        {
            logger.LogWarning(
                "Registration {RegistrationNumber} is not under organisation number {OrganisationNumber}: ReEx "
                    + "records number {ReExOrganisationNumber} and id {ReExOrganisationIdPresent} for its holder",
                registrationNumber,
                organisationNumber,
                organisation.OrganisationNumber,
                organisation.ReExOrganisationId is not null
            );
            return Results.NotFound();
        }

        var status = RegistrationStatusSource.Resolve(
            registration.RegistrationId,
            ReExResult<RegistrationHolder>.Success(organisation, StatusCodes.Status200OK),
            organisationId,
            logger
        );
        if (!status.IsSuccess)
            return Results.StatusCode(status.StatusCode!.Value);

        if (registration.Material is not { } material)
        {
            logger.LogError(
                "ReEx gives registration {RegistrationNumber} no material we know, so its pages cannot be built",
                registrationNumber
            );
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }

        return Results.Ok(
            new RegistrationStatusResponse(
                registration.RegistrationId,
                registration.RegistrationNumber,
                status.Value,
                organisation.Name,
                material,
                registration.GlassRecyclingProcess,
                registration.IsExporter,
                registration.SiteAddress,
                organisation.ReExOrganisationId
            )
        );
    }

    // A version without a ReEx registration id cannot be checked against ReEx, so it has no status to show.
    private static async Task<IResult> StatusAsync(
        RegistrationEntity? current,
        string organisationId,
        IReExApiAdapter reEx,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        if (current?.ReExRegistrationId is not { } registrationId)
            return Results.NotFound();

        var holder = await reEx.GetRegistrationHolderAsync(organisationId, registrationId, cancellationToken);
        if (holder.IsNotFound)
            return Results.NotFound();
        // RA-885: the status is ReEx's, so any other failure fails the status too (503), as does a status ReEx sends
        // that is missing or unrecognised (500): the domain model's copy is what goes stale, so it never stands in.
        var status = RegistrationStatusSource.Resolve(current, holder, organisationId, logger);
        if (!status.IsSuccess)
            return Results.StatusCode(status.StatusCode!.Value);

        return Results.Ok(
            Response(current, registrationId, status.Value, holder.Value!.Name, reExOrganisationId: null)
        );
    }

    private static ILogger Logger(ILoggerFactory loggerFactory) =>
        loggerFactory.CreateLogger(nameof(RegistrationStatusEndpoints));

    private static RegistrationStatusResponse Response(
        RegistrationEntity current,
        string registrationId,
        RegistrationStatus status,
        string? organisationName,
        string? reExOrganisationId
    ) =>
        new(
            registrationId,
            current.RegistrationNumber,
            status,
            organisationName,
            current.Material,
            current.GlassRecyclingProcess,
            current.WasteProcessingType == WasteProcessingKind.Exporter,
            SiteAddress(current.Site?.Address),
            reExOrganisationId
        );

    // As an accreditation application's site address is (Line1, town, postcode). An address with nothing in it
    // is no address, so null rather than "".
    private static string? SiteAddress(PostalAddress? address)
    {
        var joined = address is null
            ? ""
            : AddressFormatting.Join(address.Line1, address.TownOrCity, address.Postcode);
        return joined.Length == 0 ? null : joined;
    }
}
