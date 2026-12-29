using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

/// <summary>
/// RA-930: ManagementBe is asked to record an accreditation approved off service as an approved case
/// (<c>POST /work-items/re-accreditation/off-service-imports</c>), with the application as any re-accreditation is
/// submitted, and its answer gives the case's reference and id. Anything that stops it is reported, never thrown.
/// </summary>
public sealed class HttpCaseWorkingApiAdapterOffServiceImportTests
{
    private const string Url = "http://management-be";
    private static readonly ObjectId ApplicationObjectId = ObjectId.Parse("65f0c0ffee0000000000dd01");
    private static readonly Guid WorkItemId = Guid.Parse("0f9e4c5a-9a3b-4d8e-8b1a-930000000001");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly OffServiceCaseImport Import = new(
        "A27EX5009300001PL",
        new DateOnly(2027, 1, 1),
        "Approved off service",
        "RA-930 off-service import"
    );

    private static AccreditationApplicationModel Application() =>
        new()
        {
            Id = ApplicationObjectId,
            OrganisationId = "65f0c0ffee0000000000aa01",
            RegistrationId = "65f0c0ffee0000000000bb01",
            OrganisationName = "Off Service Exporter Ltd",
            OrgId = 500930,
            RegistrationReference = "R27EX5009300001PL",
            MaterialType = MaterialType.Plastic,
            Year = 2027,
            Nation = Nation.Wales,
            IsExporter = true,
            ApplicationStatus = ApplicationStatus.Approved,
            AccreditationReference = "A27EX5009300001PL",
            // A band would give a normal submission a charge; an import was never charged.
            Prns = new AccreditationApplicationPrns { PlannedTonnageBand = PlannedTonnageBand.UpTo5000 },
        };

    private static object Created(string outcome = "created") =>
        new { workItemId = WorkItemId, applicationReference = "AP-930", outcome };

    private static HttpCaseWorkingApiAdapter AdapterFor(HttpMessageHandler handler, string url = Url)
    {
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("DefaultClient").Returns(new HttpClient(handler));
        return new HttpCaseWorkingApiAdapter(
            httpClientFactory,
            Options.Create(new CaseWorkingApiConfig { Url = url, ClientId = "operator-backend" }),
            EnabledNullLogger<HttpCaseWorkingApiAdapter>.Instance
        );
    }

    [Fact]
    public async Task The_import_is_posted_to_the_off_service_imports_route_on_behalf_of_the_import()
    {
        var handler = new RecordingHandler(HttpStatusCode.Created, Created());

        await AdapterFor(handler).ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        handler.Method.Should().Be(HttpMethod.Post);
        handler.Uri.Should().Be($"{Url}/work-items/re-accreditation/off-service-imports");
        handler.Headers["x-cdp-client-id"].Should().Be("operator-backend");
        handler.Headers["x-cdp-user-id"].Should().Be(HttpCaseWorkingApiAdapter.OffServiceImportUserId);
        handler.Headers.Should().ContainKey("x-cdp-user-name");
    }

    [Fact]
    public async Task The_body_carries_the_number_start_date_reason_and_source()
    {
        var handler = new RecordingHandler(HttpStatusCode.Created, Created());

        await AdapterFor(handler).ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        var body = handler.Body!;
        body["accreditationNumber"]!.GetValue<string>().Should().Be("A27EX5009300001PL");
        body["accreditationStartDate"]!.GetValue<string>().Should().Be("2027-01-01");
        body["reason"]!.GetValue<string>().Should().Be("Approved off service");
        body["source"]!.GetValue<string>().Should().Be("RA-930 off-service import");
    }

