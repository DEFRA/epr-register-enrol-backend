using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Entities;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-659 task 005: submitting new registered ORSs. Each new ORS gets its ORS id at submission: 3 digits, one more
// than the highest the registration has ever had (its domain-model ORSs whatever their status, its accreditation
// applications' sites, and the ORS ids its change requests have already given out), never reused. It is free, so
// nothing is paid. Case Management is faked at the case-working adapter.
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    // What Case Management was sent, as it stood when sent: each item's type, ORS id and accreditation application id.
    private sealed class SentToCaseManagement
    {
        public List<List<(string ChangeType, string? OrsId, string? AccreditationApplicationId)>> Calls { get; } = [];
    }

    // A factory whose Case Management accepts every submission (or fails with failWith), recording what it was sent.
    private static (WebApplicationFactory<Program> Factory, SentToCaseManagement Sent) SubmittingFactory(
        WebApplicationFactory<Program> baseFactory,
        Exception? failWith = null
    )
    {
        var sent = new SentToCaseManagement();
        var caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
        caseWorking
            .SubmitChangeRequestAsync(
                Arg.Any<AccreditationChangeRequest>(),
                Arg.Any<ChangeRequestApplicant>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var request = call.Arg<AccreditationChangeRequest>();
                sent.Calls.Add(
                    [
                        .. request.Sites.Select(s =>
                            (s.ChangeType, s.OrsId, request.AccreditationApplicationIdOf(s))
                        ),
                    ]
                );
                if (failWith is not null)
                    throw failWith;
                return new ChangeRequestSubmissionResult(
                    [
                        .. request.Sites.Select(
                            (s, i) => new SiteWorkItemResult(s.SiteId, $"IYC-ORS-2026-{i + 1:D5}", Guid.NewGuid())
                        ),
                    ],
                    ["SUB-2026-0001"]
                );
            });
        return (
            baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton(caseWorking))
            ),
            sent
        );
    }

    private static ChangeRequestSite NewSiteItem(int siteId, string siteName, string? orsId = null) =>
        new()
        {
            ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
            SiteId = siteId,
            OrsId = orsId,
            SiteName = siteName,
            Selected = false,
            AccreditationAnswered = true,
            Answers = new ChangeRequestSiteAnswers
            {
                SiteName = siteName,
                AddressLine1 = "1 Rua Nova",
                TownOrCity = "Lisbon",
                Country = "Portugal",
                Coordinates = "38.7223, -9.1393",
                ContactName = "Ana Silva",
                ContactEmail = "ana@example.com",
                OperationCodes = ["R3"],
            },
        };

    // A registration-only draft of new ORSs, none numbered yet.
    private static AccreditationChangeRequest NewSitesDraft(params ChangeRequestSite[] items) =>
        new()
        {
            OrganisationId = Org,
            ApplicationId = null,
            RegistrationId = RegistrationId,
            MaterialType = MaterialType.Plastic,
            Year = Year,
            Sites = [.. items],
        };

    private static async Task<AccreditationChangeRequest> StoredRequest(
        WebApplicationFactory<Program> factory,
        string requestId
    ) =>
        (
            await factory
                .Services.GetRequiredService<IChangeRequestPersistence>()
                .ListForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct)
        ).Single(r => r.RequestId == requestId);

    // A registration with no accreditation: the next ids follow its domain-model ORSs, whatever their status (a
    // discarded ORS keeps its id), and the ids its other requests already gave out (a refused new ORS's too).
    [Fact]
    public async Task Submit_NewOrssOnly_AllocatesTheNextOrsIdsAndNeedsNoPayment()
    {
        using var baseFactory = Factory();
        var (factory, sent) = SubmittingFactory(baseFactory);
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(
            factory,
            Ors(registration.EntityId, "004", "Active"),
            Ors(registration.EntityId, "011", "Discarded", OverseasSiteStatus.Discarded),
            Ors(ObjectId.GenerateNewId(), "500", "Another Registration's")
        );
        var refused = NewSitesDraft(NewSiteItem(-1, "Refused Before", "015"));
        refused.Status = ChangeRequestStatus.Submitted;
        refused.Sites[0].Status = ChangeItemStatus.Rejected;
        var draft = NewSitesDraft(NewSiteItem(-1, "Lisbon Plastics"), NewSiteItem(-2, "Porto Plastics"));
        await SeedRequests(factory, refused, draft);

        var response = await client.PostAsJsonAsync(SubmitPath, Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sent.Calls.Should().ContainSingle().Which.Should().Equal(
            ("add-new-overseas-site", "016", null),
            ("add-new-overseas-site", "017", null)
        );
        var stored = await StoredRequest(factory, draft.RequestId);
        stored.Status.Should().Be(ChangeRequestStatus.Submitted);
        stored.PaymentReference.Should().BeNull();
        stored.ChargePence.Should().Be(0);
        stored.Sites.Select(s => (s.SiteName, s.OrsId, s.Status, s.CaseManagementReference))
            .Should()
            .Equal(
                ("Lisbon Plastics", "016", ChangeItemStatus.Submitted, "IYC-ORS-2026-00001"),
                ("Porto Plastics", "017", ChangeItemStatus.Submitted, "IYC-ORS-2026-00002")
            );
        var view = await response.Content.ReadFromJsonAsync<ChangeRequestView>(Ct);
        view!.SubmissionReference.Should().Be("SUB-2026-0001");
    }

    // The first ORS of a registration with none is 001.
    [Fact]
    public async Task Submit_RegistrationWithNoOrss_AllocatesOrsId001()
    {
        using var baseFactory = Factory();
        var (factory, sent) = SubmittingFactory(baseFactory);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedRequests(factory, NewSitesDraft(NewSiteItem(-1, "Lisbon Plastics")));

        (await client.PostAsJsonAsync(SubmitPath, Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        sent.Calls.Single().Single().OrsId.Should().Be("001");
    }

    // The existing 999 cap: nothing is sent and the draft stays as it was.
    [Fact]
    public async Task Submit_RegistrationOutOfOrsIds_Returns422AndSendsNothing()
    {
        using var baseFactory = Factory();
        var (factory, sent) = SubmittingFactory(baseFactory);
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(factory, Ors(registration.EntityId, "999", "Last"));
        var draft = NewSitesDraft(NewSiteItem(-1, "Lisbon Plastics"));
        await SeedRequests(factory, draft);

        var response = await client.PostAsJsonAsync(SubmitPath, Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("999");
        sent.Calls.Should().BeEmpty();
        var stored = await StoredRequest(factory, draft.RequestId);
        stored.Status.Should().Be(ChangeRequestStatus.InProgress);
        stored.Sites.Single().OrsId.Should().BeNull();
    }

    // All or nothing (RA-796 AC2): Case Management failing reopens the draft. The ORS id given out stays the item's,
    // so it is never handed to another ORS, and a resubmit (which Case Management may replay) sends the same one.
    [Fact]
    public async Task Submit_CaseManagementFails_ReopensTheDraftKeepingItsOrsIdForTheResubmit()
    {
        using var baseFactory = Factory();
        var (failing, sentFirst) = SubmittingFactory(
            baseFactory,
            new HttpRequestException("down", null, HttpStatusCode.InternalServerError)
        );
        using var failingClient = FrontendClient(failing);
        var registration = await SeedRegistration(failing);
        await SeedOrs(failing, Ors(registration.EntityId, "004", "Active"));
        var draft = NewSitesDraft(NewSiteItem(-1, "Lisbon Plastics"));
        await SeedRequests(failing, draft);

        (await failingClient.PostAsJsonAsync(SubmitPath, Declaration, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.ServiceUnavailable);

        var reopened = await StoredRequest(failing, draft.RequestId);
        reopened.Status.Should().Be(ChangeRequestStatus.InProgress);
        reopened.Sites.Single().OrsId.Should().Be("005");
        reopened.Sites.Single().CaseManagementReference.Should().BeNull();

        var (accepting, sentAgain) = SubmittingFactory(baseFactory);
        using var acceptingClient = FrontendClient(accepting);
        (await acceptingClient.PostAsJsonAsync(SubmitPath, Declaration, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);

        sentFirst.Calls.Single().Single().OrsId.Should().Be("005");
        sentAgain.Calls.Single().Single().OrsId.Should().Be("005");
        (await StoredRequest(accepting, draft.RequestId)).Status.Should().Be(ChangeRequestStatus.Submitted);
    }

    // A mixed submission: the accreditation's add is sent with its accreditation application id and charged; the new
    // ORS with none, its ORS id following the accreditation applications' sites as well as the domain model's.
    [Fact]
    public async Task Submit_Mixed_SendsTheAccreditationItemWithItsIdAndTheNewOrsWithNone()
    {
        using var baseFactory = Factory();
        var (factory, sent) = SubmittingFactory(baseFactory);
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(factory, Ors(registration.EntityId, "004", "Active"));
        var accreditation = await factory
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
                    MaterialType = MaterialType.Plastic,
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
                                SiteName = "Registered Site",
                                Country = "France",
                                Coordinates = "48.8566, 2.3522",
                                OperationCodes = ["R3"],
                                Code1 = "B3011",
                                RepatriatedLoads = "Returned to the UK.",
                                ConditionsOfExport = true,
                                IsEu = true,
                                IsOecd = true,
                                Selected = false,
                            },
                        ],
                    },
                }
            );
        var applicationId = accreditation!.Id.ToString()!;
        var draft = NewSitesDraft(
            new ChangeRequestSite
            {
                ChangeType = AccreditationChangeRequest.AddOverseasSiteChangeType,
                SiteId = 1,
                OrsId = "021",
                SiteName = "Registered Site",
                AccreditationApplicationId = applicationId,
            },
            NewSiteItem(-1, "Lisbon Plastics")
        );
        draft.ApplicationId = applicationId;
        draft.AccreditationReference = "A26EX0500030001PL";
        await SeedRequests(factory, draft);

        var response = await client.PostAsJsonAsync(
            SubmitPath,
            new { fullName = "Jane Smith", jobTitle = "Director", paymentReference = "PAY-1" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sent.Calls.Single().Should().Equal(
            ("add-overseas-site", "021", applicationId),
            ("add-new-overseas-site", "022", null)
        );
        var stored = await StoredRequest(factory, draft.RequestId);
        stored.PaymentReference.Should().Be("PAY-1");
        stored.Sites.Select(s => s.ChargePence > 0).Should().Equal(true, false);
    }

    // AC03: an incomplete new ORS blocks submit. Each missing detail is reported under the item's own (negative) site
    // id, the key the operator's page maps back to the ORS, and nothing is numbered or sent.
    [Fact]
    public async Task Submit_IncompleteNewOrs_Returns422WithItsMissingDetailsAndSendsNothing()
    {
        using var baseFactory = Factory();
        var (factory, sent) = SubmittingFactory(baseFactory);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var nameOnly = NewSiteItem(-1, "Lisbon Plastics");
        nameOnly.Answers = new ChangeRequestSiteAnswers { SiteName = "Lisbon Plastics" };
        var draft = NewSitesDraft(nameOnly);
        await SeedRequests(factory, draft);

        var response = await client.PostAsJsonAsync(SubmitPath, Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await Json(response))
            .GetProperty("errors")
            .EnumerateObject()
            .Select(p => p.Name)
            .Should()
            .BeEquivalentTo(
                "sites[-1].addressLine1",
                "sites[-1].townOrCity",
                "sites[-1].country",
                "sites[-1].coordinates",
                "sites[-1].contactName",
                "sites[-1].contactEmail",
                "sites[-1].operationCodes"
            );
        sent.Calls.Should().BeEmpty();
        var stored = await StoredRequest(factory, draft.RequestId);
        stored.Status.Should().Be(ChangeRequestStatus.InProgress);
        stored.Sites.Single().OrsId.Should().BeNull();
    }

    // ORS ids are never reused: a new ORS given an id by a submit Case Management refused, then removed from the
    // draft, keeps that id used up, so the next new ORS gets the one after it. The emptied draft is kept to hold it,
    // but reads as no draft until the next new ORS takes it up again.
    [Fact]
    public async Task RemovedNewOrs_AfterARefusedSubmit_KeepsItsOrsIdUsedUp()
    {
        using var baseFactory = Factory();
        var (refusing, _) = SubmittingFactory(
            baseFactory,
            new HttpRequestException("refused", null, HttpStatusCode.BadRequest)
        );
        using var refusingClient = FrontendClient(refusing);
        var registration = await SeedRegistration(refusing);
        await SeedOrs(refusing, Ors(registration.EntityId, "004", "Active"));
        var draft = NewSitesDraft(NewSiteItem(-1, "Lisbon Plastics"));
        await SeedRequests(refusing, draft);
        (await refusingClient.PostAsJsonAsync(SubmitPath, Declaration, Ct))
            .StatusCode.Should()
            .NotBe(HttpStatusCode.OK);
        var removed = (await StoredRequest(refusing, draft.RequestId)).Sites.Single();
        removed.OrsId.Should().Be("005");

        (await refusingClient.DeleteAsync(NewSitePath(removed.ItemId.ToString()), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NoContent);
        var kept = await StoredRequest(refusing, draft.RequestId);
        kept.Sites.Should().BeEmpty();
        kept.Status.Should().Be(ChangeRequestStatus.InProgress);
        kept.RetiredOrsIds.Should().Equal("005");
        (await refusingClient.GetAsync(DraftPath, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await refusingClient.PostAsJsonAsync(SubmitPath, Declaration, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
        var view = await GetView(refusingClient);
        view.GetProperty("activeRequest").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("requests").GetArrayLength().Should().Be(0);

        var (accepting, sent) = SubmittingFactory(baseFactory);
        using var acceptingClient = FrontendClient(accepting);
        var itemId = await StartNewSite(acceptingClient, "Porto Plastics");
        var reused = await StoredRequest(accepting, draft.RequestId);
        reused.Sites.Should().ContainSingle().Which.ItemId.ToString().Should().Be(itemId);
        reused.RetiredOrsIds.Should().Equal("005");
        (await GetView(acceptingClient, DraftPath)).GetProperty("requestId").GetString().Should().Be(draft.RequestId);
        (await acceptingClient.PatchAsJsonAsync(NewSitePath(itemId), CompleteDetails, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
        (await acceptingClient.PostAsJsonAsync(SubmitPath, Declaration, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);

        sent.Calls.Single().Single().OrsId.Should().Be("006");
    }
}
