using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.DomainModel.Persistence;

/// <summary>Phase 1 "Expand": the empty schema exists after the persistence classes are constructed, and is verifiable.</summary>
public sealed class DomainModelSchemaTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly TestClock _clock = new(new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc));

    public DomainModelSchemaTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("domainschema");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private List<IDomainModelCollection> AllCollections() =>
        [
            new OrganisationPersistence(_factory, NullLoggerFactory.Instance),
            new RegistrationPersistence(_factory, NullLoggerFactory.Instance, _clock),
            new OverseasSitePersistence(_factory, NullLoggerFactory.Instance, _clock),
            new ApplicationVersionPersistence(_factory, NullLoggerFactory.Instance, _clock),
            new AccreditationPersistence(_factory, NullLoggerFactory.Instance, _clock),
        ];

    [Fact]
    public async Task Constructor_EveryPersistenceClass_CreatesItsCollectionWithAllItsIndexes()
    {
        var collections = AllCollections();

        collections
            .Select(c => c.CollectionName)
            .Should()
            .BeEquivalentTo(
                "organisations",
                "registrationVersions",
                "overseasSiteVersions",
                "applicationVersions",
                "accreditationVersions"
            );
        foreach (var collection in collections)
        {
            collection.GetExpectedIndexNames().Should().NotBeEmpty();
            var actual = await collection.GetIndexNamesAsync(Ct);
            actual
                .Should()
                .BeEquivalentTo(collection.GetExpectedIndexNames(), collection.CollectionName);
        }
    }

    [Fact]
    public async Task Constructor_VersionedCollection_CreatesTheIdentityIndexes()
    {
        foreach (
            var collection in AllCollections()
                .Where(c => c.CollectionName.EndsWith("Versions", StringComparison.Ordinal))
        )
        {
            (await collection.GetIndexNamesAsync(Ct))
                .Should()
                .Contain(
                    ["entityId_version_u", "entityId_current_u", "entityId_asof"],
                    collection.CollectionName
                );
        }
    }

    [Fact]
    public async Task Constructor_RunTwice_IsIdempotent()
    {
        AllCollections();

        var second = AllCollections();

        foreach (var collection in second)
        {
            (await collection.GetIndexNamesAsync(Ct))
                .Should()
                .BeEquivalentTo(collection.GetExpectedIndexNames());
        }
    }

    [Fact]
    public async Task Constructor_ConflictingExistingIndex_ReconcilesIt()
    {
        // An older deploy created the same-named index without the partial filter.
        var registrations = _factory.GetCollection<RegistrationEntity>("registrationVersions");
        await registrations.Indexes.CreateOneAsync(
            new CreateIndexModel<RegistrationEntity>(
                Builders<RegistrationEntity>.IndexKeys.Ascending("registrationNumber"),
                new CreateIndexOptions { Name = "registrationNumber_current_u", Unique = true }
            ),
            cancellationToken: Ct
        );

        var sut = new RegistrationPersistence(_factory, NullLoggerFactory.Instance, _clock);

        (await sut.GetIndexNamesAsync(Ct)).Should().Contain("registrationNumber_current_u");
        var index = (await (await registrations.Indexes.ListAsync(Ct)).ToListAsync(Ct)).Single(i =>
            i["name"] == "registrationNumber_current_u"
        );
        index.Contains("partialFilterExpression").Should().BeTrue();
    }

    // RA-753: the admin Operator journey search pages through current versions newest first, and through
    // organisations most recently updated first. Each page must be read from an index, never by sorting every
    // match in memory, which at production volume would be slow or end in 503 query_timeout.
    [Theory]
    [InlineData("registrationVersions")]
    [InlineData("overseasSiteVersions")]
    [InlineData("applicationVersions")]
    [InlineData("accreditationVersions")]
    public async Task SearchOrder_CurrentVersionsNewestFirst_IsReadFromTheIndexWithoutSorting(string collection)
    {
        AllCollections();
        await InsertAsync(
            collection,
            Enumerable
                .Range(0, 3)
                .Select(i => new BsonDocument
                {
                    { "entityId", ObjectId.GenerateNewId() },
                    // Its own registration, so accreditations never collide on (registrationId, year).
                    { "registrationId", ObjectId.GenerateNewId() },
                    { "isCurrent", true },
                    { "validFrom", _clock.GetUtcNow().UtcDateTime.AddDays(i) },
                })
        );

        var plan = await WinningPlanAsync(
            collection,
            new BsonDocument("isCurrent", true),
            new BsonDocument { { "validFrom", -1 }, { "entityId", -1 } }
        );

        PlanNodes(plan).Select(n => n.GetValue("stage", "").ToString()).Should().NotContain("SORT");
        PlanNodes(plan)
            .Select(n => n.GetValue("indexName", "").ToString())
            .Should()
            .Contain("validFrom_entityId_current");
    }

    [Fact]
    public async Task SearchOrder_OrganisationsMostRecentlyUpdatedFirst_IsReadFromTheIndexWithoutSorting()
    {
        AllCollections();
        await InsertAsync(
            "organisations",
            Enumerable
                .Range(0, 3)
                .Select(i => new BsonDocument
                {
                    { "reExOrganisationId", $"reex-{i}" },
                    { "updatedAt", _clock.GetUtcNow().UtcDateTime.AddDays(i) },
                })
        );

        var plan = await WinningPlanAsync(
            "organisations",
            new BsonDocument(),
            new BsonDocument { { "updatedAt", -1 }, { "_id", -1 } }
        );

        PlanNodes(plan).Select(n => n.GetValue("stage", "").ToString()).Should().NotContain("SORT");
        PlanNodes(plan).Select(n => n.GetValue("indexName", "").ToString()).Should().Contain("updatedAt_id");
    }

    // RA-823: the admin search lists migration conflicts most recently recorded first, read from an index.
    [Fact]
    public async Task SearchOrder_MigrationConflictsMostRecentlyRecordedFirst_IsReadFromTheIndexWithoutSorting()
    {
        _ = new MigrationConflictPersistence(_factory, NullLoggerFactory.Instance);
        await InsertAsync("migrationConflicts", Conflicts());

        var plan = await WinningPlanAsync(
            "migrationConflicts",
            new BsonDocument(),
            new BsonDocument { { "recordedAt", -1 }, { "_id", -1 } }
        );

        PlanNodes(plan).Select(n => n.GetValue("stage", "").ToString()).Should().NotContain("SORT");
        PlanNodes(plan).Select(n => n.GetValue("indexName", "").ToString()).Should().Contain("recordedAt_id");
    }

    // RA-823: q matches a conflict by any of its ids, each held by an index, so no search scans every conflict.
    [Fact]
    public async Task MigrationConflictIdSearch_ReadsEachIdFromAnIndex_NeverScanningTheCollection()
    {
        _ = new MigrationConflictPersistence(_factory, NullLoggerFactory.Instance);
        await InsertAsync("migrationConflicts", Conflicts());
        var id = ObjectId.GenerateNewId();

        var plan = await WinningPlanAsync(
            "migrationConflicts",
            new BsonDocument(
                "$or",
                new BsonArray
                {
                    new BsonDocument("_id", id),
                    new BsonDocument("reExRegistrationId", "R25ER5001120018PL"),
                    new BsonDocument("registrationId", id),
                    new BsonDocument("applicationIds", id),
                    new BsonDocument("winnerApplicationId", id),
                    new BsonDocument("orsId", "ORS-0001"),
                }
            ),
            new BsonDocument()
        );

        PlanNodes(plan).Select(n => n.GetValue("stage", "").ToString()).Should().NotContain("COLLSCAN");
    }

    private IEnumerable<BsonDocument> Conflicts() =>
        Enumerable
            .Range(0, 3)
            .Select(i => new BsonDocument
            {
                { "kind", "OrsIdMissing" },
                { "reExRegistrationId", $"R25ER500112001{i}PL" },
                { "registrationId", ObjectId.GenerateNewId() },
                { "applicationIds", new BsonArray { ObjectId.GenerateNewId() } },
                { "winnerApplicationId", ObjectId.GenerateNewId() },
                { "orsId", $"ORS-000{i}" },
                { "recordedAt", _clock.GetUtcNow().UtcDateTime.AddDays(i) },
            });

    private Task InsertAsync(string collection, IEnumerable<BsonDocument> documents) =>
        _factory
            .GetClient()
            .GetDatabase(_databaseName)
            .GetCollection<BsonDocument>(collection)
            .InsertManyAsync(documents, cancellationToken: Ct);

    private async Task<BsonDocument> WinningPlanAsync(string collection, BsonDocument filter, BsonDocument sort)
    {
        var explain = await _factory
            .GetClient()
            .GetDatabase(_databaseName)
            .RunCommandAsync<BsonDocument>(
                new BsonDocument
                {
                    {
                        "explain",
                        new BsonDocument
                        {
                            { "find", collection },
                            { "filter", filter },
                            { "sort", sort },
                        }
                    },
                    { "verbosity", "queryPlanner" },
                },
                cancellationToken: Ct
            );
        return explain["queryPlanner"]["winningPlan"].AsBsonDocument;
    }

    // Every stage of a plan, however deeply nested (the shape differs between query engines).
    private static IEnumerable<BsonDocument> PlanNodes(BsonValue value) =>
        value switch
        {
            BsonDocument document => document.Values.SelectMany(PlanNodes).Prepend(document),
            BsonArray array => array.SelectMany(PlanNodes),
            _ => [],
        };

    [Fact]
    public async Task SchemaCheck_SchemaExists_IsHealthy()
    {
        var result = await DomainModelSchemaCheck.RunAsync(AllCollections(), Ct);

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task SchemaCheck_IndexMissing_NamesTheCollectionAndIndex()
    {
        var broken = Substitute.For<IDomainModelCollection>();
        broken.CollectionName.Returns("registrationVersions");
        broken
            .GetExpectedIndexNames()
            .Returns(["entityId_current_u", "registrationNumber_current_u"]);
        broken
            .GetIndexNamesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<string>>(["entityId_current_u"]));

        var result = await DomainModelSchemaCheck.RunAsync([broken], Ct);

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result
            .Description.Should()
            .Contain("registrationVersions")
            .And.Contain("registrationNumber_current_u");
        result.Description.Should().NotContain("entityId_current_u,");
    }

    [Fact]
    public async Task SchemaCheck_CollectionDoesNotExist_IsUnhealthy()
    {
        var absent = Substitute.For<IDomainModelCollection>();
        absent.CollectionName.Returns("accreditationVersions");
        absent.GetExpectedIndexNames().Returns(["entityId_version_u"]);
        absent
            .GetIndexNamesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<string>>([]));

        var result = await DomainModelSchemaCheck.RunAsync([absent], Ct);

        result.Status.Should().Be(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task SchemaCheck_MongoUnreachable_IsUnhealthyWithAShortMessage()
    {
        var failing = Substitute.For<IDomainModelCollection>();
        failing
            .GetIndexNamesAsync(Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<string>>>(_ =>
                throw new TimeoutException(
                    "server selection timed out for mongodb://user:secret@host"
                )
            );

        var result = await DomainModelSchemaCheck.RunAsync([failing], Ct);

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("TimeoutException").And.NotContain("secret");
    }

    [Fact]
    public async Task HealthCheck_NothingRecordedYet_IsUnhealthy()
    {
        var result = await new DomainModelSchemaHealthCheck(
            new DomainModelSchemaStatus()
        ).CheckHealthAsync(new HealthCheckContext(), Ct);

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("not been checked");
    }

    [Fact]
    public async Task HealthCheck_ResultRecorded_ReportsIt()
    {
        var status = new DomainModelSchemaStatus();
        status.Record(HealthCheckResult.Healthy("present"));

        var result = await new DomainModelSchemaHealthCheck(status).CheckHealthAsync(
            new HealthCheckContext(),
            Ct
        );

        result.Status.Should().Be(HealthStatus.Healthy);
        result.Description.Should().Be("present");
    }
}
