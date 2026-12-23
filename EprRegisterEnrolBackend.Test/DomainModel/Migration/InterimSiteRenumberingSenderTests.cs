using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Test.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

/// <summary>
/// RA-872: the sender asks Case Management to renumber every work item holding a pending interim site renumbering,
/// and records what came of it: Done once every work item settled, NeedsAttention when one could not be, and still
/// Pending (to be sent again) when Case Management could not be reached.
/// </summary>
public sealed class InterimSiteRenumberingSenderTests : IDisposable
{
    private static readonly DateTime Now = new(2027, 2, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid WorkItem = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01");
    private static readonly Guid ChangeWorkItem = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a02");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly AccreditationApplicationPersistence _applications;
    private readonly ApplicationGroupStores _stores;
    private readonly ICaseWorkingApiAdapter _caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
    private readonly IChangeRequestPersistence _changeRequests = Substitute.For<IChangeRequestPersistence>();

    public InterimSiteRenumberingSenderTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("renumbersender");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        var clock = new TestClock(Now);
        var logs = NullLoggerFactory.Instance;
        _applications = new AccreditationApplicationPersistence(_factory, logs);
        _stores = new ApplicationGroupStores(
            new OrganisationPersistence(_factory, logs),
            new RegistrationPersistence(_factory, logs, clock),
            new OverseasSitePersistence(_factory, logs, clock),
            new ApplicationVersionPersistence(_factory, logs, clock),
            new AccreditationPersistence(_factory, logs, clock),
            new MigrationConflictPersistence(_factory, logs),
            new InterimSiteRenumberingPersistence(_factory, logs)
        );
        _changeRequests
            .ListForRegistrationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<MaterialType>(), Arg.Any<CancellationToken>())
            .Returns([]);
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    // The model ORS the pending renumberings are for.
    private static readonly ObjectId OrsEntityId = ObjectId.GenerateNewId();

    private InterimSiteRenumberingSender Sender(bool withChangeRequests = true, int batchSize = 50) =>
        new(
            _stores,
            _applications,
            _caseWorking,
            _factory,
            new TestClock(Now),
            NullLogger<InterimSiteRenumberingSender>.Instance,
            withChangeRequests ? _changeRequests : null
        )
        {
            BatchSize = batchSize,
        };

    /// <summary>A legacy application holding interim site SN-0101 on ORS 100, stamped with its model ORS unless it has no ORS ID.</summary>
    private async Task<AccreditationApplicationModel> ApplicationAsync(Guid? workItemId, string? orsId = "100") =>
        (
            await _applications.CreateAsync(
                new AccreditationApplicationModel
                {
                    Id = ObjectId.GenerateNewId(),
                    OrganisationId = "6512a0f0c0ffee0000000001",
                    RegistrationId = "6512a0f0c0ffee0000000002",
                    Year = 2027,
                    MaterialType = MaterialType.Plastic,
                    ApplicationStatus = ApplicationStatus.Approved,
                    CaseManagementWorkItemId = workItemId,
                    OverseasSites = new AccreditationApplicationOverseasSites
                    {
                        Sites =
                        [
                            new OverseasSiteModel
                            {
                                SiteId = 1,
                                OrsId = orsId,
                                OverseasSiteEntityId = orsId is null ? null : OrsEntityId,
                                SiteName = "ORS",
                                InterimSites =
                                [
                                    new InterimSiteModel
                                    {
                                        SiteId = 2,
                                        SiteNumber = "SN-0101",
                                        Country = "Austria",
                                        SiteName = "Graz Transfer Hub",
                                        AddressLine1 = "1 Strasse",
                                        TownOrCity = "Graz",
                                        ContactName = "Contact",
                                        ContactEmail = "contact@example.com",
                                        ContactPhone = "000",
                                    },
                                ],
                            },
                        ],
                    },
                }
            )
        )!;

