using System.Text.Json;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.DomainModel.ReadModel;

/// <summary>
/// RA-705: the read-switch readiness scripts in tools/domain-model are what QA runs with mongosh before
/// <c>DomainModel:ReadFromModel</c> goes on in an environment. This runs the real scripts under Jint, standing in for
/// mongosh (as LegacyDataSurveyScriptParityTests does for the survey), against a real Mongo, so they are known to work.
/// </summary>
public sealed class ReadSwitchReadinessScriptTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Script(string name) =>
        Path.Combine(AppContext.BaseDirectory, "DomainModel", "ReadModel", name);

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;

    public ReadSwitchReadinessScriptTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("readiness");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private List<string> Run(string scriptName) => new MongoshScriptRunner(_factory, Ct).Run(Script(scriptName));

    [Fact]
    public void FixtureTest_EveryCheckFlagsItsCaseAndClearsOnceFixed()
    {
        var printed = Run("read-switch-readiness-test.js");

        printed.Should().NotContain(line => line.StartsWith("FAIL", StringComparison.Ordinal));
        printed.Last().Should().Be("ALL PASS (11)");
    }

    [Fact]
    public void ReadOnlyChecks_OnAnEmptyDatabase_RunAndFindNothingMissing()
    {
        var printed = Run("read-switch-readiness-checks.js");

        var sections = printed.Where((_, i) => i % 2 == 1).ToList();
        sections.Should().HaveCount(6, "the script prints A, B, C, E, F and D, each with its result");
        JsonSerializer
            .Deserialize<JsonElement[]>(sections[0])
            .Should()
            .BeEmpty("A: nothing missing");
        JsonSerializer.Deserialize<JsonElement[]>(sections[1]).Should().BeEmpty("B");
        JsonSerializer.Deserialize<JsonElement[]>(sections[2]).Should().BeEmpty("C");
        JsonSerializer.Deserialize<JsonElement[]>(sections[3]).Should().BeEmpty("E");
        // RA-872: no interim site renumbering left for Case Management.
        var renumberings = JsonSerializer.Deserialize<JsonElement>(sections[4]);
        renumberings.GetProperty("pending").GetInt64().Should().Be(0, "F");
        renumberings.GetProperty("needsAttention").GetInt64().Should().Be(0, "F");
        renumberings.GetProperty("needingAttention").EnumerateArray().Should().BeEmpty("F");
    }

    [Fact]
    public void ReadOnlyChecks_RenumberingsNotYetInCaseManagement_AreCountedAndListed()
    {
        var collection = _factory.GetCollection<MongoDB.Bson.BsonDocument>("interimSiteRenumberings");
        collection.InsertMany(
            [
                Renumbering("Pending", doneAt: null),
                Renumbering("NeedsAttention", doneAt: null),
                Renumbering("Done", doneAt: new DateTime(2027, 2, 1, 9, 0, 0, DateTimeKind.Utc)),
            ],
            cancellationToken: Ct
        );

        var printed = Run("read-switch-readiness-checks.js");

        var renumberings = JsonSerializer.Deserialize<JsonElement>(printed.Where((_, i) => i % 2 == 1).ToList()[4]);
        renumberings.GetProperty("pending").GetInt64().Should().Be(1);
        renumberings.GetProperty("needsAttention").GetInt64().Should().Be(1);
        renumberings.GetProperty("needingAttention").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("lastError").GetString().Should().Be("conflict: work item");
        renumberings.GetProperty("oldestDoneAt").GetProperty("$date").GetString().Should().StartWith("2027-02-01T09:00:00");
    }

    private static MongoDB.Bson.BsonDocument Renumbering(string status, DateTime? doneAt) =>
        new()
        {
            ["reExRegistrationId"] = "reex-1",
            ["registrationId"] = MongoDB.Bson.ObjectId.GenerateNewId(),
            ["overseasSiteId"] = MongoDB.Bson.ObjectId.GenerateNewId(),
            ["orsId"] = "100",
            ["oldSiteNumber"] = "SN-0101",
            ["newSiteNumber"] = "003",
            ["status"] = status,
            ["lastError"] = status == "NeedsAttention" ? "conflict: work item" : MongoDB.Bson.BsonNull.Value,
            ["recordedAt"] = new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc),
            ["doneAt"] = doneAt is { } at ? at : MongoDB.Bson.BsonNull.Value,
        };
}
