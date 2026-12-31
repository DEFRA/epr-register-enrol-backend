using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Organisation.Services;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.Registrations;

// RA-425: the local stack's Delta Green registration is Approved, so its material dashboard shows.
public sealed class DevRegistrationSeedServiceTests : IDisposable
{
    private static readonly string DeltaGreenRegistration =
        FakeOrganisationPersistence.Reg50003.ToString();

    private readonly TestMongoDbClientFactory _mongo;
    private readonly string _databaseName;
    private readonly RegistrationVersionStore _store;

    public DevRegistrationSeedServiceTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("dev_registration_seed");
        _mongo = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _store = new RegistrationVersionStore(
            () => null,
            _mongo,
            new TestClock(new DateTime(2026, 11, 3, 9, 0, 0, DateTimeKind.Utc))
        );
    }

    public void Dispose() => _mongo.GetClient().DropDatabase(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DevRegistrationSeedService CreateSut() =>
        new(
            _store,
            NullLogger<DevRegistrationSeedService>.Instance,
            new OrganisationPersistence(_mongo, NullLoggerFactory.Instance)
        );

    private Task<List<OrganisationEntity>> Organisations() =>
        _mongo
            .GetClient()
            .GetDatabase(_databaseName)
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .Find(Builders<OrganisationEntity>.Filter.Empty)
            .ToListAsync(Ct);

    private Task<List<RegistrationEntity>> DeltaGreenVersions() =>
        _store.Versions.FindAllCurrentAsync(
            Builders<RegistrationEntity>.Filter.Eq(x => x.ReExRegistrationId, DeltaGreenRegistration),
            cancellationToken: Ct
        );

    [Fact]
    public async Task SeedAsync_WritesAnApprovedCurrentVersionForDeltaGreensRegistration()
    {
        await CreateSut().SeedAsync(Ct);

        var seeded = (await DeltaGreenVersions()).Should().ContainSingle().Subject;
        seeded.Status.Should().Be(RegistrationStatus.Approved);
        seeded.Version.Should().Be(1);
        seeded.Material.Should().Be(MaterialType.Plastic);
        seeded.WasteProcessingType.Should().Be(WasteProcessingKind.Reprocessor);
        seeded.RegistrationNumber.Should()
            .Be(DevAccreditationHistorySeedService.DeltaGreen2026RegistrationReference);
        seeded.EntityId.Should().Be(ObjectId.Parse("0e0000000000000000050003"));
        seeded.OrganisationId.Should().Be(ObjectId.Parse("0d0000000000000000050003"));
    }

    // RA-968: the Admin UI's registration search fails on a link to an organisation that does not exist.
    [Fact]
    public async Task SeedAsync_WritesTheOrganisationTheRegistrationLinksTo()
    {
        await CreateSut().SeedAsync(Ct);

        var organisation = (await Organisations()).Should().ContainSingle().Subject;
        organisation.Id.Should().Be((await DeltaGreenVersions()).Single().OrganisationId);
        organisation.ReExOrganisationId.Should().Be("50003");
        organisation.OrganisationNumber.Should().Be(50003);
        organisation.Name.Should().Be("Delta Green Ltd");
    }

    [Fact]
    public async Task SeedAsync_RegistrationSeededWithoutItsOrganisation_AddsTheOrganisation()
    {
        await _store.SeedIfAbsentAsync(DevRegistrationSeedService.DeltaGreenRegistration(), Ct);

        await CreateSut().SeedAsync(Ct);

        (await Organisations())
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(ObjectId.Parse("0d0000000000000000050003"));
    }

    [Fact]
    public async Task SeedAsync_OrganisationAlreadyHeld_LeavesItAlone()
    {
        var held = new OrganisationEntity
        {
            Id = ObjectId.GenerateNewId(),
            ReExOrganisationId = "50003",
            Name = "Renamed by a tester",
        };
        await _mongo
            .GetClient()
            .GetDatabase(_databaseName)
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .InsertOneAsync(held, cancellationToken: Ct);

        await CreateSut().SeedAsync(Ct);

        var only = (await Organisations()).Should().ContainSingle().Subject;
        only.Id.Should().Be(held.Id);
        only.Name.Should().Be("Renamed by a tester");
    }

    // The dedicated exporters are DevExporterAccreditationSeedService's, so the fe-tests stack can seed them alone.
    [Fact]
    public async Task SeedAsync_DoesNotSeedTheDedicatedExportersRegistrations()
    {
        await CreateSut().SeedAsync(Ct);

        foreach (var exporter in DevExporterOrg.All)
        {
            (
                await _store.FindCurrentByReExRegistrationIdAsync(
                    exporter.RegistrationId.ToString(),
                    Ct
                )
            )
                .Should()
                .BeNull();
        }
    }

    [Fact]
    public async Task SeedAsync_RunTwice_ChangesNothing()
    {
        var sut = CreateSut();
        await sut.SeedAsync(Ct);
        var first = (await DeltaGreenVersions()).Single();

        await sut.SeedAsync(Ct);

        var versions = await _store.Versions.GetVersionsAsync(first.EntityId, cancellationToken: Ct);
        versions.Should().ContainSingle();
        versions[0].Id.Should().Be(first.Id);
    }

    [Fact]
    public async Task SeedAsync_RegistrationAlreadyHasACurrentVersion_LeavesItAlone()
    {
        var existing = await _store.Versions.InsertAsync(
            new RegistrationEntity
            {
                ReExRegistrationId = DeltaGreenRegistration,
                Status = RegistrationStatus.Cancelled,
                Material = MaterialType.Plastic,
            },
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );

        await CreateSut().SeedAsync(Ct);

        var only = (await DeltaGreenVersions()).Should().ContainSingle().Subject;
        only.Id.Should().Be(existing.Id);
        only.Status.Should().Be(RegistrationStatus.Cancelled);
    }

    [Fact]
    public async Task SeedAsync_Cancelled_DoesNotThrow()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => CreateSut().SeedAsync(cts.Token);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task StartAsync_SeedsInTheBackground()
    {
        var sut = CreateSut();

        await sut.StartAsync(Ct);
        await sut.ExecuteTask!;
        await sut.StopAsync(Ct);

        (await DeltaGreenVersions()).Should().ContainSingle();
    }
}