    private async Task<InterimSiteRenumbering> PendingAsync(
        AccreditationApplicationModel holder,
        InterimSiteRenumberingStatus status = InterimSiteRenumberingStatus.Pending,
        int attempts = 0,
        DateTime? lastAttemptAt = null,
        string? orsId = "100",
        DateTime? recordedAt = null
    )
    {
        var renumbering = new InterimSiteRenumbering
        {
            Id = ObjectId.GenerateNewId(),
            ReExRegistrationId = "6512a0f0c0ffee0000000002",
            RegistrationId = ObjectId.GenerateNewId(),
            OverseasSiteId = OrsEntityId,
            OrsId = orsId,
            OldSiteNumber = "SN-0101",
            NewSiteNumber = "003",
            ApplicationIds = [holder.Id!.Value],
            Status = status,
            Attempts = attempts,
            LastAttemptAt = lastAttemptAt,
            RecordedAt = recordedAt ?? Now.AddDays(-1),
        };
        await Collection().InsertOneAsync(renumbering, cancellationToken: Ct);
        return renumbering;
    }

    private IMongoCollection<InterimSiteRenumbering> Collection() =>
        _factory.GetCollection<InterimSiteRenumbering>(DomainModelCollections.InterimSiteRenumberings);

    private async Task<InterimSiteRenumbering> StoredAsync(ObjectId id) =>
        await Collection().Find(r => r.Id == id).SingleAsync(Ct);

    private void CaseManagementAnswers(CaseManagementInterimSiteRenumberingResult result) =>
        _caseWorking
            .RenumberInterimSitesAsync(Arg.Any<CaseManagementInterimSiteRenumbering>(), Arg.Any<CancellationToken>())
            .Returns(result);

    [Fact]
    public async Task Send_EveryWorkItemSettled_IsDone()
    {
        var renumbering = await PendingAsync(await ApplicationAsync(WorkItem));
        CaseManagementAnswers(new(true, [new CaseManagementInterimSiteOutcome(WorkItem, "updated")], null));

        await Sender().SendPendingAsync(Ct);

        await _caseWorking
            .Received(1)
            .RenumberInterimSitesAsync(
                Arg.Is<CaseManagementInterimSiteRenumbering>(r =>
                    r.RequestId == renumbering.Id.ToString()
                    && r.WorkItems.Count == 1
                    && r.WorkItems[0].WorkItemId == WorkItem
                    && r.WorkItems[0].Sites.SequenceEqual(new[] { new CaseManagementInterimSite("2", "SN-0101", "003") })
                ),
                Arg.Any<CancellationToken>()
            );
        var stored = await StoredAsync(renumbering.Id);
        Assert.Equal(InterimSiteRenumberingStatus.Done, stored.Status);
        Assert.Equal(1, stored.Attempts);
        Assert.Equal(Now, stored.DoneAt);
        Assert.Equal(Now, stored.LastAttemptAt);
        Assert.Null(stored.LastError);
    }

    [Fact]
    public async Task Send_SitesAWorkItemDoesNotHold_AreLoggedAndTheRenumberingIsStillDone()
    {
        // Work items are snapshots, so an item not holding a site the ORS has now is expected: nothing to fix.
        var renumbering = await PendingAsync(await ApplicationAsync(WorkItem));
        CaseManagementAnswers(
            new(true, [new CaseManagementInterimSiteOutcome(WorkItem, "unchanged") { NotHeldSiteIds = ["2"] }], null)
        );
        var logger = new EprRegisterEnrolBackend.Test.Utils.Logging.CapturingLogger<InterimSiteRenumberingSender>();
        var sender = new InterimSiteRenumberingSender(
            _stores,
            _applications,
            _caseWorking,
            _factory,
            new TestClock(Now),
            logger,
            _changeRequests
        );

        await sender.SendPendingAsync(Ct);

        Assert.Equal(InterimSiteRenumberingStatus.Done, (await StoredAsync(renumbering.Id)).Status);
        var entry = Assert.Single(logger.Entries, e => e.Message.Contains("does not hold"));
        Assert.Equal(LogLevel.Information, entry.LogLevel);
        Assert.Contains(WorkItem.ToString(), entry.Message);
        Assert.Contains("2", entry.Message);
    }

