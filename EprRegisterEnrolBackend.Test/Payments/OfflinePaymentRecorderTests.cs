using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.AccreditationApplication.Endpoints;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EprRegisterEnrolBackend.Test.Payments;

// RA-723: a bank transfer is known only when a regulator duly makes the item in Case Management with the date it
// was paid; each duly making records one Offline/Received payment for that item, unless it is already paid.
public class OfflinePaymentRecorderTests
{
    private const int Year = 2026;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakePaymentPersistence _payments = new();
    private readonly FakeAccreditationApplicationPersistence _applications = new();
    private readonly Guid _workItemId = Guid.NewGuid();

    private AccreditationChangeRequest Request(int charge = 32800, string? applicationId = "app")
    {
        var accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearChange, Year);
        _applications.Seed(accreditation);
        var request = new AccreditationChangeRequest
        {
            OrganisationId = accreditation.OrganisationId,
            ApplicationId = applicationId is null ? null : accreditation.ApplicationId,
            MaterialType = MaterialType.Plastic,
            Year = Year,
            Status = ChangeRequestStatus.Submitted,
            PaymentReference = "PR/PK/EXP/50019",
            Sites =
            [
                new ChangeRequestSite
                {
                    SiteId = 901910,
                    OrsId = "005",
                    SiteName = "Lyon",
                    ChargePence = charge,
                    CaseManagementReference = "IYC-ORS-2026-00001",
                    CaseManagementWorkItemId = _workItemId,
                },
            ],
        };
        request.SetSubmissionReferences(["SUB-2026-0001"]);
        return request;
    }

    private Task Record(AccreditationChangeRequest request) =>
        new OfflinePaymentRecorder(_payments, _applications, TimeProvider.System, NullLogger<OfflinePaymentRecorder>.Instance)
            .RecordFromDulyMadeAsync(
                request,
                new DulyMadePayment(_workItemId, new DateOnly(2026, 12, 1), "caseworker-1", "Casey Worker"),
                Ct
            );

    [Fact]
    public async Task Records_a_received_bank_transfer_for_the_item_with_who_recorded_it()
    {
        await Record(Request());

        var payment = _payments.All.Single();
        payment.Method.Should().Be(PaymentMethod.Offline);
        payment.Status.Should().Be(PaymentStatus.Received);
        payment.Paid.Should().BeTrue();
        payment.AmountPence.Should().Be(32800);
        payment.PaidAt.Should().Be(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        payment.Regulator.Code.Should().Be("EA");
        payment.SubmissionReference.Should().Be("SUB-2026-0001");
        payment.Applications.Single().Label.Should().Be("Lyon (005)");
        payment.Offline!.RecordedBy.Should().Be("caseworker-1");
        payment.Offline.RecordedByName.Should().Be("Casey Worker");
        payment.Offline.Channel.Should().Be("BankTransfer");
    }

    [Fact]
    public async Task Records_nothing_for_an_item_already_paid_or_a_repeat_of_the_same_push()
    {
        var request = Request();
        await Record(request);
        await Record(request);

        _payments.All.Should().ContainSingle();
    }

    [Fact]
    public async Task Records_nothing_for_a_free_item_or_an_unknown_work_item()
    {
        await Record(Request(charge: 0));
        var other = Request();
        other.Sites[0].CaseManagementWorkItemId = Guid.NewGuid();
        await Record(other);

        _payments.All.Should().BeEmpty();
    }

    [Fact]
    public async Task Names_the_regulator_other_when_the_accreditation_is_not_known()
    {
        await Record(Request(applicationId: null));

        _payments.All.Single().Regulator.Code.Should().Be("Other");
    }

    // RA-497: a tonnage band upgrade paid by bank transfer is recorded the same way, for its one item.
    [Fact]
    public async Task Records_a_received_bank_transfer_for_a_tonnage_upgrade()
    {
        var request = Request();
        request.Sites = [];
        request.TonnageBandUpgrade = new TonnageBandUpgradeItem
        {
            RequestedBand = PlannedTonnageBand.Over10000,
            ChargePence = 351900,
            CaseManagementReference = "IYC-TON-2026-0001",
            CaseManagementWorkItemId = _workItemId,
        };

        await Record(request);

        var payment = _payments.All.Single();
        payment.Purpose.Should().Be("TonnageChange");
        payment.AmountPence.Should().Be(351900);
        payment.PaidAmountPence.Should().Be(351900);
        var application = payment.Applications.Single();
        application.Legacy.ItemId.Should().Be(request.TonnageBandUpgrade.ItemId);
        application.ApplicationReference.Should().Be("IYC-TON-2026-0001");
        application.Label.Should().Be("Tonnage band upgrade (More than 10,000 tonnes)");
    }
}
