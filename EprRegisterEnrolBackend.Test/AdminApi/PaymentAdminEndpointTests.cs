using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static EprRegisterEnrolBackend.Test.TestSupport.ProblemAssertions;

namespace EprRegisterEnrolBackend.Test.AdminApi;

// RA-600: the admin payments search and detail, driven the way the admin service calls them (signed, through
// the real host outside Development) over a real ephemeral Mongo seeded with a card payment and an offline one.
public class PaymentAdminEndpointTests : IDisposable
{
    private const string AdminClientId = "epr-register-enrol-admin";
    private const string AdminSecret = "admin-integration-secret";
    private const string ReExClientId = "epr-backend";
    private const string ReExSecret = "reex-integration-secret";
    private const string Base = "/admin/payments";

    private readonly EphemeralMongoTestFactory _factory;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _client;

    public PaymentAdminEndpointTests(MongoIntegrationFixture fixture)
    {
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "admin_payments",
            Environments.Production,
            new Dictionary<string, string?>
            {
                ["ServiceClients:Clients:0:Name"] = "reex",
                ["ServiceClients:Clients:0:ClientId"] = ReExClientId,
                ["ServiceClients:Clients:1:Name"] = "admin",
                ["ServiceClients:Clients:1:ClientId"] = AdminClientId,
                ["AUTH_SHARED_SECRET:REEX"] = ReExSecret,
                ["AUTH_SHARED_SECRET:ADMIN"] = AdminSecret,
                ["AUTH_SHARED_SECRET:MANAGEMENT_BE"] = "integration-management-be-secret",
                ["AUTH_SHARED_SECRET:FRONTEND"] = "integration-frontend-secret",
                ["CaseWorking:UseStub"] = "true",
            }
        );
        // Payments are registered with in-year changes; register the collection alone here.
        _host = _factory.WithWebHostBuilder(b =>
            b.ConfigureTestServices(s => s.AddSingleton<IPaymentPersistence, PaymentPersistence>())
        );
        _client = _host.CreateClient();
        SeedAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _host.Services.GetRequiredService<IMongoDbClientFactory>().GetClient().DropDatabase(_factory.DatabaseName);
        _client.Dispose();
        _host.Dispose();
        _factory.Dispose();
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task SeedAsync()
    {
        var payments = _host.Services.GetRequiredService<IPaymentPersistence>();
        await payments.InsertAsync(Payment("card-declined", PaymentMethod.GovUkPay, PaymentStatus.Declined, "IYC-1", new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc)));
        await payments.InsertAsync(Payment("card-paid", PaymentMethod.GovUkPay, PaymentStatus.Succeeded, "IYC-1", new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)));
        await payments.InsertAsync(Payment("offline", PaymentMethod.Offline, PaymentStatus.Received, "IYC-2", new(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc)));
    }

    private static PaymentRecord Payment(string id, PaymentMethod method, PaymentStatus status, string reference, DateTime at) =>
        new()
        {
            PaymentId = id,
            OrganisationId = method == PaymentMethod.Offline ? "50019" : "50025",
            Purpose = "OrsChange",
            Regulator = new PaymentRegulator { Code = "EA", Nation = "GB-ENG" },
            SubmissionReference = "SUB-2026-0001",
            Applications =
            [
                new PaymentApplication
                {
                    Legacy = new PaymentLegacyLink { RequestId = "req", ItemId = Guid.NewGuid(), RequestVersion = 1 },
                    ApplicationReference = reference,
                    ChargePence = 32800,
                },
            ],
            AmountPence = 32800,
            PaymentReference = "PR/PK/EXP/" + (method == PaymentMethod.Offline ? "50019" : "50025"),
            Method = method,
            Status = status,
            Finished = true,
            Paid = PaymentStatusRules.IsPaid(status),
            GovUkPay = method == PaymentMethod.GovUkPay
                ? new GovUkPayDetails
                {
                    // RA-860: the paid one records its service; the declined one predates services being recorded.
                    Service = id == "card-paid" ? "NRW" : null,
                    Account = "test",
                    ReturnTokenHash = "sha256:" + id,
                    PaymentId = "gp-" + id,
                }
                : null,
            Offline = method == PaymentMethod.Offline
                ? new OfflinePaymentDetails { RecordedBy = "caseworker-1", RecordedByName = "A Caseworker" }
                : null,
            CreatedAt = at,
            UpdatedAt = at,
        };

    private Task<HttpResponseMessage> Get(string path, string clientId = AdminClientId, string secret = AdminSecret) =>
        _client.SendAsync(ServiceClientSigner.Request(HttpMethod.Get, path, clientId, secret), Ct);

    private async Task<List<string>> Ids(string path)
    {
        var response = await Get(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        return page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("paymentId").GetString()!).ToList();
    }

    [Fact]
    public async Task WithNoSearchOrFilters_EveryPaymentIsListed_NewestFirst()
    {
        (await Ids(Base)).Should().Equal("offline", "card-paid", "card-declined");
    }

    [Fact]
    public async Task Filters_NarrowByMethodStatusAndPaid()
    {
        (await Ids($"{Base}?method=GovUkPay")).Should().Equal("card-paid", "card-declined");
        (await Ids($"{Base}?status=Declined&status=Received")).Should().Equal("offline", "card-declined");
        (await Ids($"{Base}?paid=true")).Should().Equal("offline", "card-paid");
    }

    [Fact]
    public async Task Q_MatchesReferencesAsText()
    {
        (await Ids($"{Base}?q=IYC-1&searchFields=applicationReference")).Should().Equal("card-paid", "card-declined");
        (await Ids($"{Base}?q=50019&searchFields=organisation")).Should().Equal("offline");
        (await Ids($"{Base}?q=gp-card-paid")).Should().Equal("card-paid");
        (await Ids($"{Base}?q=.*")).Should().BeEmpty();
    }

    [Fact]
    public async Task Rows_HoldNoPersonalData()
    {
        var response = await Get(Base);
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.Should().NotContain("A Caseworker").And.NotContain("caseworker-1");
    }

    // RA-860: which agency's GOV.UK Pay service took a card payment; none for older card payments and offline ones.
    [Fact]
    public async Task Rows_NameTheGovUkPayServiceWhereRecorded()
    {
        var page = JsonDocument.Parse(await (await Get(Base)).Content.ReadAsStringAsync(Ct)).RootElement;
        var services = page.GetProperty("items")
            .EnumerateArray()
            .ToDictionary(i => i.GetProperty("paymentId").GetString()!, i => i.GetProperty("govUkPayService").GetString());

        services.Should().Equal(
            new Dictionary<string, string?> { ["card-paid"] = "NRW", ["card-declined"] = null, ["offline"] = null }
        );
    }

    [Fact]
    public async Task Detail_ReturnsTheStoredPayment()
    {
        var response = await Get($"{Base}/offline");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("\"recordedByName\" : \"A Caseworker\"");
    }

    [Fact]
    public async Task Detail_OfAnUnknownPayment_Is404()
    {
        await AssertProblem(await Get($"{Base}/nope"), HttpStatusCode.NotFound, "payment_not_found");
    }

    [Theory]
    [InlineData("?method=Cheque", "invalid_method")]
    [InlineData("?status=Paid", "invalid_status")]
    [InlineData("?searchFields=name&q=x", "invalid_search_fields")]
    [InlineData("?colour=red", "unknown_parameter")]
    public async Task BadInput_Is400(string query, string code)
    {
        await AssertProblem(await Get($"{Base}{query}"), HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public async Task AnotherKnownClient_Is403()
    {
        await AssertProblem(await Get(Base, ReExClientId, ReExSecret), HttpStatusCode.Forbidden, "forbidden");
    }
}