    [Fact]
    public async Task Send_AnOrsWithNoOrsId_IsFoundThroughTheModelApplication()
    {
        // Not stamped (stamping is keyed by ORS ID), so only the model Application says which ORS the site is.
        var application = await ApplicationAsync(WorkItem, orsId: null);
        await _stores.Applications.Versions.InsertAsync(
            new EprRegisterEnrolBackend.DomainModel.Entities.ApplicationEntity
            {
                EntityId = application.Id!.Value,
                ReExOrganisationId = application.OrganisationId,
                Details = new EprRegisterEnrolBackend.DomainModel.Entities.AccreditationDetails
                {
                    Kind = EprRegisterEnrolBackend.DomainModel.Entities.AccreditationKind.New,
                    Year = 2027,
                    ApplicationOverseasSites =
                    [
                        new EprRegisterEnrolBackend.DomainModel.Entities.ApplicationOverseasSiteEntry
                        {
                            SiteId = 1,
                            OverseasSiteId = OrsEntityId,
                        },
                    ],
                },
            },
            new EprRegisterEnrolBackend.DomainModel.Versioning.ChangeInfo
            {
                Reason = EprRegisterEnrolBackend.DomainModel.Versioning.ChangeReason.Migration,
            },
            cancellationToken: Ct
        );
        var renumbering = await PendingAsync(application, orsId: null);
        CaseManagementAnswers(new(true, [new CaseManagementInterimSiteOutcome(WorkItem, "updated")], null));

        await Sender().SendPendingAsync(Ct);

        await _caseWorking
            .Received(1)
            .RenumberInterimSitesAsync(
                Arg.Is<CaseManagementInterimSiteRenumbering>(r => r.WorkItems.Single().Sites.Single().SiteId == "2"),
                Arg.Any<CancellationToken>()
            );
        Assert.Equal(InterimSiteRenumberingStatus.Done, (await StoredAsync(renumbering.Id)).Status);
    }

    [Fact]
    public async Task Send_StillNotReachedOnTheLastAllowedAttempt_NeedsAttention()
    {
        // A row that never gets through must show up for a person, not hold the phase 5 gate as pending forever.
        var renumbering = await PendingAsync(
            await ApplicationAsync(WorkItem),
            attempts: InterimSiteRenumberingSender.MaxAttemptsBeforeAttention - 1,
            lastAttemptAt: Now.AddMinutes(-1)
        );
        CaseManagementAnswers(CaseManagementInterimSiteRenumberingResult.NotReached("Case Management answered 401."));

        await Sender().SendPendingAsync(Ct);

        var stored = await StoredAsync(renumbering.Id);
        Assert.Equal(InterimSiteRenumberingStatus.NeedsAttention, stored.Status);
        Assert.Equal(InterimSiteRenumberingSender.MaxAttemptsBeforeAttention, stored.Attempts);
        Assert.Equal(
            $"gave up after {InterimSiteRenumberingSender.MaxAttemptsBeforeAttention} attempts: Case Management answered 401.",
            stored.LastError
        );
    }

    [Fact]
    public async Task Send_NotReachedBeforeTheLastAllowedAttempt_StaysPending()
    {
        var renumbering = await PendingAsync(
            await ApplicationAsync(WorkItem),
            attempts: InterimSiteRenumberingSender.MaxAttemptsBeforeAttention - 2
        );
        CaseManagementAnswers(CaseManagementInterimSiteRenumberingResult.NotReached("Case Management answered 503."));

        await Sender().SendPendingAsync(Ct);

        Assert.Equal(InterimSiteRenumberingStatus.Pending, (await StoredAsync(renumbering.Id)).Status);
    }

    [Fact]
    public async Task Send_TheLeastRecentlyTriedAreSentFirst()
    {
        // A row that keeps failing goes to the back, so it cannot starve the ones behind it, even when it was recorded
        // first (oldest-first order would pick it).
        var application = await ApplicationAsync(WorkItem);
        var triedAMinuteAgo = await PendingAsync(
            application,
            attempts: 3,
            lastAttemptAt: Now.AddMinutes(-1),
            recordedAt: Now.AddDays(-2)
        );
        var neverTried = await PendingAsync(application);
        CaseManagementAnswers(new(true, [new CaseManagementInterimSiteOutcome(WorkItem, "updated")], null));

        await Sender(batchSize: 1).SendPendingAsync(Ct);

        Assert.Equal(InterimSiteRenumberingStatus.Done, (await StoredAsync(neverTried.Id)).Status);
        Assert.Equal(InterimSiteRenumberingStatus.Pending, (await StoredAsync(triedAMinuteAgo.Id)).Status);
    }

