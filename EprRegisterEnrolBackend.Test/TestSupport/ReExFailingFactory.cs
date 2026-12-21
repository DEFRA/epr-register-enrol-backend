using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.TestSupport;

internal static class ReExFailingFactory
{
    /// <summary>
    /// RA-697: the host with ReEx answering the registration holder check with a failure that is neither "found"
    /// nor 404: a server error unless told otherwise.
    /// </summary>
    public static WebApplicationFactory<Program> WithReExFailing(
        this WebApplicationFactory<Program> factory,
        ReExErrorKind kind = ReExErrorKind.ServerError
    )
    {
        var statusCode = kind == ReExErrorKind.ServerError ? 500 : (int?)null;
        var reEx = Substitute.For<IReExApiAdapter>();
        reEx.GetRegistrationHolderAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ReExResult<RegistrationHolder>.Fail(new ReExError(kind), statusCode));
        reEx.GetRegistrationByNumberAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ReExResult<ReExRegistration>.Fail(new ReExError(kind), statusCode));
        return factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton(reEx))
        );
    }

    /// <summary>
    /// The host with ReEx saying <paramref name="holder"/> holds any registration it is asked about.
    /// RA-925: by number, a plastic reprocessor's, with no site address.
    /// </summary>
    public static WebApplicationFactory<Program> WithReExHolder(
        this WebApplicationFactory<Program> factory,
        RegistrationHolder holder
    )
    {
        var reEx = Substitute.For<IReExApiAdapter>();
        reEx.GetRegistrationHolderAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ReExResult<RegistrationHolder>.Success(holder, 200));
        reEx.GetRegistrationByNumberAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                ReExResult<ReExRegistration>.Success(
                    new ReExRegistration(
                        holder,
                        "reex-registration-id",
                        call.ArgAt<string>(1),
                        MaterialType.Plastic,
                        GlassRecyclingProcess: null,
                        IsExporter: false,
                        SiteAddress: null
                    ),
                    200
                )
            );
        return factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton(reEx))
        );
    }

    /// <summary>
    /// RA-925: the host with ReEx answering every lookup by number with <paramref name="registration"/>, and no other.
    /// </summary>
    public static WebApplicationFactory<Program> WithReExRegistration(
        this WebApplicationFactory<Program> factory,
        ReExRegistration registration
    )
    {
        var reEx = Substitute.For<IReExApiAdapter>();
        reEx.GetRegistrationByNumberAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ReExResult<ReExRegistration>.Success(registration, 200));
        return factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton(reEx))
        );
    }

    /// <summary>
    /// RA-885: the host's own ReEx adapter, with every registration it holds in <paramref name="rawStatus"/>, as
    /// ReEx would send it. Everything else is the adapter's own answer.
    /// </summary>
    public static WebApplicationFactory<Program> WithReExRegistrationStatus(
        this WebApplicationFactory<Program> factory,
        string? rawStatus
    ) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                var original = services.Last(d => d.ServiceType == typeof(IReExApiAdapter));
                services.Remove(original);
                services.AddSingleton<IReExApiAdapter>(sp => new RegistrationStatusOverride(
                    Build(original, sp),
                    rawStatus
                ));
            })
        );

    private static IReExApiAdapter Build(ServiceDescriptor descriptor, IServiceProvider services) =>
        descriptor.ImplementationInstance as IReExApiAdapter
        ?? descriptor.ImplementationFactory?.Invoke(services) as IReExApiAdapter
        ?? (IReExApiAdapter)ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!);

    private sealed class RegistrationStatusOverride(IReExApiAdapter inner, string? rawStatus) : IReExApiAdapter
    {
        public async Task<ReExResult<RegistrationHolder>> GetRegistrationHolderAsync(
            string organisationId,
            string registrationId,
            CancellationToken cancellationToken = default
        )
        {
            var holder = await inner.GetRegistrationHolderAsync(organisationId, registrationId, cancellationToken);
            return holder.IsSuccess
                ? ReExResult<RegistrationHolder>.Success(
                    holder.Value! with { RegistrationStatus = rawStatus },
                    holder.StatusCode ?? 200
                )
                : holder;
        }

        public async Task<ReExResult<ReExRegistration>> GetRegistrationByNumberAsync(
            string organisationId,
            string registrationNumber,
            CancellationToken cancellationToken = default
        )
        {
            var found = await inner.GetRegistrationByNumberAsync(organisationId, registrationNumber, cancellationToken);
            return found.IsSuccess
                ? ReExResult<ReExRegistration>.Success(
                    found.Value! with { Holder = found.Value.Holder with { RegistrationStatus = rawStatus } },
                    found.StatusCode ?? 200
                )
                : found;
        }

        public async Task<ReExResult<string?>> GetRawRegistrationStatusAsync(
            string organisationId,
            string registrationId,
            CancellationToken cancellationToken = default
        )
        {
            var status = await inner.GetRawRegistrationStatusAsync(organisationId, registrationId, cancellationToken);
            return status.IsSuccess ? ReExResult<string?>.Success(rawStatus, status.StatusCode ?? 200) : status;
        }

        public Task<ReExResult<ReExAccreditationDto>> GetAccreditationAsync(
            string organisationId,
            string registrationId,
            MaterialType materialType,
            int year,
            OverseasSitesNotFound overseasSitesNotFound = OverseasSitesNotFound.NoSites
        ) =>
            inner.GetAccreditationAsync(
                organisationId,
                registrationId,
                materialType,
                year,
                overseasSitesNotFound
            );

        public Task<ReExResult<ReExAccreditationDto>> GetAccreditationBeforeAsync(
            string organisationId,
            string registrationId,
            MaterialType materialType,
            int beforeYear
        ) => inner.GetAccreditationBeforeAsync(organisationId, registrationId, materialType, beforeYear);

        public Task<ReExResult<LinkedDefraOrganisationResult>> GetLinkedDefraOrganisationAsync(
            string organisationId,
            CancellationToken cancellationToken = default
        ) => inner.GetLinkedDefraOrganisationAsync(organisationId, cancellationToken);

        public Task<ReExResult<int?>> GetOrganisationNumberAsync(
            string organisationId,
            CancellationToken cancellationToken = default
        ) => inner.GetOrganisationNumberAsync(organisationId, cancellationToken);

        public Task<ReExResult<Nation>> GetNationAsync(
            string organisationId,
            string registrationId,
            CancellationToken cancellationToken = default
        ) => inner.GetNationAsync(organisationId, registrationId, cancellationToken);
    }
}
