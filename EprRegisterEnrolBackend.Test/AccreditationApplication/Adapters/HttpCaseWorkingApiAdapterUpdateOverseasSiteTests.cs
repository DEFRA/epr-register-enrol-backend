using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

/// <summary>
/// RA-682, RA-767: a change request holding adds and ORS updates goes to ManagementBe as one submission, under the
/// request's id: add-ORS when it holds any add, each site naming its own type, adds first, with the charge and payment
/// reference only when it holds an add.
/// </summary>
public sealed class HttpCaseWorkingApiAdapterUpdateOverseasSiteTests
{
    private const string Url = "http://management-be";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly AccreditationApplicationModel Accreditation =
        DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearUpdate, 2026);

    private static ChangeRequestSite Update(int siteId, string orsId, string proposedName)
    {
        var ors = ChangeRequestRules.FindSite(Accreditation, siteId)!;
        var previous = OverseasSiteDetails.From(ors);
        return new ChangeRequestSite
        {
            ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
            SiteId = siteId,
            OrsId = orsId,
            SiteName = ors.SiteName,
            Previous = previous,
            Proposed = previous with { SiteName = proposedName },
            ChargePence = 0,
        };
    }

    private static AccreditationChangeRequest Request(params ChangeRequestSite[] sites) =>
        new()
        {
            OrganisationId = Accreditation.OrganisationId,
            ApplicationId = Accreditation.ApplicationId!,
            RegistrationId = Accreditation.RegistrationId,
            MaterialType = Accreditation.MaterialType,
            Year = 2026,
            AccreditationReference = Accreditation.AccreditationReference,
            ChargePence = sites.Count(s => !s.IsUpdate) * 32800,
            PaymentReference = sites.Any(s => !s.IsUpdate) ? "PR/PK/EX/500250" : null,
            SubmittedBy = new SubmittedByModel { FullName = "Jane Smith", JobTitle = "Director", Email = "jane@example.com" },
            Sites = [.. sites],
        };

    private static object Response(string submissionReference, params (int SiteId, string Reference)[] items) =>
        new
        {
            submissionReference,
            workItems = items.Select(i => new { siteId = i.SiteId, id = Guid.NewGuid(), applicationReference = i.Reference }),
        };

    // RA-683
    [Fact]
    public async Task A_registered_ors_update_with_no_previous_details_is_not_sent()
    {
        var handler = new QueuedHandler();
        var broken = Update(902504, "004", "Renamed");
        broken.Selected = false;
        broken.Previous = null;

        var submit = () => AdapterFor(handler).SubmitChangeRequestAsync(Request(broken), Accreditation, Ct);

        await submit.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{broken.ItemId}*no previous details*");
        handler.Bodies.Should().BeEmpty();
    }

    [Fact]
    public async Task A_mixed_request_is_sent_as_one_add_submission_with_each_sites_own_type()
    {
        var handler = new QueuedHandler(
            (
                HttpStatusCode.Created,
                Response(
                    "SUB-2026-0001",
                    (902504, "IYC-ORS-2026-00001"),
                    (902501, "IYC-ORS-2026-00002"),
                    (902502, "IYC-ORS-2026-00003")
                )
            )
        );
        var request = Request(
            Update(902501, "001", "Gdansk Recycling Renamed"),
            new ChangeRequestSite { SiteId = 902504, OrsId = "004", SiteName = "Ghent Recycling NV", ChargePence = 32800 },
            Update(902502, "002", "Porto Reciclagem Renamed")
        );

        var result = await AdapterFor(handler).SubmitChangeRequestAsync(request, Accreditation, Ct);

        var body = handler.Bodies.Should().ContainSingle().Subject;
        body["typeId"]!.GetValue<string>().Should().Be("add-overseas-site");
        var payload = body["payload"]!.AsObject();
        payload["operatorRequestId"]!.GetValue<string>().Should().Be(request.RequestId);
        payload["paymentReference"]!.GetValue<string>().Should().Be("PR/PK/EX/500250");
        payload["chargePence"]!.GetValue<int>().Should().Be(32800);
        // ManagementBe sets the submission's reference and size.
        payload.ContainsKey("submissionReference").Should().BeFalse();
        payload.ContainsKey("submissionSize").Should().BeFalse();
        payload.ContainsKey("changeType").Should().BeFalse();
        // Adds first, then the request's order.
        payload["sites"]!
            .AsArray()
            .Select(s => (s!["orsId"]!.GetValue<string>(), s["typeId"]!.GetValue<string>()))
            .Should()
            .Equal(
                ("004", "add-overseas-site"),
                ("001", "update-overseas-site"),
                ("002", "update-overseas-site")
            );
        var update = payload["sites"]![1]!;
        update["siteName"]!.GetValue<string>().Should().Be("Gdansk Recykling Sp. z o.o.");
        update["previous"]!["siteName"]!.GetValue<string>().Should().Be("Gdansk Recykling Sp. z o.o.");
        update["proposed"]!["siteName"]!.GetValue<string>().Should().Be("Gdansk Recycling Renamed");
        update["country"]!.GetValue<string>().Should().Be("Poland");

        result.SubmissionReferences.Should().Equal("SUB-2026-0001");
        result.Sites.Select(s => (s.SiteId, s.CaseReference))
            .Should()
            .Equal((902501, "IYC-ORS-2026-00002"), (902504, "IYC-ORS-2026-00001"), (902502, "IYC-ORS-2026-00003"));
    }

    [Fact]
    public async Task An_update_only_request_is_one_free_update_submission_under_the_request_id()
    {
        var handler = new QueuedHandler((HttpStatusCode.Created, Response("SUB-2026-0003", (902503, "IYC-ORS-2026-00004"))));
        var request = Request(Update(902503, "003", "Milano Riciclo Renamed"));

        var result = await AdapterFor(handler).SubmitChangeRequestAsync(request, Accreditation, Ct);

        var body = handler.Bodies.Should().ContainSingle().Subject;
        body["typeId"]!.GetValue<string>().Should().Be("update-overseas-site");
        body["payload"]!["operatorRequestId"]!.GetValue<string>().Should().Be(request.RequestId);
        body["payload"]!.AsObject().ContainsKey("paymentReference").Should().BeFalse();
        body["payload"]!["chargePence"]!.GetValue<int>().Should().Be(0);
        body["payload"]!["sites"]![0]!["typeId"]!.GetValue<string>().Should().Be("update-overseas-site");
        result.SubmissionReference.Should().Be("SUB-2026-0003");
        result.Sites.Single().CaseReference.Should().Be("IYC-ORS-2026-00004");
    }

    private static ChangeRequestSite Withdrawal(int siteId, string orsId)
    {
        var ors = ChangeRequestRules.FindSite(Accreditation, siteId)!;
        return new ChangeRequestSite
        {
            ChangeType = AccreditationChangeRequest.WithdrawOverseasSiteChangeType,
            SiteId = siteId,
            OrsId = orsId,
            SiteName = ors.SiteName,
            ChargePence = 0,
        };
    }

    // RA-676: a withdrawal-only request is one free withdraw-ORS submission; each site is sent as the ORS stands, with its
    // interim sites, and nothing else.
    [Fact]
    public async Task A_withdrawal_only_request_is_one_free_withdraw_submission_with_the_ORS_and_its_interim_sites()
    {
        var handler = new QueuedHandler((HttpStatusCode.Created, Response("SUB-2026-0020", (902501, "IYC-ORS-2026-00020"))));
        var request = Request(Withdrawal(902501, "001"));
        var ors = ChangeRequestRules.FindSite(Accreditation, 902501)!;

        var result = await AdapterFor(handler).SubmitChangeRequestAsync(request, Accreditation, Ct);

        AdapterSubmissionTypeId(request).Should().Be("withdraw-overseas-site");
        var body = handler.Bodies.Should().ContainSingle().Subject;
        body["typeId"]!.GetValue<string>().Should().Be("withdraw-overseas-site");
        var payload = body["payload"]!.AsObject();
        payload["operatorRequestId"]!.GetValue<string>().Should().Be(request.RequestId);
        payload.ContainsKey("paymentReference").Should().BeFalse();
        payload["chargePence"]!.GetValue<int>().Should().Be(0);
        var site = payload["sites"]![0]!;
        site["typeId"]!.GetValue<string>().Should().Be("withdraw-overseas-site");
        site["orsId"]!.GetValue<string>().Should().Be("001");
        site["siteName"]!.GetValue<string>().Should().Be(ors.SiteName);
        site["chargePence"]!.GetValue<int>().Should().Be(0);
        // RA-681: the ORS's selected flag, true: only an approved ORS can be withdrawn.
        ors.Selected.Should().BeTrue();
        site["selected"]!.GetValue<bool>().Should().BeTrue();
        site["interimSites"]!.AsArray().Should().HaveCount(InterimSiteCount(ors)).And.NotBeEmpty();
        site.AsObject().ContainsKey("previous").Should().BeFalse();
        site.AsObject().ContainsKey("proposed").Should().BeFalse();
        result.SubmissionReference.Should().Be("SUB-2026-0020");
        result.Sites.Single().CaseReference.Should().Be("IYC-ORS-2026-00020");
    }

    private static int InterimSiteCount(OverseasSiteModel ors) => EprRegisterEnrolBackend.AccreditationApplication.Services.InterimSiteSync.All(ors).Count();

    private static string AdapterSubmissionTypeId(AccreditationChangeRequest request) =>
        HttpCaseWorkingApiAdapter.SubmissionTypeId(request);

    // A withdrawal with updates is an update submission; with any add, an add submission, charged for the add only.
    [Fact]
    public async Task A_withdrawal_with_an_update_is_an_update_submission_and_with_an_add_an_add_submission()
    {
        AdapterSubmissionTypeId(Request(Withdrawal(902501, "001"), Update(902502, "002", "Renamed")))
            .Should().Be("update-overseas-site");
        var add = new ChangeRequestSite { SiteId = 902504, OrsId = "004", SiteName = "Ghent Recycling NV", ChargePence = 32800 };
        AdapterSubmissionTypeId(Request(Withdrawal(902501, "001"), add)).Should().Be("add-overseas-site");

        var handler = new QueuedHandler(
            (HttpStatusCode.Created, Response("SUB-2026-0021", (902504, "IYC-ORS-2026-00021"), (902501, "IYC-ORS-2026-00022")))
        );
        await AdapterFor(handler).SubmitChangeRequestAsync(Request(Withdrawal(902501, "001"), add), Accreditation, Ct);

        var sites = handler.Bodies.Single()["payload"]!["sites"]!.AsArray();
        sites.Select(s => (s!["orsId"]!.GetValue<string>(), s["typeId"]!.GetValue<string>(), s["chargePence"]!.GetValue<int>()))
            .Should()
            .Equal(("004", "add-overseas-site", 32800), ("001", "withdraw-overseas-site", 0));
    }

    [Fact]
    public async Task A_withdrawal_whose_ORS_is_not_found_is_not_sent()
    {
        var handler = new QueuedHandler();
        var withdrawal = Withdrawal(902501, "001");
        withdrawal.SiteId = 999999;

        var act = () => AdapterFor(handler).SubmitChangeRequestAsync(Request(withdrawal), Accreditation, Ct);

        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.Bodies.Should().BeEmpty();
    }

    // RA-767 AC2: a mixed request is one POST, so a refusal is the whole request's, with its own status.
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task A_mixed_request_refused_is_one_failure_with_its_status(HttpStatusCode status)
    {
        var handler = new QueuedHandler((status, new { title = "Refused" }));
        var request = Request(
            new ChangeRequestSite { SiteId = 902504, OrsId = "004", SiteName = "Ghent Recycling NV", ChargePence = 32800 },
            Update(902501, "001", "Gdansk Recycling Renamed")
        );

        var act = () => AdapterFor(handler).SubmitChangeRequestAsync(request, Accreditation, Ct);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(status);
        handler.Bodies.Should().ContainSingle();
    }

    // A defect in any site is raised before anything is sent.
    [Fact]
    public async Task A_mixed_request_with_a_defect_sends_nothing()
    {
        var handler = new QueuedHandler();
        var update = Update(902501, "001", "Gdansk Recycling Renamed");
        update.SiteId = 999999;
        var request = Request(
            new ChangeRequestSite { SiteId = 902504, OrsId = "004", SiteName = "Ghent Recycling NV", ChargePence = 32800 },
            update
        );

        var act = () => AdapterFor(handler).SubmitChangeRequestAsync(request, Accreditation, Ct);

        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.Bodies.Should().BeEmpty();
    }

    // RA-681: Case Management names an update's ORS "approved" or "registered" from its site's selected flag, so an
    // update sends its ORS's own. An add's ORS isn't approved until it is granted, so it sends false.
    [Fact]
    public async Task Every_site_is_sent_with_its_selected_flag()
    {
        ChangeRequestRules.FindSite(Accreditation, 902504)!.Selected.Should().BeFalse();
        ChangeRequestRules.FindSite(Accreditation, 902501)!.Selected.Should().BeTrue();
        var handler = new QueuedHandler(
            (
                HttpStatusCode.Created,
                Response("SUB-2026-0012", (902504, "IYC-ORS-2026-00012"), (902501, "IYC-ORS-2026-00013"))
            )
        );
        var request = Request(
            new ChangeRequestSite { SiteId = 902504, OrsId = "004", SiteName = "Ghent Recycling NV", ChargePence = 32800 },
            Update(902501, "001", "Gdansk Recycling Renamed")
        );

        await AdapterFor(handler).SubmitChangeRequestAsync(request, Accreditation, Ct);

        handler
            .Bodies.Single()["payload"]!["sites"]!
            .AsArray()
            .Select(s => (s!["typeId"]!.GetValue<string>(), s["selected"]!.GetValue<bool>()))
            .Should()
            .Equal(("add-overseas-site", false), ("update-overseas-site", true));
    }

    [Fact]
    public async Task An_update_to_a_registration_only_ORS_is_sent_as_not_selected()
    {
        var accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearUpdate, 2026);
        ChangeRequestRules.FindSite(accreditation, 902501)!.Selected = false;
        var handler = new QueuedHandler((HttpStatusCode.Created, Response("SUB-2026-0014", (902501, "IYC-ORS-2026-00014"))));

        await AdapterFor(handler)
            .SubmitChangeRequestAsync(Request(Update(902501, "001", "Gdansk Recycling Renamed")), accreditation, Ct);

        handler.Bodies.Single()["payload"]!["sites"]![0]!["selected"]!.GetValue<bool>().Should().BeFalse();
    }

    // AC02: an update can add BES evidence: it goes as addedBesEvidence, beside the ORS's own unchanged besEvidence.
    [Fact]
    public async Task An_updates_added_BES_evidence_is_sent_apart_from_the_ORS_own()
    {
        var handler = new QueuedHandler((HttpStatusCode.Created, Response("SUB-2026-0010", (902503, "IYC-ORS-2026-00010"))));
        var update = Update(902503, "003", "Milano Riciclo Renamed");
        update.BesEvidence = new BesEvidenceModel
        {
            BesEvidenceUploads =
            [
                new BesEvidenceFileModel { FileId = "new-1", Filename = "new.pdf", S3Key = "bes-evidence/new-1", ScanStatus = "Clean" },
            ],
        };

        await AdapterFor(handler).SubmitChangeRequestAsync(Request(update), Accreditation, Ct);

        var site = handler.Bodies.Single()["payload"]!["sites"]![0]!;
        site["addedBesEvidence"]!["files"]!.AsArray().Select(f => f!["fileId"]!.GetValue<string>()).Should().Equal("new-1");
        var held = ChangeRequestRules.FindSite(Accreditation, 902503)!.BesEvidence?.BesEvidenceUploads ?? [];
        site["besEvidence"]!["files"]!.AsArray().Should().HaveCount(held.Count);
    }

    [Fact]
    public async Task An_update_without_added_BES_evidence_sends_none()
    {
        var handler = new QueuedHandler((HttpStatusCode.Created, Response("SUB-2026-0011", (902503, "IYC-ORS-2026-00011"))));

        await AdapterFor(handler).SubmitChangeRequestAsync(Request(Update(902503, "003", "Renamed")), Accreditation, Ct);

        handler.Bodies.Single()["payload"]!["sites"]![0]!.AsObject().ContainsKey("addedBesEvidence").Should().BeFalse();
    }

    // RA-935: an approved ORS imported without its Basel/OECD codes, recycling operations and conditions of export.
    private static AccreditationApplicationModel AccreditationLackingAnswers(int siteId)
    {
        var accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearUpdate, 2026);
        var ors = ChangeRequestRules.FindSite(accreditation, siteId)!;
        ors.Code1 = null;
        ors.Code2 = null;
        ors.Code3 = null;
        ors.OperationCodes = [];
        ors.ConditionsOfExport = null;
        return accreditation;
    }

    private static readonly string[] AddedKeys = ["code1", "code2", "code3", "operationCodes", "conditionsOfExport"];

    // RA-935 AC9: the answers an update adds to an ORS that holds none go under proposed, as Case Management holds them
    // on a site, so each shows as changed from blank; the previous details and the ORS's own stay as held (blank).
    [Fact]
    public async Task An_updates_added_answers_are_sent_as_proposed_against_a_blank_previous()
    {
        var accreditation = AccreditationLackingAnswers(902501);
        var handler = new QueuedHandler((HttpStatusCode.Created, Response("SUB-2026-0030", (902501, "IYC-ORS-2026-00030"))));
        var update = Update(902501, "001", "Gdansk Recycling Renamed");
        update.Answers = new ChangeRequestSiteAnswers
        {
            BaselCodes = ["B3011", "A1181"],
            OperationCodes = ["R3", "R13"],
            ConditionsOfExport = false,
        };

        await AdapterFor(handler).SubmitChangeRequestAsync(Request(update), accreditation, Ct);

        var site = handler.Bodies.Single()["payload"]!["sites"]![0]!.AsObject();
        var proposed = site["proposed"]!.AsObject();
        proposed["code1"]!.GetValue<string>().Should().Be("B3011");
        proposed["code2"]!.GetValue<string>().Should().Be("A1181");
        proposed.ContainsKey("code3").Should().BeFalse();
        proposed["operationCodes"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Equal("R3", "R13");
        proposed["conditionsOfExport"]!.GetValue<bool>().Should().BeFalse();
        proposed["siteName"]!.GetValue<string>().Should().Be("Gdansk Recycling Renamed");
        site["previous"]!.AsObject().Select(p => p.Key).Should().NotContain(AddedKeys);
        site.Where(p => p.Key is "code1" or "code2" or "code3" or "conditionsOfExport").Should().BeEmpty();
        site["operationCodes"]!.AsArray().Should().BeEmpty();
    }

    // RA-935: the added answers join every proposed detail as sent without them: none is dropped or changed.
    [Fact]
    public async Task An_updates_added_answers_keep_every_proposed_detail()
    {
        var accreditation = AccreditationLackingAnswers(902501);
        var handler = new QueuedHandler((HttpStatusCode.Created, Response("SUB-2026-0033", (902501, "IYC-ORS-2026-00033"))));
        var update = Update(902501, "001", "Gdansk Recycling Renamed");
        update.Proposed = new OverseasSiteDetails
        {
            SiteName = "Gdansk Recycling Renamed",
            AddressLine1 = "1 Quay",
            AddressLine2 = "Unit 2",
            TownOrCity = "Gdansk",
            ContactName = "Ola Nowak",
            ContactEmail = "ola@example.com",
            ContactPhone = "0048 58 000 0000",
            RepatriatedLoads = "Returned by sea",
            StateOrRegion = "Pomerania",
            Postcode = "80-001",
            Country = "Poland",
            Coordinates = "54.35, 18.65",
        };
        update.Answers = new ChangeRequestSiteAnswers
        {
            BaselCodes = ["B3011", "A1181", "GC030"],
            OperationCodes = ["R3"],
            ConditionsOfExport = true,
        };

        await AdapterFor(handler).SubmitChangeRequestAsync(Request(update), accreditation, Ct);

        var proposed = handler.Bodies.Single()["payload"]!["sites"]![0]!["proposed"]!.AsObject();
        proposed.ToDictionary(p => p.Key, p => p.Value?.ToJsonString())
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, string?>
                {
                    ["siteName"] = "\"Gdansk Recycling Renamed\"",
                    ["addressLine1"] = "\"1 Quay\"",
                    ["addressLine2"] = "\"Unit 2\"",
                    ["townOrCity"] = "\"Gdansk\"",
                    ["contactName"] = "\"Ola Nowak\"",
                    ["contactEmail"] = "\"ola@example.com\"",
                    ["contactPhone"] = "\"0048 58 000 0000\"",
                    ["repatriatedLoads"] = "\"Returned by sea\"",
                    ["stateOrRegion"] = "\"Pomerania\"",
                    ["postcode"] = "\"80-001\"",
                    ["country"] = "\"Poland\"",
                    ["coordinates"] = "\"54.35, 18.65\"",
                    ["code1"] = "\"B3011\"",
                    ["code2"] = "\"A1181\"",
                    ["code3"] = "\"GC030\"",
                    ["operationCodes"] = "[\"R3\"]",
                    ["conditionsOfExport"] = "true",
                }
            );
    }

    // RA-935: nothing extra when the update adds nothing, or when the ORS has come to hold what it added (the grant
    // leaves a held value alone, so it is not offered to Case Management as a change).
    [Fact]
    public async Task An_update_that_adds_no_answers_the_ORS_lacks_sends_none()
    {
        var accreditation = AccreditationLackingAnswers(902501);
        var ors = ChangeRequestRules.FindSite(accreditation, 902501)!;
        ors.Code1 = "A1181";
        ors.OperationCodes = ["R4"];
        ors.ConditionsOfExport = true;
        var handler = new QueuedHandler(
            (HttpStatusCode.Created, Response("SUB-2026-0031", (902501, "IYC-ORS-2026-00031"), (902502, "IYC-ORS-2026-00032")))
        );
        var stale = Update(902501, "001", "Gdansk Recycling Renamed");
        stale.Answers = new ChangeRequestSiteAnswers
        {
            BaselCodes = ["B3011"],
            OperationCodes = ["R3"],
            ConditionsOfExport = false,
        };

        await AdapterFor(handler)
            .SubmitChangeRequestAsync(Request(stale, Update(902502, "002", "Porto Reciclagem Renamed")), accreditation, Ct);

        var sites = handler.Bodies.Single()["payload"]!["sites"]!.AsArray();
        sites.Select(s => s!["proposed"]!.AsObject().Select(p => p.Key).Intersect(AddedKeys)).Should().AllSatisfy(k => k.Should().BeEmpty());
        sites[0]!["code1"]!.GetValue<string>().Should().Be("A1181");
    }

    [Fact]
    public async Task An_update_whose_ORS_is_not_found_is_not_sent()
    {
        var handler = new QueuedHandler();
        var update = Update(902501, "001", "Gdansk Recycling Renamed");
        update.SiteId = 999999;
        var request = Request(update);

        var act = () => AdapterFor(handler).SubmitChangeRequestAsync(request, Accreditation, Ct);

        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.Bodies.Should().BeEmpty();
    }

    private static HttpCaseWorkingApiAdapter AdapterFor(HttpMessageHandler handler)
    {
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("DefaultClient").Returns(new HttpClient(handler));
        return new HttpCaseWorkingApiAdapter(
            httpClientFactory,
            Options.Create(new CaseWorkingApiConfig { Url = Url, ClientId = "operator-backend" }),
            EnabledNullLogger<HttpCaseWorkingApiAdapter>.Instance
        );
    }

    // Answers each request with the next queued response, and keeps every request body.
    private sealed class QueuedHandler(params (HttpStatusCode Status, object Body)[] responses) : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, object Body)> _responses = new(responses);

        public List<JsonNode> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Bodies.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!);
            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = JsonContent.Create(body) };
        }
    }
}