    [Fact]
    public async Task Send_CaseManagementNotReached_StaysPendingToBeSentAgain()
    {
        var renumbering = await PendingAsync(await ApplicationAsync(WorkItem));
        CaseManagementAnswers(CaseManagementInterimSiteRenumberingResult.NotReached("Case Management answered 503."));

        await Sender().SendPendingAsync(Ct);

        var stored = await StoredAsync(renumbering.Id);
        Assert.Equal(InterimSiteRenumberingStatus.Pending, stored.Status);
        Assert.Equal(1, stored.Attempts);
        Assert.Equal("Case Management answered 503.", stored.LastError);
        Assert.Null(stored.DoneAt);
    }

    [Fact]
    public async Task Send_AWorkItemInConflict_NeedsAttention()
    {
        var renumbering = await PendingAsync(await ApplicationAsync(WorkItem));
        CaseManagementAnswers(new(true, [new CaseManagementInterimSiteOutcome(WorkItem, "conflict")], null));

        await Sender().SendPendingAsync(Ct);

        var stored = await StoredAsync(renumbering.Id);
        Assert.Equal(InterimSiteRenumberingStatus.NeedsAttention, stored.Status);
        Assert.Equal($"conflict: {WorkItem}", stored.LastError);
    }

    [Fact]
    public async Task Send_NoWorkItemHoldsTheSite_IsDoneWithoutAskingCaseManagement()
    {
        var renumbering = await PendingAsync(await ApplicationAsync(workItemId: null));

        await Sender().SendPendingAsync(Ct);

        await _caseWorking.DidNotReceiveWithAnyArgs().RenumberInterimSitesAsync(default!, TestContext.Current.CancellationToken);
        Assert.Equal(InterimSiteRenumberingStatus.Done, (await StoredAsync(renumbering.Id)).Status);
    }

    [Fact]
    public async Task Send_OnlyPendingRenumberingsAreSent()
    {
        var application = await ApplicationAsync(WorkItem);
        var done = await PendingAsync(application, InterimSiteRenumberingStatus.Done);
        var attention = await PendingAsync(application, InterimSiteRenumberingStatus.NeedsAttention);

        await Sender().SendPendingAsync(Ct);

        await _caseWorking.DidNotReceiveWithAnyArgs().RenumberInterimSitesAsync(default!, TestContext.Current.CancellationToken);
        Assert.Equal(0, (await StoredAsync(done.Id)).Attempts);
        Assert.Equal(0, (await StoredAsync(attention.Id)).Attempts);
    }

    [Fact]
    public async Task Send_TheHoldersChangeRequestItems_AreRenumberedToo()
    {
        var application = await ApplicationAsync(workItemId: null);
        var renumbering = await PendingAsync(application);
        _changeRequests
            .ListForRegistrationAsync(application.OrganisationId, application.RegistrationId!, MaterialType.Plastic, Arg.Any<CancellationToken>())
            .Returns(
                [
                    new AccreditationChangeRequest
                    {
                        OrganisationId = application.OrganisationId,
                        ApplicationId = application.Id!.Value.ToString(),
                        RegistrationId = application.RegistrationId,
                        MaterialType = MaterialType.Plastic,
                        Year = 2027,
                        Sites = [new ChangeRequestSite { SiteId = 1, SiteName = "ORS", CaseManagementWorkItemId = ChangeWorkItem }],
                    },
                ]
            );
        CaseManagementAnswers(new(true, [new CaseManagementInterimSiteOutcome(ChangeWorkItem, "updated")], null));

        await Sender().SendPendingAsync(Ct);

        await _caseWorking
            .Received(1)
            .RenumberInterimSitesAsync(
                Arg.Is<CaseManagementInterimSiteRenumbering>(r => r.WorkItems.Single().WorkItemId == ChangeWorkItem),
                Arg.Any<CancellationToken>()
            );
        Assert.Equal(InterimSiteRenumberingStatus.Done, (await StoredAsync(renumbering.Id)).Status);
    }

