using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Test.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

/// <summary>
/// RA-870: an Organisation the model copied before it stored organisation numbers gets the number from its legacy
/// applications, which neither the migration (it skips what is already in the model) nor dual-write (it fills the
/// number only when an application is written) would otherwise do.
/// </summary>
public sealed class OrganisationNumberBackfillTests : IDisposable
{
    private const string OrganisationA = "6512a0f0c0ffee0000000001";
    private const string OrganisationB = "6512a0f0c0ffee0000000002";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly OrganisationNumberBackfill _backfill;

    public OrganisationNumberBackfillTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("orgnumberbackfill");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        // Creates the organisations collection and its unique organisationNumber index.
        _ = new OrganisationPersistence(_factory, NullLoggerFactory.Instance);
        _backfill = new OrganisationNumberBackfill(
            _factory,
            NullLogger<OrganisationNumberBackfill>.Instance
        );
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private IMongoCollection<OrganisationEntity> Organisations =>
        _factory.GetCollection<OrganisationEntity>(DomainModelCollections.Organisations);

    private async Task<ObjectId> OrganisationAsync(string reExOrganisationId, int? number = null)
    {
        var id = ObjectId.GenerateNewId();
        await Organisations.InsertOneAsync(
            new OrganisationEntity
            {
                Id = id,
                ReExOrganisationId = reExOrganisationId,
                OrganisationNumber = number,
            },
            cancellationToken: Ct
        );
        return id;
    }

    // Only the two fields the backfill reads: nothing else about a legacy application matters to it.
    private Task LegacyAsync(string reExOrganisationId, BsonValue? orgId) =>
        _factory
            .GetCollection<BsonDocument>(DomainModelCollections.LegacyApplications)
            .InsertOneAsync(
                new BsonDocument
                {
                    { "_id", ObjectId.GenerateNewId() },
                    { "organisationId", reExOrganisationId },
                    { "orgId", orgId ?? BsonNull.Value },
                },
                cancellationToken: Ct
            );

    private async Task<int?> NumberAsync(ObjectId id) =>
        (await Organisations.Find(o => o.Id == id).SingleAsync(Ct)).OrganisationNumber;

    [Fact]
    public async Task Run_OrganisationWithoutANumber_GetsTheLegacyApplicationsNumber()
    {
        var id = await OrganisationAsync(OrganisationA);
        await LegacyAsync(OrganisationA, 520451);

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new OrganisationNumberBackfillResult(1, 0, 0), result);
        Assert.Equal(520451, await NumberAsync(id));
    }

    [Fact]
    public async Task Run_SeveralApplicationsAgreeingOnTheNumber_FillsIt()
    {
        var id = await OrganisationAsync(OrganisationA);
        await LegacyAsync(OrganisationA, 520451);
        await LegacyAsync(OrganisationA, 520451);
        await LegacyAsync(OrganisationA, BsonNull.Value);

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new OrganisationNumberBackfillResult(1, 0, 0), result);
        Assert.Equal(520451, await NumberAsync(id));
    }

    [Fact]
    public async Task Run_OrganisationAlreadyHoldingANumber_KeepsIt()
    {
        var id = await OrganisationAsync(OrganisationA, 500001);
        await LegacyAsync(OrganisationA, 520451);

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new OrganisationNumberBackfillResult(0, 0, 0), result);
        Assert.Equal(500001, await NumberAsync(id));
    }

    [Fact]
    public async Task Run_NoLegacyApplicationHoldsANumber_LeavesTheOrganisationAlone()
    {
        var id = await OrganisationAsync(OrganisationA);
        await LegacyAsync(OrganisationA, BsonNull.Value);
        await LegacyAsync(OrganisationB, 520458);

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new OrganisationNumberBackfillResult(0, 0, 0), result);
        Assert.Null(await NumberAsync(id));
    }

    [Fact]
    public async Task Run_LegacyApplicationsDisagreeingOnTheNumber_LeavesItAndCountsAConflict()
    {
        var disagreeing = await OrganisationAsync(OrganisationA);
        var fine = await OrganisationAsync(OrganisationB);
        await LegacyAsync(OrganisationA, 520451);
        await LegacyAsync(OrganisationA, 520452);
        await LegacyAsync(OrganisationB, 520458);

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new OrganisationNumberBackfillResult(1, 1, 0), result);
        Assert.Null(await NumberAsync(disagreeing));
        Assert.Equal(520458, await NumberAsync(fine));
    }

    [Fact]
    public async Task Run_NumberAnotherOrganisationHolds_LeavesItAndCountsAConflict()
    {
        await OrganisationAsync(OrganisationB, 520451);
        var id = await OrganisationAsync(OrganisationA);
        await LegacyAsync(OrganisationA, 520451);

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new OrganisationNumberBackfillResult(0, 1, 0), result);
        Assert.Null(await NumberAsync(id));
    }

    [Fact]
    public async Task Run_WriteThatFailsOtherwise_IsCountedAndTheRestStillFilled()
    {
        var rejected = await OrganisationAsync(OrganisationA);
        var fine = await OrganisationAsync(OrganisationB);
        await LegacyAsync(OrganisationA, 666);
        await LegacyAsync(OrganisationB, 520458);
        // A collection rule refuses the number 666, so that update fails for a reason other than a duplicate.
        await _factory
            .GetClient()
            .GetDatabase(_databaseName)
            .RunCommandAsync<BsonDocument>(
                new BsonDocument
                {
                    { "collMod", DomainModelCollections.Organisations },
                    { "validator", new BsonDocument("organisationNumber", new BsonDocument("$ne", 666)) },
                },
                cancellationToken: Ct
            );

        var result = await _backfill.RunAsync(Ct);

        Assert.Equal(new OrganisationNumberBackfillResult(1, 0, 1), result);
        Assert.Null(await NumberAsync(rejected));
        Assert.Equal(520458, await NumberAsync(fine));
    }

    [Fact]
    public async Task Run_Twice_ChangesNothingTheSecondTime()
    {
        await OrganisationAsync(OrganisationA);
        await LegacyAsync(OrganisationA, 520451);
        await _backfill.RunAsync(Ct);

        var again = await _backfill.RunAsync(Ct);

        Assert.Equal(new OrganisationNumberBackfillResult(0, 0, 0), again);
    }

    [Fact]
    public async Task Service_AtStartup_RunsTheBackfill()
    {
        var id = await OrganisationAsync(OrganisationA);
        await LegacyAsync(OrganisationA, 520451);
        using var service = new OrganisationNumberBackfillService(
            new ServiceCollection().AddSingleton(_backfill).BuildServiceProvider(),
            NullLogger<OrganisationNumberBackfillService>.Instance
        );

        await service.StartAsync(Ct);
        await service.ExecuteTask!;

        Assert.Equal(520451, await NumberAsync(id));
    }

    [Fact]
    public async Task Service_RunThatFails_DoesNotStopTheBackend()
    {
        using var service = new OrganisationNumberBackfillService(
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<OrganisationNumberBackfillService>.Instance
        );

        await service.StartAsync(Ct);
        await service.ExecuteTask!;

        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);
    }
}
