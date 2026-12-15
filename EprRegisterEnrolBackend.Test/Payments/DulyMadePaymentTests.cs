using System.Net;
using System.Net.Http.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.AccreditationChanges;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolBackend.Test.Payments;

// RA-723: Case Management's duly-made push, with the payment date the regulator entered and who entered it, records
// the bank transfer for that item. A push without a payment date (a free item, or a card-paid one) records nothing.
public sealed class DulyMadePaymentTests : IDisposable
{
    private const int Year = 2026;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AccreditationChangeTestFactory _factory = new();
    private readonly FakePaymentPersistence _payments = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _client;
    private readonly Guid _workItemId = Guid.NewGuid();
    private readonly AccreditationChangeRequest _request;

    public DulyMadePaymentTests()
    {
        var accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearChange, Year);
        _factory.FakePersistence.Seed(accreditation);
        var request = _request = new AccreditationChangeRequest
        {
            OrganisationId = accreditation.OrganisationId,
            ApplicationId = accreditation.ApplicationId,
            MaterialType = MaterialType.Plastic,
            Year = Year,
            Status = ChangeRequestStatus.Submitted,
            SubmittedAt = new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc),
            PaymentReference = "PR/PK/EXP/50019",
            Sites =
            [
                new ChangeRequestSite
                {
                    SiteId = 901910,
                    OrsId = "005",
                    SiteName = "Lyon",
                    Status = ChangeItemStatus.Submitted,
                    ChargePence = 32800,
                    CaseManagementReference = "IYC-ORS-2026-00001",
                    CaseManagementWorkItemId = _workItemId,
                },
            ],
        };
        _factory.FakeChangeRequests.Seed(request);
        _host = _factory.WithWebHostBuilder(b =>
            b.ConfigureTestServices(s => s.AddSingleton<IPaymentPersistence>(_payments))
        );
        _client = _host.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _host.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> PushDulyMade(DateOnly? paymentDate) =>
        _client.PostAsJsonAsync(
            "/" + ChangeRequestStatusEndpoints.Route.Replace("{workItemId}", _workItemId.ToString()),
            new
            {
                toStateId = "duly-made",
                toStateDisplayName = "Duly made",
                actionId = "duly-make",
                actionDisplayName = "Duly make",
                occurredAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
                paymentDate,
                paymentRecordedById = "caseworker-1",
                paymentRecordedByName = "Casey Worker",
            },
            Ct
        );

    [Fact]
    public async Task A_duly_made_push_with_a_payment_date_records_the_bank_transfer_and_who_recorded_it()
    {
        var response = await PushDulyMade(new DateOnly(2026, 11, 28));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payment = _payments.All.Single();
        payment.Method.Should().Be(PaymentMethod.Offline);
        payment.Status.Should().Be(PaymentStatus.Received);
        payment.PaidAt.Should().Be(new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc));
        payment.Offline!.RecordedBy.Should().Be("caseworker-1");
        payment.Offline.RecordedByName.Should().Be("Casey Worker");
        payment.Applications.Single().ApplicationReference.Should().Be("IYC-ORS-2026-00001");
    }

    // RA-884: duly made whilst a query is open. Case Management pushes it as a queried -> queried self-loop
    // (duly-make-during-query), carrying the payment date as a duly make does. The bank transfer is recorded the same
    // way, and the item stays Queried: the query is still open.
    [Fact]
    public async Task A_duly_make_whilst_queried_push_records_the_bank_transfer_and_keeps_the_item_queried()
    {
        _request.Sites.Single().Status = ChangeItemStatus.Queried;
        _factory.FakeChangeRequests.Clear();
        _factory.FakeChangeRequests.Seed(_request);

        var response = await _client.PostAsJsonAsync(
            "/" + ChangeRequestStatusEndpoints.Route.Replace("{workItemId}", _workItemId.ToString()),
            new
            {
                fromStateId = "queried",
                toStateId = "queried",
                toStateDisplayName = "Queried",
                actionId = "duly-make-during-query",
                actionDisplayName = "Duly make",
                occurredAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
                paymentDate = new DateOnly(2026, 11, 28),
                paymentRecordedById = "caseworker-1",
                paymentRecordedByName = "Casey Worker",
            },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payment = _payments.All.Single();
        payment.Method.Should().Be(PaymentMethod.Offline);
        payment.PaidAt.Should().Be(new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc));
        payment.Offline!.RecordedBy.Should().Be("caseworker-1");
        _factory.FakeChangeRequests.All.Single().Sites.Single().Status.Should().Be(ChangeItemStatus.Queried);
    }

    [Fact]
    public async Task A_duly_made_push_without_a_payment_date_records_nothing()
    {
        (await PushDulyMade(null)).StatusCode.Should().Be(HttpStatusCode.OK);

        _payments.All.Should().BeEmpty();
    }
}
