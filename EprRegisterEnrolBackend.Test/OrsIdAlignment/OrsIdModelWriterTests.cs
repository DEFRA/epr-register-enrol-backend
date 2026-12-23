using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: an alignment's new IDs written to the domain model: each ORS renumbered in place, swaps that never trip the
// one-current-ORS-per-ID index, the Accreditations' copies, and discarded ORSs' IDs released.
public sealed class OrsIdModelWriterTests : IDisposable
{
    private const string ReExRegistrationId = "reg-1";
    private static readonly OrsIdChangeContext Context = new("alice-1", "Admin data correction");

    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _factory;
    private readonly ApplicationGroupStores _stores;

    public OrsIdModelWriterTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ors_id_model_writer");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        var clock = new TestClock(new DateTime(2026, 12, 11, 2, 0, 0, DateTimeKind.Utc));
        var logs = NullLoggerFactory.Instance;
        _stores = new ApplicationGroupStores(
            new OrganisationPersistence(_factory, logs),
            new RegistrationPersistence(_factory, logs, clock),
            new OverseasSitePersistence(_factory, logs, clock),
            new ApplicationVersionPersistence(_factory, logs, clock),
            new AccreditationPersistence(_factory, logs, clock),
            new MigrationConflictPersistence(_factory, logs),
            new InterimSiteRenumberingPersistence(_factory, logs)
        );
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ChangeInfo Imported = new() { Reason = ChangeReason.ReExImport };

    private async Task<ObjectId> RegistrationAsync() =>
        (
            await _stores.Registrations.Versions.InsertAsync(
                new RegistrationEntity { ReExRegistrationId = ReExRegistrationId, Material = MaterialType.Plastic },
                Imported,
                cancellationToken: Ct
            )
        ).EntityId;

    private async Task<OverseasSiteEntity> OrsAsync(
        ObjectId registration,
        string orsId,
        OverseasSiteStatus status = OverseasSiteStatus.Active
    ) =>
        await _stores.OverseasSites.Versions.InsertAsync(
            new OverseasSiteEntity { RegistrationId = registration, OrsId = orsId, Status = status },
            Imported,
            cancellationToken: Ct
        );

    private Task<OverseasSiteEntity?> CurrentAsync(OverseasSiteEntity ors) =>
        _stores.OverseasSites.Versions.GetCurrentAsync(ors.EntityId, cancellationToken: Ct);

    private async Task WriteAsync(
        IReadOnlyDictionary<string, string> newIds,
        params DiscardedOrs[] released
    )
    {
        using var session = await _factory.GetClient().StartSessionAsync(cancellationToken: Ct);
        await session.WithTransactionAsync(
            async (s, token) =>
            {
                await new OrsIdModelWriter(_stores).WriteAsync(ReExRegistrationId, newIds, released, Context, s, token);
                return true;
            },
            new TransactionOptions(readPreference: ReadPreference.Primary),
            Ct
        );
    }

    [Fact]
    public async Task WriteAsync_RenumbersTheOrsInPlace_AsANewVersion()
    {
        var registration = await RegistrationAsync();
        var ors = await OrsAsync(registration, "007");

        await WriteAsync(new Dictionary<string, string> { ["007"] = "003" });

        var current = (await CurrentAsync(ors))!;
        current.OrsId.Should().Be("003");
        current.Version.Should().Be(ors.Version + 1);
        current.LastChange!.Reason.Should().Be(ChangeReason.OrsIdCorrected);
        current.LastChange.ChangedBy.Should().Be("alice-1");
        current.LastChange.Details.Should().Contain(new Dictionary<string, string>
        {
            ["from"] = "007",
            ["to"] = "003",
            ["reason"] = "Admin data correction",
        });
    }

