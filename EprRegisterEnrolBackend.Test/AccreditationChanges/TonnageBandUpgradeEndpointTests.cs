using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.Payments;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// The tonnage band upgrade's change-request store and payments, with the clock in the accreditation's year so the
/// current-year rule holds.
/// </summary>
internal sealed class TonnageBandUpgradeTestFactory(
    FakePaymentPersistence payments,
    TimeProvider clock,
    HttpMessageHandler? caseManagement = null
) : AccreditationChangeTestFactory(caseManagement: caseManagement)
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IPaymentPersistence>(payments);
            services.AddSingleton(clock);
        });
    }
}

// RA-497: an operator asks to move a granted, current-year accreditation (exporter or reprocessor) to a higher tonnage
// band. The accreditation is DevExporterAccreditationSeedService's org 50019 fixture, on the "Up to 500 tonnes" band.
public sealed class TonnageBandUpgradeEndpointTests : IDisposable
{
    internal const int Year = 2026;
    internal static readonly FakeTimeProvider Clock = new(new DateTimeOffset(Year, 6, 1, 9, 0, 0, TimeSpan.Zero));
    internal static readonly string Org = DevExporterOrg.InYearChange.OrganisationId;
    internal static readonly string AppId =
        DevExporterAccreditationSeedService.ApplicationIdFor(DevExporterOrg.InYearChange, Year).ToString();
    internal static readonly string Base = $"/api/v1/accreditation-changes/{Org}/{AppId}/tonnage-band-upgrade";
    internal static readonly string Current = $"{Base}/requests/current";
    internal static readonly string SubmitUrl = $"{Current}/submit";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakePaymentPersistence _payments = new();
    private readonly TonnageBandUpgradeTestFactory _factory;
    private HttpClient? _client;

    public TonnageBandUpgradeEndpointTests() => _factory = new TonnageBandUpgradeTestFactory(_payments, Clock);

    public void Dispose()
    {
        _client?.Dispose();
        _factory.Dispose();
    }

    internal static AccreditationApplicationModel Accreditation(
        PlannedTonnageBand? band = PlannedTonnageBand.UpTo500,
        bool exporter = true,
        int year = Year,
        ApplicationStatus status = ApplicationStatus.Approved
    )
    {
        var accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(
            DevExporterOrg.InYearChange,
            year,
            status
        );
        accreditation.Id = DevExporterAccreditationSeedService.ApplicationIdFor(DevExporterOrg.InYearChange, Year);
        accreditation.IsExporter = exporter;
        accreditation.Prns.PlannedTonnageBand = band;
        return accreditation;
    }

    // The client, once the accreditation is seeded.
    private HttpClient Given(AccreditationApplicationModel? accreditation = null)
    {
        _factory.FakePersistence.Seed(accreditation ?? Accreditation());
        _client = _factory.CreateClient();
        return _client;
    }

    private HttpClient Client => _client ?? Given();

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private Task<HttpResponseMessage> Start(string? band = "UpTo5000") =>
        Client.PostAsJsonAsync(Current, new { requestedBand = band }, Ct);

