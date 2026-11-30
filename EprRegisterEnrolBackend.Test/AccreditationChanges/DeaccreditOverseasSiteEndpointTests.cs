using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.CdpUploader.Models;
using EprRegisterEnrolBackend.DevSeed;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-676: withdrawing an accredited ORS from the accreditation as an in-year change, alongside adds and updates in the
/// same request. Org 50025: ORSs 902501 (with interim sites), 902502 and 902503 are accredited; 902504 and 902505 are
/// registered.
/// </summary>
public sealed class DeaccreditOverseasSiteEndpointTests : IDisposable
{
    private const int Year = 2026;
    private const string DeaccreditType = "deaccredit-overseas-site";
    private const string UpdateType = "update-overseas-site";
    private static readonly string Org = DevExporterOrg.InYearUpdate.OrganisationId;
    private static readonly string AppId =
        DevExporterAccreditationSeedService.ApplicationIdFor(DevExporterOrg.InYearUpdate, Year).ToString();
    private static readonly string Base = $"/api/v1/accreditation-changes/{Org}/{AppId}";
    private static readonly string Sites = $"{Base}/requests/current/sites";
    private static readonly string SubmitUrl = $"{Base}/requests/current/submit";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AccreditationChangeTestFactory _factory;
    private readonly HttpClient _client;
    private readonly AccreditationApplicationModel _accreditation =
        DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearUpdate, Year);

    public DeaccreditOverseasSiteEndpointTests()
    {
        _factory = new AccreditationChangeTestFactory(submitToCaseManagement: false);
        _factory.FakePersistence.Seed(_accreditation);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private Task<HttpResponseMessage> Withdraw(int siteId) =>
        _client.PostAsJsonAsync(Sites, new { siteId, changeType = DeaccreditType }, Ct);

    private Task<HttpResponseMessage> StartUpdate(int siteId) =>
        _client.PostAsJsonAsync(Sites, new { siteId, changeType = UpdateType }, Ct);

    private Task<HttpResponseMessage> Add(int siteId) => _client.PostAsJsonAsync(Sites, new { siteId }, Ct);

    private static JsonElement SiteIn(JsonElement request, int siteId) =>
        request.GetProperty("sites").EnumerateArray().Single(s => s.GetProperty("siteId").GetInt32() == siteId);

    private static object Declaration(string? paymentReference) =>
        new { fullName = "Jane Smith", jobTitle = "Director", paymentReference };

    [Fact]
    public async Task Withdrawing_an_accredited_ORS_adds_a_complete_item_with_no_answers_or_charge()
    {
        var response = await Withdraw(902501);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var view = await Json(response);
        var site = SiteIn(view, 902501);
        site.GetProperty("changeType").GetString().Should().Be(DeaccreditType);
        site.GetProperty("status").GetString().Should().Be("InProgress");
        site.GetProperty("missingFields").GetArrayLength().Should().Be(0);
        site.GetProperty("isComplete").GetBoolean().Should().BeTrue();
        site.GetProperty("besEvidenceRequired").GetBoolean().Should().BeFalse();
        site.GetProperty("besEvidenceUploadAllowed").GetBoolean().Should().BeFalse();
        view.GetProperty("changeType").GetString().Should().Be(DeaccreditType);
        view.GetProperty("charge").GetProperty("chargeableSites").GetInt32().Should().Be(0);
        view.GetProperty("charge").GetProperty("totalPence").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Only_an_accredited_ORS_can_be_withdrawn()
    {
        var registered = await Withdraw(902504);
        registered.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await registered.Content.ReadAsStringAsync(Ct)).Should().Contain("Only an approved overseas site can be withdrawn.");

        (await Withdraw(999999)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Withdrawing_the_same_ORS_again_keeps_one_item()
    {
        (await Withdraw(902501)).StatusCode.Should().Be(HttpStatusCode.Created);

        var again = await Withdraw(902501);

        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(again)).GetProperty("sites").GetArrayLength().Should().Be(1);
    }

    // Q8: an ORS with a change in progress can't also be withdrawn, and one to be withdrawn can't be changed.
    [Fact]
    public async Task An_ORS_in_the_draft_with_another_change_cannot_be_withdrawn_and_the_other_way_round()
    {
        await StartUpdate(902501);
        (await Withdraw(902501)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Withdraw(902502)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await StartUpdate(902502)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _factory.FakeChangeRequests.All.Single().Sites.Select(s => s.ChangeType).Should().Equal(UpdateType, DeaccreditType);
    }

    [Fact]
    public async Task A_withdrawal_has_nothing_to_patch_and_takes_no_evidence()
    {
        await Withdraw(902501);

        var patched = await _client.PatchAsJsonAsync($"{Sites}/902501", new { siteName = "Gdansk Recycling" }, Ct);
        patched.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var ors = ChangeRequestRules.FindSite(_accreditation, 902501)!;
        ors.IsEu = false;
        ors.IsOecd = false;
        ors.ConditionsOfExport = false;
        (await UploadBes(902501, "new-1", "new.pdf")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        _factory.FakeChangeRequests.All.Single().Sites.Single().BesEvidence.Should().BeNull();
    }

    [Fact]
    public async Task A_withdrawal_only_request_is_free_and_needs_no_payment_reference()
    {
        await Withdraw(902501);
        await Withdraw(902502);

        var response = await _client.PostAsJsonAsync(SubmitUrl, Declaration(null), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = _factory.FakeChangeRequests.All.Single();
        stored.Status.Should().Be(ChangeRequestStatus.Submitted);
        stored.ChangeType.Should().Be(DeaccreditType);
        stored.ChargePence.Should().Be(0);
        stored.PaymentReference.Should().BeNull();
        stored.Sites.Should().OnlyContain(s => s.ChargePence == 0 && s.Status == ChangeItemStatus.Submitted);
        // A withdrawal is not an update, so it is not rebased or given details.
        stored.Sites.Should().OnlyContain(s => s.Previous == null && s.Proposed == null && s.InterimSiteChanges.Count == 0);
    }

    [Fact]
    public async Task A_withdrawal_with_an_update_is_an_update_request_and_with_an_add_is_charged_for_the_add_only()
    {
        await Withdraw(902501);
        await StartUpdate(902502);
        await _client.PatchAsJsonAsync($"{Sites}/902502", new { townOrCity = "Porto" }, Ct);
        (await _client.PostAsJsonAsync(SubmitUrl, Declaration(null), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.FakeChangeRequests.All.Single().ChangeType.Should().Be(UpdateType);
    }

    [Fact]
    public async Task A_withdrawal_with_an_add_is_an_add_request_charged_for_the_add_only()
    {
        await Withdraw(902501);
        var view = await Json(await Add(902504));
        view.GetProperty("changeType").GetString().Should().Be("add-overseas-site");
        view.GetProperty("charge").GetProperty("chargeableSites").GetInt32().Should().Be(1);

        (await _client.PostAsJsonAsync(SubmitUrl, Declaration(null), Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var submitted = await _client.PostAsJsonAsync(SubmitUrl, Declaration("PR/PK/EX/500250"), Ct);

        submitted.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = _factory.FakeChangeRequests.All.Single();
        stored.ChangeType.Should().Be("add-overseas-site");
        stored.Sites.Single(s => s.IsDeaccredit).ChargePence.Should().Be(0);
        stored.Sites.Single(s => !s.IsDeaccredit).ChargePence.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_withdrawal_whose_ORS_is_no_longer_accredited_cannot_be_submitted()
    {
        await Withdraw(902501);
        ChangeRequestRules.FindSite(_accreditation, 902501)!.Selected = false;

        var response = await _client.PostAsJsonAsync(SubmitUrl, Declaration(null), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("sites[902501].withdrawSite");
    }

    // The ORS is held until the regulator decides, as for any change type, and stays approved meanwhile (Q5).
    [Fact]
    public async Task A_submitted_withdrawal_holds_its_ORS_but_not_the_others()
    {
        await Withdraw(902501);
        (await _client.PostAsJsonAsync(SubmitUrl, Declaration(null), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await Withdraw(902501)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StartUpdate(902501)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Withdraw(902502)).StatusCode.Should().Be(HttpStatusCode.Created);
        var view = await Json(await _client.GetAsync(Base, Ct));
        var held = view.GetProperty("sites").EnumerateArray().Single(s => s.GetProperty("siteId").GetInt32() == 902501);
        held.GetProperty("pendingRequestStatus").GetString().Should().Be("Submitted");
        held.GetProperty("accreditationStatus").GetString().Should().Be("Accredited");
    }

    [Fact]
    public async Task A_withdrawal_can_be_removed_from_the_draft()
    {
        await Withdraw(902501);

        (await _client.DeleteAsync($"{Sites}/902501", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _factory.FakeChangeRequests.All.Should().BeEmpty();
    }

    private async Task<HttpResponseMessage> UploadBes(int siteId, string fileId, string filename)
    {
        var fileUploadId = Guid.NewGuid().ToString();
        await _factory.FakePendingUploadService.CreateAsync(fileUploadId, "http://cdp/status", ct: Ct);
        await _factory.FakePendingUploadService.CompleteAsync(
            fileUploadId,
            new CdpCallbackFile
            {
                FileId = fileId,
                Filename = filename,
                FileStatus = "complete",
                ContentType = "application/pdf",
                S3Key = $"bes-evidence/{fileId}",
                S3Bucket = "bes-evidence",
            },
            Ct
        );
        return await _client.PostAsJsonAsync($"{Sites}/{siteId}/bes-evidence/files", new { fileUploadId }, Ct);
    }
}