    // --- the final resend before phase 5 ----------------------------------------------------------------------------

    private async Task<InterimSiteRenumbering> DoneAsync(AccreditationApplicationModel holder, DateTime doneAt)
    {
        var renumbering = await PendingAsync(holder, InterimSiteRenumberingStatus.Done);
        await Collection()
            .UpdateOneAsync(
                r => r.Id == renumbering.Id,
                Builders<InterimSiteRenumbering>.Update.Set(r => r.DoneAt, doneAt).Set(r => r.Attempts, 1),
                cancellationToken: Ct
            );
        return renumbering;
    }

    [Fact]
    public async Task Resend_ARenumberingDoneBeforeTheCutoff_IsSentAgainAndDoneLater()
    {
        var renumbering = await DoneAsync(await ApplicationAsync(WorkItem), Now.AddHours(-2));
        CaseManagementAnswers(new(true, [new CaseManagementInterimSiteOutcome(WorkItem, "unchanged")], null));

        var requeued = await Sender().ResendDoneBeforeAsync(new DateTimeOffset(Now.AddHours(-1)), Ct);
        await Sender().SendPendingAsync(Ct);

        Assert.Equal(1, requeued);
        await _caseWorking.ReceivedWithAnyArgs(1).RenumberInterimSitesAsync(default!, TestContext.Current.CancellationToken);
        var stored = await StoredAsync(renumbering.Id);
        Assert.Equal(InterimSiteRenumberingStatus.Done, stored.Status);
        Assert.Equal(Now, stored.DoneAt);
        Assert.Equal(2, stored.Attempts);
    }

    [Fact]
    public async Task Resend_ARenumberingDoneAfterTheCutoff_IsLeftDone()
    {
        var renumbering = await DoneAsync(await ApplicationAsync(WorkItem), Now.AddMinutes(-30));

        var requeued = await Sender().ResendDoneBeforeAsync(new DateTimeOffset(Now.AddHours(-1)), Ct);

        Assert.Equal(0, requeued);
        Assert.Equal(InterimSiteRenumberingStatus.Done, (await StoredAsync(renumbering.Id)).Status);
    }

    [Fact]
    public async Task Resend_ACutoffInTheFuture_IsIgnored()
    {
        // Otherwise what it finished would be sent again on every pass until the cutoff passed.
        var renumbering = await DoneAsync(await ApplicationAsync(WorkItem), Now.AddHours(-2));

        var requeued = await Sender().ResendDoneBeforeAsync(new DateTimeOffset(Now.AddHours(1)), Ct);

        Assert.Equal(0, requeued);
        Assert.Equal(InterimSiteRenumberingStatus.Done, (await StoredAsync(renumbering.Id)).Status);
    }

    [Fact]
    public async Task Resend_ARenumberingThatNeedsAttention_IsLeftForAPerson()
    {
        var renumbering = await PendingAsync(await ApplicationAsync(WorkItem), InterimSiteRenumberingStatus.NeedsAttention);

        var requeued = await Sender().ResendDoneBeforeAsync(new DateTimeOffset(Now.AddHours(-1)), Ct);

        Assert.Equal(0, requeued);
        Assert.Equal(InterimSiteRenumberingStatus.NeedsAttention, (await StoredAsync(renumbering.Id)).Status);
    }

    [Fact]
    public async Task Resend_NoCutoff_RequeuesNothing()
    {
        await DoneAsync(await ApplicationAsync(WorkItem), Now.AddHours(-2));

        Assert.Equal(0, await Sender().ResendDoneBeforeAsync(null, Ct));
    }

