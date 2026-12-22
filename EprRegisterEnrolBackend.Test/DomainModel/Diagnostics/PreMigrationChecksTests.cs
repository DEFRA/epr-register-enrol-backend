using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Diagnostics;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.DomainModel.Diagnostics;

/// <summary>RA-929: the read-only data checks that run before the phase 4 migration, where nobody can read the database.</summary>
public sealed class PreMigrationChecksTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly IMongoCollection<BsonDocument> _applications;

    public PreMigrationChecksTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("premigration");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _applications = _factory.GetCollection<BsonDocument>("accreditationApplications");
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static BsonDocument App(params (string Name, BsonValue Value)[] elements)
    {
        var doc = new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "organisationId", "org" },
            { "registrationId", "reg" },
            { "registrationReference", "R26EX0000001PL" },
            { "orgId", 500001 },
            { "year", 2027 },
            { "materialType", "Plastic" },
            { "applicationStatus", "Submitted" },
        };
        foreach (var (name, value) in elements)
        {
            doc[name] = value;
        }

        return doc;
    }

    private static BsonDocument Ors(string? orsId, params string[] interimNumbers) =>
        new()
        {
            { "siteId", 1 },
            { "orsId", orsId is null ? BsonNull.Value : orsId },
            {
                "interimSites",
                new BsonArray(interimNumbers.Select(n => new BsonDocument("siteNumber", n)))
            },
        };

    private static BsonDocument Sites(params BsonDocument[] sites) =>
        new("sites", new BsonArray(sites));

    private async Task<Dictionary<string, long>> CountsAsync(string checkRef)
    {
        var results = await PreMigrationChecks.RunAsync(_applications, Ct);
        results.Should().OnlyContain(r => r.ErrorKind == null);
        return results
            .Where(r => r.Check == checkRef)
            .ToDictionary(r => r.Name, r => r.Count);
    }

    private async Task<long> CountAsync(string checkRef) =>
        (await CountsAsync(checkRef)).Values.Sum();

    [Fact]
    public async Task CleanData_EveryCheckIsZero()
    {
        await _applications.InsertManyAsync(
            [
                App(("overseasSites", Sites(Ors("001", "001", "002")))),
                App(("overseasSites", Sites(Ors("002", "003")))),
            ],
            cancellationToken: Ct
        );

        var results = await PreMigrationChecks.RunAsync(_applications, Ct);

        results.Should().OnlyContain(r => r.Count == 0 && r.ErrorKind == null && r.ApplicationIds.Count == 0);
        results.Select(r => r.Check).Distinct().Should().Contain(["A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M1", "M2", "N"]);
    }

    [Fact]
    public async Task A_RegistrationNumberUsedByTwoRegistrations_IsFoundWithTheApplicationIds()
    {
        var first = App(("registrationId", "r1"));
        var second = App(("registrationId", "r2"));
        await _applications.InsertManyAsync([first, second], cancellationToken: Ct);

        var a = (await PreMigrationChecks.RunAsync(_applications, Ct)).Single(r => r.Check == "A");

        a.Count.Should().Be(1);
        a.ApplicationIds.Should().BeEquivalentTo([first["_id"].ToString(), second["_id"].ToString()]);
    }

    [Fact]
    public async Task B_OrganisationNumberUsedByTwoOrganisations_IsFound()
    {
        await _applications.InsertManyAsync(
            [App(("organisationId", "o1")), App(("organisationId", "o2"))],
            cancellationToken: Ct
        );

        (await CountAsync("B")).Should().Be(1);
    }

    [Fact]
    public async Task C_RegistrationHeldByTwoOrganisations_IsFound()
    {
        await _applications.InsertManyAsync(
            [App(("organisationId", "o1"), ("orgId", 1)), App(("organisationId", "o2"), ("orgId", 2))],
            cancellationToken: Ct
        );

        (await CountAsync("C")).Should().Be(1);
    }

    [Fact]
    public async Task D_TwoApprovedApplicationsForOneRegistrationAndYear_IsFound()
    {
        await _applications.InsertManyAsync(
            [App(("applicationStatus", "Approved")), App(("applicationStatus", "Approved"))],
            cancellationToken: Ct
        );

        (await CountAsync("D")).Should().Be(1);
    }

    [Fact]
    public async Task E_DuplicateApplicationReference_IsFound()
    {
        await _applications.InsertManyAsync(
            [App(("applicationReference", "AP1")), App(("applicationReference", "AP1"))],
            cancellationToken: Ct
        );

        (await CountAsync("E")).Should().Be(1);
    }

    [Fact]
    public async Task F_RegistrationWithMoreThanTheGroupLimit_IsFoundButOneAtTheLimitIsNot()
    {
        await _applications.InsertManyAsync(
            Enumerable.Range(0, 100).Select(_ => App()),
            cancellationToken: Ct
        );
        (await CountAsync("F")).Should().Be(0);

        await _applications.InsertOneAsync(App(), cancellationToken: Ct);

        (await CountAsync("F")).Should().Be(1);
    }

    [Fact]
    public async Task G_NoOrganisationIdOrRegistrationId_IsFound()
    {
        await _applications.InsertManyAsync(
            [
                App(("registrationId", BsonNull.Value)),
                App(("organisationId", "")),
                App(),
            ],
            cancellationToken: Ct
        );

        (await CountAsync("G")).Should().Be(2);
    }

    [Fact]
    public async Task H_IdThatIsNotAnObjectId_IsCountedAndItsIdIsNotReported()
    {
        await _applications.InsertOneAsync(App(("_id", "not-an-object-id")), cancellationToken: Ct);

        var h = (await PreMigrationChecks.RunAsync(_applications, Ct)).Single(r => r.Check == "H");

        h.Count.Should().Be(1);
        h.ApplicationIds.Should().BeEmpty();
    }

    [Fact]
    public async Task I_RegistrationWithTwoMaterials_IsFound()
    {
        await _applications.InsertManyAsync(
            [App(("materialType", "Glass")), App(("materialType", "Wood"))],
            cancellationToken: Ct
        );

        (await CountAsync("I")).Should().Be(1);
    }

    [Fact]
    public async Task J_ValueThatDiffersOrIsPartlyBlank_IsFoundPerField()
    {
        await _applications.InsertManyAsync(
            [
                App(("companiesHouseNumber", "12345678")),
                App(("companiesHouseNumber", "")),
                App(("permitNumbers", new BsonArray(["P1"]))),
                App(("permitNumbers", new BsonArray())),
            ],
            cancellationToken: Ct
        );

        var found = (await CountsAsync("J")).Where(c => c.Value > 0).Select(c => c.Key).ToList();

        found.Should().BeEquivalentTo(
            "organisation: companiesHouseNumber differs or is partly blank",
            "registration: permitNumbers differs or is partly blank"
        );
    }

    [Fact]
    public async Task J_TheSameValueOnEveryApplication_IsNotFound()
    {
        await _applications.InsertManyAsync(
            [App(("companiesHouseNumber", "12345678")), App(("companiesHouseNumber", "12345678"))],
            cancellationToken: Ct
        );

        (await CountAsync("J")).Should().Be(0);
    }

    [Fact]
    public async Task K_SiteWithNoOrsId_IsFound()
    {
        await _applications.InsertManyAsync(
            [App(("overseasSites", Sites(Ors(null)))), App(("overseasSites", Sites(Ors("001"))))],
            cancellationToken: Ct
        );

        (await CountAsync("K")).Should().Be(1);
    }

    [Fact]
    public async Task L_ApprovedWithNoAccreditationReference_IsFound()
    {
        await _applications.InsertManyAsync(
            [
                App(("applicationStatus", "Approved"), ("registrationId", "r1"), ("registrationReference", "R1")),
                App(
                    ("applicationStatus", "Approved"),
                    ("registrationId", "r2"),
                    ("registrationReference", "R2"),
                    ("accreditationReference", "A1")
                ),
            ],
            cancellationToken: Ct
        );

        (await CountAsync("L")).Should().Be(1);
    }

    // A number is renumbered when ANY interim site of the ORS has a bad one, not only when all do.
    [Fact]
    public async Task M1_AnInterimSiteNumberThatIsNotThreeDigits_IsFoundEvenBesideAGoodOne()
    {
        await _applications.InsertManyAsync(
            [
                App(("overseasSites", Sites(Ors("001", "001", "SN-0101")))),
                App(("overseasSites", Sites(Ors("002", "002")))),
            ],
            cancellationToken: Ct
        );

        (await CountAsync("M1")).Should().Be(1);
    }

    [Fact]
    public async Task M2_OneNumberOnTwoOrsesOfARegistration_IsFoundButOneOrsAcrossApplicationsIsNot()
    {
        await _applications.InsertManyAsync(
            [
                App(("overseasSites", Sites(Ors("001", "001")))),
                App(("overseasSites", Sites(Ors("001", "001")))),
            ],
            cancellationToken: Ct
        );
        (await CountAsync("M2")).Should().Be(0);

        await _applications.InsertOneAsync(
            App(("overseasSites", Sites(Ors("002", "001")))),
            cancellationToken: Ct
        );

        (await CountAsync("M2")).Should().Be(1);
    }

    [Fact]
    public async Task N_WithdrawnInterimSiteList_IsFound()
    {
        var ors = Ors("001", "001");
        ors["withdrawnInterimSiteIds"] = new BsonArray([5]);
        await _applications.InsertOneAsync(App(("overseasSites", Sites(ors))), cancellationToken: Ct);

        (await CountAsync("N")).Should().Be(1);
    }

    [Fact]
    public async Task EveryIdIsReported_NotASample()
    {
        await _applications.InsertManyAsync(
            Enumerable.Range(0, 30).Select(i => App(("overseasSites", Sites(Ors("001", "SN-" + i))))),
            cancellationToken: Ct
        );

        var m1 = (await PreMigrationChecks.RunAsync(_applications, Ct)).Single(r => r.Check == "M1");

        m1.Count.Should().Be(30);
        m1.ApplicationIds.Should().HaveCount(30);
    }

    [Fact]
    public async Task Running_WritesNothing()
    {
        await _applications.InsertManyAsync(
            [App(("overseasSites", Sites(Ors(null, "SN-0101")))), App(("registrationId", "r2"))],
            cancellationToken: Ct
        );
        var database = _factory.GetClient().GetDatabase(_databaseName);
        var before = await SnapshotAsync(database);

        await PreMigrationChecks.RunAsync(_applications, Ct);
        await Service(_factory, enabled: true, new CapturingLogger<PreMigrationChecksService>()).RunAsync(Ct);

        (await SnapshotAsync(database)).Should().Be(before);
    }

    private static async Task<string> SnapshotAsync(IMongoDatabase database)
    {
        var parts = new List<string>();
        foreach (var name in await (await database.ListCollectionNamesAsync(cancellationToken: Ct)).ToListAsync(Ct))
        {
            var docs = await database
                .GetCollection<BsonDocument>(name)
                .Find(new BsonDocument())
                .ToListAsync(Ct);
            parts.Add(name + ":" + string.Join("|", docs.Select(d => d.ToJson()).Order()));
        }

        return string.Join("\n", parts.Order());
    }

    // ---- the service

    private static PreMigrationChecksService Service(
        IMongoDbClientFactory factory,
        bool enabled,
        ILogger<PreMigrationChecksService> logger
    ) =>
        new(
            factory,
            Options.Create(new DomainModelConfig { PreMigrationChecksEnabled = enabled }),
            logger
        );

    [Fact]
    public async Task Service_NotEnabled_DoesNothing()
    {
        var factory = Substitute.For<IMongoDbClientFactory>();
        var logger = new CapturingLogger<PreMigrationChecksService>();

        await Service(factory, enabled: false, logger).RunAsync(Ct);

        factory.ReceivedCalls().Should().BeEmpty();
        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Service_Enabled_LogsTheSurveyOneLinePerCheckAndASummary_WithNoPersonalData()
    {
        await _applications.InsertManyAsync(
            [
                App(
                    ("organisationName", "Secret Trading Name Ltd"),
                    ("siteAddress", "1 Secret Street"),
                    ("submitterContactDetails", new BsonDocument("email", "secret@example.com")),
                    ("overseasSites", Sites(Ors("001", "SN-0101")))
                ),
                App(("registrationId", "r2")),
            ],
            cancellationToken: Ct
        );
        var logger = new CapturingLogger<PreMigrationChecksService>();

        await Service(_factory, enabled: true, logger).RunAsync(Ct);

        var lines = logger.Entries.Select(e => e.Message).ToList();
        lines.Should().NotContain(l => l.Contains("Secret") || l.Contains("secret"));
        lines.Should().Contain(l => l.Contains("survey") && l.Contains("applications=2"));
        lines.Should().Contain(l => l.Contains("check=A") && l.Contains("count=1") && l.Contains("ids="));
        lines.Should().Contain(l => l.Contains("check=M1") && l.Contains("count=1"));
        lines.Should().ContainSingle(l => l.Contains("complete") && l.Contains("failed=0"));
        // Findings stand out from the clean checks, and nothing is an error.
        logger.Entries.Should().NotContain(e => e.LogLevel == LogLevel.Error);
        logger.Entries.Should().Contain(e => e.LogLevel == LogLevel.Warning && e.Message.Contains("check=A"));
        logger.Entries.Should().Contain(e => e.LogLevel == LogLevel.Information && e.Message.Contains("check=G"));
        // It must not run the transaction smoke test, which writes.
        lines.Should().NotContain(l => l.Contains("transactions"));
    }

    [Fact]
    public async Task Service_LogsEveryIdAcrossLines_WhenThereAreMoreThanOneLineHolds()
    {
        await _applications.InsertManyAsync(
            Enumerable.Range(0, 800).Select(i => App(("overseasSites", Sites(Ors("001", "SN-" + i))))),
            cancellationToken: Ct
        );
        var logger = new CapturingLogger<PreMigrationChecksService>();

        await Service(_factory, enabled: true, logger).RunAsync(Ct);

        var m1 = logger.Entries.Select(e => e.Message).Where(l => l.Contains("check=M1")).ToList();
        m1.Should().HaveCount(3);
        m1.Should().OnlyContain(l => l.Contains("count=800") && l.Contains("idCount=800"));
        var logged = m1.SelectMany(l => l[(l.IndexOf("ids=", StringComparison.Ordinal) + 4)..].Split(',')).ToList();
        logged.Should().HaveCount(800).And.OnlyHaveUniqueItems();
        m1.Should().OnlyContain(l => l.Length < 12_000);
    }

    [Fact]
    public async Task Service_LogsTheSummaryFirst_ThenTheSurveyAndTheChecks()
    {
        await _applications.InsertOneAsync(App(("overseasSites", Sites(Ors("001", "SN-0101")))), cancellationToken: Ct);
        var logger = new CapturingLogger<PreMigrationChecksService>();

        await Service(_factory, enabled: true, logger).RunAsync(Ct);

        var lines = logger.Entries.Select(e => e.Message).ToList();
        lines.First().Should().Contain("complete");
        lines.FindIndex(l => l.Contains("survey")).Should().BeLessThan(lines.FindIndex(l => l.Contains("check=A")));
    }

    [Fact]
    public async Task Service_SurveyFails_IsLoggedAndTheChecksStillRun()
    {
        await _applications.InsertOneAsync(App(("overseasSites", Sites(Ors("001", "SN-0101")))), cancellationToken: Ct);
        var collection = Substitute.For<IMongoCollection<BsonDocument>>();
        collection
            .CountDocumentsAsync(
                Arg.Any<FilterDefinition<BsonDocument>>(),
                Arg.Any<CountOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException<long>(new TimeoutException("mongodb://user:secret@host")));
        collection
            .AggregateAsync(
                Arg.Any<PipelineDefinition<BsonDocument, BsonDocument>>(),
                Arg.Any<AggregateOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                _applications.AggregateAsync(
                    call.Arg<PipelineDefinition<BsonDocument, BsonDocument>>(),
                    call.Arg<AggregateOptions>(),
                    call.Arg<CancellationToken>()
                )
            );
        var factory = Substitute.For<IMongoDbClientFactory>();
        factory.GetCollection<BsonDocument>(Arg.Any<string>()).Returns(collection);
        var logger = new CapturingLogger<PreMigrationChecksService>();

        await Service(factory, enabled: true, logger).RunAsync(Ct);

        logger.Entries.Should().Contain(e =>
            e.LogLevel == LogLevel.Error && e.Message.Contains("survey failed") && e.Message.Contains("TimeoutException")
        );
        logger.Entries.Should().NotContain(e => e.Message.Contains("secret"));
        logger.Entries.Select(e => e.Message).Should().Contain(l => l.Contains("check=M1") && l.Contains("count=1"));
        logger.Entries.Select(e => e.Message).Should().ContainSingle(l => l.Contains("complete") && l.Contains("failed=0"));
    }

    [Fact]
    public async Task Survey_BoundedAndOneAtATime_GivesTheSameReportAsUnbounded()
    {
        await _applications.InsertManyAsync(
            [App(("overseasSites", Sites(Ors("001", "SN-0101")))), App(("registrationId", "r2"))],
            cancellationToken: Ct
        );

        var unbounded = await LegacyDataSurvey.RunAsync(_applications, Ct);
        var bounded = await LegacyDataSurvey.RunAsync(
            _applications,
            Ct,
            PreMigrationChecks.QueryTimeout,
            oneAtATime: true
        );

        bounded.Should().BeEquivalentTo(unbounded);
    }

    [Fact]
    public async Task M2_AnInterimNumberHeldThroughTheSingularShape_IsCompared()
    {
        var singular = new BsonDocument
        {
            { "siteId", 1 },
            { "orsId", "001" },
            { "interimSites", new BsonArray() },
            { "interimSite", new BsonDocument("siteNumber", "001") },
        };
        await _applications.InsertManyAsync(
            [App(("overseasSites", Sites(singular))), App(("overseasSites", Sites(Ors("002", "001"))))],
            cancellationToken: Ct
        );

        (await CountAsync("M2")).Should().Be(1);
    }

    [Fact]
    public async Task M2_SitesWithAnEmptyOrsId_AreOneOrsPerRegistration_AsTheMigratorGroupsThem()
    {
        await _applications.InsertManyAsync(
            [
                App(("overseasSites", Sites(Ors("", "001")))),
                App(("overseasSites", Sites(Ors("", "001")))),
            ],
            cancellationToken: Ct
        );

        (await CountAsync("M2")).Should().Be(0);
    }

    [Fact]
    public async Task M2_SitesWithNoOrsId_AreEachTheirOwnOrsPerApplication()
    {
        await _applications.InsertManyAsync(
            [
                App(("overseasSites", Sites(Ors(null, "001")))),
                App(("overseasSites", Sites(Ors(null, "001")))),
            ],
            cancellationToken: Ct
        );

        (await CountAsync("M2")).Should().Be(1);
    }

    [Fact]
    public async Task Service_Fails_LogsAShortErrorAndDoesNotThrow()
    {
        var factory = Substitute.For<IMongoDbClientFactory>();
        factory
            .GetCollection<BsonDocument>(Arg.Any<string>())
            .Returns(_ => throw new TimeoutException("mongodb://user:secret@host"));
        var logger = new CapturingLogger<PreMigrationChecksService>();

        await Service(factory, enabled: true, logger).RunAsync(Ct);

        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.LogLevel.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain("TimeoutException").And.NotContain("secret");
    }

    [Fact]
    public async Task ACheckThatFails_IsReportedWithTheExceptionTypeOnly_AndTheOthersStillRun()
    {
        var collection = Substitute.For<IMongoCollection<BsonDocument>>();
        collection
            .AggregateAsync(
                Arg.Any<PipelineDefinition<BsonDocument, BsonDocument>>(),
                Arg.Any<AggregateOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<IAsyncCursor<BsonDocument>>>(_ => throw new TimeoutException("mongodb://user:secret@host"));

        var results = await PreMigrationChecks.RunAsync(collection, Ct);

        results.Should().HaveCountGreaterThan(10);
        results.Should().OnlyContain(r => r.ErrorKind == nameof(TimeoutException) && r.Count == 0);
    }

    [Fact]
    public async Task Cancelled_StopsTheRunInsteadOfReportingEveryCheckAsFailed()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions
            .Awaiting(() => PreMigrationChecks.RunAsync(_applications, cancelled.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Service_Cancelled_EndsQuietlyWithoutAnErrorLine()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var logger = new CapturingLogger<PreMigrationChecksService>();

        await Service(_factory, enabled: true, logger).RunAsync(cancelled.Token);

        logger.Entries.Should().NotContain(e => e.LogLevel == LogLevel.Error);
        logger.Entries.Should().NotContain(e => e.Message.Contains("complete"));
    }

    [Fact]
    public void Service_LogsACheckThatFailedAsAnErrorWithTheExceptionType()
    {
        var logger = new CapturingLogger<PreMigrationChecksService>();
        var service = Service(_factory, enabled: true, logger);

        service.Log(new PreMigrationCheckResult("A", "a check", 0, [], nameof(TimeoutException)));

        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.LogLevel.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain("check=A").And.Contain("TimeoutException");
    }
}