    private async Task<JsonElement> Status()
    {
        var response = await Client.GetAsync(Base, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await Json(response);
    }

    private static object Declaration => new { fullName = "Jane Smith", jobTitle = "Director", email = "jane@example.com", paymentReference = "PAY-1" };

    // A tonnage band upgrade request for the fixture's accreditation, as submit leaves it.
    private AccreditationChangeRequest SeedRequest(
        ChangeRequestStatus status,
        ChangeItemStatus itemStatus,
        PlannedTonnageBand requested = PlannedTonnageBand.UpTo5000
    )
    {
        var request = new AccreditationChangeRequest
        {
            OrganisationId = Org,
            ApplicationId = AppId,
            RegistrationId = DevExporterOrg.InYearChange.RegistrationId.ToString(),
            MaterialType = DevExporterOrg.InYearChange.Material,
            Year = Year,
            Status = status,
            PaymentReference = status == ChangeRequestStatus.Submitted ? "PAY-1" : null,
            TonnageBandUpgrade = new TonnageBandUpgradeItem
            {
                FromBand = PlannedTonnageBand.UpTo500,
                RequestedBand = requested,
                Status = itemStatus,
                AccreditationApplicationId = AppId,
            },
        };
        if (status == ChangeRequestStatus.Submitted)
            request.SetCharge(ChangeRequestRules.Charge(0), TonnageUpgradeCharges.Charge(PlannedTonnageBand.UpTo500, requested));
        _factory.FakeChangeRequests.Seed(request);
        return request;
    }

    private AccreditationChangeRequest StoredTonnage() =>
        _factory.FakeChangeRequests.All.Single(r => r.IsTonnageBandUpgrade);

    // ---------------------------------------------------------------- status (the landing link's routing, AC6)

    [Fact]
    public async Task Status_WithNoRequest_IsNoneWithTheCurrentBandAndEveryHigherBand()
    {
        var status = await Status();

        status.GetProperty("state").GetString().Should().Be("None");
        status.GetProperty("requestId").ValueKind.Should().Be(JsonValueKind.Null);
        status.GetProperty("currentBand").GetString().Should().Be("UpTo500");
        status.GetProperty("currentBandAssumed").GetBoolean().Should().BeFalse();
        status.GetProperty("higherBands").EnumerateArray().Select(b => b.GetString())
            .Should().Equal("UpTo5000", "UpTo10000", "Over10000");
    }

    // AC17: an accreditation with no band recorded (seed data or a hand edit) is taken to be on "Up to 500 tonnes",
    // and the response says the band was assumed so the pages can warn the operator.
    [Fact]
    public async Task Status_WithNoBandRecorded_AssumesUpTo500()
    {
        Given(Accreditation(band: null));

        var status = await Status();

        status.GetProperty("state").GetString().Should().Be("None");
        status.GetProperty("currentBand").GetString().Should().Be("UpTo500");
        status.GetProperty("currentBandAssumed").GetBoolean().Should().BeTrue();
        status.GetProperty("higherBands").EnumerateArray().Select(b => b.GetString())
            .Should().Equal("UpTo5000", "UpTo10000", "Over10000");
    }

    [Fact]
    public async Task Status_OnTheTopBand_IsTopBand()
    {
        Given(Accreditation(PlannedTonnageBand.Over10000));

        var status = await Status();

        status.GetProperty("state").GetString().Should().Be("TopBand");
        status.GetProperty("higherBands").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Status_WithADraft_IsDraftWithItsId()
    {
        var draft = await Json(await Start());

        var status = await Status();

        status.GetProperty("state").GetString().Should().Be("Draft");
        status.GetProperty("requestId").GetString().Should().Be(draft.GetProperty("requestId").GetString());
    }

    [Fact]
    public async Task Status_SubmittedAndNotPaidFor_IsUnpaid()
    {
        var request = SeedRequest(ChangeRequestStatus.Submitted, ChangeItemStatus.Submitted);

        var status = await Status();

        status.GetProperty("state").GetString().Should().Be("Unpaid");
        status.GetProperty("requestId").GetString().Should().Be(request.RequestId);
    }

    [Fact]
    public async Task Status_SubmittedAndPaidByCard_IsPending()
    {
        var request = SeedRequest(ChangeRequestStatus.Submitted, ChangeItemStatus.Submitted);
        var payment = PaymentRecords.New(
            request,
            [request.TonnageBandUpgrade!],
            new PaymentRegulator { Code = "EA", Nation = "GB-ENG" },
            1,
            new NewPayment(PaymentMethod.GovUkPay, PaymentStatus.Succeeded, "PAY-1"),
            Clock.GetUtcNow().UtcDateTime
        );
        payment.Paid = true;
        payment.Finished = true;
        _payments.Seed(payment);

        var status = await Status();

        status.GetProperty("state").GetString().Should().Be("Pending");
        status.GetProperty("requestId").GetString().Should().Be(request.RequestId);
    }

    [Fact]
    public async Task Status_DulyMade_IsPending()
    {
        var request = SeedRequest(ChangeRequestStatus.Submitted, ChangeItemStatus.DulyMade);

        var status = await Status();

        status.GetProperty("state").GetString().Should().Be("Pending");
        status.GetProperty("requestId").GetString().Should().Be(request.RequestId);
    }

    // AC6: after Approved or Refused, the link starts a new request.
    [Theory]
    [InlineData(ChangeItemStatus.Approved)]
    [InlineData(ChangeItemStatus.Rejected)]
    public async Task Status_OnceDecided_IsNoneAgain(ChangeItemStatus decided)
    {
        SeedRequest(ChangeRequestStatus.Submitted, decided);

        (await Status()).GetProperty("state").GetString().Should().Be("None");
    }

    // An ORS draft is not a tonnage one.
    [Fact]
    public async Task Status_IgnoresTheOrsDraft()
    {
        _factory.FakeChangeRequests.Seed(
            new AccreditationChangeRequest
            {
                OrganisationId = Org,
                ApplicationId = AppId,
                RegistrationId = DevExporterOrg.InYearChange.RegistrationId.ToString(),
                MaterialType = DevExporterOrg.InYearChange.Material,
                Year = Year,
                Sites = [new ChangeRequestSite { SiteId = 901910, OrsId = "005", SiteName = "Site" }],
            }
        );

        (await Status()).GetProperty("state").GetString().Should().Be("None");
    }

    // ---------------------------------------------------------------- eligibility

    // D1: a reprocessor can upgrade its band; only ORS changes are exporter-only.
    [Fact]
    public async Task Start_ForAReprocessor_CreatesTheDraft()
    {
        Given(Accreditation(exporter: false));

        (await Start()).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Start_OnAnAccreditationThatIsNotApproved_Is409()
    {
        Given(Accreditation(status: ApplicationStatus.Submitted));

        (await Start()).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Client.GetAsync(Base, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Start_OnLastYearsAccreditation_Is409()
    {
        Given(Accreditation(year: Year - 1));

        (await Start()).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Client.GetAsync(Base, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _factory.FakeChangeRequests.All.Should().BeEmpty();
    }

    // A legacy accreditation without its registration id is refused, as the draft is the registration's.
    [Fact]
    public async Task Start_OnAnAccreditationWithNoRegistration_Is409()
    {
        var accreditation = Accreditation();
        accreditation.RegistrationId = null;
        Given(accreditation);

        (await Start()).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Client.GetAsync(Base, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _factory.FakeChangeRequests.All.Should().BeEmpty();
    }

    // AC17: no band recorded is "Up to 500 tonnes": the draft moves from it and is charged from it.
    [Fact]
    public async Task Start_WithNoBandRecorded_ChargesFromUpTo500()
    {
        Given(Accreditation(band: null));

        var response = await Start("UpTo10000");

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var upgrade = (await Json(response)).GetProperty("tonnageBandUpgrade");
        upgrade.GetProperty("fromBand").GetString().Should().Be("UpTo500");
        upgrade.GetProperty("charge").GetProperty("bandDifferencePence").GetInt32().Should().Be(273_000);
        upgrade.GetProperty("charge").GetProperty("totalPence").GetInt32().Should().Be(283_000);
        StoredTonnage().TonnageBandUpgrade!.FromBand.Should().Be(PlannedTonnageBand.UpTo500);
    }

    // AC17: only a band higher than the assumed one.
    [Fact]
    public async Task Start_WithNoBandRecordedAndUpTo500Asked_Is400()
    {
        Given(Accreditation(band: null));

        (await Start("UpTo500")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Start_OnTheTopBand_Is409()
    {
        Given(Accreditation(PlannedTonnageBand.Over10000));

        var response = await Start("Over10000");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("highest tonnage band");
        _factory.FakeChangeRequests.All.Should().BeEmpty();
    }

    // AC2: only a higher band.
    [Theory]
    [InlineData("UpTo500")]
    [InlineData(null)]
    public async Task Start_WithABandThatIsNotHigher_Is400(string? band)
    {
        Given(Accreditation(PlannedTonnageBand.UpTo500));

        var response = await Start(band);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(response)).GetProperty("errors").GetProperty("requestedBand")[0].GetString()
            .Should().Be("Select a higher tonnage band");
        _factory.FakeChangeRequests.All.Should().BeEmpty();
    }

    [Fact]
    public async Task Start_WithALowerBand_Is400()
    {
        Given(Accreditation(PlannedTonnageBand.UpTo10000));

        (await Start("UpTo5000")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(ChangeItemStatus.Submitted)]
    [InlineData(ChangeItemStatus.DulyMade)]
    [InlineData(ChangeItemStatus.Updated)]
    public async Task Start_WhileAnotherUpgradeAwaitsADecision_Is409(ChangeItemStatus undecided)
    {
        SeedRequest(ChangeRequestStatus.Submitted, undecided);

        var response = await Start();

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _factory.FakeChangeRequests.All.Should().ContainSingle();
    }

    [Theory]
    [InlineData(ChangeItemStatus.Approved)]
    [InlineData(ChangeItemStatus.Rejected)]
    public async Task Start_AfterADecidedUpgrade_CreatesANewDraft(ChangeItemStatus decided)
    {
        SeedRequest(ChangeRequestStatus.Submitted, decided);

        (await Start()).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task TheRoutesAreOnlyMappedWithTheInYearChangesFlag()
    {
        using var factory = new AccreditationChangeTestFactory(inYearChangesEnabled: false);
        factory.FakePersistence.Seed(Accreditation());
        using var client = factory.CreateClient();

        (await client.GetAsync(Base, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(Current, new { requestedBand = "UpTo5000" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---------------------------------------------------------------- the draft and its charge

    [Fact]
    public async Task Start_CreatesADraftHoldingOnlyTheUpgradeWithItsCharge()
    {
        var response = await Start("UpTo10000");

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var view = await Json(response);
        view.GetProperty("status").GetString().Should().Be("InProgress");
        view.GetProperty("sites").GetArrayLength().Should().Be(0);
        var upgrade = view.GetProperty("tonnageBandUpgrade");
        upgrade.GetProperty("fromBand").GetString().Should().Be("UpTo500");
        upgrade.GetProperty("requestedBand").GetString().Should().Be("UpTo10000");
        // AC4: £3,276 − £546 for the bands, plus the £100 admin fee.
        var charge = upgrade.GetProperty("charge");
        charge.GetProperty("bandDifferencePence").GetInt32().Should().Be(273_000);
        charge.GetProperty("adminFeePence").GetInt32().Should().Be(10_000);
        charge.GetProperty("totalPence").GetInt32().Should().Be(283_000);
        view.GetProperty("charge").GetProperty("totalPence").GetInt32().Should().Be(283_000);

        var stored = StoredTonnage();
        stored.Sites.Should().BeEmpty();
        stored.ApplicationId.Should().Be(AppId);
        stored.Year.Should().Be(Year);
        stored.TonnageBandUpgrade!.FromBand.Should().Be(PlannedTonnageBand.UpTo500);
        stored.TonnageBandUpgrade.RequestedBand.Should().Be(PlannedTonnageBand.UpTo10000);
        stored.TonnageBandUpgrade.AccreditationApplicationId.Should().Be(AppId);
    }

    // Starting again resumes the one draft with the band chosen now.
    [Fact]
    public async Task Start_WithADraft_ResumesItWithTheNewBand()
    {
        var first = await Json(await Start("UpTo5000"));

        var response = await Start("Over10000");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response)).GetProperty("requestId").GetString().Should().Be(first.GetProperty("requestId").GetString());
        StoredTonnage().TonnageBandUpgrade!.RequestedBand.Should().Be(PlannedTonnageBand.Over10000);
    }

    [Fact]
    public async Task SetBand_ChangesTheDraftsBand()
    {
        await Start("UpTo5000");

        var response = await Client.PatchAsJsonAsync(Current, new { requestedBand = "UpTo10000" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response)).GetProperty("tonnageBandUpgrade").GetProperty("requestedBand").GetString()
            .Should().Be("UpTo10000");
        StoredTonnage().TonnageBandUpgrade!.RequestedBand.Should().Be(PlannedTonnageBand.UpTo10000);
    }

    [Fact]
    public async Task SetBand_ToABandThatIsNotHigher_Is400AndKeepsTheBand()
    {
        await Start("UpTo5000");

        var response = await Client.PatchAsJsonAsync(Current, new { requestedBand = "UpTo500" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        StoredTonnage().TonnageBandUpgrade!.RequestedBand.Should().Be(PlannedTonnageBand.UpTo5000);
    }

    [Fact]
    public async Task SetBand_WithNoDraft_Is404()
    {
        (await Client.PatchAsJsonAsync(Current, new { requestedBand = "UpTo5000" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // RA-739: once Case Management may hold the upgrade, a resubmit replays it as first sent, so its band is fixed.
    [Fact]
    public async Task SetBand_WhenCaseManagementMayHoldIt_Is409()
    {
        var request = SeedRequest(ChangeRequestStatus.InProgress, ChangeItemStatus.InProgress);
        _factory.FakeChangeRequests.Clear();
        request.TonnageBandUpgrade!.CaseManagementMayHold = true;
        _factory.FakeChangeRequests.Seed(request);

        (await Client.PatchAsJsonAsync(Current, new { requestedBand = "UpTo10000" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Client.DeleteAsync(Current, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task GetDraft_ReturnsTheDraftOr404()
    {
        (await Client.GetAsync(Current, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await Start("UpTo5000");

        var response = await Client.GetAsync(Current, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var upgrade = (await Json(response)).GetProperty("tonnageBandUpgrade");
        upgrade.GetProperty("requestedBand").GetString().Should().Be("UpTo5000");
        // Figma: £2,184 − £546 + £100 = £1,738.
        upgrade.GetProperty("charge").GetProperty("totalPence").GetInt32().Should().Be(173_800);
    }

    [Fact]
    public async Task Cancel_DeletesTheDraft()
    {
        await Start();

        (await Client.DeleteAsync(Current, Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _factory.FakeChangeRequests.All.Should().BeEmpty();
        (await Client.DeleteAsync(Current, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // AC7: the tonnage draft and the ORS draft are separate requests; neither's steps take up the other.
    [Fact]
    public async Task TheTonnageDraftAndTheOrsDraftAreSeparateRequests()
    {
        var steel = AccreditationChangeEndpointsTests.SteelAccreditation();
        steel.Prns.PlannedTonnageBand = PlannedTonnageBand.UpTo500;
        Given(steel);
        var sites = $"/api/v1/accreditation-changes/{Org}/{AppId}/requests/current/sites";
        (await Client.PostAsJsonAsync(sites, new { siteId = 901910 }, Ct)).StatusCode.Should().Be(HttpStatusCode.Created);

        (await Start()).StatusCode.Should().Be(HttpStatusCode.Created);

        _factory.FakeChangeRequests.All.Should().HaveCount(2);
        var ors = _factory.FakeChangeRequests.All.Single(r => !r.IsTonnageBandUpgrade);
        ors.Sites.Should().ContainSingle();
        ors.TonnageBandUpgrade.Should().BeNull();
        StoredTonnage().Sites.Should().BeEmpty();
        // The accreditation's ORS view shows the ORS draft as its active request.
        var view = await Json(await Client.GetAsync($"/api/v1/accreditation-changes/{Org}/{AppId}", Ct));
        view.GetProperty("activeRequest").GetProperty("requestId").GetString().Should().Be(ors.RequestId);
        // Another ORS goes into the ORS draft, not the tonnage one.
        (await Client.PostAsJsonAsync(sites, new { siteId = 901912 }, Ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        _factory.FakeChangeRequests.All.Single(r => !r.IsTonnageBandUpgrade).Sites.Should().HaveCount(2);
        StoredTonnage().Sites.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- submit

    private void CaseManagementAnswers(string applicationReference = "IYC-TON-2026-0001", Guid? workItemId = null) =>
        _factory
            .MockCaseWorkingAdapter.SubmitChangeRequestAsync(
                Arg.Any<AccreditationChangeRequest>(),
                Arg.Any<ChangeRequestApplicant>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChangeRequestSubmissionResult([], ["SUB-2026-0042"], new(applicationReference, workItemId)));

    private Task<HttpResponseMessage> SubmitDraft(object? declaration = null) =>
        Client.PostAsJsonAsync(SubmitUrl, declaration ?? Declaration, Ct);

    [Fact]
    public async Task Submit_SendsTheUpgradeToCaseManagementAndStoresItsChargeAndReferences()
    {
        var workItemId = Guid.NewGuid();
        CaseManagementAnswers(workItemId: workItemId);
        await Start("UpTo5000");

        var response = await SubmitDraft();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = StoredTonnage();
        stored.Status.Should().Be(ChangeRequestStatus.Submitted);
        stored.SubmittedBy!.FullName.Should().Be("Jane Smith");
        stored.SubmittedBy.JobTitle.Should().Be("Director");
        stored.PaymentReference.Should().Be("PAY-1");
        stored.ChargePence.Should().Be(173_800);
        stored.SubmissionReference.Should().Be("SUB-2026-0042");
        var item = stored.TonnageBandUpgrade!;
        item.Status.Should().Be(ChangeItemStatus.Submitted);
        item.ChargePence.Should().Be(173_800);
        item.AdminFeePence.Should().Be(10_000);
        item.CaseManagementReference.Should().Be("IYC-TON-2026-0001");
        item.CaseManagementWorkItemId.Should().Be(workItemId);
        await _factory.MockCaseWorkingAdapter.Received(1).SubmitChangeRequestAsync(
            Arg.Is<AccreditationChangeRequest>(r =>
                r.TonnageBandUpgrade!.FromBand == PlannedTonnageBand.UpTo500 && r.ChargePence == 173_800
            ),
            Arg.Is<ChangeRequestApplicant>(a => a.Accreditation!.Id.ToString() == AppId),
            Arg.Any<CancellationToken>()
        );

        var view = await Json(response);
        view.GetProperty("status").GetString().Should().Be("Submitted");
        view.GetProperty("submissionReference").GetString().Should().Be("SUB-2026-0042");
        var upgrade = view.GetProperty("tonnageBandUpgrade");
        upgrade.GetProperty("caseManagementReference").GetString().Should().Be("IYC-TON-2026-0001");
        upgrade.GetProperty("charge").GetProperty("adminFeePence").GetInt32().Should().Be(10_000);
        upgrade.GetProperty("charge").GetProperty("bandDifferencePence").GetInt32().Should().Be(163_800);
        upgrade.GetProperty("charge").GetProperty("totalPence").GetInt32().Should().Be(173_800);
        // AC6: the link now goes to its pay page.
        var status = await Status();
        status.GetProperty("state").GetString().Should().Be("Unpaid");
        status.GetProperty("requestId").GetString().Should().Be(stored.RequestId);
    }

    // A reprocessor's upgrade is submitted and paid for as an exporter's is.
    [Fact]
    public async Task Submit_ForAReprocessor_IsSent()
    {
        Given(Accreditation(exporter: false));
        CaseManagementAnswers();
        await Start();

        (await SubmitDraft()).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // AC17: with no band recorded the upgrade is sent, and charged, from "Up to 500 tonnes".
    [Fact]
    public async Task Submit_WithNoBandRecorded_IsSentFromUpTo500()
    {
        Given(Accreditation(band: null));
        CaseManagementAnswers();
        await Start("UpTo5000");

        (await SubmitDraft()).StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = StoredTonnage();
        stored.Status.Should().Be(ChangeRequestStatus.Submitted);
        stored.TonnageBandUpgrade!.FromBand.Should().Be(PlannedTonnageBand.UpTo500);
        stored.TonnageBandUpgrade.ChargePence.Should().Be(173_800);
        await _factory.MockCaseWorkingAdapter.Received(1).SubmitChangeRequestAsync(
            Arg.Is<AccreditationChangeRequest>(r => r.TonnageBandUpgrade!.FromBand == PlannedTonnageBand.UpTo500),
            Arg.Any<ChangeRequestApplicant>(),
            Arg.Any<CancellationToken>()
        );
    }

    // AC4: the charge is always above 0, so the payment reference the operator was given is required.
    [Fact]
    public async Task Submit_WithoutAPaymentReference_Is400()
    {
        await Start();

        var response = await SubmitDraft(new { fullName = "Jane Smith", jobTitle = "Director" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(response)).GetProperty("errors").TryGetProperty("PaymentReference", out _).Should().BeTrue();
        StoredTonnage().Status.Should().Be(ChangeRequestStatus.InProgress);
    }

    [Fact]
    public async Task Submit_WithNoDraft_Is404()
    {
        (await SubmitDraft()).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // The band was raised (another upgrade granted) since the draft was started, so it is no longer an upgrade.
    [Fact]
    public async Task Submit_WhenTheBandIsNoLongerHigher_Is409AndSendsNothing()
    {
        var accreditation = Accreditation(PlannedTonnageBand.UpTo500);
        Given(accreditation);
        await Start("UpTo5000");
        accreditation.Prns.PlannedTonnageBand = PlannedTonnageBand.UpTo5000;

        var response = await SubmitDraft();

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await _factory.MockCaseWorkingAdapter.DidNotReceiveWithAnyArgs().SubmitChangeRequestAsync(default!, default!, Ct);
        StoredTonnage().Status.Should().Be(ChangeRequestStatus.InProgress);
    }

    // The charge is worked out from the band at submit, not when the draft was started.
    [Fact]
    public async Task Submit_ChargesFromTheBandAtSubmit()
    {
        var accreditation = Accreditation(PlannedTonnageBand.UpTo500);
        Given(accreditation);
        CaseManagementAnswers();
        await Start("Over10000");
        accreditation.Prns.PlannedTonnageBand = PlannedTonnageBand.UpTo5000;

        (await SubmitDraft()).StatusCode.Should().Be(HttpStatusCode.OK);

        var item = StoredTonnage().TonnageBandUpgrade!;
        item.FromBand.Should().Be(PlannedTonnageBand.UpTo5000);
        // £3,965 − £2,184 + £100.
        item.ChargePence.Should().Be(188_100);
    }

    // AC7: never sent with ORS changes.
    [Fact]
    public async Task Submit_ARequestHoldingSitesAndAnUpgrade_Is422AndSendsNothing()
    {
        var request = SeedRequest(ChangeRequestStatus.InProgress, ChangeItemStatus.InProgress);
        _factory.FakeChangeRequests.Clear();
        request.Sites = [new ChangeRequestSite { SiteId = 901910, OrsId = "005", SiteName = "Site" }];
        _factory.FakeChangeRequests.Seed(request);

        var response = await SubmitDraft();

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        await _factory.MockCaseWorkingAdapter.DidNotReceiveWithAnyArgs().SubmitChangeRequestAsync(default!, default!, Ct);
    }

    // AC9: as ORS, a failure reopens the draft and is a 503, so the operator stays on the declaration and can retry.
    [Theory]
    [InlineData("rejected")]
    [InlineData("timeout")]
    [InlineData("not-configured")]
    public async Task Submit_CaseManagementFails_Returns503AndKeepsTheDraft(string failure)
    {
        _factory
            .MockCaseWorkingAdapter.SubmitChangeRequestAsync(
                Arg.Any<AccreditationChangeRequest>(),
                Arg.Any<ChangeRequestApplicant>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(
                failure switch
                {
                    "rejected" => new HttpRequestException("refused", null, HttpStatusCode.BadRequest),
                    "timeout" => new CaseWorkingApiTimeoutException("timed out", new TaskCanceledException()),
                    _ => new CaseWorkingNotConfiguredException(),
                }
            );
        await Start();

        var response = await SubmitDraft();

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var stored = StoredTonnage();
        stored.Status.Should().Be(ChangeRequestStatus.InProgress);
        stored.SubmittedBy.Should().BeNull();
        stored.PaymentReference.Should().BeNull();
        stored.ChargePence.Should().BeNull();
        stored.SubmissionReference.Should().BeNull();
        var item = stored.TonnageBandUpgrade!;
        item.Status.Should().Be(ChangeItemStatus.InProgress);
        item.ChargePence.Should().BeNull();
        item.AdminFeePence.Should().BeNull();
        item.CaseManagementReference.Should().BeNull();
        // A timeout may leave Case Management holding it, so its band is then fixed; a refusal proves it holds nothing.
        item.CaseManagementMayHold.Should().Be(failure == "timeout");
        (await Status()).GetProperty("state").GetString().Should().Be("Draft");
    }

    [Fact]
    public async Task Submit_WhileAnotherUpgradeAwaitsADecision_Is409()
    {
        await Start();
        SeedRequest(ChangeRequestStatus.Submitted, ChangeItemStatus.DulyMade);

        (await SubmitDraft()).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    // The ORS submit never sends the tonnage draft.
    [Fact]
    public async Task OrsSubmit_WithOnlyATonnageDraft_Is404()
    {
        await Start();

        var response = await Client.PostAsJsonAsync(
            $"/api/v1/accreditation-changes/{Org}/{AppId}/requests/current/submit",
            Declaration,
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}

// RA-497: the submission as ManagementBe receives it, through the real HttpCaseWorkingApiAdapter: T2's
// upgrade-tonnage-band contract (management-be docs/work-items.md, "Tonnage band upgrade").
public sealed class TonnageBandUpgradeCaseManagementHttpTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeManagementBe _managementBe = new();
    private readonly TonnageBandUpgradeTestFactory _factory;
    private readonly HttpClient _client;

    public TonnageBandUpgradeCaseManagementHttpTests()
    {
        _factory = new TonnageBandUpgradeTestFactory(new FakePaymentPersistence(), TonnageBandUpgradeEndpointTests.Clock, _managementBe);
        _factory.FakePersistence.Seed(TonnageBandUpgradeEndpointTests.Accreditation(PlannedTonnageBand.UpTo500));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _managementBe.Dispose();
    }

    // ManagementBe's 201: the work item itself, its references in its payload.
    private static (HttpStatusCode, string) Created(Guid id, string? applicationReference = "IYC-TON-2026-0007") =>
        (
            HttpStatusCode.Created,
            JsonSerializer.Serialize(
                new
                {
                    id,
                    typeId = "upgrade-tonnage-band",
                    stateId = "submitted",
                    payload = new { submissionReference = "SUB-2026-0042", submissionSize = 1, applicationReference },
                }
            )
        );

    private async Task<HttpResponseMessage> StartAndSubmit(string band = "UpTo5000")
    {
        (await _client.PostAsJsonAsync(TonnageBandUpgradeEndpointTests.Current, new { requestedBand = band }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        return await Submit();
    }

    private Task<HttpResponseMessage> Submit() =>
        _client.PostAsJsonAsync(
            TonnageBandUpgradeEndpointTests.SubmitUrl,
            new { fullName = "Jane Smith", jobTitle = "Director", email = "jane@example.com", paymentReference = "PAY-1" },
            Ct
        );

    [Fact]
    public async Task Submit_PostsOneUpgradeTonnageBandWorkItemAndStoresItsReferences()
    {
        var id = Guid.NewGuid();
        _managementBe.Respond = _ => Created(id);

        var response = await StartAndSubmit();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var sent = _managementBe.Requests.Single();
        sent["typeId"]!.GetValue<string>().Should().Be("upgrade-tonnage-band");
        sent["source"]!.GetValue<string>().Should().Be("operator-fe");
        var payload = sent["payload"]!.AsObject();
        var stored = _factory.FakeChangeRequests.All.Single();
        var accreditation = TonnageBandUpgradeEndpointTests.Accreditation();
        payload["operatorRequestId"]!.GetValue<string>().Should().Be(stored.RequestId);
        payload["operatorOrganisationId"]!.GetValue<string>().Should().Be(TonnageBandUpgradeEndpointTests.Org);
        payload["accreditationApplicationId"]!.GetValue<string>().Should().Be(TonnageBandUpgradeEndpointTests.AppId);
        payload["organisationName"]!.GetValue<string>().Should().Be(accreditation.OrganisationName);
        payload["registrationId"]!.GetValue<string>().Should().Be(accreditation.RegistrationId);
        payload["registrationReference"]!.GetValue<string>().Should().Be(accreditation.RegistrationReference);
        payload["accreditationReference"]!.GetValue<string>().Should().Be(accreditation.AccreditationReference);
        payload["material"]!.GetValue<string>().Should().Be(accreditation.MaterialType.ToString());
        payload["accreditationYear"]!.GetValue<int>().Should().Be(TonnageBandUpgradeEndpointTests.Year);
        payload["nation"]!.GetValue<string>().Should().Be(accreditation.Nation.ToString());
        payload["wasteProcessingType"]!.GetValue<string>().Should().Be("exporter");
        payload["operatorOrgNumber"]!.GetValue<int>().Should().Be(accreditation.OrgId);
        payload["chargePence"]!.GetValue<int>().Should().Be(173_800);
        payload["paymentReference"]!.GetValue<string>().Should().Be("PAY-1");
        payload["submittedBy"]!["fullName"]!.GetValue<string>().Should().Be("Jane Smith");
        payload["submittedBy"]!["jobTitle"]!.GetValue<string>().Should().Be("Director");
        payload["tonnageBand"]!["fromBand"]!.GetValue<string>().Should().Be("UpTo500");
        payload["tonnageBand"]!["toBand"]!.GetValue<string>().Should().Be("UpTo5000");
        payload.ContainsKey("sites").Should().BeFalse();

        stored.SubmissionReference.Should().Be("SUB-2026-0042");
        stored.TonnageBandUpgrade!.CaseManagementReference.Should().Be("IYC-TON-2026-0007");
        stored.TonnageBandUpgrade.CaseManagementWorkItemId.Should().Be(id);
    }

    // AC17: Case Management is sent "Up to 500 tonnes" as the band moved from when none is recorded.
    [Fact]
    public async Task Submit_WithNoBandRecorded_SendsUpTo500AsTheFromBand()
    {
        var accreditation = (
            await _factory.FakePersistence.GetByIdAsync(
                TonnageBandUpgradeEndpointTests.Org,
                TonnageBandUpgradeEndpointTests.AppId
            )
        )!;
        accreditation.Prns.PlannedTonnageBand = null;
        await _factory.FakePersistence.UpdateAsync(accreditation);
        _managementBe.Respond = _ => Created(Guid.NewGuid());

        (await StartAndSubmit("UpTo10000")).StatusCode.Should().Be(HttpStatusCode.OK);

        var payload = _managementBe.Requests.Single()["payload"]!;
        payload["tonnageBand"]!["fromBand"]!.GetValue<string>().Should().Be("UpTo500");
        payload["tonnageBand"]!["toBand"]!.GetValue<string>().Should().Be("UpTo10000");
        payload["chargePence"]!.GetValue<int>().Should().Be(283_000);
    }

    // AC9: a failed submit reopens the draft; the retry is sent with the same operatorRequestId, which ManagementBe
    // replays idempotently.
    [Fact]
    public async Task Submit_AfterAFailure_RetriesWithTheSameOperatorRequestId()
    {
        _managementBe.Respond = _ => (HttpStatusCode.BadGateway, "{}");
        (await StartAndSubmit()).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        _factory.FakeChangeRequests.All.Single().Status.Should().Be(ChangeRequestStatus.InProgress);

        var id = Guid.NewGuid();
        _managementBe.Respond = _ => Created(id);
        var retry = await Submit();

        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        _managementBe.Requests.Should().HaveCount(2);
        _managementBe.Requests.Select(r => r["payload"]!["operatorRequestId"]!.GetValue<string>())
            .Distinct().Should().ContainSingle().Which.Should().Be(_factory.FakeChangeRequests.All.Single().RequestId);
        _factory.FakeChangeRequests.All.Single().TonnageBandUpgrade!.CaseManagementWorkItemId.Should().Be(id);
    }

    // A 201 without the upgrade's reference is a work item the operator could never be shown: it fails as ORS does.
    [Fact]
    public async Task Submit_WhenTheResponseHasNoApplicationReference_Is503AndReopens()
    {
        _managementBe.Respond = _ => Created(Guid.NewGuid(), applicationReference: null);

        (await StartAndSubmit()).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        _factory.FakeChangeRequests.All.Single().Status.Should().Be(ChangeRequestStatus.InProgress);
    }

    private sealed class FakeManagementBe : HttpMessageHandler
    {
        public Func<JsonNode, (HttpStatusCode Status, string Body)> Respond { get; set; } =
            _ => (HttpStatusCode.NotFound, "{}");

        public List<JsonNode> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            request.RequestUri!.ToString().Should().Be($"{AccreditationChangeTestFactory.CaseManagementUrl}/work-items");
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            Requests.Add(body);
            var (status, json) = Respond(body);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
