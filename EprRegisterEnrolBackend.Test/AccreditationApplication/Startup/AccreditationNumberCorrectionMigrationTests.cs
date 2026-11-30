using System.Diagnostics.Metrics;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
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
using Migration = EprRegisterEnrolBackend.AccreditationApplication.Startup.AccreditationNumberCorrectionMigration;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Startup;

// RA-785: against the real ephemeral mongod, so the lookups and the guarded update run against real Mongo. Most tests
// write through the legacy-only unit of work; the dual-write tests use the real one, as prod does.
public sealed class AccreditationNumberCorrectionMigrationTests : IDisposable
{
    // Clearfield Envirotech: issued a number from its registration instead of its 2026 accreditation.
    private const string OldNumber = "A27ER5003240079PL";
    private const string NewNumber = "A27ER5003240164PL";
    private const string Reviewer = "A Reviewer";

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

    // Another application (other) is another registration, so the two are separate records.
    private static AccreditationApplicationModel Clearfield(
        string? accreditationReference = OldNumber,
        int other = 0
    ) =>
        new()
        {
            OrganisationId = "6512a0f0c0ffee0000000001",
            RegistrationId = other == 0 ? "6512a0f0c0ffee0000000002" : ObjectId.GenerateNewId().ToString(),
            OrgId = 500324,
            OrganisationName = "Clearfield Envirotech Ltd",
            Nation = Nation.England,
            Year = 2027,
            MaterialType = MaterialType.Plastic,
            ApplicationStatus = ApplicationStatus.Approved,
            ApplicationReference = other == 0 ? "AP27EA5003243RBPL" : $"AP27EA500324{other}XXXPL",
            RegistrationReference = other == 0 ? "R26ER5003240079PL" : $"R26ER500324{other:D4}PL",
            AccreditationReference = accreditationReference,
        };

    private async Task<ObjectId> SeedAsync(AccreditationApplicationModel application)
    {
        await _persistence.CreateAsync(application);
        return application.Id!.Value;
    }

