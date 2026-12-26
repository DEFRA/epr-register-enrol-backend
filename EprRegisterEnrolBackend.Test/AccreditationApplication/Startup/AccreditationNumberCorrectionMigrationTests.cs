using System.Diagnostics.Metrics;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;
using Migration = EprRegisterEnrolBackend.AccreditationApplication.Startup.AccreditationNumberCorrectionMigration;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Startup;

// RA-785: against the real ephemeral mongod, so the lookups and the guarded update run against real Mongo. Most tests
// write through the legacy-only unit of work; the dual-write tests use the real one, as prod does. All data is
// synthetic.
public sealed class AccreditationNumberCorrectionMigrationTests : IDisposable
{
    // A number issued from the registration instead of last year's accreditation, and the right one. Organisation
    // 999999 is not a real one.
    private const string OldNumber = "A27ER9999990001PL";
    private const string NewNumber = "A27ER9999990456PL";
    private const string Reviewer = "A Reviewer";
    private const string OrganisationName = "Test Organisation Ltd";

    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _factory;
    private readonly AccreditationApplicationPersistence _persistence;
    private readonly IMongoCollection<BsonDocument> _raw;
    private readonly CapturingLogger<Migration> _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public AccreditationNumberCorrectionMigrationTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ra785");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new AccreditationApplicationPersistence(_factory, NullLoggerFactory.Instance);
        _raw = _factory.GetCollection<BsonDocument>(DomainModelCollections.LegacyApplications);
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    // Each `other` is another registration of the same organisation, so the applications are separate records.
    private static AccreditationApplicationModel Application(
        string? accreditationReference = OldNumber,
        int other = 0,
        ApplicationStatus status = ApplicationStatus.Approved
    ) =>
        new()
        {
            OrganisationId = "6512a0f0c0ffee0000000001",
            RegistrationId = other == 0 ? "6512a0f0c0ffee0000000002" : ObjectId.GenerateNewId().ToString(),
            OrgId = 999999,
            OrganisationName = OrganisationName,
            Nation = Nation.England,
            Year = 2027,
            MaterialType = MaterialType.Plastic,
            ApplicationStatus = status,
            ApplicationReference = $"APP-TEST-{other}",
            RegistrationReference = $"R26ER999999{other + 1:D4}PL",
            AccreditationReference = accreditationReference,
        };

    private async Task<ObjectId> SeedAsync(AccreditationApplicationModel application)
    {
        (await _persistence.CreateAsync(application)).Should().NotBeNull();
        return application.Id!.Value;
    }

    private Migration CreateMigration(
        string? mode = "DryRun",
        string? ticket = "RA-785",
        string? oldNumber = OldNumber,
        string? newNumber = NewNumber,
        string? confirmedBy = Reviewer,
        IDualWriteUnitOfWork? unitOfWork = null,
        ApplicationGroupStores? stores = null,
        IAccreditationApplicationPersistence? persistence = null,
        bool? dualWrite = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(persistence ?? _persistence);
        services.AddSingleton(unitOfWork ?? new LegacyOnlyUnitOfWork());
        // As in the app: Expand registers the model's persistences, and DomainModel:DualWrite says which unit of
        // work is in use.
        if (stores is not null)
        {
            services.AddSingleton(stores.Accreditations);
            services.AddSingleton(
                Options.Create(
                    new DomainModelConfig { DualWrite = dualWrite ?? unitOfWork is DualWriteUnitOfWork }
                )
            );
        }
        return new Migration(
            services.BuildServiceProvider(),
            Options.Create(
                new AccreditationNumberCorrectionOptions
                {
                    Mode = mode,
                    Ticket = ticket,
                    OldNumber = oldNumber,
                    NewNumber = newNumber,
                    SpotCheckConfirmedBy = confirmedBy,
                }
            ),
            _logger
        );
    }

    private Task<Migration.RunResult> ApplyAsync(IDualWriteUnitOfWork? unitOfWork = null) =>
        CreateMigration(mode: "Apply", unitOfWork: unitOfWork).RunAsync(Ct);

