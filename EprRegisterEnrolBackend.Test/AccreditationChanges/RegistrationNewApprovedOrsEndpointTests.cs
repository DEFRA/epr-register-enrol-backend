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
            new { baselCodes = new[] { " B3011 ", "B3020" }, rejectedLoadsArrangements = "  Returned to the UK. " },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = ItemIn(await Json(response), itemId);
        item.GetProperty("isComplete").GetBoolean().Should().BeTrue();
        var answers = (await StoredDraft(factory))!.Sites.Single().Answers;
        answers.BaselCodes.Should().Equal("B3011", "B3020");
        answers.RejectedLoadsArrangements.Should().Be("Returned to the UK.");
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

    // A draft that never answered the question (as every draft before RA-667) stays registered only.
    [Fact]
    public async Task PatchNewSite_NeverAnswered_StaysRegisteredOnly()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);

        var itemId = await CompleteNewSite(client);

        var item = ItemIn(await GetView(client, $"{Path}/requests/current"), itemId);
        item.GetProperty("selected").GetBoolean().Should().BeFalse();
        item.GetProperty("isComplete").GetBoolean().Should().BeTrue();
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
            new { baselCodes = new[] { "B3011" } },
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
            new { selected = true, baselCodes = new[] { "B3011" } },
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
            new { selected = true, baselCodes = new[] { "B3011" }, rejectedLoadsArrangements = "Returned." },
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
            new { selected = true, baselCodes = new[] { "B3011" }, rejectedLoadsArrangements = "Returned." },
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
            new { selected = true, baselCodes = new[] { "B3011" }, rejectedLoadsArrangements = "Returned." },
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
    public async Task AddNewSiteBesFile_SiteNeedsNone_Returns422()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);
        await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = true }, Ct);
        var upload = await SeedCleanUpload(factory, "evidence.pdf");

        (await client.PostAsJsonAsync(BesFilesPath(itemId), new { fileUploadId = upload }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.UnprocessableEntity);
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
}