    [Fact]
    public async Task The_payload_is_the_application_as_a_submission_sends_it_keyed_on_its_id()
    {
        var handler = new RecordingHandler(HttpStatusCode.Created, Created());

        await AdapterFor(handler).ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        var payload = handler.Body!["payload"]!;
        payload["operatorApplicationId"]!.GetValue<string>().Should().Be(ApplicationObjectId.ToString());
        payload["operatorOrganisationId"]!.GetValue<string>().Should().Be("65f0c0ffee0000000000aa01");
        payload["organisationName"]!.GetValue<string>().Should().Be("Off Service Exporter Ltd");
        payload["material"]!.GetValue<string>().Should().Be("plastic");
        payload["nation"]!.GetValue<string>().Should().Be("Wales");
        payload["registrationNumber"]!.GetValue<string>().Should().Be("R27EX5009300001PL");
    }

    [Fact]
    public async Task The_payload_carries_no_charge_as_none_was_taken()
    {
        var handler = new RecordingHandler(HttpStatusCode.Created, Created());

        await AdapterFor(handler).ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        // By any name: the adapter removes the submission payload's charge field, so a rename there must not let one through.
        handler.Body!["payload"]!.AsObject().Select(p => p.Key).Should().NotContain(key =>
            key.Contains("charge", StringComparison.OrdinalIgnoreCase)
        );
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, "created")]
    [InlineData(HttpStatusCode.OK, "already-imported")]
    public async Task The_case_s_reference_and_id_are_handed_back(HttpStatusCode status, string outcome)
    {
        var result = await AdapterFor(new RecordingHandler(status, Created(outcome)))
            .ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        result.Should().Be(OffServiceCaseImportResult.Imported("AP-930", WorkItemId));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_refusal_is_not_imported_and_says_what_ManagementBe_answered(HttpStatusCode status)
    {
        var result = await AdapterFor(new RecordingHandler(status, new { errorCode = "x" }))
            .ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        result.IsImported.Should().BeFalse();
        result.Failure.Should().Contain(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task An_answer_without_an_application_reference_is_not_imported()
    {
        var result = await AdapterFor(new RecordingHandler(HttpStatusCode.Created, new { workItemId = WorkItemId }))
            .ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        result.IsImported.Should().BeFalse();
    }

    public static TheoryData<object> AnswersWithoutAUsableWorkItemId =>
        new()
        {
            new { applicationReference = "AP-930" },
            new { applicationReference = "AP-930", workItemId = "not-a-guid" },
            new { applicationReference = "AP-930", workItemId = Guid.Empty },
        };

    // Without the case's id the application cannot be linked to it, and a re-run would post the case again.
    [Theory]
    [MemberData(nameof(AnswersWithoutAUsableWorkItemId))]
    public async Task An_answer_without_a_usable_work_item_id_is_not_imported(object answer)
    {
        var result = await AdapterFor(new RecordingHandler(HttpStatusCode.Created, answer))
            .ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        result.IsImported.Should().BeFalse();
        result.Failure.Should().Contain("work item id");
    }

    [Fact]
    public async Task An_answer_that_is_not_json_is_not_imported()
    {
        var result = await AdapterFor(new RecordingHandler(HttpStatusCode.Created, null))
            .ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        result.IsImported.Should().BeFalse();
    }

    [Fact]
    public async Task An_unreachable_ManagementBe_is_not_imported()
    {
        var result = await AdapterFor(new ThrowingHandler()).ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        result.IsImported.Should().BeFalse();
        result.Failure.Should().Contain("reached");
    }

    [Fact]
    public async Task Without_a_ManagementBe_url_nothing_is_sent()
    {
        var handler = new RecordingHandler(HttpStatusCode.Created, Created());

        var result = await AdapterFor(handler, url: "").ImportOffServiceAccreditationAsync(Application(), Import, Ct);

        result.IsImported.Should().BeFalse();
        handler.Uri.Should().BeNull();
    }

    // Answers with status and body (raw text "not json" when body is null).
    private sealed class RecordingHandler(HttpStatusCode status, object? body) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Uri { get; private set; }
        public Dictionary<string, string> Headers { get; } = [];
        public JsonNode? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri!.ToString();
            foreach (var header in request.Headers)
            {
                Headers[header.Key] = string.Join(",", header.Value);
            }
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status)
            {
                Content = body is null ? new StringContent("not json") : JsonContent.Create(body),
            };
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused");
    }
}
