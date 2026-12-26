using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.CdpUploader.Services;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using NSubstitute;
using NSubstitute.Core;

namespace EprRegisterEnrolBackend.Test.DomainModel.Persistence;

/// <summary>
/// The migration path for the empty schema: with <c>DomainModel:ExpandEnabled</c> set, deploying the app creates it
/// and readiness reports it; without the flag, nothing changes.
/// </summary>
public sealed class DomainModelStartupTests(MongoIntegrationFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> s_expandEnabled = new()
    {
        ["DomainModel:ExpandEnabled"] = "true",
    };

    [Fact]
    public async Task InitializeAsync_ExpandEnabled_CreatesTheSchemaAndReadinessPasses()
    {
        using var factory = new EphemeralMongoTestFactory(
            fixture,
            "domainstartup",
            settings: s_expandEnabled
        );
        _ = factory.CreateClient();
        var initializer = factory
            .Services.GetServices<IHostedService>()
            .OfType<MongoIndexInitializerService>()
            .Single();

        await initializer.InitializeAsync(Ct);

        var collections = factory.Services.GetServices<IDomainModelCollection>().ToList();
        collections
            .Select(c => c.CollectionName)
            .Should()
            .BeEquivalentTo(
                "organisations",
                "registrationVersions",
                "overseasSiteVersions",
                "applicationVersions",
                "accreditationVersions",
                "migrationConflicts",
                "interimSiteRenumberings"
            );
        foreach (var collection in collections)
        {
            (await collection.GetIndexNamesAsync(Ct))
                .Should()
                .BeEquivalentTo(collection.GetExpectedIndexNames(), collection.CollectionName);
        }

        var report = await factory
            .Services.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(r => r.Name == "domain-model-schema", Ct);
        report.Status.Should().Be(HealthStatus.Healthy);
        report.Entries.Should().ContainKey("domain-model-schema");
    }

    [Fact]
    public void HealthChecks_ExpandEnabled_SchemaCheckGatesReadiness()
    {
        using var factory = new EphemeralMongoTestFactory(
            fixture,
            "domainstartup",
            settings: s_expandEnabled
        );

        var registration = factory
            .Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Single(r => r.Name == "domain-model-schema");

        registration.Tags.Should().Contain("ready");
    }

    [Fact]
    public void Services_ExpandNotEnabled_RegisterNoCollectionsAndNoSchemaCheck()
    {
        using var factory = new EphemeralMongoTestFactory(fixture, "domainstartup");

        factory.Services.GetServices<IDomainModelCollection>().Should().BeEmpty();
        factory
            .Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Should()
            .NotContain(r => r.Name == "domain-model-schema");
    }

    [Fact]
    public async Task InitializeAsync_CollectionsRegistered_BuildsEachAndRecordsTheSchemaCheck()
    {
        var resolved = 0;
        var status = new DomainModelSchemaStatus();
        var services = LegacyPersistences()
            .AddSingleton<IDomainModelSchemaStatus>(status)
            .AddSingleton(_ =>
            {
                resolved++;
                return Collection("organisations", ["reExOrganisationId_u"]);
            })
            .AddSingleton(_ =>
            {
                resolved++;
                return Collection("registrationVersions", ["entityId_version_u"]);
            })
            .BuildServiceProvider();
        var logger = new CapturingLogger<MongoIndexInitializerService>();

        await new MongoIndexInitializerService(services, logger).InitializeAsync(Ct);

        resolved.Should().Be(2);
        logger.Entries.Should().NotContain(e => e.LogLevel == LogLevel.Error);
        status.Result.Status.Should().Be(HealthStatus.Healthy);
    }

    // A validator the database user may not apply (no collMod permission) won't appear on a retry. The constructor's
    // refusal is enough: it is reported as Degraded and nothing tries again, with or without backoff.
    [Fact]
    public async Task InitializeAsync_ValidatorNotPermitted_RecordsDegradedAndDoesNotRetry()
    {
        var status = new DomainModelSchemaStatus();
        var withoutValidator = ValidatedCollection(
            _ => ValidatorApplyResult.NotPermitted,
            atStartup: ValidatorApplyResult.NotPermitted
        );

        var ready = await FastValidatorRetries(Services(status, withoutValidator))
            .InitializeAsync(Ct);

        ready.Should().BeTrue();
        status.Result.Status.Should().Be(HealthStatus.Degraded);
        withoutValidator.DidNotReceive().TryApplyValidator();
    }

    // RA-758: a brief Mongo error during collMod (a failover, a dropped connection) is retried with backoff, so the
    // validator is back on within about 30 seconds instead of staying off until the next restart.
    [Fact]
    public async Task InitializeAsync_ValidatorFailsBrieflyThenApplies_RecordsHealthy()
    {
        var applied = false;
        var attempts = 0;
        var status = new DomainModelSchemaStatus();
        var collection = ValidatedCollection(
            _ =>
            {
                if (++attempts < 2)
                {
                    return ValidatorApplyResult.Transient;
                }

                applied = true;
                return ValidatorApplyResult.Applied;
            },
            () => applied
        );

        var ready = await FastValidatorRetries(Services(status, collection)).InitializeAsync(Ct);

        ready.Should().BeTrue();
        attempts.Should().Be(2);
        status.Result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task InitializeAsync_ValidatorKeepsFailing_StopsAfterTheBackoffAndRecordsDegraded()
    {
        var status = new DomainModelSchemaStatus();
        var collection = ValidatedCollection(_ => ValidatorApplyResult.Transient);
        var logger = new CapturingLogger<MongoIndexInitializerService>();
        var initializer = FastValidatorRetries(Services(status, collection), logger);

        var ready = await initializer.InitializeAsync(Ct);

        ready.Should().BeTrue();
        status.Result.Status.Should().Be(HealthStatus.Degraded);
        collection.Received(initializer.ValidatorRetryDelays.Count).TryApplyValidator();
        logger
            .Entries.Should()
            .Contain(e =>
                e.LogLevel == LogLevel.Warning && e.Message.Contains("applicationVersions")
            );
    }

    [Fact]
    public async Task InitializeAsync_ValidatorMissingButIndexesFine_DoesNotRetryAnyOtherCollection()
    {
        var withValidator = ValidatedCollection(_ => ValidatorApplyResult.Transient);
        var without = Collection("organisations", ["reExOrganisationId_u"]);

        await FastValidatorRetries(Services(new DomainModelSchemaStatus(), withValidator, without))
            .InitializeAsync(Ct);

        without.DidNotReceive().TryApplyValidator();
    }

    // One collection refused permission must not stop the retries for another whose failure was transient.
    [Fact]
    public async Task InitializeAsync_OneValidatorNotPermitted_StillRetriesTheOthers()
    {
        var applied = false;
        var refused = ValidatedCollection(
            _ => ValidatorApplyResult.NotPermitted,
            atStartup: ValidatorApplyResult.NotPermitted,
            name: "accreditationVersions"
        );
        var transient = ValidatedCollection(
            _ =>
            {
                applied = true;
                return ValidatorApplyResult.Applied;
            },
            () => applied
        );

        await FastValidatorRetries(Services(new DomainModelSchemaStatus(), refused, transient))
            .InitializeAsync(Ct);

        applied.Should().BeTrue();
        refused.DidNotReceive().TryApplyValidator();
    }

    // Mongo dropping out during the retry must not take readiness down: before RA-758 the same blip left it Degraded.
    [Fact]
    public async Task InitializeAsync_MongoFailsDuringTheValidatorRetry_StaysDegradedAndCarriesOn()
    {
        var applied = false;
        var reads = 0;
        var status = Substitute.For<IDomainModelSchemaStatus>();
        var collection = ValidatedCollection(_ =>
        {
            applied = true;
            return ValidatorApplyResult.Applied;
        });
        var expected = collection.GetExpectedValidation();
        collection
            .GetValidationAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
                ++reads == 2
                    ? throw new TimeoutException("server selection timed out")
                    : Task.FromResult(applied ? expected : null)
            );

        var ready = await FastValidatorRetries(Services(status, collection)).InitializeAsync(Ct);

        ready.Should().BeTrue();
        applied.Should().BeTrue();
        status
            .DidNotReceive()
            .Record(Arg.Is<HealthCheckResult>(r => r.Status == HealthStatus.Unhealthy));
        status.Received().Record(Arg.Is<HealthCheckResult>(r => r.Status == HealthStatus.Healthy));
    }

    // An Unhealthy recheck is a failed round, not success: nothing is logged as applied and readiness stays Degraded.
    [Fact]
    public async Task InitializeAsync_RecheckUnhealthy_KeepsDegradedAndDoesNotReportSuccess()
    {
        var indexChecks = 0;
        var status = new DomainModelSchemaStatus();
        var collection = ValidatedCollection(_ => ValidatorApplyResult.Applied);
        collection
            .GetIndexNamesAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
                ++indexChecks == 1
                    ? Task.FromResult<IReadOnlyList<string>>(["entityId_version_u"])
                    : throw new TimeoutException("server selection timed out")
            );
        var logger = new CapturingLogger<MongoIndexInitializerService>();

        var ready = await FastValidatorRetries(Services(status, collection), logger)
            .InitializeAsync(Ct);

        ready.Should().BeTrue();
        status.Result.Status.Should().Be(HealthStatus.Degraded);
        logger
            .Entries.Should()
            .NotContain(e =>
                e.LogLevel == LogLevel.Information && e.Message.Contains("applied after retrying")
            );
    }

    [Fact]
    public async Task InitializeAsync_HostStoppingDuringTheValidatorBackoff_EndsQuietly()
    {
        var collection = ValidatedCollection(_ => ValidatorApplyResult.Transient);
        var initializer = new MongoIndexInitializerService(
            Services(new DomainModelSchemaStatus(), collection),
            new CapturingLogger<MongoIndexInitializerService>()
        )
        {
            ValidatorRetryDelays = [TimeSpan.FromMinutes(1)],
        };
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var initialize = () => initializer.InitializeAsync(stopping.Token);

        (await initialize.Should().NotThrowAsync()).Which.Should().BeTrue();
        collection.DidNotReceive().TryApplyValidator();
    }

    // A round applies the validator but its recheck fails, so nothing is recorded. The next round has nothing left to
    // apply; it must still recheck and record, or readiness stays Degraded until restart with the validator on.
    [Fact]
    public async Task InitializeAsync_AppliedButRecheckFailedThenNothingMissing_RecordsHealthy()
    {
        var applied = false;
        var indexChecks = 0;
        var status = new DomainModelSchemaStatus();
        var collection = ValidatedCollection(
            _ =>
            {
                applied = true;
                return ValidatorApplyResult.Applied;
            },
            () => applied
        );
        collection
            .GetIndexNamesAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
                ++indexChecks == 2
                    ? throw new TimeoutException("server selection timed out")
                    : Task.FromResult<IReadOnlyList<string>>(["entityId_version_u"])
            );

        var ready = await FastValidatorRetries(Services(status, collection)).InitializeAsync(Ct);

        ready.Should().BeTrue();
        collection.Received(1).TryApplyValidator();
        status.Result.Status.Should().Be(HealthStatus.Healthy);
    }

    // Only refused collections are wrong, so the retry stops before its first delay instead of waiting it out.
    [Fact]
    public async Task InitializeAsync_OnlyRefusedValidatorsWrong_DoesNotWaitForTheFirstDelay()
    {
        var refused = ValidatedCollection(
            _ => ValidatorApplyResult.NotPermitted,
            atStartup: ValidatorApplyResult.NotPermitted
        );
        var applied = ValidatedCollection(
            _ => ValidatorApplyResult.Applied,
            () => true,
            atStartup: ValidatorApplyResult.Applied,
            name: "accreditationVersions"
        );
        var initializer = new MongoIndexInitializerService(
            Services(new DomainModelSchemaStatus(), refused, applied),
            new CapturingLogger<MongoIndexInitializerService>()
        )
        {
            ValidatorRetryDelays = [TimeSpan.FromMinutes(10)],
        };

        var ready = await initializer.InitializeAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        ready.Should().BeTrue();
    }

    // A retry round can itself be refused permission; that collection is then not tried again.
    [Fact]
    public async Task InitializeAsync_RetryRefusedPartway_StopsRetryingThatCollection()
    {
        var status = new DomainModelSchemaStatus();
        var collection = ValidatedCollection(_ => ValidatorApplyResult.NotPermitted);

        var ready = await FastValidatorRetries(Services(status, collection)).InitializeAsync(Ct);

        ready.Should().BeTrue();
        collection.Received(1).TryApplyValidator();
        status.Result.Status.Should().Be(HealthStatus.Degraded);
    }

    // The final warning reports how long the retry really took, which can be minutes while Mongo is unreachable.
    // The clock is fake, so each delay takes at least its full 40ms however the real timer rounds.
    [Fact]
    public async Task InitializeAsync_ValidatorKeepsFailing_WarningLogsTheElapsedTime()
    {
        var clock = new FakeTimeProvider();
        var collection = ValidatedCollection(_ => ValidatorApplyResult.Transient);
        var logger = new CapturingLogger<MongoIndexInitializerService>();
        var initializer = new MongoIndexInitializerService(
            Services(new DomainModelSchemaStatus(), collection),
            logger
        )
        {
            ValidatorRetryDelays = [TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(40)],
            TimeProvider = clock,
        };

        var initialize = initializer.InitializeAsync(Ct);
        while (!initialize.IsCompleted)
        {
            clock.Advance(TimeSpan.FromMilliseconds(40));
            await Task.Delay(TimeSpan.FromMilliseconds(1), Ct);
        }

        await initialize;

        var warning = logger.Entries.Single(e =>
            e.LogLevel == LogLevel.Warning && e.Message.Contains("still not applied")
        );
        var match = System.Text.RegularExpressions.Regex.Match(
            warning.Message,
            @"retrying for (\d+:\d{2}:\d{2}(?:\.\d+)?)"
        );
        match.Success.Should().BeTrue(warning.Message);
        TimeSpan
            .Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
            .Should()
            // The two delays sum to 80ms; a timer can fire a little early, so leave some slack.
            .BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(60));
    }

    [Fact]
    public void ValidatorRetryDelays_ByDefault_BackOffForAboutThirtySeconds()
    {
        var initializer = new MongoIndexInitializerService(
            new ServiceCollection().BuildServiceProvider(),
            new CapturingLogger<MongoIndexInitializerService>()
        );

        initializer
            .ValidatorRetryDelays.Should()
            .Equal(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(4),
                TimeSpan.FromSeconds(8),
                TimeSpan.FromSeconds(15)
            );
    }

    [Fact]
    public async Task InitializeAsync_BuildingACollectionFails_LeavesReadinessUnhealthy()
    {
        var status = new DomainModelSchemaStatus();
        var services = LegacyPersistences()
            .AddSingleton<IDomainModelSchemaStatus>(status)
            .AddSingleton<IDomainModelCollection>(_ =>
                throw new TimeoutException("server selection timed out")
            )
            .BuildServiceProvider();
        var logger = new CapturingLogger<MongoIndexInitializerService>();

        await new MongoIndexInitializerService(services, logger).InitializeAsync(Ct);

        logger.Entries.Should().Contain(e => e.LogLevel == LogLevel.Error);
        status.Result.Status.Should().Be(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task RetrySchemaAsync_MongoBackAfterAStartupOutage_ReadinessRecovers()
    {
        var attempts = 0;
        var status = new DomainModelSchemaStatus();
        var services = LegacyPersistences()
            .AddSingleton<IDomainModelSchemaStatus>(status)
            .AddSingleton(_ =>
                ++attempts < 3
                    ? throw new TimeoutException("server selection timed out")
                    : Collection("organisations", ["reExOrganisationId_u"])
            )
            .BuildServiceProvider();
        var initializer = new MongoIndexInitializerService(
            services,
            new CapturingLogger<MongoIndexInitializerService>()
        )
        {
            FirstRetryDelay = TimeSpan.FromMilliseconds(1),
        };

        (await initializer.InitializeAsync(Ct)).Should().BeFalse();
        status.Result.Status.Should().Be(HealthStatus.Unhealthy);

        await initializer.RetrySchemaAsync(Ct);

        attempts.Should().Be(3);
        status.Result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task RetrySchemaAsync_IndexesMissingThenPresent_ReadinessRecovers()
    {
        var checks = 0;
        IReadOnlyList<string> expected = ["entityId_version_u"];
        var collection = Substitute.For<IDomainModelCollection>();
        collection.CollectionName.Returns("registrationVersions");
        collection.GetExpectedIndexNames().Returns(expected);
        collection
            .GetIndexNamesAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(++checks < 2 ? [] : expected));
        var status = new DomainModelSchemaStatus();
        var services = LegacyPersistences()
            .AddSingleton<IDomainModelSchemaStatus>(status)
            .AddSingleton(collection)
            .BuildServiceProvider();
        var initializer = new MongoIndexInitializerService(
            services,
            new CapturingLogger<MongoIndexInitializerService>()
        )
        {
            FirstRetryDelay = TimeSpan.FromMilliseconds(1),
        };

        (await initializer.InitializeAsync(Ct)).Should().BeFalse();
        status.Result.Description.Should().Contain("entityId_version_u");

        await initializer.RetrySchemaAsync(Ct);

        status.Result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task RetrySchemaAsync_HostStopping_EndsWithoutThrowing()
    {
        var services = LegacyPersistences()
            .AddSingleton<IDomainModelSchemaStatus>(new DomainModelSchemaStatus())
            .AddSingleton<IDomainModelCollection>(_ => throw new TimeoutException())
            .BuildServiceProvider();
        var initializer = new MongoIndexInitializerService(
            services,
            new CapturingLogger<MongoIndexInitializerService>()
        );
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var retry = () => initializer.RetrySchemaAsync(stopping.Token);

        await retry.Should().NotThrowAsync();
    }

    private static IServiceCollection LegacyPersistences() =>
        new ServiceCollection()
            .AddSingleton(Substitute.For<IAccreditationApplicationPersistence>())
            .AddSingleton(Substitute.For<IRecyclingOperationsAuditPersistence>())
            .AddSingleton(Substitute.For<IPendingUploadService>())
            .AddSingleton(Substitute.For<ICaseManagementAuthNonceStore>());

    private static IServiceProvider Services(
        IDomainModelSchemaStatus status,
        params IDomainModelCollection[] collections
    )
    {
        var services = LegacyPersistences().AddSingleton(status);
        foreach (var collection in collections)
        {
            services.AddSingleton(collection);
        }

        return services.BuildServiceProvider();
    }

    // As many retries as production makes, each 1ms apart.
    private static MongoIndexInitializerService FastValidatorRetries(
        IServiceProvider services,
        CapturingLogger<MongoIndexInitializerService>? logger = null
    )
    {
        logger ??= new CapturingLogger<MongoIndexInitializerService>();
        var defaults = new MongoIndexInitializerService(services, logger).ValidatorRetryDelays;
        return new(services, logger)
        {
            ValidatorRetryDelays = defaults.Select(_ => TimeSpan.FromMilliseconds(1)).ToList(),
        };
    }

    // A collection (applicationVersions unless named) whose indexes are all present and whose validator is missing
    // until isApplied says otherwise. apply stands in for TryApplyValidator; atStartup is the constructor's result.
    // LastValidatorApplyResult follows the most recent apply, as the real persistence's does.
    private static IDomainModelCollection ValidatedCollection(
        Func<CallInfo, ValidatorApplyResult> apply,
        Func<bool>? isApplied = null,
        ValidatorApplyResult atStartup = ValidatorApplyResult.Transient,
        string name = "applicationVersions"
    )
    {
        var expected = new BsonDocument("validator", new BsonDocument("required", "name"));
        var collection = Collection(name, ["entityId_version_u"]);
        collection.GetExpectedValidation().Returns(expected);
        collection
            .GetValidationAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(isApplied?.Invoke() == true ? expected : null));
        var last = atStartup;
        collection.TryApplyValidator().Returns(call => last = apply(call));
        collection.LastValidatorApplyResult.Returns(_ => last);
        return collection;
    }

    private static IDomainModelCollection Collection(string name, IReadOnlyList<string> indexes)
    {
        var collection = Substitute.For<IDomainModelCollection>();
        collection.CollectionName.Returns(name);
        collection.GetExpectedIndexNames().Returns(indexes);
        collection
            .GetIndexNamesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(indexes));
        return collection;
    }
}