    [Fact]
    public async Task WriteAsync_SwapsTwoOrssIds()
    {
        var registration = await RegistrationAsync();
        var first = await OrsAsync(registration, "001");
        var second = await OrsAsync(registration, "002");

        await WriteAsync(new Dictionary<string, string> { ["001"] = "002", ["002"] = "001" });

        (await CurrentAsync(first))!.OrsId.Should().Be("002");
        (await CurrentAsync(second))!.OrsId.Should().Be("001");
    }

    [Fact]
    public async Task WriteAsync_UpdatesTheAccreditationsCopiesOfTheId()
    {
        var registration = await RegistrationAsync();
        var ors = await OrsAsync(registration, "007");
        var other = await OrsAsync(registration, "002");
        var accreditation = await _stores.Accreditations.Versions.InsertAsync(
            new AccreditationEntity
            {
                RegistrationId = registration,
                Year = 2027,
                AccreditationOverseasSites =
                [
                    new AccreditationOverseasSiteEntry { OverseasSiteId = ors.EntityId, OrsId = "007" },
                    new AccreditationOverseasSiteEntry { OverseasSiteId = other.EntityId, OrsId = "002" },
                ],
            },
            Imported,
            cancellationToken: Ct
        );

        await WriteAsync(new Dictionary<string, string> { ["007"] = "003" });

        var current = (await _stores.Accreditations.Versions.GetCurrentAsync(accreditation.EntityId, cancellationToken: Ct))!;
        current.AccreditationOverseasSites.Select(e => e.OrsId).Should().Equal("003", "002");
        current.LastChange!.Reason.Should().Be(ChangeReason.OrsIdCorrected);
    }

    [Fact]
    public async Task WriteAsync_ReleasesADiscardedOrssId_SoAnotherOrsCanTakeIt()
    {
        var registration = await RegistrationAsync();
        var discarded = await OrsAsync(registration, "009", OverseasSiteStatus.Discarded);
        var ors = await OrsAsync(registration, "002");

        await WriteAsync(
            new Dictionary<string, string> { ["002"] = "009" },
            new DiscardedOrs(discarded.EntityId.ToString(), "009")
        );

        (await CurrentAsync(discarded))!.OrsId.Should().BeNull();
        (await CurrentAsync(ors))!.OrsId.Should().Be("009");
    }

    // RA-867 review: an ORS named both as moving and as released is moved, once.
    [Fact]
    public async Task WriteAsync_MovesADiscardedOrsThatIsAlsoNamedAsReleased()
    {
        var registration = await RegistrationAsync();
        var discarded = await OrsAsync(registration, "009", OverseasSiteStatus.Discarded);
        var active = await OrsAsync(registration, "010");

        await WriteAsync(
            new Dictionary<string, string> { ["009"] = "010", ["010"] = "009" },
            new DiscardedOrs(discarded.EntityId.ToString(), "009")
        );

        (await CurrentAsync(discarded))!.OrsId.Should().Be("010");
        (await CurrentAsync(active))!.OrsId.Should().Be("009");
    }

    [Fact]
    public async Task WriteAsync_RefusesAnIdHeldByAnotherOrsInTheModel()
    {
        var registration = await RegistrationAsync();
        await OrsAsync(registration, "002");
        await OrsAsync(registration, "004", OverseasSiteStatus.Proposed);

        var write = () => WriteAsync(new Dictionary<string, string> { ["002"] = "004" });

        (await write.Should().ThrowAsync<OrsIdAlignmentRefusedException>()).Which.Problem.Code.Should().Be("ors_id_taken");
    }

