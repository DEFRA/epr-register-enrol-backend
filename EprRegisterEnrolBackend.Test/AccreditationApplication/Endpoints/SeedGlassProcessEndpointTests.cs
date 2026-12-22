using System.Net;
using System.Net.Http.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Endpoints;

// RA-765: the manage page finds a glass operator's applications, and the apply page its registration, by glass
// recycling process. ReEx can give none (or one we don't recognise) where it gave one before, so a seed must lose
// neither copy. Driven through the real host and Mongo, as the two copies are written to different collections.
public sealed class SeedGlassProcessEndpointTests(MongoIntegrationFixture fixture)
{
    private const string OrganisationId = "6512a0f0c0ffee0000000765";
    private const string RegistrationId = "6512a0f0c0ffee0000000766";
    private const int Year = 2029;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReExGivesNoProcess_BothCopiesKeepTheKnownOne(bool dualWriteSeed)
    {
        using var host = Host(reEx: null, dualWriteSeed: dualWriteSeed);
        await HoldsApplication(host, Year - 1, GlassRecyclingProcess.Remelt);
        await HoldsRegistration(host, GlassRecyclingProcess.Remelt);

        var seeded = await Seed(host);

        seeded.GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Remelt);
        var registration = await Registration(host);
        registration!.GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Remelt);
        // Without a refresh the registration could not have lost it, and this would prove nothing.
        if (dualWriteSeed)
            registration.Version.Should().BeGreaterThan(1);
    }

    // An operator that changed process since its last grant: its renewal keeps its number, so the latest granted
    // application can hold the old one.
    [Fact]
    public async Task ReExGivesNoProcess_TheRegistrationsIsUsedBeforeTheLatestGrantedApplications()
    {
        using var host = Host(reEx: null);
        await HoldsApplication(host, Year - 1, GlassRecyclingProcess.Remelt);
        await HoldsRegistration(host, GlassRecyclingProcess.Other);

        (await Seed(host)).GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Other);
        (await Registration(host))!.GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Other);
    }

    [Fact]
    public async Task ReExGivesNoProcess_TheLatestGrantedApplicationsIsUsedWhenTheRegistrationHasNone()
    {
        using var host = Host(reEx: null);
        await HoldsApplication(host, Year - 2, GlassRecyclingProcess.Remelt);
        await HoldsApplication(host, Year - 1, GlassRecyclingProcess.Other);
        await HoldsRegistration(host, process: null);

        (await Seed(host)).GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Other);
    }

    // A lapsed operator, so seeded from the year it was last granted rather than last year.
    [Fact]
    public async Task ReExGivesNoProcess_ALapsedOperatorsLatestGrantedApplicationsIsUsed()
    {
        using var host = Host(reEx: null, reExYear: Year - 2);
        await HoldsApplication(host, Year - 2, GlassRecyclingProcess.Remelt);

        var seeded = await Seed(host);

        seeded.SourceYear.Should().Be(Year - 2);
        seeded.GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Remelt);
    }

    [Fact]
    public async Task ReExGivesNoProcess_TheRegistrationsIsUsedWhenTheLatestGrantedApplicationHasNone()
    {
        using var host = Host(reEx: null);
        await HoldsApplication(host, Year - 1, process: null);
        await HoldsRegistration(host, GlassRecyclingProcess.Other);

        (await Seed(host)).GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Other);
    }

    [Fact]
    public async Task ReExGivesNoProcess_TheRegistrationsIsUsedWhenNothingWasGrantedHere()
    {
        using var host = Host(reEx: null);
        await HoldsApplication(host, Year - 1, GlassRecyclingProcess.Remelt, ApplicationStatus.Rejected);
        await HoldsRegistration(host, GlassRecyclingProcess.Other);

        (await Seed(host)).GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Other);
    }

    [Fact]
    public async Task ReExGivesNoProcessAndNoneIsKnown_SeedsWithoutOneAsBefore()
    {
        using var host = Host(reEx: null);
        await HoldsApplication(host, Year - 1, process: null);

        (await Seed(host)).GlassRecyclingProcess.Should().BeNull();
    }

    [Fact]
    public async Task ReExGivesAProcess_BothCopiesTakeIt()
    {
        using var host = Host(reEx: GlassRecyclingProcess.Other);
        await HoldsApplication(host, Year - 1, GlassRecyclingProcess.Remelt);
        await HoldsRegistration(host, GlassRecyclingProcess.Remelt);

        (await Seed(host)).GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Other);
        (await Registration(host))!.GlassRecyclingProcess.Should().Be(GlassRecyclingProcess.Other);
    }

    [Fact]
    public async Task AnotherMaterialNeverTakesAProcess()
    {
        using var host = Host(reEx: null, MaterialType.Plastic);
        await HoldsApplication(
            host,
            Year - 1,
            GlassRecyclingProcess.Remelt,
            material: MaterialType.Plastic
        );
        await HoldsRegistration(host, GlassRecyclingProcess.Remelt, MaterialType.Plastic);

        (await Seed(host, MaterialType.Plastic)).GlassRecyclingProcess.Should().BeNull();
        (await Registration(host))!.GlassRecyclingProcess.Should().BeNull();
    }

    // ReEx holds one accreditation for the registration: for whichever year is asked, or, for a
    // re-accreditation's lookup of any earlier year, for reExYear.
    private WebApplicationFactory<Program> Host(
        GlassRecyclingProcess? reEx,
        MaterialType material = MaterialType.Glass,
        bool dualWriteSeed = true,
        int reExYear = Year - 1
    )
    {
        ReExResult<ReExAccreditationDto> Holds(int year) =>
            ReExResult<ReExAccreditationDto>.Success(
                new ReExAccreditationDto
                {
                    RegistrationStatus = RegistrationStatus.Approved,
                    RegistrationReference = "R28ER0007650001GR",
                    OrganisationId = OrganisationId,
                    OrganisationName = "Glass Ltd",
                    MaterialType = material,
                    Year = year,
                    GlassRecyclingProcess = reEx,
                    OverseasSites = [],
                },
                200
            );
        var adapter = Substitute.For<IReExApiAdapter>();
        adapter
            .GetAccreditationAsync(
                OrganisationId,
                RegistrationId,
                material,
                Arg.Any<int>(),
                Arg.Any<OverseasSitesNotFound>()
            )
            .Returns(call => Holds(call.ArgAt<int>(3)));
        adapter
            .GetAccreditationBeforeAsync(OrganisationId, RegistrationId, material, Arg.Any<int>())
            .Returns(_ => Holds(reExYear));
        return new EphemeralMongoTestFactory(
            fixture,
            "seed_glass_process",
            Environments.Development,
            new Dictionary<string, string?>
            {
                ["DomainModel:ExpandEnabled"] = "true",
                ["DomainModel:DualWriteSeed"] = dualWriteSeed ? "true" : "false",
            }
        ).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton(adapter))
        );
    }

    private static async Task HoldsApplication(
        WebApplicationFactory<Program> host,
        int year,
        GlassRecyclingProcess? process,
        ApplicationStatus status = ApplicationStatus.Approved,
        MaterialType material = MaterialType.Glass
    ) =>
        (
            await host
                .Services.GetRequiredService<IAccreditationApplicationPersistence>()
                .CreateAsync(
                    new AccreditationApplicationModel
                    {
                        OrganisationId = OrganisationId,
                        RegistrationId = RegistrationId,
                        MaterialType = material,
                        Year = year,
                        ApplicationStatus = status,
                        AccreditationReference = $"A{year % 100:D2}ER0007650001GR",
                        GlassRecyclingProcess = process,
                    }
                )
        )
            .Should()
            .NotBeNull();

    private static Task<RegistrationEntity> HoldsRegistration(
        WebApplicationFactory<Program> host,
        GlassRecyclingProcess? process,
        MaterialType material = MaterialType.Glass
    ) =>
        host
            .Services.GetRequiredService<RegistrationVersionStore>()
            .Versions.InsertAsync(
                new RegistrationEntity
                {
                    OrganisationId = ObjectId.GenerateNewId(),
                    ReExRegistrationId = RegistrationId,
                    RegistrationNumber = "R28ER0007650001GR",
                    Status = RegistrationStatus.Approved,
                    WasteProcessingType = WasteProcessingKind.Reprocessor,
                    Material = material,
                    GlassRecyclingProcess = process,
                },
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

    private static Task<RegistrationEntity?> Registration(WebApplicationFactory<Program> host) =>
        host
            .Services.GetRequiredService<RegistrationVersionStore>()
            .FindCurrentByReExRegistrationIdAsync(RegistrationId, Ct);

    // As stored, not as the response says.
    private static async Task<AccreditationApplicationModel> Seed(
        WebApplicationFactory<Program> host,
        MaterialType material = MaterialType.Glass
    )
    {
        using var client = host.CreateClient();
        using var response = await client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/{OrganisationId}/{RegistrationId}/{material}/seed",
            new SeedRequest { Year = Year },
            Ct
        );
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (
            await host
                .Services.GetRequiredService<IAccreditationApplicationPersistence>()
                .GetByOrganisationAsync(OrganisationId)
        ).Single(a => a.Year == Year);
    }
}
