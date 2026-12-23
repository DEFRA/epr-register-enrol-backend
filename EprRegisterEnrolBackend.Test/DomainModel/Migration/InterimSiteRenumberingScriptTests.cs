using System.Text.Json;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

/// <summary>
/// RA-872: the interim site renumbering scripts in tools/domain-model are what QA runs with mongosh. This runs the real
/// scripts under Jint, standing in for mongosh, against a real Mongo, so they are known to work, and checks the
/// read-only one against documents the backend itself writes, so its element names and status strings are the real
/// ones.
/// </summary>
public sealed class InterimSiteRenumberingScriptTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Script(string name) =>
        Path.Combine(AppContext.BaseDirectory, "DomainModel", "Migration", name);

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly InterimSiteRenumberingPersistence _renumberings;
    private readonly MigrationConflictPersistence _conflicts;
    private readonly OverseasSitePersistence _overseasSites;

    public InterimSiteRenumberingScriptTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("renumberscripts");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        var logs = NullLoggerFactory.Instance;
        // Constructing the persistence builds the collection's indexes, as the backend does at startup.
        _renumberings = new InterimSiteRenumberingPersistence(_factory, logs);
        _conflicts = new MigrationConflictPersistence(_factory, logs);
        _overseasSites = new OverseasSitePersistence(_factory, logs, new TestClock(DateTime.UtcNow));
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private List<string> Run(string scriptName) => new MongoshScriptRunner(_factory, Ct).Run(Script(scriptName));

    // The script prints a heading, then its result, for A, B and C.
    private List<JsonElement> Sections(string scriptName) =>
        Run(scriptName).Where((_, i) => i % 2 == 1).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToList();

    [Fact]
    public void QaScript_EveryCheckFlagsItsCaseAndClearsOnceFixed()
    {
        var printed = Run("interim-site-renumbering-qa.js");

        printed.Should().NotContain(line => line.StartsWith("FAIL", StringComparison.Ordinal));
        printed.Last().Should().Be("ALL PASS (8)");
    }

    [Fact]
    public void CheckScript_OnAnEmptyDatabase_FindsNothingOutstanding()
    {
        var sections = Sections("interim-site-renumbering-check.js");

        sections.Should().HaveCount(3, "the script prints A, B and C, each with its result");
        sections[0].GetProperty("pending").GetInt64().Should().Be(0);
        sections[0].GetProperty("needsAttention").GetInt64().Should().Be(0);
        sections[1].GetProperty("unrecorded").GetInt64().Should().Be(0);
        sections[2].GetProperty("notHeld").GetInt64().Should().Be(0);
    }

    [Fact]
    public async Task CheckScript_ReadsTheDocumentsTheBackendWrites()
    {
        var registrationId = ObjectId.GenerateNewId();
        var site = await _overseasSites.Versions.InsertAsync(
            new OverseasSiteEntity
            {
                RegistrationId = registrationId,
                OrsId = "100",
                InterimSites = [new InterimSiteEntry { SiteNumber = "003", PreviousSiteNumbers = ["SN-0101"] }],
            },
            new ChangeInfo { Reason = ChangeReason.Migration },
            cancellationToken: Ct
        );
        using (var session = await _factory.GetClient().StartSessionAsync(cancellationToken: Ct))
        {
            await _conflicts.InsertManyAsync(
                [
                    new MigrationConflict
                    {
                        Id = ObjectId.GenerateNewId(),
                        Kind = MigrationConflictKind.InterimSiteRenumbered,
                        ReExRegistrationId = "reex-1",
                        RegistrationId = registrationId,
                        OrsId = "100",
                        SiteNumber = "SN-0101",
                        RecordedAt = DateTime.UtcNow,
                    },
                ],
                session,
                Ct
            );
        }
        await _renumberings.InsertIfAbsentAsync(
            new InterimSiteRenumbering
            {
                Id = ObjectId.GenerateNewId(),
                ReExRegistrationId = "reex-1",
                RegistrationId = registrationId,
                OverseasSiteId = site.EntityId,
                OrsId = "100",
                OldSiteNumber = "SN-0101",
                NewSiteNumber = "003",
                Status = InterimSiteRenumberingStatus.NeedsAttention,
                RecordedAt = DateTime.UtcNow,
            },
            Ct
        );

        var sections = Sections("interim-site-renumbering-check.js");

        sections[0].GetProperty("needsAttention").GetInt64().Should().Be(1, "A reads the status as the backend writes it");
        sections[0].GetProperty("needingAttention").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("oldSiteNumber").GetString().Should().Be("SN-0101");
        sections[1].GetProperty("conflicts").GetInt64().Should().Be(1, "B reads the conflict kind as the backend writes it");
        sections[1].GetProperty("unrecorded").GetInt64().Should().Be(0, "B matches the renumbering to its conflict");
        sections[2].GetProperty("checked").GetInt64().Should().Be(1);
        sections[2].GetProperty("notHeld").GetInt64().Should().Be(0, "C finds the new number on the model's ORS");
    }
}