    private async Task<List<BsonDocument>> SnapshotAsync() =>
        await _raw.Find(FilterDefinition<BsonDocument>.Empty)
            .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
            .ToListAsync(Ct);

    private IMongoCollection<AccreditationApplicationModel> Applications =>
        _factory.GetCollection<AccreditationApplicationModel>(DomainModelCollections.LegacyApplications);

    private async Task<AccreditationApplicationModel> ReadAsync(ObjectId id) =>
        await Applications.Find(a => a.Id == id).FirstAsync(Ct);

    private Task SetAsync(ObjectId id, string number, params string[] previous) =>
        Applications.UpdateOneAsync(
            a => a.Id == id,
            Builders<AccreditationApplicationModel>
                .Update.Set(a => a.AccreditationReference, number)
                .Set(a => a.PreviousAccreditationNumbers, previous.ToList()),
            cancellationToken: Ct
        );

    private IEnumerable<string> Logged(LogLevel level) =>
        _logger.Entries.Where(e => e.LogLevel == level).Select(e => e.Message);

    // --- switched off and invalid config ----------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Off")]
    [InlineData("off")]
    public async Task Off_is_a_no_op_that_never_resolves_the_persistence(string? mode)
    {
        var persistence = Substitute.For<IAccreditationApplicationPersistence>();

        var result = await CreateMigration(mode: mode, persistence: persistence).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Off);
        persistence.ReceivedCalls().Should().BeEmpty();
        _logger.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Run", "RA-785", OldNumber, NewNumber, "Mode must be Off, DryRun or Apply")]
    [InlineData("2", "RA-785", OldNumber, NewNumber, "Mode must be Off, DryRun or Apply")]
    [InlineData("Apply", null, OldNumber, NewNumber, "Ticket")]
    [InlineData("Apply", "785", OldNumber, NewNumber, "Ticket")]
    [InlineData("Apply", "RA-785", null, NewNumber, "must both be accreditation numbers")]
    [InlineData("Apply", "RA-785", OldNumber, "R26ER9999990456PL", "must both be accreditation numbers")]
    [InlineData("Apply", "RA-785", OldNumber, OldNumber, "the same")]
    [InlineData("Apply", "RA-785", OldNumber, "A28ER9999990456PL", "year")]
    [InlineData("Apply", "RA-785", OldNumber, "A27WR9999990456PL", "agencyAndProcess")]
    [InlineData("Apply", "RA-785", OldNumber, "A27ER9999990456GR", "material")]
    [InlineData("Apply", "RA-785", OldNumber, "A27ER9999990456GL", "must both be accreditation numbers")]
    // A non-ASCII digit (Arabic-Indic three) is not a digit here.
    [InlineData("Apply", "RA-785", OldNumber, "A27ER999999045\u0663PL", "must both be accreditation numbers")]
    public async Task Invalid_config_reads_nothing_and_says_why(
        string mode,
        string? ticket,
        string? oldNumber,
        string? newNumber,
        string problem
    )
    {
        var persistence = Substitute.For<IAccreditationApplicationPersistence>();

        var result = await CreateMigration(mode, ticket, oldNumber, newNumber, persistence: persistence)
            .RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Invalid);
        persistence.ReceivedCalls().Should().BeEmpty();
        Logged(LogLevel.Error).Should().ContainSingle(m => m.Contains(problem));
    }

    // An incident can ask for a correction too; the organisation digits may change, as a renewal's can.
    [Theory]
    [InlineData("INC1234567", "A27ER8888880456PL")]
    [InlineData("RA-785", NewNumber)]
    public async Task A_jira_key_or_an_incident_and_another_organisations_digits_are_accepted(
        string ticket,
        string newNumber
    )
    {
        await SeedAsync(Application());

        var result = await CreateMigration(ticket: ticket, newNumber: newNumber).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.DryRun);
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    // --- dry run ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Dry_run_names_the_application_it_found_and_writes_nothing()
    {
        var id = await SeedAsync(Application());
        var before = await SnapshotAsync();

        var result = await CreateMigration().RunAsync(Ct);

        result.Should().Be(Migration.RunResult.DryRun);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Information)
            .Should()
            .ContainSingle(m => m.StartsWith("RA-785 DRY RUN would correct"))
            .Which.Should()
            .Contain(id.ToString())
            .And.Contain("APP-TEST-0")
            .And.Contain("org 999999")
            .And.Contain("R26ER9999990001PL")
            .And.Contain("Approved")
            .And.Contain($"{OldNumber} -> {NewNumber}");
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    [Fact]
    public async Task Apply_without_a_spot_check_runs_as_a_dry_run()
    {
        await SeedAsync(Application());
        var before = await SnapshotAsync();

        var result = await CreateMigration(mode: "Apply", confirmedBy: " ").RunAsync(Ct);

        result.Should().Be(Migration.RunResult.DryRun);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error).Should().ContainSingle(m => m.Contains("SpotCheckConfirmedBy"));
    }

    // --- apply ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Apply_replaces_the_number_and_adds_the_old_one_to_those_replaced()
    {
        var id = await SeedAsync(Application());
        await SetAsync(id, OldNumber, "A27ER9999990777PL");
        var other = await SeedAsync(Application("A27ER9999990789PL", other: 1));
        var otherBefore = await ReadAsync(other);

        var result = await ApplyAsync();

        result.Should().Be(Migration.RunResult.Applied);
        var application = await ReadAsync(id);
        application.AccreditationReference.Should().Be(NewNumber);
        application.PreviousAccreditationNumbers.Should().Equal("A27ER9999990777PL", OldNumber);
        (await ReadAsync(other)).Should().BeEquivalentTo(otherBefore);
        Logged(LogLevel.Information)
            .Should()
            .ContainSingle(m => m.StartsWith("RA-785 APPLIED") && m.Contains($"{OldNumber} -> {NewNumber}"));
    }

    // The reviewer's name is in cdp-app-config's history, and the organisation number is enough to identify the
    // organisation; both are names, so neither is logged.
    [Fact]
    public async Task Neither_the_reviewer_nor_the_organisation_is_named_in_the_logs()
    {
        await SeedAsync(Application());

        await CreateMigration().RunAsync(Ct);
        await ApplyAsync();
        await ApplyAsync();

        _logger.Entries.Should()
            .NotContain(e => e.Message.Contains(Reviewer) || e.Message.Contains(OrganisationName));
    }

    [Fact]
    public async Task A_second_run_finds_it_already_done_and_writes_nothing()
    {
        await SeedAsync(Application());
        await ApplyAsync();
        var before = await SnapshotAsync();
        _logger.Entries.Clear();

        var result = await ApplyAsync();

        result.Should().Be(Migration.RunResult.AlreadyDone);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Information).Should().ContainSingle(m => m.StartsWith("RA-785 already done"));
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    // --- aborts -----------------------------------------------------------------------------------------------------

    public static TheoryData<string[]> AbortCases =>
        new()
        {
            // Neither number held: OldNumber is wrong, or the record has moved on.
            new[] { "A27ER9999990002PL" },
            // Both held.
            new[] { OldNumber, NewNumber },
            // The old number held twice.
            new[] { OldNumber, OldNumber },
            // The new number held twice.
            new[] { NewNumber, NewNumber },
            // The new number held, but by an application that never held the old one: a mistyped OldNumber must not
            // read as "already done".
            new[] { NewNumber },
        };

    [Theory]
    [MemberData(nameof(AbortCases))]
    public async Task Any_other_holding_aborts_with_nothing_written(string[] held)
    {
        for (var i = 0; i < held.Length; i++)
            await SeedAsync(Application(held[i], other: i));
        var before = await SnapshotAsync();

        var result = await ApplyAsync();

        result.Should().Be(Migration.RunResult.Aborted);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error)
            .Should()
            .ContainSingle(m => m.StartsWith("RA-785 ABORTED, nothing written"))
            .Which.Should()
            .Contain(held.Contains(OldNumber) || held.Contains(NewNumber) ? "APP-TEST-0" : "by 0 application(s)");
    }

    // A number another application of the organisation replaced is not given out again by a correction. (The issuer's
    // continuous-renewal path doesn't check replaced numbers, so this is the correction's own rule.)
    [Fact]
    public async Task A_new_number_another_application_replaced_aborts()
    {
        await SeedAsync(Application());
        var retired = await SeedAsync(Application("A27ER9999990789PL", other: 1));
        await SetAsync(retired, "A27ER9999990789PL", NewNumber);
        var before = await SnapshotAsync();

        var result = await ApplyAsync();

        result.Should().Be(Migration.RunResult.Aborted);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error).Should().ContainSingle(m => m.Contains("not issued again here"));
    }

    // --- the guarded write ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_number_changed_after_planning_is_not_overwritten()
    {
        var id = await SeedAsync(Application());
        const string changedMeanwhile = "A27ER9999990999PL";
        var racing = new BeforeWorkUnitOfWork(() => SetAsync(id, changedMeanwhile));

        var result = await ApplyAsync(racing);

        result.Should().Be(Migration.RunResult.NotWritten);
        var application = await ReadAsync(id);
        application.AccreditationReference.Should().Be(changedMeanwhile);
        application.PreviousAccreditationNumbers.Should().BeEmpty();
        Logged(LogLevel.Error).Should().ContainSingle(m => m.Contains("changed after planning"));
    }

    // Every instance runs this at startup: the one that loses the race finds the work done, which isn't an error.
    [Fact]
    public async Task Another_instance_applying_it_first_is_reported_as_already_done()
    {
        var id = await SeedAsync(Application());
        var racing = new BeforeWorkUnitOfWork(() => SetAsync(id, NewNumber, OldNumber));

        var result = await ApplyAsync(racing);

        result.Should().Be(Migration.RunResult.AlreadyDone);
        Logged(LogLevel.Information)
            .Should()
            .ContainSingle(m => m.StartsWith("RA-785 already done by another instance"));
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    // A failure at startup is logged, by its type only, and never stops the host.
    [Fact]
    public async Task A_failure_is_logged_and_does_not_stop_the_host()
    {
        var persistence = Substitute.For<IAccreditationApplicationPersistence>();
        persistence
            .GetByAccreditationReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<AccreditationApplicationModel>>(_ =>
                throw new InvalidOperationException("a message that could quote a document")
            );
        var migration = CreateMigration(persistence: persistence);

        await migration.StartAsync(Ct);
        await migration.ExecuteTask!;

        Logged(LogLevel.Error)
            .Should()
            .ContainSingle(m => m.StartsWith("RA-785 accreditation number correction failed"))
            .Which.Should()
            .Contain(nameof(InvalidOperationException))
            .And.NotContain("could quote a document");
    }

    // --- dual-write -------------------------------------------------------------------------------------------------

    private (DualWriteUnitOfWork UnitOfWork, ApplicationGroupStores Stores) DualWrite()
    {
        var clock = new TestClock(new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc));
        var logs = NullLoggerFactory.Instance;
        var stores = new ApplicationGroupStores(
            new OrganisationPersistence(_factory, logs),
            new RegistrationPersistence(_factory, logs, clock),
            new OverseasSitePersistence(_factory, logs, clock),
            new ApplicationVersionPersistence(_factory, logs, clock),
            new AccreditationPersistence(_factory, logs, clock),
            new MigrationConflictPersistence(_factory, logs),
            new InterimSiteRenumberingPersistence(_factory, logs)
        );
        var meters = new ServiceCollection()
            .AddMetrics()
            .BuildServiceProvider()
            .GetRequiredService<IMeterFactory>();
        var unitOfWork = new DualWriteUnitOfWork(
            _factory,
            new ApplicationGroupMigrator(_persistence, stores, clock),
            new ApplicationModelSync(_persistence, stores, clock, NullLogger<ApplicationModelSync>.Instance),
            new DualWriteMetrics(meters),
            NullLogger<DualWriteUnitOfWork>.Instance
        );
        return (unitOfWork, stores);
    }

    private IMongoCollection<AccreditationEntity> ModelAccreditations =>
        _factory.GetCollection<AccreditationEntity>(DomainModelCollections.AccreditationVersions);

    private async Task<AccreditationDetails> ModelApplicationAsync(ObjectId id) =>
        (
            await _factory
                .GetCollection<ApplicationEntity>(DomainModelCollections.ApplicationVersions)
                .Find(a => a.IsCurrent && a.EntityId == id)
                .SingleAsync(Ct)
        ).AsAccreditation();

    // With DomainModel:DualWrite on, as in prod, the unit of work migrates the application first, which gives its
    // Accreditation the old number. The sync never changes that, so the correction does, in the same transaction.
    [Fact]
    public async Task Apply_with_dual_write_on_corrects_the_domain_model_too()
    {
        var (unitOfWork, stores) = DualWrite();
        var id = await SeedAsync(Application());

        var result = await CreateMigration(mode: "Apply", unitOfWork: unitOfWork, stores: stores).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Applied);
        (await ReadAsync(id)).AccreditationReference.Should().Be(NewNumber);
        var accreditation = await ModelAccreditations.Find(a => a.IsCurrent && a.ApplicationId == id).SingleAsync(Ct);
        accreditation.AccreditationNumber.Should().Be(NewNumber);
        accreditation.LastChange.Reason.Should().Be(ChangeReason.AccreditationNumberCorrected);
        accreditation.LastChange.Details.Should()
            .Contain("from", OldNumber)
            .And.Contain("to", NewNumber)
            .And.Contain("reason", "RA-785");
        var application = await ModelApplicationAsync(id);
        application.ReservedAccreditationNumber.Should().Be(NewNumber);
        application.PreviousReservedAccreditationNumbers.Should().Equal(OldNumber);
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    // An application not yet approved has no Accreditation: only the Application's reserved number changes.
    [Fact]
    public async Task Apply_with_dual_write_on_and_no_model_accreditation_corrects_the_application()
    {
        var (unitOfWork, stores) = DualWrite();
        var id = await SeedAsync(Application(status: ApplicationStatus.Submitted));

        var result = await CreateMigration(mode: "Apply", unitOfWork: unitOfWork, stores: stores).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Applied);
        (await ModelAccreditations.CountDocumentsAsync(a => a.ApplicationId == id, cancellationToken: Ct))
            .Should()
            .Be(0);
        (await ModelApplicationAsync(id)).ReservedAccreditationNumber.Should().Be(NewNumber);
    }

    // Migrates the application with the real unit of work, as the first dual-write would.
    private static Task MigrateAsync(IDualWriteUnitOfWork unitOfWork, ObjectId id) =>
        unitOfWork.RunAsync("Test", id.ToString(), (_, _) => Task.FromResult<IResult>(Results.Ok()), Ct);

    // With DualWrite off the write can't reach the model, and nothing would correct its Accreditation later, so it
    // aborts rather than leave the two disagreeing for good.
    [Fact]
    public async Task Dual_write_off_with_a_model_accreditation_aborts()
    {
        var (dualWrite, stores) = DualWrite();
        var id = await SeedAsync(Application());
        await MigrateAsync(dualWrite, id);
        var before = await SnapshotAsync();

        var result = await CreateMigration(mode: "Apply", unitOfWork: new LegacyOnlyUnitOfWork(), stores: stores)
            .RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Aborted);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error).Should().ContainSingle(m => m.Contains("DualWrite is off"));
    }

    // The model must never disagree with legacy: planning reads the model too, so even the dry run reports an
    // Accreditation holding some other number, and nothing is written.
    [Theory]
    [InlineData("DryRun")]
    [InlineData("Apply")]
    public async Task A_model_accreditation_holding_another_number_aborts(string mode)
    {
        var (unitOfWork, stores) = DualWrite();
        var id = await SeedAsync(Application());
        // Migrate the application, then give its Accreditation a number that is neither the old nor the new one.
        await MigrateAsync(unitOfWork, id);
        await ModelAccreditations.UpdateOneAsync(
            a => a.IsCurrent && a.ApplicationId == id,
            Builders<AccreditationEntity>.Update.Set(a => a.AccreditationNumber, "A27ER9999990555PL"),
            cancellationToken: Ct
        );

        var result = await CreateMigration(mode: mode, unitOfWork: unitOfWork, stores: stores).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Aborted);
        var application = await ReadAsync(id);
        application.AccreditationReference.Should().Be(OldNumber);
        application.PreviousAccreditationNumbers.Should().BeEmpty();
        (await ModelAccreditations.Find(a => a.IsCurrent && a.ApplicationId == id).SingleAsync(Ct))
            .AccreditationNumber.Should()
            .Be("A27ER9999990555PL");
        Logged(LogLevel.Error)
            .Should()
            .ContainSingle(m => m.StartsWith("RA-785 ABORTED") && m.Contains("holds A27ER9999990555PL, not " + OldNumber));
    }

    private Task SetModelNumberAsync(ObjectId applicationId, string number) =>
        ModelAccreditations.UpdateOneAsync(
            a => a.IsCurrent && a.ApplicationId == applicationId,
            Builders<AccreditationEntity>.Update.Set(a => a.AccreditationNumber, number),
            cancellationToken: Ct
        );

    // Another Accreditation already holding the new number would break the model's global uniqueness: planning sees
    // it, even when no legacy application holds the number.
    [Fact]
    public async Task A_model_accreditation_already_holding_the_new_number_aborts()
    {
        var (unitOfWork, stores) = DualWrite();
        var id = await SeedAsync(Application());
        var other = await SeedAsync(Application("A27ER9999990789PL", other: 1));
        await MigrateAsync(unitOfWork, id);
        await MigrateAsync(unitOfWork, other);
        await SetModelNumberAsync(other, NewNumber);
        var before = await SnapshotAsync();

        var result = await CreateMigration(unitOfWork: unitOfWork, stores: stores).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Aborted);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error)
            .Should()
            .ContainSingle(m => m.StartsWith("RA-785 ABORTED") && m.Contains("already holds " + NewNumber));
    }

    // The model changing between planning and the write is caught inside the transaction: the write throws, and the
    // unit of work rolls the legacy write back too, so the two never disagree.
    [Fact]
    public async Task A_model_accreditation_changed_after_planning_rolls_the_whole_write_back()
    {
        var (unitOfWork, stores) = DualWrite();
        var id = await SeedAsync(Application());
        await MigrateAsync(unitOfWork, id);
        var racing = new BeforeRealWorkUnitOfWork(
            unitOfWork,
            () => SetModelNumberAsync(id, "A27ER9999990555PL")
        );

        var result = await CreateMigration(mode: "Apply", unitOfWork: racing, stores: stores, dualWrite: true)
            .RunAsync(Ct);

        result.Should().Be(Migration.RunResult.NotWritten);
        var application = await ReadAsync(id);
        application.AccreditationReference.Should().Be(OldNumber);
        application.PreviousAccreditationNumbers.Should().BeEmpty();
        (await ModelAccreditations.Find(a => a.IsCurrent && a.ApplicationId == id).SingleAsync(Ct))
            .AccreditationNumber.Should()
            .Be("A27ER9999990555PL");
        Logged(LogLevel.Error).Should().Contain(m => m.Contains("now holds A27ER9999990555PL, not " + OldNumber));
        Logged(LogLevel.Error).Should().Contain(m => m.Contains("rolled back"));
    }

    // Runs something just before handing the work to the real unit of work: after planning, before the transaction.
    private sealed class BeforeRealWorkUnitOfWork(IDualWriteUnitOfWork inner, Func<Task> before) : IDualWriteUnitOfWork
    {
        public async Task<IResult> RunAsync(
            string operation,
            string applicationId,
            Func<IClientSessionHandle?, CancellationToken, Task<IResult>> work,
            CancellationToken cancellationToken = default
        )
        {
            await before();
            return await inner.RunAsync(operation, applicationId, work, cancellationToken);
        }
    }

    // Runs something just before the work, to change the record between planning and writing.
    private sealed class BeforeWorkUnitOfWork(Func<Task> before) : IDualWriteUnitOfWork
    {
        public async Task<IResult> RunAsync(
            string operation,
            string applicationId,
            Func<IClientSessionHandle?, CancellationToken, Task<IResult>> work,
            CancellationToken cancellationToken = default
        )
        {
            await before();
            return await work(null, cancellationToken);
        }
    }
}