    private Migration CreateMigration(
        string? mode = "DryRun",
        string? ticket = "RA-785",
        string? oldNumber = OldNumber,
        string? newNumber = NewNumber,
        string? confirmedBy = Reviewer,
        bool registerPersistence = true,
        IDualWriteUnitOfWork? unitOfWork = null,
        ApplicationGroupStores? stores = null
    )
    {
        var services = new ServiceCollection();
        if (registerPersistence)
            services.AddSingleton<IAccreditationApplicationPersistence>(_persistence);
        services.AddSingleton(unitOfWork ?? new LegacyOnlyUnitOfWork());
        if (stores is not null)
            services.AddSingleton(stores);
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

    private Task<Migration.RunResult> ApplyAsync() => CreateMigration(mode: "Apply").RunAsync(Ct);

    private async Task<List<BsonDocument>> SnapshotAsync() =>
        await _raw.Find(FilterDefinition<BsonDocument>.Empty)
            .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
            .ToListAsync(Ct);

    private async Task<AccreditationApplicationModel> ReadAsync(ObjectId id) =>
        await _factory
            .GetCollection<AccreditationApplicationModel>(DomainModelCollections.LegacyApplications)
            .Find(a => a.Id == id)
            .FirstAsync(Ct);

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
        await SeedAsync(Clearfield());
        var before = await SnapshotAsync();

        var result = await CreateMigration(mode: mode, registerPersistence: false).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Off);
        (await SnapshotAsync()).Should().Equal(before);
        _logger.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Run", "RA-785", OldNumber, NewNumber, "not Off, DryRun or Apply")]
    [InlineData("Apply", null, OldNumber, NewNumber, "Ticket")]
    [InlineData("Apply", "785", OldNumber, NewNumber, "Ticket")]
    [InlineData("Apply", "RA-785", null, NewNumber, "must both be accreditation numbers")]
    [InlineData("Apply", "RA-785", OldNumber, "R26ER5003240164PL", "must both be accreditation numbers")]
    [InlineData("Apply", "RA-785", OldNumber, OldNumber, "the same")]
    [InlineData("Apply", "RA-785", OldNumber, "A28ER5003240164PL", "different years")]
    [InlineData("Apply", "RA-785", OldNumber, "A27ER5003240164GL", "different materials")]
    public async Task Invalid_config_writes_nothing_and_says_why(
        string mode,
        string? ticket,
        string? oldNumber,
        string? newNumber,
        string problem
    )
    {
        await SeedAsync(Clearfield());
        var before = await SnapshotAsync();

        var result = await CreateMigration(mode, ticket, oldNumber, newNumber, registerPersistence: false)
            .RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Invalid);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error).Should().ContainSingle(m => m.Contains(problem));
    }

    // --- dry run ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Dry_run_names_the_application_it_found_and_writes_nothing()
    {
        var id = await SeedAsync(Clearfield());
        var before = await SnapshotAsync();

        var result = await CreateMigration().RunAsync(Ct);

        result.Should().Be(Migration.RunResult.DryRun);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Information)
            .Should()
            .ContainSingle(m => m.StartsWith("RA-785 DRY RUN would correct"))
            .Which.Should()
            .Contain(id.ToString())
            .And.Contain("AP27EA5003243RBPL")
            .And.Contain("org 500324 Clearfield Envirotech Ltd")
            .And.Contain("R26ER5003240079PL")
            .And.Contain($"{OldNumber} -> {NewNumber}");
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    [Fact]
    public async Task Apply_without_a_spot_check_runs_as_a_dry_run()
    {
        await SeedAsync(Clearfield());
        var before = await SnapshotAsync();

        var result = await CreateMigration(mode: "Apply", confirmedBy: " ").RunAsync(Ct);

        result.Should().Be(Migration.RunResult.DryRun);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error).Should().ContainSingle(m => m.Contains("SpotCheckConfirmedBy"));
    }

    // --- apply ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Apply_replaces_the_number_and_keeps_the_old_one()
    {
        var id = await SeedAsync(Clearfield());
        var other = await SeedAsync(Clearfield("A27ER5003240165PL", other: 1));
        var otherBefore = await ReadAsync(other);

        var result = await ApplyAsync();

        result.Should().Be(Migration.RunResult.Applied);
        var application = await ReadAsync(id);
        application.AccreditationReference.Should().Be(NewNumber);
        application.PreviousAccreditationNumbers.Should().Equal(OldNumber);
        (await ReadAsync(other)).Should().BeEquivalentTo(otherBefore);
        Logged(LogLevel.Information)
            .Should()
            .ContainSingle(m => m.StartsWith("RA-785 APPLIED") && m.Contains($"{OldNumber} -> {NewNumber}"));
    }

    // The reviewer's name is in cdp-app-config's history; it is a person's name, so it is not logged.
    [Fact]
    public async Task The_reviewers_name_is_never_logged()
    {
        await SeedAsync(Clearfield());

        await CreateMigration().RunAsync(Ct);
        await ApplyAsync();

        _logger.Entries.Should().NotContain(e => e.Message.Contains(Reviewer));
    }

    [Fact]
    public async Task A_second_run_finds_it_already_done_and_writes_nothing()
    {
        await SeedAsync(Clearfield());
        await ApplyAsync();
        var before = await SnapshotAsync();
        _logger.Entries.Clear();

        var result = await ApplyAsync();

        result.Should().Be(Migration.RunResult.AlreadyDone);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Information).Should().Contain(m => m.Contains("already holds " + NewNumber));
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    // --- aborts -----------------------------------------------------------------------------------------------------

    public static TheoryData<string?[]> AbortCases =>
        new()
        {
            // Neither number held: OldNumber is wrong, or the record has moved on.
            new string?[] { "A27ER5003240001PL" },
            // Both held.
            new string?[] { OldNumber, NewNumber },
            // The old number held twice.
            new string?[] { OldNumber, OldNumber },
            // The new number held twice, the old one not at all.
            new string?[] { NewNumber, NewNumber },
        };

    [Theory]
    [MemberData(nameof(AbortCases))]
    public async Task Anything_but_one_holder_aborts_with_nothing_written(string?[] held)
    {
        for (var i = 0; i < held.Length; i++)
            (await _persistence.CreateAsync(Clearfield(held[i], other: i))).Should().NotBeNull();
        var before = await SnapshotAsync();

        var result = await ApplyAsync();

        result.Should().Be(Migration.RunResult.Aborted);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error).Should().ContainSingle(m => m.StartsWith("RA-785 ABORTED, nothing written"));
    }

    // --- the guarded write ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_number_changed_after_planning_is_not_overwritten()
    {
        var id = await SeedAsync(Clearfield());
        const string changedMeanwhile = "A27ER5003240999PL";
        var racing = new BeforeWorkUnitOfWork(() =>
            _factory
                .GetCollection<AccreditationApplicationModel>(DomainModelCollections.LegacyApplications)
                .UpdateOneAsync(
                    a => a.Id == id,
                    Builders<AccreditationApplicationModel>.Update.Set(
                        a => a.AccreditationReference,
                        changedMeanwhile
                    ),
                    cancellationToken: Ct
                )
        );

        var result = await CreateMigration(mode: "Apply", unitOfWork: racing).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.NotWritten);
        var application = await ReadAsync(id);
        application.AccreditationReference.Should().Be(changedMeanwhile);
        application.PreviousAccreditationNumbers.Should().BeEmpty();
        Logged(LogLevel.Error).Should().ContainSingle(m => m.Contains("changed after planning"));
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
            new MigrationConflictPersistence(_factory, logs)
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

    private async Task<AccreditationEntity> ModelAccreditationAsync(ObjectId applicationId) =>
        await _factory
            .GetCollection<AccreditationEntity>(DomainModelCollections.AccreditationVersions)
            .Find(a => a.IsCurrent && a.ApplicationId == applicationId)
            .SingleAsync(Ct);

    // With DomainModel:DualWrite on, as in prod, the unit of work migrates the application first, which gives its
    // Accreditation the old number. The sync never changes that, so the correction does, in the same transaction.
    [Fact]
    public async Task Apply_with_dual_write_on_corrects_the_domain_model_too()
    {
        var (unitOfWork, stores) = DualWrite();
        var id = await SeedAsync(Clearfield());

        var result = await CreateMigration(mode: "Apply", unitOfWork: unitOfWork, stores: stores).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.Applied);
        (await ReadAsync(id)).AccreditationReference.Should().Be(NewNumber);
        var accreditation = await ModelAccreditationAsync(id);
        accreditation.AccreditationNumber.Should().Be(NewNumber);
        accreditation.LastChange.Reason.Should().Be(ChangeReason.AccreditationNumberCorrected);
        accreditation.LastChange.Details.Should()
            .Contain("from", OldNumber)
            .And.Contain("to", NewNumber)
            .And.Contain("reason", "RA-785");
        var application = (
            await _factory
                .GetCollection<ApplicationEntity>(DomainModelCollections.ApplicationVersions)
                .Find(a => a.IsCurrent && a.EntityId == id)
                .SingleAsync(Ct)
        ).AsAccreditation();
        application.ReservedAccreditationNumber.Should().Be(NewNumber);
        application.PreviousReservedAccreditationNumbers.Should().Equal(OldNumber);
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    // The model must never disagree with legacy: an Accreditation holding some other number rolls the legacy write back.
    [Fact]
    public async Task A_model_accreditation_holding_another_number_rolls_the_whole_write_back()
    {
        var (unitOfWork, stores) = DualWrite();
        var id = await SeedAsync(Clearfield());
        // Migrate the application, then give its Accreditation a number that is neither the old nor the new one.
        await unitOfWork.RunAsync("Test", id.ToString(), (_, _) => Task.FromResult<IResult>(Results.Ok()), Ct);
        await _factory
            .GetCollection<AccreditationEntity>(DomainModelCollections.AccreditationVersions)
            .UpdateOneAsync(
                a => a.IsCurrent && a.ApplicationId == id,
                Builders<AccreditationEntity>.Update.Set(a => a.AccreditationNumber, "A27ER5003240555PL"),
                cancellationToken: Ct
            );

        var result = await CreateMigration(mode: "Apply", unitOfWork: unitOfWork, stores: stores).RunAsync(Ct);

        result.Should().Be(Migration.RunResult.NotWritten);
        var application = await ReadAsync(id);
        application.AccreditationReference.Should().Be(OldNumber);
        application.PreviousAccreditationNumbers.Should().BeEmpty();
        (await ModelAccreditationAsync(id)).AccreditationNumber.Should().Be("A27ER5003240555PL");
        Logged(LogLevel.Error).Should().ContainSingle(m => m.Contains("rolled back"));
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