    [Fact]
    public async Task WriteAsync_RefusesWhenTheModelHasNoOrsHoldingAnOldId()
    {
        await RegistrationAsync();

        var write = () => WriteAsync(new Dictionary<string, string> { ["007"] = "003" });

        (await write.Should().ThrowAsync<OrsIdAlignmentRefusedException>()).Which.Problem.Code.Should().Be("model_out_of_step");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteAsync_AppliesAChainOfPairs_InAnyOrderOfTheModelsOrss(bool holdersInsertedFirstToLast)
    {
        var registration = await RegistrationAsync();
        OverseasSiteEntity first;
        OverseasSiteEntity second;
        if (holdersInsertedFirstToLast)
        {
            first = await OrsAsync(registration, "001");
            second = await OrsAsync(registration, "002");
        }
        else
        {
            second = await OrsAsync(registration, "002");
            first = await OrsAsync(registration, "001");
        }

        await WriteAsync(new Dictionary<string, string> { ["001"] = "002", ["002"] = "003" });

        (await CurrentAsync(first))!.OrsId.Should().Be("002");
        (await CurrentAsync(second))!.OrsId.Should().Be("003");
    }

    [Fact]
    public async Task WriteAsync_AppliesAChainOfPairs_WhateverTheOrderTheyAreListedIn()
    {
        var registration = await RegistrationAsync();
        var first = await OrsAsync(registration, "001");
        var second = await OrsAsync(registration, "002");
        var third = await OrsAsync(registration, "003");

        await WriteAsync(new Dictionary<string, string> { ["003"] = "004", ["002"] = "003", ["001"] = "002" });

        (await CurrentAsync(first))!.OrsId.Should().Be("002");
        (await CurrentAsync(second))!.OrsId.Should().Be("003");
        (await CurrentAsync(third))!.OrsId.Should().Be("004");
    }

    [Fact]
    public async Task WriteAsync_AppliesACycleOfThree()
    {
        var registration = await RegistrationAsync();
        var first = await OrsAsync(registration, "001");
        var second = await OrsAsync(registration, "002");
        var third = await OrsAsync(registration, "003");

        await WriteAsync(new Dictionary<string, string> { ["001"] = "002", ["002"] = "003", ["003"] = "001" });

        (await CurrentAsync(first))!.OrsId.Should().Be("002");
        (await CurrentAsync(second))!.OrsId.Should().Be("003");
        (await CurrentAsync(third))!.OrsId.Should().Be("001");
    }

    private async Task CheckAsync(IReadOnlyDictionary<string, string> newIds, string reExRegistrationId = ReExRegistrationId) =>
        await new OrsIdModelWriter(_stores).CheckAsync(reExRegistrationId, newIds, [], null, Ct);

    [Fact]
    public async Task CheckAsync_RefusesWhatWriteAsyncWouldRefuse_AndWritesNothing()
    {
        var registration = await RegistrationAsync();
        var ors = await OrsAsync(registration, "002");
        await OrsAsync(registration, "004", OverseasSiteStatus.Proposed);

        var check = () => CheckAsync(new Dictionary<string, string> { ["002"] = "004" });

        (await check.Should().ThrowAsync<OrsIdAlignmentRefusedException>()).Which.Problem.Code.Should().Be("ors_id_taken");
        (await CurrentAsync(ors))!.OrsId.Should().Be("002");
        (await CurrentAsync(ors))!.Version.Should().Be(ors.Version);
    }

    [Fact]
    public async Task CheckAsync_RefusesAnOldIdNoModelOrsHolds()
    {
        await RegistrationAsync();

        var check = () => CheckAsync(new Dictionary<string, string> { ["007"] = "003" });

        (await check.Should().ThrowAsync<OrsIdAlignmentRefusedException>()).Which.Problem.Code.Should().Be("model_out_of_step");
    }

    [Fact]
    public async Task CheckAsync_PassesARegistrationTheModelDoesNotHoldYet()
    {
        var check = () => CheckAsync(new Dictionary<string, string> { ["007"] = "003" }, "not-yet-migrated");

        await check.Should().NotThrowAsync();
    }

    [Fact]
    public async Task CheckAsync_PassesAChange_TheModelCanMake()
    {
        var registration = await RegistrationAsync();
        await OrsAsync(registration, "001");
        await OrsAsync(registration, "002");

        var check = () => CheckAsync(new Dictionary<string, string> { ["001"] = "002", ["002"] = "003" });

        await check.Should().NotThrowAsync();
    }
}
