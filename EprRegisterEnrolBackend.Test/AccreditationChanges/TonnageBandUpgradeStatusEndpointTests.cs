using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.Payments;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-497 T6 (RA-838 AC04/AC10): Case Management pushes a tonnage band upgrade work item's status changes to the
// request's one tonnage item, mapped as an ORS item's are. Its approval, sent at confirm contact (Granted) with the
// approval date as effectiveDate, moves the accreditation to the requested band; a refusal changes nothing. The
// accreditation is TonnageBandUpgradeEndpointTests' org 50019 fixture, on the "Up to 500 tonnes" band.
public sealed class TonnageBandUpgradeStatusEndpointTests : IDisposable
{
    private static readonly DateTime Watermark = new(2026, 6, 2, 9, 0, 0, DateTimeKind.Utc);

    // The approval date Case Management sends: the UK date the request was determined.
    private static readonly DateOnly ApprovalDate = new(2026, 6, 10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakePaymentPersistence _payments = new();
    private readonly TonnageBandUpgradeTestFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _workItemId = Guid.NewGuid();

    public TonnageBandUpgradeStatusEndpointTests()
    {
        _factory = new TonnageBandUpgradeTestFactory(_payments, TonnageBandUpgradeEndpointTests.Clock);
        _factory.FakePersistence.Seed(TonnageBandUpgradeEndpointTests.Accreditation());
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    // A submitted upgrade from "Up to 500 tonnes" to "Up to 5,000 tonnes", given its work item.
    private AccreditationChangeRequest SeedSubmitted(ChangeItemStatus status = ChangeItemStatus.Submitted)
    {
        var request = new AccreditationChangeRequest
        {
            OrganisationId = TonnageBandUpgradeEndpointTests.Org,
            ApplicationId = TonnageBandUpgradeEndpointTests.AppId,
            RegistrationId = DevExporterOrg.InYearChange.RegistrationId.ToString(),
            MaterialType = DevExporterOrg.InYearChange.Material,
            Year = TonnageBandUpgradeEndpointTests.Year,
            Status = ChangeRequestStatus.Submitted,
            SubmittedAt = Watermark.AddDays(-1),
            PaymentReference = "PAY-1",
            TonnageBandUpgrade = new TonnageBandUpgradeItem
            {
                FromBand = PlannedTonnageBand.UpTo500,
                RequestedBand = PlannedTonnageBand.UpTo5000,
                Status = status,
                AccreditationApplicationId = TonnageBandUpgradeEndpointTests.AppId,
                CaseManagementReference = "IYC-TON-2026-0001",
                CaseManagementWorkItemId = _workItemId,
            },
        };
        request.SetCharge(
            ChangeRequestRules.Charge(0),
            TonnageUpgradeCharges.Charge(PlannedTonnageBand.UpTo500, PlannedTonnageBand.UpTo5000)
        );
        _factory.FakeChangeRequests.Seed(request);
        return request;
    }

    private Task<HttpResponseMessage> Push(
        string toStateId,
        DateTime occurredAt,
        DateOnly? effectiveDate = null,
        DateOnly? paymentDate = null,
        Guid? workItemId = null
    ) =>
        _client.PostAsJsonAsync(
            "/" + ChangeRequestStatusEndpoints.Route.Replace("{workItemId}", (workItemId ?? _workItemId).ToString()),
            new
            {
                toStateId,
                toStateDisplayName = toStateId,
                actionId = "some-action",
                actionDisplayName = "Some action",
                occurredAt,
                effectiveDate,
                paymentDate,
                paymentRecordedById = paymentDate is null ? null : "caseworker-1",
                paymentRecordedByName = paymentDate is null ? null : "Casey Worker",
            },
            Ct
        );

    private TonnageBandUpgradeItem Item() => _factory.FakeChangeRequests.All.Single().TonnageBandUpgrade!;

    private async Task<PlannedTonnageBand?> AccreditationBand() =>
        (
            await _factory.FakePersistence.GetByIdAsync(
                TonnageBandUpgradeEndpointTests.Org,
                TonnageBandUpgradeEndpointTests.AppId
            )
        )!.Prns.PlannedTonnageBand;

    // ---------------------------------------------------------------- the grant

    [Fact]
    public async Task Approved_MovesTheAccreditationToTheRequestedBand_ValidFromTheApprovalDateToTheAccreditationsEnd()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);
        var occurredAt = Watermark.AddDays(8);

        var response = await Push("approved", occurredAt, ApprovalDate);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.UpTo5000);
        Item().Status.Should().Be(ChangeItemStatus.Approved);
        Item().ValidFrom.Should().Be(new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc));
        Item().ValidTo.Should().Be(new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));
        Item().CaseManagementStatusUpdatedAt.Should().Be(occurredAt);
    }

    // Review BE F8: valid-to is inclusive. The new band holds on every day from the approval date to 31 December,
    // that day included, and not on 1 January.
    [Fact]
    public async Task Approved_TheNewBandIsValidOnItsValidToDayAndNotTheDayAfter()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);

        (await Push("approved", Watermark.AddDays(8), ApprovalDate)).StatusCode.Should().Be(HttpStatusCode.OK);

        var item = Item();
        ChangeItemValidity.IsValidOn(item.ValidFrom, item.ValidTo, new DateOnly(2026, 6, 9)).Should().BeFalse();
        ChangeItemValidity.IsValidOn(item.ValidFrom, item.ValidTo, new DateOnly(2026, 6, 10)).Should().BeTrue();
        ChangeItemValidity.IsValidOn(item.ValidFrom, item.ValidTo, new DateOnly(2026, 12, 31)).Should().BeTrue();
        ChangeItemValidity.IsValidOn(item.ValidFrom, item.ValidTo, new DateOnly(2027, 1, 1)).Should().BeFalse();
        ChangeItemValidity
            .EndsAt(item.ValidTo!.Value)
            .Should()
            .Be(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    // An older Case Management sends no effectiveDate: the upgrade, like an ORS update, takes effect from the UK date
    // of occurredAt, when it confirmed the contact.
    [Fact]
    public async Task Approved_WithoutAnEffectiveDate_IsValidFromTheUkDateOfOccurredAt()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);

        var response = await Push("approved", new DateTime(2026, 6, 10, 23, 30, 0, DateTimeKind.Utc));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.UpTo5000);
        Item().ValidFrom.Should().Be(new DateTime(2026, 6, 11, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task Approved_RespondsWithTheGrantedTonnageItem()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);

        var response = await Push("approved", Watermark.AddDays(8), ApprovalDate);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("status").GetString().Should().Be("Approved");
        body.GetProperty("requestedBand").GetString().Should().Be("UpTo5000");
        body.GetProperty("validTo").GetDateTime().Should().Be(new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));
    }

    // Case Management's confirm-contact retry: the repeat is accepted and writes nothing.
    [Fact]
    public async Task ApprovedAgain_ChangesNothing()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);
        var first = Watermark.AddDays(8);
        (await Push("approved", first, ApprovalDate)).StatusCode.Should().Be(HttpStatusCode.OK);
        var version = _factory.FakeChangeRequests.All.Single().Version;

        var again = await Push("approved", first.AddMinutes(5), ApprovalDate);

        again.StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.FakeChangeRequests.All.Single().Version.Should().Be(version);
        Item().CaseManagementStatusUpdatedAt.Should().Be(first);
        Item().ValidFrom.Should().Be(new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc));
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.UpTo5000);
    }

    // Without a transaction (dual-write off) the band can land and the item's write be lost: the retry finds the band
    // already moved, writes it no more, and grants the item.
    [Fact]
    public async Task Approved_BandAlreadyMovedByALostGrant_GrantsTheItem()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);
        var accreditation = (
            await _factory.FakePersistence.GetByIdAsync(
                TonnageBandUpgradeEndpointTests.Org,
                TonnageBandUpgradeEndpointTests.AppId
            )
        )!;
        accreditation.Prns.PlannedTonnageBand = PlannedTonnageBand.UpTo5000;
        await _factory.FakePersistence.UpdateAsync(accreditation);

        var response = await Push("approved", Watermark.AddDays(8), ApprovalDate);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Approved);
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.UpTo5000);
    }

    // The accreditation moved past the requested band some other way: granting would lower it, so nothing is written.
    [Fact]
    public async Task Approved_AccreditationAlreadyOnAHigherBand_Returns409AndWritesNothing()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);
        var accreditation = (
            await _factory.FakePersistence.GetByIdAsync(
                TonnageBandUpgradeEndpointTests.Org,
                TonnageBandUpgradeEndpointTests.AppId
            )
        )!;
        accreditation.Prns.PlannedTonnageBand = PlannedTonnageBand.Over10000;
        await _factory.FakePersistence.UpdateAsync(accreditation);

        var response = await Push("approved", Watermark.AddDays(8), ApprovalDate);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item().Status.Should().Be(ChangeItemStatus.DulyMade);
        Item().CaseManagementStatusUpdatedAt.Should().BeNull();
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.Over10000);
    }

    // AC17: an accreditation with no band recorded is on "Up to 500 tonnes", so an upgrade from it is granted.
    [Fact]
    public async Task Approved_WithNoBandRecorded_MovesTheAccreditationToTheRequestedBand()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);
        var accreditation = (
            await _factory.FakePersistence.GetByIdAsync(
                TonnageBandUpgradeEndpointTests.Org,
                TonnageBandUpgradeEndpointTests.AppId
            )
        )!;
        accreditation.Prns.PlannedTonnageBand = null;
        await _factory.FakePersistence.UpdateAsync(accreditation);

        var response = await Push("approved", Watermark.AddDays(8), ApprovalDate);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Approved);
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.UpTo5000);
    }

    // ---------------------------------------------------------------- refusal

    // RA-838 AC13: a refusal changes nothing, and the operator can ask again.
    [Fact]
    public async Task Rejected_LeavesTheBandAndLetsTheOperatorAskAgain()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);

        var response = await Push("rejected", Watermark.AddDays(8));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Rejected);
        Item().ValidFrom.Should().BeNull();
        Item().ValidTo.Should().BeNull();
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.UpTo500);
        var status = await _client.GetFromJsonAsync<JsonElement>(TonnageBandUpgradeEndpointTests.Base, Ct);
        status.GetProperty("state").GetString().Should().Be("None");
        (await _client.PostAsJsonAsync(TonnageBandUpgradeEndpointTests.Current, new { requestedBand = "UpTo10000" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task RejectedThenApproved_Returns409AndLeavesTheBand()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);
        (await Push("rejected", Watermark.AddDays(8))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await Push("approved", Watermark.AddDays(9), ApprovalDate);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item().Status.Should().Be(ChangeItemStatus.Rejected);
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.UpTo500);
    }

    // ---------------------------------------------------------------- the lifecycle before a decision

    [Theory]
    [InlineData("submitted", ChangeItemStatus.Submitted)]
    [InlineData("duly-made", ChangeItemStatus.DulyMade)]
    [InlineData("assessment-started", ChangeItemStatus.DulyMade)]
    [InlineData("assessment-in-progress", ChangeItemStatus.Updated)]
    [InlineData("updated", ChangeItemStatus.Updated)]
    public async Task MappedState_SetsTheTonnageItemsStatusAsAnOrsItems(string toStateId, ChangeItemStatus expected)
    {
        SeedSubmitted();
        var occurredAt = Watermark.AddMinutes(5);

        var response = await Push(toStateId, occurredAt);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(expected);
        Item().CaseManagementStatusUpdatedAt.Should().Be(occurredAt);
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.UpTo500);
    }

    // RA-497 AC5: a bank transfer's payment date, entered by the caseworker at duly made, records the payment for the
    // upgrade's own charge.
    [Fact]
    public async Task DulyMade_WithAPaymentDate_RecordsTheBankTransferForTheUpgrade()
    {
        var request = SeedSubmitted();

        var response = await Push("duly-made", Watermark.AddMinutes(5), paymentDate: new DateOnly(2026, 6, 1));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.DulyMade);
        var payment = _payments.All.Single();
        payment.Method.Should().Be(PaymentMethod.Offline);
        payment.Paid.Should().BeTrue();
        payment.PaidAmountPence.Should().Be(request.TonnageBandUpgrade!.ChargePence);
        payment.PaidAt.Should().Be(new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        payment.Applications.Single().ApplicationReference.Should().Be("IYC-TON-2026-0001");
    }

    [Fact]
    public async Task UnknownWorkItem_Returns404()
    {
        SeedSubmitted();

        var response = await Push("approved", Watermark.AddDays(8), ApprovalDate, workItemId: Guid.NewGuid());

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Item().Status.Should().Be(ChangeItemStatus.Submitted);
        (await AccreditationBand()).Should().Be(PlannedTonnageBand.UpTo500);
    }

    // What the operator's change-requests list and detail read: the decided item's status, and once granted, the dates
    // its band holds between.
    [Fact]
    public async Task Approved_TheOperatorsRequestsShowTheUpgradeGrantedWithItsDates()
    {
        SeedSubmitted(ChangeItemStatus.DulyMade);
        (await Push("approved", Watermark.AddDays(8), ApprovalDate)).StatusCode.Should().Be(HttpStatusCode.OK);

        var view = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/v1/accreditation-changes/{TonnageBandUpgradeEndpointTests.Org}/{TonnageBandUpgradeEndpointTests.AppId}",
            Ct
        );

        var upgrade = view.GetProperty("requests")[0].GetProperty("tonnageBandUpgrade");
        upgrade.GetProperty("status").GetString().Should().Be("Approved");
        upgrade.GetProperty("requestedBand").GetString().Should().Be("UpTo5000");
        upgrade.GetProperty("validFrom").GetDateTime().Should().Be(new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc));
        upgrade.GetProperty("validTo").GetDateTime().Should().Be(new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));
    }
}
