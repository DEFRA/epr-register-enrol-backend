using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.Payments;

// RA-720 (F29): an operator who pays on GOV.UK Pay and never comes back to the service must still have the payment
// recorded and Case Management told, without anyone opening a page.
public class OpenPaymentFollowUpServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakePaymentPersistence _store = new();
    private readonly FakeGovPayClient _govPay = new();
    private readonly ICaseWorkingApiAdapter _caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly GovPayConfig _config = new();
    private readonly CapturingLogger<PaymentLifecycle> _lifecycleLog = new();
    private readonly CapturingLogger<OpenPaymentFollowUpService> _serviceLog = new();

    public OpenPaymentFollowUpServiceTests() =>
        _caseWorking
            .RecordCardPaymentAsync(Arg.Any<Guid>(), Arg.Any<CardPaymentNotice>(), Arg.Any<CancellationToken>())
            .Returns(CardPaymentNoticeResult.Recorded);

    private OpenPaymentFollowUpService Service()
    {
        var services = new ServiceCollection()
            .AddSingleton<IPaymentPersistence>(_store)
            .AddSingleton<IGovPayClient>(_govPay)
            .AddSingleton(Options.Create(_config))
            .AddSingleton(_caseWorking)
            .AddSingleton<TimeProvider>(_clock)
            .AddLogging()
            .AddSingleton<ILogger<PaymentLifecycle>>(_lifecycleLog)
            .AddScoped<PaymentLifecycle>()
            .BuildServiceProvider();
        return new OpenPaymentFollowUpService(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(_config),
            _clock,
            _serviceLog
        );
    }

    private PaymentRecord Seed(
        string? govUkPayId,
        TimeSpan age,
        bool paid = false,
        DateTime? notified = null,
        DateTime? rejected = null,
        string? service = "EA",
        DateTime? cancelRequestedAt = null
    )
    {
        var at = _clock.GetUtcNow().UtcDateTime - age;
        var payment = new PaymentRecord
        {
            PaymentId = Guid.NewGuid().ToString(),
            OrganisationId = "50030",
            Purpose = "OrsChange",
            Regulator = service == "NRW"
                ? new PaymentRegulator { Code = "NRW", Nation = "GB-WLS" }
                : new PaymentRegulator { Code = "EA", Nation = "GB-ENG" },
            Applications =
            [
                new PaymentApplication
                {
                    Legacy = new PaymentLegacyLink { RequestId = Guid.NewGuid().ToString(), ItemId = Guid.NewGuid() },
                    WorkItemId = Guid.NewGuid(),
                    ChargePence = 32800,
                    CaseManagementNotifiedAt = notified,
                    CaseManagementRejectedAt = rejected,
                },
            ],
            AmountPence = 32800,
            PaymentReference = "PR/PK/EXP/50030",
            Method = PaymentMethod.GovUkPay,
            Status = paid ? PaymentStatus.Succeeded : PaymentStatus.InProgress,
            Finished = paid,
            Paid = paid,
            PaidAt = paid ? at : null,
            PaidAmountPence = paid ? 32800 : null,
            GovUkPay = new GovUkPayDetails
            {
                PaymentId = govUkPayId,
                Service = service,
                Account = "test",
                ReturnTokenHash = Guid.NewGuid().ToString(),
                CancelRequestedAt = cancelRequestedAt,
            },
            CreatedAt = at,
            UpdatedAt = at,
        };
        _store.Seed(payment);
        return payment;
    }

    private PaymentRecord Stored(PaymentRecord payment) => _store.All.Single(p => p.PaymentId == payment.PaymentId);

    // A second instance's lifecycle over the same store, as two instances running the same pass have.
    private PaymentLifecycle Lifecycle() =>
        new(_store, _govPay, Options.Create(_config), _caseWorking, _clock, _lifecycleLog);

    private IEnumerable<CapturingLogger<PaymentLifecycle>.Entry> Errors =>
        _lifecycleLog.Entries.Where(e => e.LogLevel == LogLevel.Error);

    // RA-844: the dashboard counts runs and payments picked up, and an alert fires when runs stop, from these lines.
    [Fact]
    public async Task A_run_that_finds_nothing_still_logs_that_it_ran()
    {
        await Service().RunOnceAsync(Ct);

        _serviceLog
            .Entries.Should()
            .ContainSingle()
            .Which.Should()
            .Match<CapturingLogger<OpenPaymentFollowUpService>.Entry>(e =>
                e.LogLevel == LogLevel.Information
                && e.Message == "Followed up 0 card payments; GOV.UK Pay could not be asked about 0"
            );
    }

    [Fact]
    public async Task Each_payment_picked_up_is_logged_with_why()
    {
        var open = Seed("govpay-open", TimeSpan.FromMinutes(20));
        _govPay.States["govpay-open"] = ("failed", "P0030", 32800);
        var orphan = Seed(govUkPayId: null, TimeSpan.FromMinutes(20));
        var notTold = Seed("govpay-paid", TimeSpan.FromMinutes(20), paid: true);

        await Service().RunOnceAsync(Ct);

        _serviceLog
            .Entries.Where(e => e.LogLevel == LogLevel.Information)
            .Select(e => e.Message)
            .Should()
            .BeEquivalentTo(
                $"Card payment follow-up picked up payment {open.PaymentId}: open in GOV.UK Pay",
                $"Card payment follow-up picked up payment {orphan.PaymentId}: never given a GOV.UK Pay id",
                $"Card payment follow-up picked up payment {notTold.PaymentId}: Case Management not told",
                "Followed up 3 card payments; GOV.UK Pay could not be asked about 0"
            );
    }

    // RA-844: a payment that never reached GOV.UK Pay, or couldn't be started, is counted and alerted on as a failure.
    [Fact]
    public async Task A_payment_closed_as_failed_logs_its_outcome_like_any_other_failure()
    {
        var payment = Seed(govUkPayId: null, TimeSpan.FromMinutes(20));

        await Lifecycle().FailAsync(payment, null);

        _lifecycleLog
            .Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.Contains("ended Error"))
            .Which.Message.Should()
            .Contain(payment.PaymentId);
    }

    [Fact]
    public async Task A_payment_the_operator_never_came_back_to_is_recorded_as_paid_and_Case_Management_is_told()
    {
        var payment = Seed("govpay-left", TimeSpan.FromMinutes(20));
        _govPay.States["govpay-left"] = ("success", null, 32800);

        await Service().RunOnceAsync(Ct);

        var stored = Stored(payment);
        stored.Paid.Should().BeTrue();
        stored.Status.Should().Be(PaymentStatus.Succeeded);
        stored.History.Should().ContainSingle(h => h.Source == PaymentHistorySources.FollowUp);
        stored.Applications.Single().CaseManagementNotifiedAt.Should().NotBeNull();
        await _caseWorking
            .Received(1)
            .RecordCardPaymentAsync(
                payment.Applications[0].WorkItemId!.Value,
                Arg.Is<CardPaymentNotice>(n => n.AmountPence == 32800 && n.PaymentReference == "PR/PK/EXP/50030"),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task An_attempt_that_ended_unpaid_is_recorded_as_such_and_Case_Management_is_not_told()
    {
        var payment = Seed("govpay-declined", TimeSpan.FromMinutes(20));
        _govPay.States["govpay-declined"] = ("failed", "P0010", null);

        await Service().RunOnceAsync(Ct);

        var stored = Stored(payment);
        stored.Finished.Should().BeTrue();
        stored.Paid.Should().BeFalse();
        stored.Status.Should().Be(PaymentStatus.Declined);
        await _caseWorking
            .DidNotReceiveWithAnyArgs()
            .RecordCardPaymentAsync(default, default!, Ct);
    }

    // RA-920 (F3): an attempt the service asked GOV.UK Pay to cancel so the operator could start a new one is not a
    // failure, whichever check records it cancelled, so the failure alerts (which match "ended") don't fire for it.
    [Fact]
    public async Task An_attempt_the_service_cancelled_to_start_a_new_payment_is_not_logged_as_a_failure()
    {
        var payment = Seed(
            "govpay-cancelled",
            TimeSpan.FromMinutes(20),
            cancelRequestedAt: _clock.GetUtcNow().UtcDateTime.AddMinutes(-15)
        );
        _govPay.States["govpay-cancelled"] = ("cancelled", "P0040", null);

        await Service().RunOnceAsync(Ct);

        Stored(payment).Status.Should().Be(PaymentStatus.CancelledByService);
        _lifecycleLog.Entries.Should().NotContain(e => e.Message.Contains("ended"));
        _lifecycleLog
            .Entries.Should()
            .ContainSingle(e => e.Message.Contains("cancelled to start a new payment"))
            .Which.LogLevel.Should()
            .Be(LogLevel.Information);
    }

    // Cancelled any other way (in GOV.UK Pay's admin tool, say) is still a failed payment, logged and alerted on.
    [Fact]
    public async Task An_attempt_cancelled_outside_the_service_is_still_logged_as_ended()
    {
        Seed("govpay-cancelled", TimeSpan.FromMinutes(20));
        _govPay.States["govpay-cancelled"] = ("cancelled", "P0040", null);

        await Service().RunOnceAsync(Ct);

        _lifecycleLog
            .Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.Contains("ended CancelledByService"));
        _lifecycleLog.Entries.Should().NotContain(e => e.Message.Contains("cancelled to start a new payment"));
    }

    [Fact]
    public async Task An_attempt_the_operator_may_still_be_paying_is_left_alone()
    {
        var payment = Seed("govpay-recent", TimeSpan.FromMinutes(1));
        _govPay.States["govpay-recent"] = ("success", null, 32800);

        await Service().RunOnceAsync(Ct);

        Stored(payment).Paid.Should().BeFalse();
        Stored(payment).History.Should().BeEmpty();
    }

    [Fact]
    public async Task Case_Management_is_told_again_about_a_paid_payment_it_missed()
    {
        var payment = Seed("govpay-paid", TimeSpan.FromMinutes(1), paid: true);

        await Service().RunOnceAsync(Ct);

        Stored(payment).Applications.Single().CaseManagementNotifiedAt.Should().NotBeNull();
        await _caseWorking
            .Received(1)
            .RecordCardPaymentAsync(Arg.Any<Guid>(), Arg.Any<CardPaymentNotice>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_payment_Case_Management_already_has_or_refused_is_not_sent_again()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        Seed("govpay-told", TimeSpan.FromMinutes(30), paid: true, notified: now);
        Seed("govpay-refused", TimeSpan.FromMinutes(30), paid: true, rejected: now);

        await Service().RunOnceAsync(Ct);

        await _caseWorking
            .DidNotReceiveWithAnyArgs()
            .RecordCardPaymentAsync(default, default!, Ct);
    }

    [Fact]
    public async Task An_attempt_that_never_reached_GOV_UK_Pay_is_closed()
    {
        var payment = Seed(govUkPayId: null, TimeSpan.FromMinutes(20));

        await Service().RunOnceAsync(Ct);

        var stored = Stored(payment);
        stored.Finished.Should().BeTrue();
        stored.Paid.Should().BeFalse();
        stored.History.Should().ContainSingle(h => h.Source == PaymentHistorySources.Orphaned);
    }

    [Fact]
    public async Task When_GOV_UK_Pay_cannot_be_asked_the_attempt_stays_open_for_next_time()
    {
        var payment = Seed("govpay-down", TimeSpan.FromMinutes(20));
        _govPay.GetThrows = new HttpRequestException("down");

        await Service().RunOnceAsync(Ct);

        var stored = Stored(payment);
        stored.Finished.Should().BeFalse();
        stored.Paid.Should().BeFalse();
    }

    [Fact]
    public async Task An_attempt_GOV_UK_Pay_keeps_answering_with_an_error_goes_to_the_back_and_stays_open()
    {
        _config.FollowUpBatchSize = 1;
        var missing = Seed("govpay-missing", TimeSpan.FromMinutes(30));
        var waiting = Seed("govpay-waiting", TimeSpan.FromMinutes(20));
        _govPay.GetHttpStatuses["govpay-missing"] = 404;
        _govPay.States["govpay-waiting"] = ("success", null, 32800);
        var service = Service();

        await service.RunOnceAsync(Ct);

        var stored = Stored(missing);
        stored.Finished.Should().BeFalse();
        stored.Version.Should().Be(missing.Version);
        stored.History.Should().BeEmpty();
        stored.UpdatedAt.Should().BeAfter(missing.UpdatedAt);
        Stored(waiting).Paid.Should().BeFalse();

        await service.RunOnceAsync(Ct);

        Stored(waiting).Paid.Should().BeTrue();
        Stored(missing).Finished.Should().BeFalse();
    }

    [Fact]
    public async Task An_orphan_another_instance_closed_first_is_not_logged_as_an_error()
    {
        var orphan = Seed(govUkPayId: null, TimeSpan.FromMinutes(20));
        var first = Stored(orphan);
        var second = Stored(orphan);

        await Lifecycle().FollowUpAsync([first], Ct);
        await Lifecycle().FollowUpAsync([second], Ct);

        Stored(orphan).Finished.Should().BeTrue();
        Stored(orphan).History.Should().ContainSingle(h => h.Source == PaymentHistorySources.Orphaned);
        Errors.Should().BeEmpty();
        _lifecycleLog.Entries.Should().Contain(e => e.LogLevel == LogLevel.Information && e.Message.Contains("already finished"));
    }

    [Fact]
    public async Task An_orphan_that_could_not_be_closed_and_is_still_open_is_logged_as_an_error()
    {
        var orphan = Seed(govUkPayId: null, TimeSpan.FromMinutes(20));
        _store.RefuseUpdates = 1;

        await Lifecycle().FollowUpAsync([Stored(orphan)], Ct);

        Stored(orphan).Finished.Should().BeFalse();
        Errors.Should().ContainSingle().Which.Message.Should().Contain("could not be marked as an error");
    }

    [Fact]
    public async Task A_refusal_two_instances_both_get_is_logged_at_Error_once()
    {
        _caseWorking
            .RecordCardPaymentAsync(Arg.Any<Guid>(), Arg.Any<CardPaymentNotice>(), Arg.Any<CancellationToken>())
            .Returns(CardPaymentNoticeResult.Rejected);
        var payment = Seed("govpay-refused-twice", TimeSpan.FromMinutes(20), paid: true);
        var first = Stored(payment);
        var second = Stored(payment);

        await Lifecycle().FollowUpAsync([first], Ct);
        await Lifecycle().FollowUpAsync([second], Ct);

        Stored(payment).Applications.Single().CaseManagementRejectedAt.Should().NotBeNull();
        Errors.Should().ContainSingle().Which.Message.Should().Contain("needs marking as paid by hand");
        _lifecycleLog.Entries.Should().Contain(e => e.LogLevel == LogLevel.Information && e.Message.Contains("already recorded"));
    }

    [Fact]
    public async Task A_refusal_whose_save_is_lost_is_not_logged_at_Error_until_it_is_saved()
    {
        _caseWorking
            .RecordCardPaymentAsync(Arg.Any<Guid>(), Arg.Any<CardPaymentNotice>(), Arg.Any<CancellationToken>())
            .Returns(CardPaymentNoticeResult.Rejected);
        var payment = Seed("govpay-refused-lost", TimeSpan.FromMinutes(20), paid: true);
        _store.RefuseUpdates = 1;

        await Service().RunOnceAsync(Ct);

        Errors.Should().BeEmpty();
        Stored(payment).Applications.Single().CaseManagementRejectedAt.Should().BeNull();

        await Service().RunOnceAsync(Ct);

        Errors.Should().ContainSingle().Which.Message.Should().Contain("needs marking as paid by hand");
        Stored(payment).Applications.Single().CaseManagementRejectedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Turned_off_it_follows_nothing_up()
    {
        _config.FollowUpInterval = TimeSpan.Zero;
        var payment = Seed("govpay-off", TimeSpan.FromMinutes(20));
        _govPay.States["govpay-off"] = ("success", null, 32800);
        var service = Service();

        await service.StartAsync(Ct);
        // Turned off, the loop ends at once; turned on, it would wait on the timer and this would time out.
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        // And moving the clock on, as the interval test does, follows nothing up.
        var deadline = DateTime.UtcNow.AddSeconds(1);
        while (DateTime.UtcNow < deadline)
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(20, Ct);
        }
        await service.StopAsync(Ct);

        Stored(payment).Paid.Should().BeFalse();
    }

    [Fact]
    public async Task On_its_interval_it_follows_up_without_anyone_opening_a_page()
    {
        _config.FollowUpInterval = TimeSpan.FromMinutes(5);
        var payment = Seed("govpay-timer", TimeSpan.FromMinutes(20));
        _govPay.States["govpay-timer"] = ("success", null, 32800);
        var service = Service();

        // The service starts its loop on another thread, so the clock moves on until the timer has fired.
        await service.StartAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!Stored(payment).Paid && DateTime.UtcNow < deadline)
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(20, Ct);
        }
        await service.StopAsync(Ct);

        Stored(payment).Paid.Should().BeTrue();
    }

    // RA-860: a service with no API key set can't be asked; the other service's payments are still followed up.
    [Fact]
    public async Task A_service_with_no_key_does_not_stop_the_other_services_payments_being_followed_up()
    {
        var welsh = Seed("govpay-nrw", TimeSpan.FromMinutes(20), service: "NRW");
        var english = Seed("govpay-ea", TimeSpan.FromMinutes(20), service: "EA");
        _govPay.GetThrowsIn["NRW"] = new GovPayNotConfiguredException("NRW");
        _govPay.States["govpay-ea"] = ("success", null, 32800);

        await Service().RunOnceAsync(Ct);

        _govPay.CheckedIn.Should().BeEquivalentTo(["NRW", "EA"]);
        Errors.Should().ContainSingle(e => e.Message.Contains("(NRW) is not configured"));
        Stored(english).Paid.Should().BeTrue();
        Stored(welsh).Finished.Should().BeFalse();
        Stored(welsh).History.Should().BeEmpty();
    }

    // RA-860: one with no service recorded isn't guessed at: it is logged as an error and left unknown.
    [Fact]
    public async Task A_payment_with_no_service_recorded_is_not_asked_about_and_is_logged_as_an_error()
    {
        var payment = Seed("govpay-old", TimeSpan.FromMinutes(20), service: null);
        _govPay.States["govpay-old"] = ("success", null, 32800);

        await Service().RunOnceAsync(Ct);

        _govPay.CheckedIn.Should().BeEmpty();
        Errors.Should().ContainSingle(e => e.Message.Contains("has no GOV.UK Pay service recorded"));
        Stored(payment).Paid.Should().BeFalse();
    }
}