    [Fact]
    public async Task Service_APassThatFails_IsFollowedByAnotherThatSends()
    {
        await PendingAsync(await ApplicationAsync(WorkItem));
        var calls = 0;
        var sent = new TaskCompletionSource();
        _caseWorking
            .RenumberInterimSitesAsync(Arg.Any<CaseManagementInterimSiteRenumbering>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new InvalidOperationException("first pass fails");
                }
                sent.TrySetResult();
                return new CaseManagementInterimSiteRenumberingResult(true, [new CaseManagementInterimSiteOutcome(WorkItem, "updated")], null);
            });
        await using var provider = new ServiceCollection().AddSingleton(Sender()).BuildServiceProvider();
        using var service = new InterimSiteRenumberingSenderService(
            provider,
            TimeProvider.System,
            Options.Create(new InterimSiteRenumberingOptions()),
            new InterimSiteRenumberingHealth(),
            NullLogger<InterimSiteRenumberingSenderService>.Instance
        )
        {
            Interval = TimeSpan.FromMilliseconds(20),
        };

        await service.StartAsync(Ct);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await service.StopAsync(Ct);

        Assert.True(calls >= 2);
    }

    [Fact]
    public async Task Service_APassThatThrows_RecordsReadinessAsFailed()
    {
        await PendingAsync(await ApplicationAsync(WorkItem));
        _caseWorking
            .RenumberInterimSitesAsync(Arg.Any<CaseManagementInterimSiteRenumbering>(), Arg.Any<CancellationToken>())
            .Returns<CaseManagementInterimSiteRenumberingResult>(_ => throw new InvalidOperationException("every pass fails"));
        var health = new InterimSiteRenumberingHealth();
        await using var provider = new ServiceCollection().AddSingleton(Sender()).BuildServiceProvider();
        using var service = new InterimSiteRenumberingSenderService(
            provider,
            TimeProvider.System,
            Options.Create(new InterimSiteRenumberingOptions()),
            health,
            NullLogger<InterimSiteRenumberingSenderService>.Instance
        )
        {
            Interval = TimeSpan.FromHours(1),
        };

        await service.StartAsync(Ct);
        // The first pass fails straight away; wait for readiness to show it.
        for (var i = 0; i < 300 && !(health.Result.Description ?? "").Contains("failed"); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }
        await service.StopAsync(Ct);

        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded, health.Result.Status);
        Assert.Contains("InvalidOperationException", health.Result.Description);
    }

    [Fact]
    public async Task Service_ResendsWhatWasDoneBeforeTheConfiguredCutoff_AndRecordsHealth()
    {
        var renumbering = await DoneAsync(await ApplicationAsync(WorkItem), Now.AddHours(-2));
        var sent = new TaskCompletionSource();
        _caseWorking
            .RenumberInterimSitesAsync(Arg.Any<CaseManagementInterimSiteRenumbering>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                sent.TrySetResult();
                return CaseManagementInterimSiteRenumberingResult.NotReached("Case Management answered 503.");
            });
        var health = new InterimSiteRenumberingHealth();
        await using var provider = new ServiceCollection().AddSingleton(Sender()).BuildServiceProvider();
        using var service = new InterimSiteRenumberingSenderService(
            provider,
            new TestClock(Now),
            Options.Create(new InterimSiteRenumberingOptions { ResendDoneBefore = new DateTimeOffset(Now.AddHours(-1)) }),
            health,
            NullLogger<InterimSiteRenumberingSenderService>.Instance
        )
        {
            Interval = TimeSpan.FromHours(1),
        };

        await service.StartAsync(Ct);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        // The pass records its result after the send; wait for health to show it.
        for (var i = 0; i < 300 && !(health.Result.Description ?? "").Contains("1 pending"); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }
        await service.StopAsync(Ct);

        Assert.Equal(InterimSiteRenumberingStatus.Pending, (await StoredAsync(renumbering.Id)).Status);
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded, health.Result.Status);
        Assert.Contains("1 pending", health.Result.Description);
    }

    [Fact]
    public async Task Send_WithInYearChangesOff_SendsTheApplicationsOwnWorkItemOnly()
    {
        var renumbering = await PendingAsync(await ApplicationAsync(WorkItem));
        CaseManagementAnswers(new(true, [new CaseManagementInterimSiteOutcome(WorkItem, "updated")], null));

        await Sender(withChangeRequests: false).SendPendingAsync(Ct);

        Assert.Equal(InterimSiteRenumberingStatus.Done, (await StoredAsync(renumbering.Id)).Status);
    }
}
