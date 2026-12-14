using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.CdpUploader.Models;
using EprRegisterEnrolBackend.CdpUploader.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-667: a new ORS the operator adds to the registration's current-year approved accreditation ("New approved ORS"):
// the answer to "add it to an existing accreditation?" sets the item's selected, and a selected new ORS then needs
// RA-492's accreditation answers: Basel codes, rejected loads, conditions of export (steel and aluminium only) and
// BES evidence when its site needs it.
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    private static string SteelNewSitesPath => NewSitesPath.Replace("/plastic/", "/steel/");

    // Constant request values, shared rather than allocated per call (CA1861).
    private static readonly string[] BaselCodeB3011 = ["B3011"];
    private static readonly string[] UntrimmedBaselCodes = [" B3011 ", "B3020"];
    private static readonly string[] LowerCaseBaselCodes = [" b3011 ", "gc030"];

    private static async Task<AccreditationApplicationModel> SeedApprovedAccreditation(
        WebApplicationFactory<Program> factory,
        MaterialType material = MaterialType.Plastic,
        params string[] besFilenames
    ) =>
        (await factory
            .Services.GetRequiredService<IAccreditationApplicationPersistence>()
            .CreateAsync(
                new AccreditationApplicationModel
                {
                    Id = ObjectId.GenerateNewId(),
                    OrganisationId = Org,
                    OrganisationName = "Delta Green Ltd",
                    RegistrationId = RegistrationId,
                    IsExporter = true,
                    WasteProcessingType = "exporter",
                    Nation = Nation.England,
                    MaterialType = material,
                    Year = Year,
                    ApplicationStatus = ApplicationStatus.Approved,
                    RegistrationReference = "R26EX0500030001PL",
                    AccreditationReference = "A26EX0500030001PL",
                    OverseasSites = new AccreditationApplicationOverseasSites
                    {
                        Sites =
                        [
                            new OverseasSiteModel
                            {
                                SiteId = 1,
                                OrsId = "021",
                                SiteName = "Approved Site",
                                Selected = true,
                                BesEvidence = new BesEvidenceModel
                                {
                                    BesEvidenceUploads =
                                    [
                                        .. besFilenames.Select(name => new BesEvidenceFileModel
                                        {
                                            FileId = name,
                                            Filename = name,
                                            ScanStatus = "Clean",
                                            S3Key = name,
                                        }),
                                    ],
                                },
                            },
                        ],
                    },
                }
            ))!;

    // A new ORS with every registration detail, in the given country.
    private static async Task<string> CompleteNewSite(
        HttpClient client,
        string country = "Portugal",
        string? newSitesPath = null
    )
    {
        var path = newSitesPath ?? NewSitesPath;
        var started = await client.PostAsJsonAsync(path, new { siteName = "Lisbon Plastics" }, Ct);
        started.StatusCode.Should().Be(HttpStatusCode.Created);
        var itemId = (await Json(started)).GetProperty("itemId").GetString()!;
        var details = new Dictionary<string, object>
        {
            ["addressLine1"] = "1 Rua Nova",
            ["townOrCity"] = "Lisbon",
            ["country"] = country,
            ["coordinates"] = "38.7223, -9.1393",
            ["contactName"] = "Ana Silva",
            ["contactEmail"] = "ana@example.com",
            ["operationCodes"] = new[] { "R3" },
        };
        (await client.PatchAsJsonAsync($"{path}/{itemId}", details, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        return itemId;
    }

    private static List<string?> MissingFieldsOf(JsonElement item) =>
        item.GetProperty("missingFields").EnumerateArray().Select(f => f.GetString()).ToList();

    [Fact]
    public async Task PatchNewSite_Selected_WithAnApprovedAccreditation_NeedsTheAccreditationAnswers()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);

        var response = await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = true }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = ItemIn(await Json(response), itemId);
        item.GetProperty("selected").GetBoolean().Should().BeTrue();
        item.GetProperty("isComplete").GetBoolean().Should().BeFalse();
        // Plastic is not asked about conditions of export, and Portugal needs no BES evidence.
        MissingFieldsOf(item).Should().Equal("baselCodes", "rejectedLoadsArrangements");
        (await StoredDraft(factory))!.Sites.Single().Selected.Should().BeTrue();
    }

    [Fact]
    public async Task PatchNewSite_Selected_WithTheAnswers_IsComplete()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);
        await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = true }, Ct);

        var response = await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new { baselCodes = UntrimmedBaselCodes, rejectedLoadsArrangements = "  Returned to the UK. " },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = ItemIn(await Json(response), itemId);
        item.GetProperty("isComplete").GetBoolean().Should().BeTrue();
        var answers = (await StoredDraft(factory))!.Sites.Single().Answers;
        answers.BaselCodes.Should().Equal("B3011", "B3020");
        answers.RejectedLoadsArrangements.Should().Be("Returned to the UK.");
    }

    // Stored as RA-492 and the application journey store them, upper case, so the grant writes them so.
    [Fact]
    public async Task PatchNewSite_LowerCaseBaselCodes_AreStoredUpperCase()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);
        await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = true }, Ct);

        var response = await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new { baselCodes = LowerCaseBaselCodes },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredDraft(factory))!.Sites.Single().Answers.BaselCodes.Should().Equal("B3011", "GC030");
    }

    [Fact]
    public async Task PatchNewSite_Selected_WithoutAnApprovedAccreditation_Returns409()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await CompleteNewSite(client);

        var response = await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = true }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StoredDraft(factory))!.Sites.Single().Selected.Should().BeFalse();
    }

    // po9.19: with an approved accreditation the question must be answered. Until it is, the new ORS is incomplete,
    // not registered only.
    [Fact]
    public async Task PatchNewSite_NeverAnswered_IsIncompleteUntilAnswered()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);

        var itemId = await CompleteNewSite(client);

        var item = ItemIn(await GetView(client, $"{Path}/requests/current"), itemId);
        item.GetProperty("accreditationAnswered").GetBoolean().Should().BeFalse();
        item.GetProperty("isComplete").GetBoolean().Should().BeFalse();
        MissingFieldsOf(item).Should().Equal("addToAccreditation");
    }

    // po9.19: No is stored as an answer, so the page can pre-select it on return.
    [Fact]
    public async Task PatchNewSite_AnsweringNo_IsAnAnswer()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);

        var response = await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = false }, Ct);

        var item = ItemIn(await Json(response), itemId);
        item.GetProperty("selected").GetBoolean().Should().BeFalse();
        item.GetProperty("accreditationAnswered").GetBoolean().Should().BeTrue();
        item.GetProperty("isComplete").GetBoolean().Should().BeTrue();
        (await StoredDraft(factory))!.Sites.Single().AccreditationAnswered.Should().BeTrue();
    }

    // po9.19: without an approved accreditation the question isn't asked, so nothing needs answering.
    [Fact]
    public async Task NewSite_WithoutAnApprovedAccreditation_NeedsNoAnswer()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        var itemId = await CompleteNewSite(client);

        var item = ItemIn(await GetView(client, $"{Path}/requests/current"), itemId);
        item.GetProperty("isComplete").GetBoolean().Should().BeTrue();
        MissingFieldsOf(item).Should().BeEmpty();
    }

    // po9.19: a draft stored before answers were, with no answer, is unanswered unless it was selected (Yes).
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task OlderDraft_WithNoStoredAnswer_IsAnsweredOnlyWhenSelected(bool selected, bool answered)
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var draft = NewOrsDraft();
        draft.Sites.Single().Selected = selected;
        await SeedRequests(factory, draft);

        var item = (await GetView(client, DraftPath)).GetProperty("sites").EnumerateArray().Single();

        item.GetProperty("accreditationAnswered").GetBoolean().Should().Be(answered);
        MissingFieldsOf(item).Contains("addToAccreditation").Should().Be(!answered);
    }

    // po9.19: a new ORS that hasn't answered the question can't be submitted.
    [Fact]
    public async Task Submit_NewSiteNotAnswered_Returns422AndSendsNothing()
    {
        using var baseFactory = Factory();
        var (factory, sent) = SubmittingFactory(baseFactory);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        await SeedRequests(factory, NewOrsDraft());

        var response = await client.PostAsJsonAsync(SubmitPath, Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await Json(response)).GetProperty("errors").TryGetProperty("sites[9].addToAccreditation", out _)
            .Should().BeTrue();
        sent.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task PatchNewSite_AccreditationAnswersOnARegisteredOnlySite_Returns422()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);

        var response = await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new { baselCodes = BaselCodeB3011 },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    // Answering No after Yes drops the accreditation answers, leaving a complete registered-only ORS.
    [Fact]
    public async Task PatchNewSite_AnsweringNo_DropsTheAccreditationAnswers()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);
        await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new { selected = true, baselCodes = BaselCodeB3011 },
            Ct
        );

        var response = await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = false }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        ItemIn(await Json(response), itemId).GetProperty("isComplete").GetBoolean().Should().BeTrue();
        var site = (await StoredDraft(factory))!.Sites.Single();
        site.Selected.Should().BeFalse();
        site.Answers.BaselCodes.Should().BeNull();
    }

    [Theory]
    [InlineData("B3011,B3020,B3025,B3030")]
    [InlineData("NOT-A-CODE")]
    [InlineData("B3011,b3011")]
    [InlineData("")]
    public async Task PatchNewSite_InvalidBaselCodes_Returns400(string sent)
    {
        var codes = sent.Split(',', StringSplitOptions.RemoveEmptyEntries);
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);

        var response = await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new { selected = true, baselCodes = codes },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(response)).GetProperty("errors").TryGetProperty("baselCodes", out _).Should().BeTrue();
    }

    [Fact]
    public async Task PatchNewSite_ConditionsOfExportForPlastic_Returns400()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);

        var response = await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new { selected = true, conditionsOfExport = false },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // Steel is asked about conditions of export; a site outside the EU and OECD that doesn't meet them needs BES
    // evidence, and one that does needs none.
    [Fact]
    public async Task PatchNewSite_SteelOutsideTheEuAndOecd_NeedsConditionsThenBesUnlessTheyAreMet()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory, material: MaterialType.Steel);
        await SeedApprovedAccreditation(factory, MaterialType.Steel);
        var itemId = await CompleteNewSite(client, "India", SteelNewSitesPath);
        var path = $"{SteelNewSitesPath}/{itemId}";
        await client.PatchAsJsonAsync(
            path,
            new { selected = true, baselCodes = BaselCodeB3011, rejectedLoadsArrangements = "Returned." },
            Ct
        );

        var unanswered = ItemIn(await Json(await client.PatchAsJsonAsync(path, new { }, Ct)), itemId);
        MissingFieldsOf(unanswered).Should().Equal("conditionsOfExport", "besEvidence");
        unanswered.GetProperty("besEvidenceRequired").GetBoolean().Should().BeTrue();

        var notMet = ItemIn(await Json(await client.PatchAsJsonAsync(path, new { conditionsOfExport = false }, Ct)), itemId);
        MissingFieldsOf(notMet).Should().Equal("besEvidence");
        notMet.GetProperty("besEvidenceUploadAllowed").GetBoolean().Should().BeTrue();

        var met = ItemIn(await Json(await client.PatchAsJsonAsync(path, new { conditionsOfExport = true }, Ct)), itemId);
        MissingFieldsOf(met).Should().BeEmpty();
        met.GetProperty("besEvidenceRequired").GetBoolean().Should().BeFalse();
    }

    // Plastic outside the EU and OECD can't meet the conditions of export, so needs BES evidence.
    [Fact]
    public async Task PatchNewSite_PlasticOutsideTheEuAndOecd_NeedsBesEvidence()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client, "India");

        var response = await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new { selected = true, baselCodes = BaselCodeB3011, rejectedLoadsArrangements = "Returned." },
            Ct
        );

        MissingFieldsOf(ItemIn(await Json(response), itemId)).Should().Equal("besEvidence");
    }

    [Fact]
    public async Task AddNewSite_WithAnAccreditationAnswer_Returns400()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);

        var response = await client.PostAsJsonAsync(
            NewSitesPath,
            new { siteName = "Lisbon Plastics", selected = true },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ------------------------------------------------------------------ BES evidence, keyed by item

    private static async Task<string> SeedCleanUpload(WebApplicationFactory<Program> factory, string filename)
    {
        var uploads = factory.Services.GetRequiredService<IPendingUploadService>();
        var fileUploadId = Guid.NewGuid().ToString();
        await uploads.CreateAsync(fileUploadId, "http://cdp/status", ct: Ct);
        await uploads.CompleteAsync(
            fileUploadId,
            new CdpCallbackFile
            {
                FileId = $"file-{filename}",
                Filename = filename,
                FileStatus = "complete",
                ContentType = "application/pdf",
                S3Key = $"bes-evidence/{filename}",
                S3Bucket = "bes-evidence",
            },
            Ct
        );
        return fileUploadId;
    }

    private static string BesFilesPath(string itemId) => $"{NewSitePath(itemId)}/bes-evidence/files";

    private static async Task<string> SelectedNewSiteNeedingBes(HttpClient client)
    {
        var itemId = await CompleteNewSite(client, "India");
        await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new { selected = true, baselCodes = BaselCodeB3011, rejectedLoadsArrangements = "Returned." },
            Ct
        );
        return itemId;
    }

    [Fact]
    public async Task AddNewSiteBesFile_ACleanFile_CompletesTheSite_AndCanBeRemoved()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await SelectedNewSiteNeedingBes(client);
        var upload = await SeedCleanUpload(factory, "evidence.pdf");

        var response = await client.PostAsJsonAsync(BesFilesPath(itemId), new { fileUploadId = upload }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var item = ItemIn(await Json(response), itemId);
        item.GetProperty("isComplete").GetBoolean().Should().BeTrue();
        (await StoredDraft(factory))!.Sites.Single().BesEvidence!.BesEvidenceUploads.Single().Filename
            .Should().Be("evidence.pdf");

        var removed = await client.DeleteAsync($"{BesFilesPath(itemId)}/file-evidence.pdf", Ct);

        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        MissingFieldsOf(ItemIn(await Json(removed), itemId)).Should().Equal("besEvidence");
    }

    [Fact]
    public async Task AddNewSiteBesFile_SelectedSiteNeedsNone_TakesAnOptionalFile()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);
        await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = true }, Ct);
        var upload = await SeedCleanUpload(factory, "evidence.pdf");

        var response = await client.PostAsJsonAsync(BesFilesPath(itemId), new { fileUploadId = upload }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var item = ItemIn(await Json(response), itemId);
        item.GetProperty("besEvidenceOffered").GetBoolean().Should().BeTrue();
        item.GetProperty("besEvidenceRequired").GetBoolean().Should().BeFalse();
        MissingFieldsOf(item).Should().NotContain("besEvidence");
        (await StoredDraft(factory))!.Sites.Single().BesEvidence!.BesEvidenceUploads.Single().Filename
            .Should().Be("evidence.pdf");
    }

    [Fact]
    public async Task AddNewSiteBesFile_SiteNotAddedToTheAccreditation_Returns422()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);
        await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = false }, Ct);
        var upload = await SeedCleanUpload(factory, "evidence.pdf");

        (await client.PostAsJsonAsync(BesFilesPath(itemId), new { fileUploadId = upload }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.UnprocessableEntity);
        (await StoredDraft(factory))!.Sites.Single().BesEvidence.Should().BeNull();
    }

    // RA-571's filename rule takes in the accreditation the new ORS joins, where its grant puts the files.
    [Fact]
    public async Task AddNewSiteBesFile_NameHeldOnTheAccreditation_Returns422()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory, MaterialType.Plastic, "evidence.pdf");
        var itemId = await SelectedNewSiteNeedingBes(client);
        var upload = await SeedCleanUpload(factory, "evidence.pdf");

        (await client.PostAsJsonAsync(BesFilesPath(itemId), new { fileUploadId = upload }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task DeleteNewSiteBesFile_UnknownFile_Returns404()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await SelectedNewSiteNeedingBes(client);

        (await client.DeleteAsync($"{BesFilesPath(itemId)}/nope", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ------------------------------------------------------------------ RA-667 task 010: accreditation, charge, submit

    // A complete new approved ORS (Portugal, plastic: no conditions or BES) beside a complete new registered one.
    private static async Task<(string Approved, string Registered)> MixedNewSites(HttpClient client)
    {
        var approved = await CompleteNewSite(client);
        (await client.PatchAsJsonAsync(
            NewSitePath(approved),
            new { selected = true, baselCodes = BaselCodeB3011, rejectedLoadsArrangements = "Returned." },
            Ct
        )).StatusCode.Should().Be(HttpStatusCode.OK);
        var registered = await CompleteNewSite(client);
        (await client.PatchAsJsonAsync(NewSitePath(registered), new { selected = false }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return (approved, registered);
    }

    // Selecting a new ORS puts it, and the draft, on the accreditation it joins; answering No takes them off again.
    [Fact]
    public async Task PatchNewSite_Selected_HoldsTheAccreditation_AndNoReleasesIt()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var accreditation = await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);

        var selected = await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = true }, Ct);

        selected.StatusCode.Should().Be(HttpStatusCode.OK);
        ItemIn(await Json(selected), itemId).GetProperty("accreditationApplicationId").GetString()
            .Should().Be(accreditation.ApplicationId);
        var held = (await StoredDraft(factory))!;
        held.ApplicationId.Should().Be(accreditation.ApplicationId);
        held.AccreditationReference.Should().Be("A26EX0500030001PL");
        held.Sites.Single().AccreditationApplicationId.Should().Be(accreditation.ApplicationId);

        (await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = false }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var released = (await StoredDraft(factory))!;
        released.ApplicationId.Should().BeNull();
        released.AccreditationReference.Should().BeNull();
        released.Sites.Single().AccreditationApplicationId.Should().BeNull();
    }

    [Fact]
    public async Task RemoveNewSite_TheLastApprovedOne_ReleasesTheAccreditation()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var (approved, _) = await MixedNewSites(client);

        (await client.DeleteAsync(NewSitePath(approved), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await StoredDraft(factory))!.ApplicationId.Should().BeNull();
    }

    // Only the new approved ORS is charged: £328.00, and the draft's total is that.
    [Fact]
    public async Task Draft_MixedNewOrss_ChargesOnlyTheApprovedOne()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        await MixedNewSites(client);

        var charge = (await GetView(client, $"{Path}/requests/current")).GetProperty("charge");

        charge.GetProperty("chargeableSites").GetInt32().Should().Be(1);
        charge.GetProperty("chargePerSitePence").GetInt32().Should().Be(32800);
        charge.GetProperty("totalPence").GetInt32().Should().Be(32800);
    }

    [Fact]
    public async Task Submit_NewApprovedOrsWithoutAPaymentReference_Returns400AndSendsNothing()
    {
        using var baseFactory = Factory();
        var (factory, sent) = SubmittingFactory(baseFactory);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        await MixedNewSites(client);

        var response = await client.PostAsJsonAsync(SubmitPath, Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(response)).GetProperty("errors").TryGetProperty("PaymentReference", out _).Should().BeTrue();
        sent.Calls.Should().BeEmpty();
    }

    // Submitted with the payment reference, the charge is snapshotted (the approved ORS's £328.00, the registered
    // one's 0), each new ORS gets its ORS id, and Case Management is sent the approved one with its accreditation.
    [Fact]
    public async Task Submit_MixedNewOrss_TakesThePaymentAndSnapshotsTheCharge()
    {
        using var baseFactory = Factory();
        var (factory, sent) = SubmittingFactory(baseFactory);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var accreditation = await SeedApprovedAccreditation(factory);
        await MixedNewSites(client);

        var response = await client.PostAsJsonAsync(
            SubmitPath,
            new { fullName = "Jane Smith", jobTitle = "Director", paymentReference = "PR/IYC/0001" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = (await factory.Services.GetRequiredService<IChangeRequestPersistence>()
            .ListForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct)).Single();
        stored.Status.Should().Be(ChangeRequestStatus.Submitted);
        stored.PaymentReference.Should().Be("PR/IYC/0001");
        stored.ChargePence.Should().Be(32800);
        stored.Sites.Select(s => (s.Selected, s.ChargePence)).Should().Equal((true, 32800), (false, 0));
        stored.Sites.Should().OnlyContain(s => s.OrsId != null && s.CaseManagementReference != null);
        sent.Calls.Should().ContainSingle().Which.Select(c => c.AccreditationApplicationId)
            .Should().Equal(accreditation.ApplicationId, null);
    }
}
