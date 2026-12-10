using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using EprRegisterEnrolBackend.TestData;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Migration = EprRegisterEnrolBackend.AccreditationApplication.Startup.RegistrationStatusBackfillMigration;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Startup;

// RA-816: against the real ephemeral mongod, so the version-guarded write runs as it does in production.
public sealed class RegistrationStatusBackfillMigrationTests : IDisposable
{
    private const string ReExOrganisationId = "reex-org-816";
    private const string Reviewer = "A Reviewer";
    private const string ErrorMessage = "secret-upstream-detail";

    private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("ra816");
    private readonly TestMongoDbClientFactory _factory;
    private readonly RegistrationVersionStore _store;
    private readonly IReExApiAdapter _reEx = Substitute.For<IReExApiAdapter>();
    private readonly CapturingLogger<Migration> _logger = new();
    private readonly ObjectId _organisationId = ObjectId.GenerateNewId();

    public RegistrationStatusBackfillMigrationTests(MongoIntegrationFixture fixture)
    {
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _store = new RegistrationVersionStore(() => null, _factory, TimeProvider.System);
        _factory
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .InsertOne(
                new OrganisationEntity
                {
                    Id = _organisationId,
                    ReExOrganisationId = ReExOrganisationId,
                }
            );
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<RegistrationEntity> SeedAsync(
        string reExRegistrationId = "reg-1",
        RegistrationStatus status = RegistrationStatus.Created,
        ObjectId? organisationId = null
    ) =>
        _store.Versions.InsertAsync(
            new RegistrationEntity
            {
                OrganisationId = organisationId ?? _organisationId,
                ReExRegistrationId = reExRegistrationId,
                RegistrationNumber = "NUM-" + reExRegistrationId,
                Status = status,
            },
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );

    private void ReExReturns(string? rawStatus, string reExRegistrationId = "reg-1") =>
        _reEx
            .GetRawRegistrationStatusAsync(
                ReExOrganisationId,
                reExRegistrationId,
                Arg.Any<CancellationToken>()
            )
            .Returns(ReExResult<string?>.Success(rawStatus, 200));

    private Migration Create(bool enabled = true, bool apply = false, string? confirmedBy = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMongoDbClientFactory>(_factory);
        services.AddSingleton(_store);
        services.AddSingleton(_reEx);
        return new Migration(
            services.BuildServiceProvider(),
            Options.Create(
                new RegistrationStatusBackfillOptions
                {
                    Enabled = enabled,
                    Apply = apply,
                    SpotCheckConfirmedBy = confirmedBy,
                }
            ),
            _logger
        );
    }

    private Migration Applying() => Create(apply: true, confirmedBy: Reviewer);

    private async Task<List<RegistrationEntity>> VersionsAsync(ObjectId entityId) =>
        await _factory
            .GetCollection<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
            .Find(x => x.EntityId == entityId)
            .SortBy(x => x.Version)
            .ToListAsync(Ct);

    private IEnumerable<string> Errors =>
        _logger.Entries.Where(e => e.LogLevel == LogLevel.Error).Select(e => e.Message);

    [Fact]
    public async Task Disabled_does_nothing()
    {
        await SeedAsync();

        var summary = await Create(enabled: false, apply: true, confirmedBy: Reviewer).RunAsync(Ct);

        summary.Candidates.Should().Be(0);
        _reEx.ReceivedCalls().Should().BeEmpty();
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Dry_run_writes_nothing_and_logs_each_registration_and_a_summary()
    {
        var changing = await SeedAsync();
        await SeedAsync("reg-2");
        ReExReturns("approved");
        ReExReturns("created", "reg-2");

        var summary = await Create().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Candidates: 2, Unchanged: 1, ToApproved: 1));
        (await VersionsAsync(changing.EntityId)).Should().ContainSingle();
        var lines = _logger.Entries.Select(e => e.Message).ToList();
        lines.Should().ContainSingle(l => l.Contains("NUM-reg-1") && l.EndsWith("Created -> Approved"));
        lines.Should().ContainSingle(l => l.Contains("NUM-reg-2") && l.EndsWith("unchanged"));
        lines.Last().Should().StartWith("RA-816 DRY RUN").And.Contain("would-change=1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Apply_without_a_reviewer_stays_a_dry_run(string? confirmedBy)
    {
        var seeded = await SeedAsync();
        ReExReturns("approved");

        await Create(apply: true, confirmedBy: confirmedBy).RunAsync(Ct);

        (await VersionsAsync(seeded.EntityId)).Should().ContainSingle();
        Errors.Should().ContainSingle().Which.Should().Contain("without SpotCheckConfirmedBy");
    }

    [Theory]
    [InlineData("approved", RegistrationStatus.Approved)]
    [InlineData("rejected", RegistrationStatus.Rejected)]
    [InlineData("cancelled", RegistrationStatus.Cancelled)]
    public async Task Apply_writes_a_new_ReExRefresh_version(string raw, RegistrationStatus expected)
    {
        var seeded = await SeedAsync();
        ReExReturns(raw);

        var summary = await Applying().RunAsync(Ct);

        summary.Changed.Should().Be(1);
        var versions = await VersionsAsync(seeded.EntityId);
        versions.Should().HaveCount(2);
        versions[1].IsCurrent.Should().BeTrue();
        versions[1].Status.Should().Be(expected);
        versions[1].LastChange.Reason.Should().Be(ChangeReason.ReExRefresh);
        versions[1].LastChange.Details.Should().Contain("reason", "RA-816");
        _logger.Entries.Should().NotContain(e => e.Message.Contains(Reviewer));
    }

    [Fact]
    public async Task Apply_leaves_a_registration_ReEx_holds_as_created()
    {
        var seeded = await SeedAsync();
        ReExReturns("created");

        var summary = await Applying().RunAsync(Ct);

        summary.Unchanged.Should().Be(1);
        (await VersionsAsync(seeded.EntityId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Only_current_Created_versions_are_selected()
    {
        await SeedAsync("reg-approved", RegistrationStatus.Approved);
        var moved = await SeedAsync("reg-moved");
        moved.Status = RegistrationStatus.Approved;
        await _store.Versions.UpdateAsync(
            moved,
            moved.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );

        var summary = await Applying().RunAsync(Ct);

        summary.Candidates.Should().Be(0);
        _reEx.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_ReEx_failure_is_counted_and_the_run_carries_on(bool throws)
    {
        var failing = await SeedAsync();
        await SeedAsync("reg-2");
        var call = _reEx.GetRawRegistrationStatusAsync(
            ReExOrganisationId,
            "reg-1",
            Arg.Any<CancellationToken>()
        );
        if (throws)
            call.ThrowsAsync(new HttpRequestException(ErrorMessage));
        else
            call.Returns(
                ReExResult<string?>.Fail(
                    new ReExError(ReExErrorKind.ServerError, ErrorMessage),
                    503
                )
            );
        ReExReturns("approved", "reg-2");

        var summary = await Applying().RunAsync(Ct);

        summary.ReExErrors.Should().Be(1);
        summary.ToApproved.Should().Be(1);
        (await VersionsAsync(failing.EntityId)).Should().ContainSingle();
        Errors.Should().ContainSingle().Which.Should().Contain(failing.EntityId.ToString());
        _logger.Entries.Should().NotContain(e => e.Message.Contains(ErrorMessage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RA_646_test_data_is_not_a_candidate_and_gets_no_ReEx_call_or_error(bool apply)
    {
        var fixtures = new List<RegistrationEntity>();
        foreach (var id in AccreditationApiTestData.ReExRegistrationIds)
            fixtures.Add(await SeedAsync(id));
        await SeedAsync("reg-2");
        ReExReturns("approved", "reg-2");
        var migration = apply ? Applying() : Create();

        var first = await migration.RunAsync(Ct);
        var second = await migration.RunAsync(Ct);

        first.Candidates.Should().Be(1);
        first.ReExErrors.Should().Be(0);
        first.Changed.Should().Be(1);
        second.Candidates.Should().Be(apply ? 0 : 1);
        second.ReExErrors.Should().Be(0);
        Errors.Should().BeEmpty();
        foreach (var fixture in fixtures)
            (await VersionsAsync(fixture.EntityId)).Should().ContainSingle();
        await _reEx
            .DidNotReceive()
            .GetRawRegistrationStatusAsync(
                Arg.Any<string>(),
                Arg.Is<string>(r => AccreditationApiTestData.ReExRegistrationIds.Contains(r)),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("suspended")]
    [InlineData("active")]
    [InlineData("junk")]
    public async Task An_unknown_status_is_counted_and_not_written(string? raw)
    {
        var seeded = await SeedAsync();
        ReExReturns(raw);

        var summary = await Applying().RunAsync(Ct);

        summary.UnknownStatus.Should().Be(1);
        summary.ReExErrors.Should().Be(0);
        (await VersionsAsync(seeded.EntityId)).Should().ContainSingle();
        Errors.Should().Contain(m => m.Contains(seeded.EntityId.ToString()));
    }

    [Fact]
    public async Task A_registration_that_moved_on_is_skipped()
    {
        var seeded = await SeedAsync();
        ReExReturns("approved");
        var migration = Applying();
        migration.BeforeWriteForTest = async read =>
        {
            var other = (await _store.Versions.GetCurrentAsync(read.EntityId, cancellationToken: Ct))!;
            other.Status = RegistrationStatus.Cancelled;
            await _store.Versions.UpdateAsync(
                other,
                other.Version,
                new ChangeInfo { Reason = ChangeReason.ReExRefresh },
                cancellationToken: Ct
            );
        };

        var summary = await migration.RunAsync(Ct);

        summary.VersionConflicts.Should().Be(1);
        summary.Changed.Should().Be(0);
        var versions = await VersionsAsync(seeded.EntityId);
        versions.Should().HaveCount(2);
        versions[1].Status.Should().Be(RegistrationStatus.Cancelled);
        Errors.Should().ContainSingle().Which.Should().Contain("changed since it was read");
    }

    [Fact]
    public async Task A_re_run_after_apply_finds_nothing_to_change()
    {
        await SeedAsync();
        ReExReturns("approved");
        await Applying().RunAsync(Ct);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary());
    }

    [Fact]
    public async Task A_registration_without_a_ReEx_organisation_is_skipped()
    {
        await SeedAsync(organisationId: ObjectId.GenerateNewId());

        var summary = await Applying().RunAsync(Ct);

        summary.SkippedMissingKey.Should().Be(1);
        _reEx.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Cancellation_part_way_keeps_what_was_written()
    {
        await SeedAsync();
        await SeedAsync("reg-2");
        ReExReturns("approved");
        ReExReturns("approved", "reg-2");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var writes = 0;
        var migration = Applying();
        migration.BeforeWriteForTest = _ =>
        {
            if (++writes == 2)
                cancel.Cancel();
            return Task.CompletedTask;
        };

        var run = () => migration.RunAsync(cancel.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        _logger
            .Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning)
            .Which.Message.Should()
            .Contain("cancelled part-way");
        (await Applying().RunAsync(Ct)).ToApproved.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_logs_settings_that_fail_to_bind_instead_of_throwing()
    {
        var options = Substitute.For<IOptions<RegistrationStatusBackfillOptions>>();
        options.Value.Returns(_ => throw new InvalidOperationException(ErrorMessage));
        var migration = new Migration(
            new ServiceCollection().BuildServiceProvider(),
            options,
            _logger
        );

        await migration.StartAsync(Ct);
        await (migration.ExecuteTask ?? Task.CompletedTask);

        Errors.Should().ContainSingle().Which.Should().Contain("settings could not be read");
    }

    [Fact]
    public void Settings_default_off_and_bind_from_their_section()
    {
        new RegistrationStatusBackfillOptions()
            .Should()
            .BeEquivalentTo(new { Enabled = false, Apply = false, SpotCheckConfirmedBy = (string?)null });

        var bound = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Migrations:Ra816RegistrationStatusBackfill:Enabled"] = "true",
                    ["Migrations:Ra816RegistrationStatusBackfill:Apply"] = "true",
                    ["Migrations:Ra816RegistrationStatusBackfill:SpotCheckConfirmedBy"] = Reviewer,
                }
            )
            .Build()
            .GetSection(RegistrationStatusBackfillOptions.SectionName)
            .Get<RegistrationStatusBackfillOptions>();

        bound
            .Should()
            .BeEquivalentTo(new { Enabled = true, Apply = true, SpotCheckConfirmedBy = Reviewer });
    }
}
