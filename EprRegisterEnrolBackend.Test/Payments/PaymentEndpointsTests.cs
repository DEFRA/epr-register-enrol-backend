using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.AccreditationChanges;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.Payments;

// RA-600: paying for a submitted in-year change by card through GOV.UK Pay (a fake here), returning from it, and the
// payment status the operator's pages read. Org 50019's seeded accreditation, with requests seeded straight into the
// change-request store.
public sealed class PaymentEndpointsTests : IDisposable
{
    private const int Year = 2026;
    private static readonly string Org = DevExporterOrg.InYearChange.OrganisationId;
    private static readonly string AppId = DevExporterAccreditationSeedService
        .ApplicationIdFor(DevExporterOrg.InYearChange, Year)
        .ToString();
    private static readonly string Base = $"/api/v1/accreditation-changes/{Org}/{AppId}";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakePaymentPersistence _payments = new();
    private readonly FakeGovPayClient _govPay = new();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly CapturingLogger<PaymentLifecycle> _lifecycleLog = new();
    private PaymentTestFactory? _factory;
    private HttpClient? _client;

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private sealed class PaymentTestFactory(
        FakePaymentPersistence payments,
        FakeGovPayClient govPay,
        TimeProvider clock,
        ILogger<PaymentLifecycle> lifecycleLog,
        int? cardLimitPence,
        bool nrwKeySet,
        bool nrwEnabled
    ) : AccreditationChangeTestFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("GovPay:FrontendBaseUrl", "http://frontend.test");
            // RA-860: card payment is only offered for an agency whose GOV.UK Pay key is set. RA-941: every
            // agency's key is given here, null for not set, and added last, so a GOV_PAY__{agency}__API_KEY in the
            // environment of the machine running the tests can't stand in for one.
            builder.ConfigureAppConfiguration(config =>
                config.AddInMemoryCollection(
                    PaymentRules.CardRegulatorCodes.ToDictionary(
                        GovPayConfig.ApiKeyConfigKey,
                        code =>
                            code switch
                            {
                                "EA" => "test-ea-key",
                                "NRW" when nrwKeySet => "test-nrw-key",
                                _ => (string?)null,
                            }
                    )
                )
            );
            // RA-891: and only while the agency's card payments are turned on.
            builder.UseSetting("GovPay:CardPaymentsEnabled:EA", "true");
            builder.UseSetting("GovPay:CardPaymentsEnabled:NRW", nrwEnabled ? "true" : "false");
            // Unless a test sets its own, the limit appsettings.json ships with.
            if (cardLimitPence is { } limit)
                builder.UseSetting(
                    "GovPay:CardLimitPence",
                    limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
                );
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IPaymentPersistence>(payments);
                services.AddSingleton<IGovPayClient>(govPay);
                services.AddSingleton(clock);
                services.AddSingleton(lifecycleLog);
            });
        }
    }

    private HttpClient Client(
        Nation nation = Nation.England,
        int? cardLimitPence = null,
        bool nrwKeySet = true,
        bool nrwEnabled = true,
        bool exporter = true
    )
    {
        _factory = new PaymentTestFactory(_payments, _govPay, _clock, _lifecycleLog, cardLimitPence, nrwKeySet, nrwEnabled);
        var accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearChange, Year);
        accreditation.Nation = nation;
        accreditation.IsExporter = exporter;
        _factory.FakePersistence.Seed(accreditation);
        _factory
            .MockCaseWorkingAdapter.RecordCardPaymentAsync(
                Arg.Any<Guid>(),
                Arg.Any<CardPaymentNotice>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(CardPaymentNoticeResult.Recorded);
        _client = _factory.CreateClient();
        return _client;
    }

    private AccreditationChangeRequest Seed(params (int Charge, ChangeItemStatus Status)[] items) =>
        Seed(ChangeRequestStatus.Submitted, items);

    private AccreditationChangeRequest Seed(
        ChangeRequestStatus status,
        params (int Charge, ChangeItemStatus Status)[] items
    ) => Seed(status, "PR/PK/EXP/50019", items);

    private AccreditationChangeRequest Seed(
        ChangeRequestStatus status,
        string? paymentReference,
        params (int Charge, ChangeItemStatus Status)[] items
    )
    {
        var request = new AccreditationChangeRequest
        {
            OrganisationId = Org,
            ApplicationId = AppId,
            MaterialType = MaterialType.Plastic,
            Year = Year,
            Status = status,
            PaymentReference = paymentReference,
            Sites =
            [
                .. items.Select(
                    (item, i) =>
                        new ChangeRequestSite
                        {
                            SiteId = 901910 + i,
                            OrsId = $"00{i + 5}",
                            SiteName = $"Site {i + 1}",
                            Status = item.Status,
                            ChargePence = item.Charge,
                            CaseManagementReference = $"IYC-ORS-2026-0000{i + 1}",
                            CaseManagementWorkItemId = Guid.NewGuid(),
                        }
                ),
            ],
        };
        request.SetSubmissionReferences(["SUB-2026-0001"]);
        _factory!.FakeChangeRequests.Seed(request);
        return request;
    }

    private static (int, ChangeItemStatus) Charged => (32800, ChangeItemStatus.Submitted);
    private static (int, ChangeItemStatus) Free => (0, ChangeItemStatus.Submitted);

    private PaymentRecord SeedPayment(
        AccreditationChangeRequest request,
        PaymentMethod method,
        PaymentStatus status,
        bool finished,
        int itemCount = 1,
        string? govUkPayId = "govpay-seeded",
        DateTime? createdAt = null,
        string? govUkPayService = "EA",
        string? returnToken = null,
        DateTime? cancelRequestedAt = null,
        CancelReason? cancelReason = null
    )
    {
        var payment = new PaymentRecord
        {
            PaymentId = Guid.NewGuid().ToString(),
            OrganisationId = Org,
            Purpose = "OrsChange",
            Regulator = new PaymentRegulator { Code = "EA", Nation = "GB-ENG" },
            Applications =
            [
                .. request
                    .Sites.Take(itemCount)
                    .Select(s => new PaymentApplication
                    {
                        Legacy = new PaymentLegacyLink { RequestId = request.RequestId, ItemId = s.ItemId },
                        ApplicationReference = s.CaseManagementReference,
                        WorkItemId = s.CaseManagementWorkItemId,
                        ChargePence = s.ChargePence ?? 0,
                    }),
            ],
            AmountPence = 32800 * itemCount,
            Method = method,
            Status = status,
            Finished = finished,
            Paid = PaymentStatusRules.IsPaid(status),
            GovUkPay =
                method == PaymentMethod.GovUkPay
                    ? new GovUkPayDetails
                    {
                        Service = govUkPayService,
                        Account = "test",
                        ReturnTokenHash = returnToken is null
                            ? $"sha256:{Guid.NewGuid()}"
                            : PaymentEndpoints.Hash(returnToken),
                        PaymentId = govUkPayId,
                        CancelRequestedAt = cancelRequestedAt,
                        CancelReason = cancelReason,
                    }
                    : null,
            CreatedAt = createdAt ?? DateTime.UtcNow.AddMinutes(-5),
            UpdatedAt = createdAt ?? DateTime.UtcNow.AddMinutes(-5),
        };
        _payments.Seed(payment);
        return payment;
    }

    private Task<HttpResponseMessage> Create(AccreditationChangeRequest request) =>
        _client!.PostAsync($"{Base}/requests/{request.RequestId}/payments", null, Ct);

    private Task<HttpResponseMessage> CancelOpen(AccreditationChangeRequest request) =>
        _client!.PostAsync($"{Base}/requests/{request.RequestId}/payments/cancel-open", null, Ct);

    private static async Task<string?> ProblemTitle(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString();

    private string ReturnToken() => _govPay.Created[^1].ReturnUrl.Split('/')[^1];

    // --- Creating a card payment (RA-719) ---

    [Fact]
    public async Task Create_starts_a_GOV_UK_Pay_payment_for_the_whole_charge_and_records_it()
    {
        Client();
        var request = Seed(Charged, Charged, Free);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<CreatePaymentResponse>(Json, Ct);
        body!.NextUrl.Should().Be(FakeGovPayClient.NextUrl);
        var (amount, reference, description, returnUrl) = _govPay.Created.Single();
        amount.Should().Be(65600);
        reference.Should().Be("PR/PK/EXP/50019");
        description.Should().Contain("add 2 new overseas reprocessing sites").And.Contain("£328 each");
        // Straight to the manage path's page for the request, which needs no frontend session of its own.
        returnUrl.Should().StartWith(ManageReturnUrl(request));

        var payment = _payments.All.Single();
        payment.Status.Should().Be(PaymentStatus.Created);
        payment.Applications.Select(a => a.ApplicationReference)
            .Should()
            .Equal("IYC-ORS-2026-00001", "IYC-ORS-2026-00002");
        payment.GovUkPay!.PaymentId.Should().Be("govpay1");
        payment.GovUkPay.ReturnTokenHash.Should().Be(PaymentEndpoints.Hash(ReturnToken()));
        payment.SubmissionReference.Should().Be("SUB-2026-0001");
        payment.Attempt.Should().Be(1);
        _govPay.Languages.Should().Equal("en");
    }

    private static string ManageReturnUrl(AccreditationChangeRequest request) =>
        $"http://frontend.test/manage/{Org}/{DevExporterOrg.InYearChange.RegistrationNumberFor(Year)}/{DevExporterOrg.InYearChange.Material}/change-applications/{request.RequestId}/payment/return/";

    // A tonnage band upgrade never opens the overseas sites page, so it has no session for the accreditation-keyed
    // address to read.
    [Fact]
    public async Task A_tonnage_band_upgrade_returns_to_the_manage_path()
    {
        Client();
        var request = SeedTonnage();

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        _govPay.Created.Single().ReturnUrl.Should().StartWith(ManageReturnUrl(request));
    }

    // Legacy data without the numbers the manage path is keyed by returns to the accreditation-keyed address, which
    // the frontend still serves.
    [Theory]
    [InlineData(null, "R26EX0500190001PL")]
    [InlineData(50019, null)]
    [InlineData(50019, " ")]
    public void Return_url_falls_back_to_the_accreditation_path_without_the_organisation_or_registration_number(
        int? organisationNumber,
        string? registrationNumber
    )
    {
        var accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearChange, Year);
        accreditation.OrgId = organisationNumber;
        accreditation.RegistrationReference = registrationNumber;

        PaymentEndpoints
            .ReturnUrl("http://frontend.test/", "req-1", accreditation, "tok")
            .Should()
            .Be($"http://frontend.test/accreditation/manage-overseas-sites/{AppId}/payment/return/tok");
    }

    [Fact]
    public void Return_url_escapes_the_registration_number_and_request_id()
    {
        var accreditation = new AccreditationApplicationModel
        {
            OrganisationId = Org,
            Year = Year,
            MaterialType = MaterialType.Glass,
            OrgId = 50019,
            RegistrationReference = "R26/EX",
        };

        PaymentEndpoints
            .ReturnUrl("http://frontend.test", "req 1", accreditation, "tok")
            .Should()
            .Be("http://frontend.test/manage/50019/R26%2FEX/Glass/change-applications/req%201/payment/return/tok");
    }

    // GOV.UK Pay's pages follow the operator's language: Welsh when asked, English otherwise.
    [Theory]
    [InlineData("?language=cy", "cy")]
    [InlineData("?language=CY", "cy")]
    [InlineData("?language=fr", "en")]
    [InlineData("", "en")]
    public async Task Create_asks_GOV_UK_Pay_for_the_operators_language(string query, string expected)
    {
        Client();
        var request = Seed(Charged);

        (await _client!.PostAsync($"{Base}/requests/{request.RequestId}/payments{query}", null, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);

        _govPay.Languages.Should().Equal(expected);
    }

    [Fact]
    public async Task Create_is_404_for_a_request_that_is_not_submitted()
    {
        Client();
        var request = Seed(ChangeRequestStatus.InProgress, Charged);

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client!.PostAsync($"{Base}/requests/unknown/payments", null, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Create_refuses_a_request_with_nothing_to_pay()
    {
        Client();
        var request = Seed(Free, (32800, ChangeItemStatus.Rejected), (32800, ChangeItemStatus.Withdrawn));

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _govPay.Created.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Nation.Scotland)]
    [InlineData(Nation.NorthernIreland)]
    public async Task Create_refuses_a_regulator_GOV_UK_Pay_does_not_serve(Nation nation)
    {
        Client(nation);
        var request = Seed(Charged);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.CardNotAvailableTitle);
        (await Status(request)).GetProperty("cardAvailable").GetBoolean().Should().BeFalse();
        _govPay.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_charges_NRW_operators_too()
    {
        Client(Nation.Wales);
        var request = Seed(Charged);

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        _payments.All.Single().Regulator.Code.Should().Be("NRW");
    }

    // RA-860: each agency's own GOV.UK Pay service takes its payments, and the payment records which.
    [Theory]
    [InlineData(Nation.England, "EA")]
    [InlineData(Nation.Wales, "NRW")]
    public async Task Create_takes_the_payment_in_the_agencys_own_GOV_UK_Pay_service(Nation nation, string service)
    {
        Client(nation);
        var request = Seed(Charged);

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        _govPay.CreatedIn.Should().Equal(service);
        _payments.All.Single().GovUkPay!.Service.Should().Be(service);
    }

    [Fact]
    public async Task Return_checks_the_payment_in_the_GOV_UK_Pay_service_that_took_it()
    {
        Client(Nation.Wales);
        var request = Seed(Charged);
        await Create(request);
        _govPay.States["govpay1"] = ("success", null, 32800);

        (await Return(ReturnToken())).GetProperty("paid").GetBoolean().Should().BeTrue();

        _govPay.CheckedIn.Should().NotBeEmpty().And.OnlyContain(s => s == "NRW");
    }

    // RA-860: a card payment with no service recorded can't be asked about, so a new one can't start either.
    [Fact]
    public async Task Create_cannot_confirm_an_open_attempt_with_no_service_recorded()
    {
        Client(Nation.Wales);
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false, govUkPayService: null);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.StatusUnknownTitle);
        _govPay.CheckedIn.Should().BeEmpty();
    }

    // RA-860: an agency part way through set-up, with no GOV.UK Pay key yet, is offered bank transfer only.
    [Fact]
    public async Task Card_is_not_offered_or_started_for_an_agency_whose_GOV_UK_Pay_key_is_not_set()
    {
        Client(Nation.Wales, nrwKeySet: false);
        var request = Seed(Charged);

        (await Status(request)).GetProperty("cardAvailable").GetBoolean().Should().BeFalse();
        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.CardNotAvailableTitle);
        _payments.All.Should().BeEmpty();
        _govPay.CreatedIn.Should().BeEmpty();
    }

    [Fact]
    public async Task Card_is_still_offered_for_the_other_agency_when_one_key_is_not_set()
    {
        Client(Nation.England, nrwKeySet: false);
        var request = Seed(Charged);

        (await Status(request)).GetProperty("cardAvailable").GetBoolean().Should().BeTrue();
        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        _govPay.CreatedIn.Should().Equal("EA");
    }

    // RA-891 AC01, AC02: an agency whose card payments are turned off gets bank transfer only, as SEPA and NIEA do.
    [Fact]
    public async Task Card_is_not_offered_or_started_for_an_agency_whose_card_payments_are_turned_off()
    {
        Client(Nation.Wales, nrwEnabled: false);
        var request = Seed(Charged);

        (await Status(request)).GetProperty("cardAvailable").GetBoolean().Should().BeFalse();
        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.CardNotAvailableTitle);
        _payments.All.Should().BeEmpty();
        _govPay.CreatedIn.Should().BeEmpty();
    }

    // RA-891 AC05
    [Fact]
    public async Task Card_is_still_offered_for_the_other_agency_when_one_is_turned_off()
    {
        Client(Nation.England, nrwEnabled: false);
        var request = Seed(Charged);

        (await Status(request)).GetProperty("cardAvailable").GetBoolean().Should().BeTrue();
        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        _govPay.CreatedIn.Should().Equal("EA");
    }

    // RA-891 AC06: turning an agency off stops new card payments only; one already started is still checked and
    // completed.
    [Fact]
    public async Task A_card_payment_started_before_its_agency_was_turned_off_still_completes()
    {
        Client(Nation.Wales, nrwEnabled: false);
        var request = Seed(Charged);
        var card = SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.InProgress,
            finished: false,
            govUkPayService: "NRW"
        );
        _govPay.States["govpay-seeded"] = ("success", null, 32800);

        (await Status(request, verify: true)).GetProperty("state").GetString().Should().Be("Paid");

        _govPay.CheckedIn.Should().Contain("NRW");
        _payments.All.Single(p => p.PaymentId == card.PaymentId).Status.Should().Be(PaymentStatus.Succeeded);
    }

    // RA-860: a missing key is asked about last, so an already-paid request still says so.
    [Fact]
    public async Task Create_says_already_paid_before_card_is_not_available()
    {
        Client(Nation.Wales, nrwKeySet: false);
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.Offline, PaymentStatus.Received, finished: true, govUkPayId: null);

        (await ProblemTitle(await Create(request))).Should().Be(PaymentEndpoints.AlreadyPaidTitle);
    }

    [Fact]
    public async Task Create_refuses_a_charge_over_the_configured_card_limit()
    {
        Client(cardLimitPence: 50000);
        var request = Seed(Charged, Charged);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.OverCardLimitTitle);
        _govPay.Created.Should().BeEmpty();
    }

    // RA-934 AC02: GOV.UK Pay's £50,000 card limit, as shipped, takes a charge of exactly £50,000.
    [Fact]
    public async Task Create_takes_a_charge_of_exactly_the_50000_pound_card_limit()
    {
        Client();
        var request = Seed((5_000_000, ChangeItemStatus.Submitted));

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _govPay.Created.Single().Amount.Should().Be(5_000_000);
    }

    // RA-934 AC03: a penny over £50,000 is bank transfer only.
    [Fact]
    public async Task Create_refuses_a_charge_a_penny_over_the_50000_pound_card_limit()
    {
        Client();
        var request = Seed((5_000_001, ChangeItemStatus.Submitted));

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.OverCardLimitTitle);
        _govPay.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_refuses_a_request_already_paid()
    {
        Client();
        var request = Seed(Charged, Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.Succeeded, finished: true, itemCount: 2);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.AlreadyPaidTitle);
    }

    [Fact]
    public async Task Create_refuses_card_once_a_bank_transfer_is_being_recorded_for_part_of_it()
    {
        Client();
        var request = Seed(Charged, Charged);
        SeedPayment(request, PaymentMethod.Offline, PaymentStatus.Received, finished: true, govUkPayId: null);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.PayingByBankTransferTitle);
    }

    [Fact]
    public async Task Create_counts_an_item_duly_made_with_no_payment_record_as_paid()
    {
        Client();
        var request = Seed((32800, ChangeItemStatus.DulyMade), Charged);

        var response = await Create(request);

        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.PayingByBankTransferTitle);
    }

    // RA-920: an operator who left GOV.UK Pay without finishing can pay again straight away. The unfinished attempt
    // is cancelled with GOV.UK Pay (no money is taken for it) and a new one started.
    [Fact]
    public async Task Create_cancels_an_unfinished_earlier_attempt_and_starts_a_new_one()
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _govPay.Cancelled.Should().Equal("govpay-seeded");
        var cancelled = _payments.All.Single(p => p.PaymentId == earlier.PaymentId);
        cancelled.Status.Should().Be(PaymentStatus.CancelledByService);
        cancelled.Finished.Should().BeTrue();
        cancelled.GovUkPay!.State!.Code.Should().Be("P0040");
        cancelled.History.Should().ContainSingle(h => h.Source == PaymentHistorySources.Cancel);
        cancelled.GovUkPay.CancelReason.Should().Be(CancelReason.NewPayment);
        var created = _payments.All.Single(p => p.PaymentId != earlier.PaymentId);
        created.Status.Should().Be(PaymentStatus.Created);
        created.Attempt.Should().Be(2);
        _govPay.Created.Should().ContainSingle();
    }

    // RA-920: GOV.UK Pay won't cancel a payment it has finished (400 P0501) or is authorising (409 P0502); read
    // again, one since paid is paid.
    [Theory]
    [InlineData(400)]
    [InlineData(409)]
    public async Task Create_says_already_paid_when_GOV_UK_Pay_will_not_cancel_an_attempt_it_has_since_taken(int answer)
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("submitted", null, null);
        _govPay.CancelHttpStatuses["govpay-seeded"] = answer;
        // Authorised between the recheck and the cancel.
        _govPay.Cancelling = id => _govPay.States[id] = ("success", null, 32800);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.AlreadyPaidTitle);
        var stored = _payments.All.Single();
        stored.PaymentId.Should().Be(earlier.PaymentId);
        stored.Status.Should().Be(PaymentStatus.Succeeded);
        stored.Applications.Single().CaseManagementNotifiedAt.Should().NotBeNull();
        _govPay.Created.Should().BeEmpty();
    }

    // RA-920: a card being authorised can't be cancelled (409 P0502); the operator is asked to wait.
    [Theory]
    [InlineData(400)]
    [InlineData(409)]
    public async Task Create_says_in_progress_when_GOV_UK_Pay_will_not_cancel_an_attempt_still_being_paid(int answer)
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("submitted", null, null);
        _govPay.CancelHttpStatuses["govpay-seeded"] = answer;

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.InProgressTitle);
        var stored = _payments.All.Single();
        stored.PaymentId.Should().Be(earlier.PaymentId);
        stored.Finished.Should().BeFalse();
        stored.History.Should().ContainSingle(h => h.Source == PaymentHistorySources.Cancel);
        _govPay.Created.Should().BeEmpty();
        _lifecycleLog.Entries.Should().NotContain(e => e.LogLevel == LogLevel.Warning);
    }

    // RA-920: a refusal to cancel with any other GOV.UK Pay code is still read again, but logged, as it isn't one
    // GOV.UK Pay documents for a payment past the point it can be cancelled.
    [Theory]
    [InlineData(400, "P0999")]
    [InlineData(409, "P0501")]
    public async Task Create_logs_an_unexpected_refusal_to_cancel_and_reads_the_attempt_again(int answer, string code)
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("submitted", null, null);
        _govPay.CancelHttpStatuses["govpay-seeded"] = answer;
        _govPay.CancelErrorCodes["govpay-seeded"] = code;

        var response = await Create(request);

        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.InProgressTitle);
        _payments.All.Single().History.Should().ContainSingle(h => h.Source == PaymentHistorySources.Cancel);
        _lifecycleLog
            .Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning)
            .Which.Message.Should()
            .ContainAll($"HTTP {answer}", code, earlier.PaymentId, "(EA)");
    }

    // RA-920, RA-777 AC08: cancelled, but GOV.UK Pay then can't say how it stands, so nothing new is started.
    [Fact]
    public async Task Create_cannot_confirm_an_earlier_attempt_GOV_UK_Pay_cancels_but_cannot_then_read()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        _govPay.Cancelling = id => _govPay.GetHttpStatuses[id] = 500;

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.StatusUnknownTitle);
        _govPay.Cancelled.Should().Equal("govpay-seeded");
        _govPay.Created.Should().BeEmpty();
    }

    // RA-920: nothing is cancelled for a request refused anyway, over the card limit or with card payments off; its
    // open attempt expires in GOV.UK Pay.
    [Fact]
    public async Task Create_does_not_cancel_an_earlier_attempt_for_a_request_over_the_card_limit()
    {
        Client(cardLimitPence: 50000);
        var request = Seed(Charged, Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false, itemCount: 2);
        _govPay.States["govpay-seeded"] = ("started", null, null);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.OverCardLimitTitle);
        _govPay.Cancelled.Should().BeEmpty();
        _govPay.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_does_not_cancel_an_earlier_attempt_for_an_agency_whose_card_payments_are_turned_off()
    {
        Client(Nation.Wales, nrwEnabled: false);
        var request = Seed(Charged);
        SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.InProgress,
            finished: false,
            govUkPayService: "NRW"
        );
        _govPay.States["govpay-seeded"] = ("started", null, null);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.CardNotAvailableTitle);
        _govPay.Cancelled.Should().BeEmpty();
        _govPay.Created.Should().BeEmpty();
    }

    // RA-920: one that finished unpaid between the recheck and the cancel no longer blocks a new attempt.
    [Fact]
    public async Task Create_starts_a_new_attempt_when_GOV_UK_Pay_will_not_cancel_one_that_has_since_failed()
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        _govPay.CancelHttpStatuses["govpay-seeded"] = 400;
        _govPay.Cancelling = id => _govPay.States[id] = ("failed", "P0010", null);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _payments.All.Single(p => p.PaymentId == earlier.PaymentId).Status.Should().Be(PaymentStatus.Declined);
        _govPay.Created.Should().ContainSingle();
    }

    // RA-920, RA-777 AC08: when GOV.UK Pay can't cancel the earlier attempt or say how it stands, nothing is started.
    [Theory]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task Create_cannot_confirm_an_earlier_attempt_GOV_UK_Pay_answers_an_error_cancelling(int answer)
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        _govPay.CancelHttpStatuses["govpay-seeded"] = answer;

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.StatusUnknownTitle);
        _payments.All.Single().Finished.Should().BeFalse();
        _govPay.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_cannot_confirm_an_earlier_attempt_when_GOV_UK_Pay_cannot_be_reached_to_cancel_it()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        _govPay.CancelThrows = new HttpRequestException("down");

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.StatusUnknownTitle);
        _govPay.Created.Should().BeEmpty();
    }

    // RA-860, RA-920: a service with no API key set can't be asked to cancel; that is logged as an error, not as
    // GOV.UK Pay being unreachable, and the earlier attempt is still unknown.
    [Fact]
    public async Task Create_cannot_confirm_an_earlier_attempt_when_its_GOV_UK_Pay_service_is_not_configured()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        _govPay.CancelThrows = new GovPayNotConfiguredException("EA");

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.StatusUnknownTitle);
        _govPay.Created.Should().BeEmpty();
        _lifecycleLog
            .Entries.Should()
            .ContainSingle(e =>
                e.LogLevel == LogLevel.Error
                && e.Message.Contains("is not configured, so payment")
                && e.Message.Contains("could not be cancelled")
            );
        _lifecycleLog.Entries.Should().NotContain(e => e.Message.Contains("could not be reached to cancel payment"));
    }

    // RA-920: nothing is cancelled for a request refused anyway; its open attempt expires in GOV.UK Pay.
    [Fact]
    public async Task Create_does_not_cancel_an_earlier_attempt_for_a_request_paying_by_bank_transfer()
    {
        Client();
        var request = Seed(Charged, Charged);
        SeedPayment(request, PaymentMethod.Offline, PaymentStatus.Received, finished: true, govUkPayId: null);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false, itemCount: 2);
        _govPay.States["govpay-seeded"] = ("started", null, null);

        var response = await Create(request);

        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.PayingByBankTransferTitle);
        _govPay.Cancelled.Should().BeEmpty();
    }

    // RA-920: the "Card payment failed" alerts match "ended"; a cancel made to start a new attempt is not a failure,
    // so it is logged in its own words, which the dashboard counts as Cancelled.
    [Fact]
    public async Task An_attempt_cancelled_to_start_a_new_one_is_logged_as_that_not_as_a_failure()
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        _lifecycleLog.Entries.Should().NotContain(e => e.Message.Contains("ended"));
        _lifecycleLog
            .Entries.Should()
            .ContainSingle(e => e.Message.Contains("cancelled to start a new payment"))
            .Which.Should()
            .Match<CapturingLogger<PaymentLifecycle>.Entry>(e =>
                e.LogLevel == LogLevel.Information
                && e.Message.Contains(earlier.PaymentId)
                && e.Message.Contains("(EA)")
                && e.Message.Contains("for submission")
            );
    }

    // Cancelled any other way (in GOV.UK Pay's admin tool, say) is still a failed payment, logged and alerted on.
    [Fact]
    public async Task An_attempt_found_cancelled_in_GOV_UK_Pay_still_logs_as_ended()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("cancelled", "P0040", null);

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        _govPay.Cancelled.Should().BeEmpty();
        _lifecycleLog
            .Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.Contains("ended CancelledByService"));
        _lifecycleLog.Entries.Should().NotContain(e => e.Message.Contains("cancelled to start a new payment"));
    }

    // RA-920 (F3): the service's cancel is saved on the attempt before GOV.UK Pay is asked, so a later check that
    // records it cancelled (here the follow-up, after GOV.UK Pay cancelled it but couldn't then be read) still logs
    // it as cancelled to start a new payment, not as a failure.
    [Fact]
    public async Task An_attempt_cancelled_but_not_then_read_is_not_logged_as_a_failure_when_a_later_check_records_it()
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        _govPay.Cancelling = id => _govPay.GetHttpStatuses[id] = 500;
        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        _payments.All.Single().GovUkPay!.CancelRequestedAt.Should().NotBeNull();
        _govPay.GetHttpStatuses.Clear();

        await Lifecycle().FollowUpAsync([.. _payments.All], Ct);

        _payments.All.Single().Status.Should().Be(PaymentStatus.CancelledByService);
        _lifecycleLog.Entries.Should().NotContain(e => e.Message.Contains("ended"));
        _lifecycleLog
            .Entries.Should()
            .ContainSingle(e => e.Message.Contains("cancelled to start a new payment"))
            .Which.Message.Should()
            .Contain(earlier.PaymentId);
    }

    // RA-920 (F3): the service's own save of the cancel loses the version check, so the operator's next visit
    // records it; that is still a cancel made to start a new payment.
    [Fact]
    public async Task An_attempt_cancelled_whose_save_is_lost_is_not_logged_as_a_failure_when_rechecked()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        _govPay.Cancelling = _ => _payments.RefuseUpdates = 1;
        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _govPay.Cancelling = null;

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        _lifecycleLog.Entries.Should().NotContain(e => e.Message.Contains("ended"));
        _lifecycleLog.Entries.Should().ContainSingle(e => e.Message.Contains("cancelled to start a new payment"));
    }

    // RA-920 (F3): GOV.UK Pay is only asked to cancel once the request is saved on the attempt; when that save loses
    // the version check (and the attempt is still open) nothing is cancelled or started.
    [Fact]
    public async Task Create_cannot_confirm_an_earlier_attempt_whose_cancel_request_cannot_be_saved()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        _payments.RefuseUpdates = 2; // the recheck's save, then the cancel request's

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.StatusUnknownTitle);
        _govPay.Cancelled.Should().BeEmpty();
        _govPay.Created.Should().BeEmpty();
        _payments.All.Single().GovUkPay!.CancelRequestedAt.Should().BeNull();
    }

    // --- Cancelling the open card payment when the operator goes to bank transfer (RA-920) ---

    // An operator who chooses bank transfer has any unfinished card payment cancelled first, so it can't also be paid
    // in an old GOV.UK Pay tab. Nothing to cancel is not an error: opening the bank details page always asks.
    [Fact]
    public async Task Cancel_open_answers_no_content_for_a_request_with_no_attempts()
    {
        Client();
        var request = Seed(Charged);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _govPay.Cancelled.Should().BeEmpty();
        _payments.All.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancel_open_cancels_an_unfinished_attempt_for_bank_transfer()
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _govPay.Cancelled.Should().Equal("govpay-seeded");
        var cancelled = _payments.All.Single();
        cancelled.PaymentId.Should().Be(earlier.PaymentId);
        cancelled.Status.Should().Be(PaymentStatus.CancelledByService);
        cancelled.Finished.Should().BeTrue();
        cancelled.GovUkPay!.CancelRequestedAt.Should().NotBeNull();
        cancelled.GovUkPay.CancelReason.Should().Be(CancelReason.BankTransfer);
        cancelled.History.Should().ContainSingle(h => h.Source == PaymentHistorySources.Cancel);
        _govPay.Created.Should().BeEmpty();
    }

    // Repeating it (the bank details page reloaded) finds nothing open and asks GOV.UK Pay nothing more.
    [Fact]
    public async Task Cancel_open_again_finds_nothing_left_to_cancel()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        (await CancelOpen(request)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var again = await CancelOpen(request);

        again.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _govPay.Cancelled.Should().Equal("govpay-seeded");
    }

    // A cancel the service asked for earlier to start a new payment that GOV.UK Pay couldn't then confirm: the
    // operator has since chosen bank transfer, so that is the reason recorded.
    [Fact]
    public async Task Cancel_open_records_bank_transfer_on_an_attempt_an_earlier_cancel_left_open()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.InProgress,
            finished: false,
            cancelRequestedAt: DateTime.UtcNow.AddMinutes(-1),
            cancelReason: CancelReason.NewPayment
        );
        _govPay.States["govpay-seeded"] = ("started", null, null);

        (await CancelOpen(request)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _payments.All.Single().GovUkPay!.CancelReason.Should().Be(CancelReason.BankTransfer);
    }

    [Fact]
    public async Task Cancel_open_says_already_paid_and_cancels_nothing_when_the_attempt_has_been_paid()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("success", null, 32800);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.AlreadyPaidTitle);
        _govPay.Cancelled.Should().BeEmpty();
        _payments.All.Single().Paid.Should().BeTrue();
    }

    [Fact]
    public async Task Cancel_open_says_already_paid_for_a_request_already_paid_by_card()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.Succeeded, finished: true);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.AlreadyPaidTitle);
        _govPay.Cancelled.Should().BeEmpty();
    }

    // Authorised between the recheck and the cancel: GOV.UK Pay refuses the cancel and, read again, it is paid.
    [Fact]
    public async Task Cancel_open_says_already_paid_when_GOV_UK_Pay_will_not_cancel_an_attempt_it_has_since_taken()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("submitted", null, null);
        _govPay.CancelHttpStatuses["govpay-seeded"] = 409;
        _govPay.Cancelling = id => _govPay.States[id] = ("success", null, 32800);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.AlreadyPaidTitle);
        _payments.All.Single().Status.Should().Be(PaymentStatus.Succeeded);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(409)]
    public async Task Cancel_open_says_in_progress_when_GOV_UK_Pay_will_not_cancel_an_attempt_still_being_paid(
        int answer
    )
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("submitted", null, null);
        _govPay.CancelHttpStatuses["govpay-seeded"] = answer;

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.InProgressTitle);
        _payments.All.Single().Finished.Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_open_cannot_confirm_an_attempt_when_GOV_UK_Pay_cannot_be_reached_to_cancel_it()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);
        _govPay.CancelThrows = new HttpRequestException("down");

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.StatusUnknownTitle);
        _payments.All.Single().Finished.Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_open_cannot_confirm_an_attempt_GOV_UK_Pay_cannot_be_asked_about()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.GetThrows = new HttpRequestException("down");

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.StatusUnknownTitle);
        _govPay.Cancelled.Should().BeEmpty();
    }

    // RA-860: an agency with no GOV.UK Pay key has nothing that can be cancelled; GOV.UK Pay isn't asked.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_open_does_nothing_for_an_agency_with_no_GOV_UK_Pay_key(bool enabled)
    {
        Client(Nation.Wales, nrwKeySet: false, nrwEnabled: enabled);
        var request = Seed(Charged);
        SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.InProgress,
            finished: false,
            govUkPayService: "NRW"
        );
        _govPay.States["govpay-seeded"] = ("started", null, null);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _govPay.CheckedIn.Should().BeEmpty();
        _govPay.Cancelled.Should().BeEmpty();
        _payments.All.Single().Finished.Should().BeFalse();
    }

    // RA-891: card payments switched off for an agency whose key is still set stops new card payments, not the
    // cancel of one started before they were switched off.
    [Fact]
    public async Task Cancel_open_cancels_an_unfinished_attempt_when_card_payments_are_off_but_the_key_is_set()
    {
        Client(Nation.Wales, nrwKeySet: true, nrwEnabled: false);
        var request = Seed(Charged);
        SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.InProgress,
            finished: false,
            govUkPayService: "NRW"
        );
        _govPay.States["govpay-seeded"] = ("started", null, null);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _govPay.Cancelled.Should().Equal("govpay-seeded");
        var cancelled = _payments.All.Single();
        cancelled.Status.Should().Be(PaymentStatus.CancelledByService);
        cancelled.GovUkPay!.CancelReason.Should().Be(CancelReason.BankTransfer);
    }

    // Part paid by bank transfer (an item duly made): the rest goes by bank transfer too, so an open card attempt is
    // cancelled rather than refused as creating a payment is.
    [Fact]
    public async Task Cancel_open_cancels_an_unfinished_attempt_for_a_request_partly_paid_by_bank_transfer()
    {
        Client();
        var request = Seed((32800, ChangeItemStatus.DulyMade), Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false, itemCount: 2);
        _govPay.States["govpay-seeded"] = ("started", null, null);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _govPay.Cancelled.Should().Equal("govpay-seeded");
        var cancelled = _payments.All.Single();
        cancelled.Status.Should().Be(PaymentStatus.CancelledByService);
        cancelled.GovUkPay!.CancelReason.Should().Be(CancelReason.BankTransfer);
    }

    [Fact]
    public async Task Cancel_open_answers_no_content_for_a_request_partly_paid_by_bank_transfer_with_no_attempts()
    {
        Client();
        var request = Seed((32800, ChangeItemStatus.DulyMade), Charged);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _govPay.Cancelled.Should().BeEmpty();
    }

    // Bank transfer is the way round the card limit, so the limit doesn't stop the cancel.
    [Fact]
    public async Task Cancel_open_cancels_an_unfinished_attempt_for_a_request_over_the_card_limit()
    {
        Client(cardLimitPence: 50000);
        var request = Seed(Charged, Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false, itemCount: 2);
        _govPay.States["govpay-seeded"] = ("started", null, null);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _govPay.Cancelled.Should().Equal("govpay-seeded");
        _payments.All.Single().Status.Should().Be(PaymentStatus.CancelledByService);
    }

    [Fact]
    public async Task Cancel_open_refuses_a_request_that_is_not_submitted()
    {
        Client();
        var request = Seed(ChangeRequestStatus.InProgress, Charged);

        var response = await CancelOpen(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // The "Card payment failed" alerts match "ended"; a cancel made for bank transfer is not a failure, so it is
    // logged in its own words, which the dashboard counts as Cancelled.
    [Fact]
    public async Task An_attempt_cancelled_for_bank_transfer_is_logged_as_that_not_as_a_failure()
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("started", null, null);

        (await CancelOpen(request)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _lifecycleLog.Entries.Should().NotContain(e => e.Message.Contains("ended"));
        _lifecycleLog.Entries.Should().NotContain(e => e.Message.Contains("cancelled to start a new payment"));
        _lifecycleLog
            .Entries.Should()
            .ContainSingle(e => e.Message.Contains("bank transfer"))
            .Which.Should()
            .Match<CapturingLogger<PaymentLifecycle>.Entry>(e =>
                e.LogLevel == LogLevel.Information
                && e.Message.StartsWith($"Card payment {earlier.PaymentId} in GOV.UK Pay (EA) for submission ")
                && e.Message.EndsWith(" was cancelled as the operator chose bank transfer (attempt 1)")
            );
    }

    // The old GOV.UK Pay tab, returned from after the operator chose bank transfer, says why it was cancelled.
    [Fact]
    public async Task Return_says_an_attempt_cancelled_for_bank_transfer_was_cancelled_for_bank_transfer()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false, returnToken: "earlier");
        _govPay.States["govpay-seeded"] = ("started", null, null);
        (await CancelOpen(request)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var view = await Return("earlier");

        view.GetProperty("status").GetString().Should().Be("CancelledByService");
        view.GetProperty("cancelledForBankTransfer").GetBoolean().Should().BeTrue();
        view.GetProperty("cancelledForNewPayment").GetBoolean().Should().BeFalse();
    }

    // Cancelled before the reason was recorded, an attempt the service cancelled was always for a new payment.
    [Fact]
    public async Task Return_reads_a_service_cancel_with_no_reason_recorded_as_cancelled_for_a_new_payment()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.CancelledByService,
            finished: true,
            returnToken: "older",
            cancelRequestedAt: DateTime.UtcNow.AddMinutes(-1)
        );

        var view = await Return("older");

        view.GetProperty("cancelledForNewPayment").GetBoolean().Should().BeTrue();
        view.GetProperty("cancelledForBankTransfer").GetBoolean().Should().BeFalse();
    }

    private PaymentLifecycle Lifecycle() =>
        new(
            _payments,
            _govPay,
            Microsoft.Extensions.Options.Options.Create(new GovPayConfig()),
            _factory!.MockCaseWorkingAdapter,
            _clock,
            _lifecycleLog
        );

    [Fact]
    public async Task Create_refuses_when_GOV_UK_Pay_cannot_say_how_an_earlier_attempt_ended()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.GetThrows = new HttpRequestException("down");

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.StatusUnknownTitle);
    }

    [Fact]
    public async Task Create_refuses_when_GOV_UK_Pay_answers_an_error_about_an_earlier_attempt()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.GetHttpStatus = 500;

        (await ProblemTitle(await Create(request))).Should().Be(PaymentEndpoints.StatusUnknownTitle);
    }

    [Fact]
    public async Task Create_finds_an_earlier_attempt_that_succeeded_records_it_and_tells_Case_Management()
    {
        Client();
        var request = Seed(Charged);
        var earlier = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("success", null, 32800);

        var response = await Create(request);

        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.AlreadyPaidTitle);
        var stored = _payments.All.Single(p => p.PaymentId == earlier.PaymentId);
        stored.Status.Should().Be(PaymentStatus.Succeeded);
        // Dated when GOV.UK Pay took it, not when this request happened to ask.
        stored.PaidAt.Should().Be(new DateTime(2026, 11, 30, 23, 50, 12, DateTimeKind.Utc));
        stored.Applications.Single().CaseManagementNotifiedAt.Should().NotBeNull();
        await _factory!
            .MockCaseWorkingAdapter.Received(1)
            .RecordCardPaymentAsync(
                request.Sites[0].CaseManagementWorkItemId!.Value,
                Arg.Is<CardPaymentNotice>(n => n.AmountPence == 32800 && n.PaymentReference == null),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Create_does_not_send_the_operator_to_GOV_UK_Pay_when_the_new_payment_cannot_be_saved()
    {
        Client();
        var request = Seed(Charged);
        // The insert succeeds; the save of GOV.UK Pay's answer is refused.
        _payments.RefuseUpdates = 1;

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync(Ct)).Should().NotContain(FakeGovPayClient.NextUrl);
    }

    [Fact]
    public async Task Create_stores_the_reference_it_sends_to_GOV_UK_Pay_when_the_request_has_none()
    {
        Client();
        var request = Seed(ChangeRequestStatus.Submitted, null, Charged);

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        var sent = _govPay.Created.Single().Reference;
        sent.Should().Be(request.RequestId);
        _payments.All.Single().PaymentReference.Should().Be(sent);
    }

    [Fact]
    public async Task An_attempt_never_given_a_GOV_UK_Pay_id_blocks_card_payment_until_two_minutes_have_passed()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.Created,
            finished: false,
            govUkPayId: null,
            createdAt: _clock.GetUtcNow().UtcDateTime
        );

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _clock.Advance(TimeSpan.FromMinutes(3));
        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Return_says_money_was_taken_when_GOV_UK_Pay_took_less_than_the_charge()
    {
        Client();
        var request = Seed(Charged);
        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        _govPay.States["govpay1"] = ("success", null, 100);

        var payment = await Return(ReturnToken());

        payment.GetProperty("paid").GetBoolean().Should().BeFalse();
        payment.GetProperty("status").GetString().Should().Be("Error");
        payment.GetProperty("moneyTaken").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Return_does_not_say_money_was_taken_for_a_declined_card()
    {
        Client();
        var request = Seed(Charged);
        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        _govPay.States["govpay1"] = ("failed", "P0010", null);

        (await Return(ReturnToken())).GetProperty("moneyTaken").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Create_closes_an_attempt_that_was_never_given_a_GOV_UK_Pay_id_and_starts_a_new_one()
    {
        Client();
        var request = Seed(Charged);
        var orphan = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.Created, finished: false, govUkPayId: null);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var closed = _payments.All.Single(p => p.PaymentId == orphan.PaymentId);
        closed.Status.Should().Be(PaymentStatus.Error);
        closed.Finished.Should().BeTrue();
        closed.History.Should().ContainSingle(h => h.Source == PaymentHistorySources.Orphaned);
        _govPay.Created.Should().ContainSingle();
    }

    [Fact]
    public async Task Create_still_refuses_while_an_attempt_without_a_GOV_UK_Pay_id_may_be_being_made()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.Created,
            finished: false,
            govUkPayId: null,
            createdAt: _clock.GetUtcNow().UtcDateTime
        );

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _govPay.Created.Should().BeEmpty();
    }

    // RA-920: refused by the one-open-attempt index (a concurrent attempt), the operator gets the same in-progress
    // answer as for an open attempt GOV.UK Pay won't cancel.
    [Fact]
    public async Task Create_says_in_progress_when_the_one_open_attempt_index_refuses_the_new_attempt()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.Created,
            finished: false,
            govUkPayId: null,
            createdAt: _clock.GetUtcNow().UtcDateTime
        );

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(response)).Should().Be(PaymentEndpoints.InProgressTitle);
    }

    [Fact]
    public async Task Status_shows_an_orphaned_attempt_as_outstanding_so_the_operator_can_pay_again()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.Created, finished: false, govUkPayId: null);

        (await Status(request)).GetProperty("state").GetString().Should().Be("Outstanding");
    }

    [Fact]
    public async Task A_card_success_for_an_item_already_paid_by_bank_transfer_is_kept_unpaid_and_not_told_to_Case_Management()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.Offline, PaymentStatus.Received, finished: true, govUkPayId: null);
        var card = SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("success", null, 32800);

        (await Status(request, verify: true)).GetProperty("state").GetString().Should().Be("Paid");

        var stored = _payments.All.Single(p => p.PaymentId == card.PaymentId);
        stored.Status.Should().Be(PaymentStatus.Succeeded);
        stored.Finished.Should().BeTrue();
        stored.Paid.Should().BeFalse();
        PaymentView.From(stored).MoneyTaken.Should().BeTrue();
        await _factory!
            .MockCaseWorkingAdapter.DidNotReceive()
            .RecordCardPaymentAsync(Arg.Any<Guid>(), Arg.Any<CardPaymentNotice>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_starts_a_new_attempt_after_one_that_failed()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("failed", "P0010", null);

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _payments.All.Should().HaveCount(2);
        _payments.All.Single(p => p.Status == PaymentStatus.Declined).Finished.Should().BeTrue();
        _payments.All.Single(p => p.Status == PaymentStatus.Created).Attempt.Should().Be(2);
    }

    [Fact]
    public async Task Create_marks_the_attempt_an_error_when_GOV_UK_Pay_cannot_be_reached()
    {
        Client();
        var request = Seed(Charged);
        _govPay.CreateThrows = new HttpRequestException("down");

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var payment = _payments.All.Single();
        payment.Status.Should().Be(PaymentStatus.Error);
        payment.Finished.Should().BeTrue();
        payment.Paid.Should().BeFalse();
    }

    [Fact]
    public async Task Create_marks_the_attempt_an_error_when_GOV_UK_Pay_refuses_it()
    {
        Client();
        var request = Seed(Charged);
        _govPay.CreateHttpStatus = 422;

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var payment = _payments.All.Single();
        payment.Status.Should().Be(PaymentStatus.Error);
        payment.History.Single().GovUkPay!.HttpStatus.Should().Be(422);
    }

    // --- Returning from GOV.UK Pay (RA-720) ---

    private async Task<JsonElement> Return(string token)
    {
        var response = await _client!.GetAsync($"{Base}/payments/{token}", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    [Theory]
    [InlineData("success", null, "Succeeded", true)]
    [InlineData("failed", "P0010", "Declined", false)]
    [InlineData("failed", "P0020", "Expired", false)]
    [InlineData("failed", "P0030", "CancelledByUser", false)]
    [InlineData("cancelled", "P0040", "CancelledByService", false)]
    [InlineData("error", "P0050", "Error", false)]
    [InlineData("started", null, "InProgress", false)]
    public async Task Return_asks_GOV_UK_Pay_how_it_ended_and_records_it(
        string state,
        string? code,
        string expected,
        bool paid
    )
    {
        Client();
        var request = Seed(Charged);
        await Create(request);
        _govPay.States["govpay1"] = (state, code, 32800);

        var view = await Return(ReturnToken());

        view.GetProperty("status").GetString().Should().Be(expected);
        view.GetProperty("paid").GetBoolean().Should().Be(paid);
        view.GetProperty("requestId").GetString().Should().Be(request.RequestId);
        view.GetProperty("applications")[0].GetProperty("itemId").GetGuid().Should().Be(request.Sites[0].ItemId);
        var stored = _payments.All.Single();
        stored.Status.ToString().Should().Be(expected);
        stored.GovUkPay!.LastResponse!.Contains("email").Should().BeFalse();
        stored.History.Should().Contain(h => h.Source == PaymentHistorySources.Return);
    }

    // RA-920: GOV.UK Pay's "cancelled" is CancelledByService however it was cancelled. Only the service's own
    // cancel, made to start a new payment, sets CancelRequestedAt, so the frontend can say "you started a new
    // payment" for that one and show the ordinary cancelled page for any other.
    [Fact]
    public async Task Return_says_an_attempt_cancelled_to_start_a_new_one_was_cancelled_for_a_new_payment()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false, returnToken: "earlier");
        _govPay.States["govpay-seeded"] = ("started", null, null);
        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        var view = await Return("earlier");

        view.GetProperty("status").GetString().Should().Be("CancelledByService");
        view.GetProperty("cancelledForNewPayment").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Return_does_not_say_an_attempt_cancelled_in_GOV_UK_Pay_was_cancelled_for_a_new_payment()
    {
        Client();
        var request = Seed(Charged);
        await Create(request);
        _govPay.States["govpay1"] = ("cancelled", "P0040", null);

        var view = await Return(ReturnToken());

        view.GetProperty("status").GetString().Should().Be("CancelledByService");
        view.GetProperty("cancelledForNewPayment").GetBoolean().Should().BeFalse();
    }

    // The cancel lost a race: GOV.UK Pay took the payment before it could be cancelled.
    [Fact]
    public async Task Return_does_not_say_a_paid_attempt_the_service_tried_to_cancel_was_cancelled_for_a_new_payment()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(
            request,
            PaymentMethod.GovUkPay,
            PaymentStatus.Succeeded,
            finished: true,
            returnToken: "raced",
            cancelRequestedAt: DateTime.UtcNow.AddMinutes(-1)
        );

        var view = await Return("raced");

        view.GetProperty("paid").GetBoolean().Should().BeTrue();
        view.GetProperty("cancelledForNewPayment").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Return_tells_Case_Management_about_each_work_item_once_paid()
    {
        Client();
        var request = Seed(Charged, Charged);
        await Create(request);
        _govPay.States["govpay1"] = ("success", null, 65600);

        await Return(ReturnToken());

        foreach (var site in request.Sites)
            await _factory!
                .MockCaseWorkingAdapter.Received(1)
                .RecordCardPaymentAsync(
                    site.CaseManagementWorkItemId!.Value,
                    Arg.Is<CardPaymentNotice>(n =>
                        n.AmountPence == 32800 && n.TotalPaidPence == 65600 && n.PaymentReference == "PR/PK/EXP/50019"
                    ),
                    Arg.Any<CancellationToken>()
                );
        _payments.All.Single().Applications.Should().OnlyContain(a => a.CaseManagementNotifiedAt != null);
    }

    [Fact]
    public async Task Return_tries_Case_Management_again_on_the_next_read_when_it_could_not_be_told()
    {
        Client();
        _factory!
            .MockCaseWorkingAdapter.RecordCardPaymentAsync(
                Arg.Any<Guid>(),
                Arg.Any<CardPaymentNotice>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(CardPaymentNoticeResult.Retry, CardPaymentNoticeResult.Recorded);
        var request = Seed(Charged);
        await Create(request);
        _govPay.States["govpay1"] = ("success", null, 32800);

        await Return(ReturnToken());
        _payments.All.Single().Applications[0].CaseManagementNotifiedAt.Should().BeNull();
        await Return(ReturnToken());

        _payments.All.Single().Applications[0].CaseManagementNotifiedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Return_stops_telling_Case_Management_once_it_refuses_the_notice_as_invalid()
    {
        Client();
        _factory!
            .MockCaseWorkingAdapter.RecordCardPaymentAsync(
                Arg.Any<Guid>(),
                Arg.Any<CardPaymentNotice>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(CardPaymentNoticeResult.Rejected);
        var request = Seed(Charged);
        await Create(request);
        _govPay.States["govpay1"] = ("success", null, 32800);

        await Return(ReturnToken());
        await Return(ReturnToken());

        var application = _payments.All.Single().Applications[0];
        application.CaseManagementNotifiedAt.Should().BeNull();
        application.CaseManagementRejectedAt.Should().NotBeNull();
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .RecordCardPaymentAsync(Arg.Any<Guid>(), Arg.Any<CardPaymentNotice>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Return_never_counts_less_than_the_full_charge_as_paid()
    {
        Client();
        var request = Seed(Charged);
        await Create(request);
        _govPay.States["govpay1"] = ("success", null, 100);

        var view = await Return(ReturnToken());

        view.GetProperty("status").GetString().Should().Be("Error");
        view.GetProperty("paid").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Return_leaves_the_payment_as_it_was_when_GOV_UK_Pay_cannot_be_reached()
    {
        Client();
        var request = Seed(Charged);
        await Create(request);
        _govPay.GetThrows = new TaskCanceledException();

        var view = await Return(ReturnToken());

        view.GetProperty("status").GetString().Should().Be("Created");
    }

    [Fact]
    public async Task Return_is_404_for_an_unknown_token_or_another_organisation()
    {
        Client();
        var request = Seed(Charged);
        await Create(request);

        (await _client!.GetAsync($"{Base}/payments/not-a-token", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/api/v1/accreditation-changes/50018/{AppId}/payments/{ReturnToken()}", Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    // --- Payment status (RA-777) ---

    private async Task<JsonElement> Status(AccreditationChangeRequest request, bool verify = false)
    {
        var response = await _client!.GetAsync(
            $"{Base}/requests/{request.RequestId}/payment-status?verify={(verify ? "true" : "false")}",
            Ct
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    [Fact]
    public async Task Status_of_an_unpaid_request_is_outstanding_with_its_items_and_the_card_limit()
    {
        Client(cardLimitPence: 400_000);
        var request = Seed(Charged, Charged, Free);

        var status = await Status(request);

        status.GetProperty("state").GetString().Should().Be("Outstanding");
        status.GetProperty("chargedPence").GetInt32().Should().Be(65600);
        status.GetProperty("outstandingPence").GetInt32().Should().Be(65600);
        status.GetProperty("cardLimitPence").GetInt32().Should().Be(400_000);
        status.GetProperty("cardAvailable").GetBoolean().Should().BeTrue();
        status.GetProperty("items").GetArrayLength().Should().Be(2);
        status.GetProperty("cardPayment").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Status_of_a_free_request_is_not_charged()
    {
        Client();
        var request = Seed(Free);

        (await Status(request)).GetProperty("state").GetString().Should().Be("NotCharged");
    }

    [Fact]
    public async Task Status_of_a_paid_request_is_paid_with_its_card_payment()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.Succeeded, finished: true);

        var status = await Status(request);

        status.GetProperty("state").GetString().Should().Be("Paid");
        status.GetProperty("items")[0].GetProperty("paidBy").GetString().Should().Be("GovUkPay");
        status.GetProperty("cardPayment").GetProperty("paid").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Status_of_a_request_partly_paid_by_bank_transfer_is_paying_by_bank_transfer()
    {
        Client();
        var request = Seed(Charged, Charged);
        SeedPayment(request, PaymentMethod.Offline, PaymentStatus.Received, finished: true, govUkPayId: null);

        var status = await Status(request);

        status.GetProperty("state").GetString().Should().Be("PayingByBankTransfer");
        status.GetProperty("paidPence").GetInt32().Should().Be(32800);
        status.GetProperty("outstandingPence").GetInt32().Should().Be(32800);
    }

    [Fact]
    public async Task Status_shows_an_open_attempt_in_progress_without_asking_GOV_UK_Pay()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.GetThrows = new InvalidOperationException("GOV.UK Pay should not be asked");

        (await Status(request)).GetProperty("state").GetString().Should().Be("InProgress");
    }

    [Fact]
    public async Task Status_with_verify_asks_GOV_UK_Pay_and_is_unknown_when_it_cannot()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.GetThrows = new HttpRequestException("down");

        (await Status(request, verify: true)).GetProperty("state").GetString().Should().Be("Unknown");
    }

    [Fact]
    public async Task Status_with_verify_records_an_attempt_that_has_since_succeeded()
    {
        Client();
        var request = Seed(Charged);
        SeedPayment(request, PaymentMethod.GovUkPay, PaymentStatus.InProgress, finished: false);
        _govPay.States["govpay-seeded"] = ("success", null, 32800);

        (await Status(request, verify: true)).GetProperty("state").GetString().Should().Be("Paid");
    }

    [Fact]
    public async Task Status_is_404_for_a_request_that_is_not_submitted()
    {
        Client();

        (await _client!.GetAsync($"{Base}/requests/unknown/payment-status", Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Statuses_lists_every_submitted_request()
    {
        Client();
        var paid = Seed(Charged);
        SeedPayment(paid, PaymentMethod.GovUkPay, PaymentStatus.Succeeded, finished: true);
        Seed(Charged);
        Seed(ChangeRequestStatus.InProgress, Charged);

        var response = await _client!.GetAsync($"{Base}/payment-status", Ct);

        var statuses = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        statuses.EnumerateArray().Select(s => s.GetProperty("state").GetString())
            .Should()
            .BeEquivalentTo(["Paid", "Outstanding"]);
    }

    // --- RA-497: a tonnage band upgrade is paid for as an ORS change is, for an exporter or a reprocessor ---

    private static string AccreditationReference =>
        DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearChange, Year).AccreditationReference!;

    private AccreditationChangeRequest SeedTonnage(int charge = 173800, ChangeItemStatus status = ChangeItemStatus.Submitted)
    {
        var request = new AccreditationChangeRequest
        {
            OrganisationId = Org,
            ApplicationId = AppId,
            AccreditationReference = AccreditationReference,
            MaterialType = MaterialType.Plastic,
            Year = Year,
            Status = ChangeRequestStatus.Submitted,
            PaymentReference = "PR/PK/REP/50019",
            ChargePence = charge,
            TonnageBandUpgrade = new TonnageBandUpgradeItem
            {
                RequestedBand = PlannedTonnageBand.UpTo5000,
                Status = status,
                ChargePence = charge,
                CaseManagementReference = "IYC-TON-2026-0001",
                CaseManagementWorkItemId = Guid.NewGuid(),
            },
        };
        request.SetSubmissionReferences(["SUB-2026-0002"]);
        _factory!.FakeChangeRequests.Seed(request);
        return request;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_starts_a_card_payment_for_a_tonnage_upgrade_of_either_operator_type(bool exporter)
    {
        Client(exporter: exporter);
        var request = SeedTonnage();

        var response = await Create(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var (amount, reference, description, _) = _govPay.Created.Single();
        amount.Should().Be(173800);
        reference.Should().Be("PR/PK/REP/50019");
        description.Should().Be($"Upgrade tonnage to up to 5,000 tonnes for accreditation {AccreditationReference}");
        var payment = _payments.All.Single();
        payment.Purpose.Should().Be("TonnageChange");
        var application = payment.Applications.Single();
        application.Legacy.ItemId.Should().Be(request.TonnageBandUpgrade!.ItemId);
        application.ApplicationReference.Should().Be("IYC-TON-2026-0001");
        application.ChargePence.Should().Be(173800);
        application.Label.Should().Be("Upgrade tonnage (Up to 5,000 tonnes)");
    }

    [Fact]
    public async Task An_overseas_site_request_still_needs_an_exporter_accreditation()
    {
        Client(exporter: false);
        var request = Seed(Charged);

        (await Create(request)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _govPay.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_is_404_for_an_unknown_request_of_a_reprocessor()
    {
        Client(exporter: false);

        (await _client!.PostAsync($"{Base}/requests/unknown/payments", null, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
        _govPay.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task Status_of_an_unpaid_tonnage_upgrade_is_outstanding_with_its_one_item()
    {
        Client(exporter: false);
        var request = SeedTonnage();

        var status = await Status(request);

        status.GetProperty("state").GetString().Should().Be("Outstanding");
        status.GetProperty("chargedPence").GetInt32().Should().Be(173800);
        status.GetProperty("outstandingPence").GetInt32().Should().Be(173800);
        status.GetProperty("cardAvailable").GetBoolean().Should().BeTrue();
        var item = status.GetProperty("items").EnumerateArray().Single();
        item.GetProperty("itemId").GetGuid().Should().Be(request.TonnageBandUpgrade!.ItemId);
        item.GetProperty("applicationReference").GetString().Should().Be("IYC-TON-2026-0001");
        item.GetProperty("chargePence").GetInt32().Should().Be(173800);
    }

    [Fact]
    public async Task Status_of_a_tonnage_upgrade_duly_made_is_paid()
    {
        Client(exporter: false);
        var request = SeedTonnage(status: ChangeItemStatus.DulyMade);

        (await Status(request)).GetProperty("state").GetString().Should().Be("Paid");
    }

    [Fact]
    public async Task Status_of_a_refused_tonnage_upgrade_is_not_charged()
    {
        Client(exporter: false);
        var request = SeedTonnage(status: ChangeItemStatus.Rejected);

        (await Status(request)).GetProperty("state").GetString().Should().Be("NotCharged");
    }

    [Fact]
    public async Task A_paid_tonnage_upgrade_is_refused_a_second_payment_and_listed_as_paid()
    {
        Client(exporter: false);
        var request = SeedTonnage();
        await Create(request);
        _govPay.States["govpay1"] = ("success", null, 173800);
        await Return(ReturnToken());

        var again = await Create(request);

        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemTitle(again)).Should().Be(PaymentEndpoints.AlreadyPaidTitle);
        var statuses = await (await _client!.GetAsync($"{Base}/payment-status", Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        statuses.EnumerateArray().Select(s => s.GetProperty("state").GetString()).Should().Equal("Paid");
    }

    [Fact]
    public async Task A_paid_tonnage_upgrade_is_told_to_Case_Management()
    {
        Client(exporter: false);
        var request = SeedTonnage();
        await Create(request);
        _govPay.States["govpay1"] = ("success", null, 173800);

        await Return(ReturnToken());

        await _factory!
            .MockCaseWorkingAdapter.Received(1)
            .RecordCardPaymentAsync(
                request.TonnageBandUpgrade!.CaseManagementWorkItemId!.Value,
                Arg.Is<CardPaymentNotice>(n => n.AmountPence == 173800 && n.TotalPaidPence == 173800),
                Arg.Any<CancellationToken>()
            );
    }
}
