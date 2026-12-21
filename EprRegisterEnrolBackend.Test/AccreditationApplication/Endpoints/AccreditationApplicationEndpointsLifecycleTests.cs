using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;
using FluentAssertions;
using MongoDB.Bson;
using NSubstitute;
using NSubstitute.ClearExtensions;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Endpoints;

// Branch-coverage top-up for Seed / Submit / Resubmit / Withdraw / QueryFromCaseManagement /
// StatusChangedFromCaseManagement. Deliberately a separate file from
// AccreditationApplicationEndpointsTests.cs (which other work is landing in parallel) so this
// only adds tests for branches that file does not already exercise.
public class AccreditationApplicationEndpointsLifecycleTests
    : IClassFixture<AccreditationApplicationTestFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly AccreditationApplicationTestFactory _factory;
    private readonly HttpClient _client;

    public AccreditationApplicationEndpointsLifecycleTests(
        AccreditationApplicationTestFactory factory
    )
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private void Reset()
    {
        _factory.FakePersistence.Clear();
        _factory.MockReExAdapter.ClearSubstitute(ClearOptions.All);
        _factory.MockCaseWorkingAdapter.ClearSubstitute(ClearOptions.All);
        _factory.MockCdpUploaderService.ClearSubstitute(ClearOptions.All);
    }

    private AccreditationApplicationModel SeedApplication(
        string orgId = "org-123",
        ApplicationStatus status = ApplicationStatus.Saved,
        Action<AccreditationApplicationModel>? configure = null
    )
    {
        var app = new AccreditationApplicationModel
        {
            Id = ObjectId.GenerateNewId(),
            OrganisationId = orgId,
            Year = 2026,
            MaterialType = MaterialType.Steel,
            ApplicationStatus = status,
        };
        configure?.Invoke(app);
        _factory.FakePersistence.Seed(app);
        return app;
    }

    private static ReExResult<ReExAccreditationDto> MinimalAdapterSuccess(
        string orgId = "org-123",
        MaterialType material = MaterialType.Steel,
        int year = 2025,
        bool isExporter = false
    ) =>
        ReExResult<ReExAccreditationDto>.Success(
            new ReExAccreditationDto
            {
                RegistrationStatus = RegistrationStatus.Approved,
                AccreditationId = $"reex-acc-{orgId}-{material}-{year}",
                OrganisationId = orgId,
                MaterialType = material,
                Year = year,
                OrganisationName = "Stub Org Ltd",
                IsExporter = isExporter,
                OverseasSites = isExporter
                    ?
                    [
                        new OverseasSiteModel
                        {
                            SiteId = 1,
                            OrsId = "ORS-1",
                            SiteName = "Test Overseas Site",
                            Selected = true,
                        },
                    ]
                    : [],
            },
            200
        );

    // --- Seed ---

    [Fact]
    public async Task Seed_AdapterReturnsClientError_Returns503()
    {
        // IsUpstreamFailure is false for ClientError (unlike ServerError/Timeout/etc), so this
        // must fall through to the 503 branch rather than the 502 (upstream-failure) branch.
        Reset();
        _factory
            .MockReExAdapter.GetAccreditationAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<MaterialType>(),
                Arg.Any<int>(),
                Arg.Any<OverseasSitesNotFound>()
            )
            .Returns(
                Task.FromResult(
                    ReExResult<ReExAccreditationDto>.Fail(
                        new ReExError(ReExErrorKind.ClientError, "bad request upstream"),
                        400
                    )
                )
            );

        var request = new SeedRequest { Year = 2026 };
        var response = await _client.PostAsJsonAsync(
            "/api/v1/accreditation-applications/org-123/reg-1/Steel/seed",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Seed_WhenPriorYearIsExporter_PopulatesOverseasSites()
    {
        Reset();
        _factory
            .MockReExAdapter.GetAccreditationAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<MaterialType>(),
                Arg.Any<int>(),
                Arg.Any<OverseasSitesNotFound>()
            )
            .Returns(Task.FromResult(MinimalAdapterSuccess(isExporter: true)));

        var request = new SeedRequest { Year = 2026 };
        var response = await _client.PostAsJsonAsync(
            "/api/v1/accreditation-applications/org-123/reg-1/Steel/seed",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.IsExporter.Should().BeTrue();
        body.OverseasSites.Should().NotBeNull();
        body.OverseasSites!.Sites.Should().ContainSingle(s => s.OrsId == "ORS-1");
    }

    // --- Submit ---

    [Fact]
    public async Task Submit_InvalidRequest_Returns400()
    {
        Reset();
        var app = SeedApplication(status: ApplicationStatus.Started);

        var request = new SubmitRequest { FullName = "", JobTitle = "" };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/submit",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await _factory
            .MockCaseWorkingAdapter.DidNotReceive()
            .SubmitApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Submit_ApplicationNotFound_Returns404()
    {
        Reset();
        var request = new SubmitRequest
        {
            FullName = "John",
            JobTitle = "Manager",
            Email = "j@x.com",
        };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{ObjectId.GenerateNewId()}/submit",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Submit_WhenAdapterTimesOut_Returns504GatewayTimeout()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Started,
            configure: a =>
            {
                a.Prns.SectionStatus = SectionStatus.Completed;
                a.BusinessPlan.SectionStatus = SectionStatus.Completed;
                a.SamplingPlan.SectionStatus = SectionStatus.Completed;
            }
        );
        _factory
            .MockCaseWorkingAdapter.SubmitApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromException<CaseWorkingSubmissionResult>(
                    new CaseWorkingApiTimeoutException(
                        "timed out",
                        new TaskCanceledException("timed out")
                    )
                )
            );

        var request = new SubmitRequest
        {
            FullName = "John",
            JobTitle = "Manager",
            Email = "j@x.com",
        };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/submit",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.GatewayTimeout);
        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!.ApplicationStatus.Should().Be(ApplicationStatus.Started);
        stored.ApplicationReference.Should().BeNull();
    }

    // RA-503: OrgId must be resolved from ReEx and threaded onto the application passed to
    // SubmitApplicationAsync, so BuildPayload can send the operator/regulator-safe numeric
    // organisation number rather than leaving it unset.
    [Fact]
    public async Task Submit_ResolvesOrgIdFromReExAndPassesItToCaseWorkingAdapter()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Started,
            configure: a =>
            {
                a.Prns.SectionStatus = SectionStatus.Completed;
                a.BusinessPlan.SectionStatus = SectionStatus.Completed;
                a.SamplingPlan.SectionStatus = SectionStatus.Completed;
            }
        );
        _factory
            .MockReExAdapter.GetOrganisationNumberAsync(
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(ReExResult<int?>.Success(500500, 200)));
        _factory
            .MockCaseWorkingAdapter.SubmitApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new CaseWorkingSubmissionResult("AP26EA500500", null)));

        var request = new SubmitRequest
        {
            FullName = "John",
            JobTitle = "Manager",
            Email = "j@x.com",
        };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/submit",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .SubmitApplicationAsync(
                Arg.Is<AccreditationApplicationModel>(a => a.OrgId == 500500),
                Arg.Any<CancellationToken>()
            );
    }

    // RA-503: a ReEx lookup failure must not block submission - OrgId is left null and the
    // adapter is still called, same fallback-friendly behaviour as ResolveOrgIdAsync elsewhere.
    [Fact]
    public async Task Submit_ReExOrgIdLookupFails_StillSubmitsWithNullOrgId()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Started,
            configure: a =>
            {
                a.Prns.SectionStatus = SectionStatus.Completed;
                a.BusinessPlan.SectionStatus = SectionStatus.Completed;
                a.SamplingPlan.SectionStatus = SectionStatus.Completed;
            }
        );
        _factory
            .MockReExAdapter.GetOrganisationNumberAsync(
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    ReExResult<int?>.Fail(new ReExError(ReExErrorKind.ServerError, "down"), 500)
                )
            );
        _factory
            .MockCaseWorkingAdapter.SubmitApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new CaseWorkingSubmissionResult("AP26EA", null)));

        var request = new SubmitRequest
        {
            FullName = "John",
            JobTitle = "Manager",
            Email = "j@x.com",
        };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/submit",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .SubmitApplicationAsync(
                Arg.Is<AccreditationApplicationModel>(a => a.OrgId == null),
                Arg.Any<CancellationToken>()
            );
    }

    // RA-503: the operator's real, frontend-computed bank payment reference (SubmitRequest.
    // PaymentReference) must reach the case-working adapter on the application it submits, so
    // BuildPayload can forward it to management-be instead of leaving the regulator's
    // duly-making page to show a different reference than the one the operator was told to quote.
    [Fact]
    public async Task Submit_ForwardsPaymentReferenceFromRequestToTheSubmittedApplication()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Started,
            configure: a =>
            {
                a.Prns.SectionStatus = SectionStatus.Completed;
                a.BusinessPlan.SectionStatus = SectionStatus.Completed;
                a.SamplingPlan.SectionStatus = SectionStatus.Completed;
            }
        );
        _factory
            .MockCaseWorkingAdapter.SubmitApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new CaseWorkingSubmissionResult("AP26EA500500", null)));

        var request = new SubmitRequest
        {
            FullName = "John",
            JobTitle = "Manager",
            Email = "j@x.com",
            PaymentReference = "PR/PK/REP/500500",
        };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/submit",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .SubmitApplicationAsync(
                Arg.Is<AccreditationApplicationModel>(a =>
                    a.PaymentReference == "PR/PK/REP/500500"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // --- Resubmit ---

    [Fact]
    public async Task Resubmit_ApplicationNotFound_Returns404()
    {
        Reset();
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{ObjectId.GenerateNewId()}/resubmit",
            new ResubmitRequest
            {
                FullName = "Jane",
                Email = "jane@example.com",
                Role = "Manager",
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Resubmit_NullContactDetails_DefaultsToEmptyStringsAndSucceeds()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.CaseManagementWorkItemId = Guid.NewGuid();
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = ["business-plan"],
                };
            }
        );
        _factory
            .MockCaseWorkingAdapter.ResumeFromQueryAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(ResumeFromQueryResult.Resumed));

        // FullName/Email/Role all omitted -> null on the wire.
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
            new ResubmitRequest(),
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.Query!.QuerySubmissions.Should().ContainSingle();
        var contact = body.Query.QuerySubmissions[0].QuerySubmitterContactDetails;
        contact.FullName.Should().BeEmpty();
        contact.Email.Should().BeEmpty();
        contact.Role.Should().BeEmpty();
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeFromQueryAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Is<QuerySubmitterContactDetails>(c =>
                    c.FullName == "" && c.Email == "" && c.Role == ""
                ),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Resubmit_QueriedSectionKeysContainsUnknownKey_IgnoresUnknownKeyButProcessesKnownOnes()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.CaseManagementWorkItemId = Guid.NewGuid();
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    // "not-a-real-key" cannot be mapped back to an OperatorSection and must be
                    // silently dropped rather than blowing up the resubmit.
                    QueriedSectionKeys = ["business-plan", "not-a-real-key"],
                };
            }
        );
        _factory
            .MockCaseWorkingAdapter.ResumeFromQueryAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(ResumeFromQueryResult.Resumed));

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
            new ResubmitRequest
            {
                FullName = "Jane",
                Email = "jane@example.com",
                Role = "Manager",
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.ApplicationStatus.Should().Be(ApplicationStatus.Updated);
        body.BusinessPlan.SectionStatus.Should().Be(SectionStatus.NotStarted);
    }

    [Fact]
    public async Task Resubmit_SectionAlreadyResolved_LeavesItsStatusUntouched()
    {
        // BusinessPlan is listed as queried, but its live SectionStatus is already Completed (not
        // Queried) by the time resubmit runs — the recompute-on-resubmit branch must not fire, so
        // it should not be forced back through ComputeCurrentStatus.
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.CaseManagementWorkItemId = Guid.NewGuid();
                a.BusinessPlan.SectionStatus = SectionStatus.Completed;
                a.BusinessPlan.NewInfrastructurePercent = 10;
                a.BusinessPlan.PriceSupportPercent = 10;
                a.BusinessPlan.BusinessCollectionsPercent = 20;
                a.BusinessPlan.CommunicationsPercent = 20;
                a.BusinessPlan.NewMarketsPercent = 20;
                a.BusinessPlan.NewUsesPercent = 20;
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = ["business-plan"],
                };
            }
        );
        _factory
            .MockCaseWorkingAdapter.ResumeFromQueryAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(ResumeFromQueryResult.Resumed));

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
            new ResubmitRequest
            {
                FullName = "Jane",
                Email = "jane@example.com",
                Role = "Manager",
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.BusinessPlan.SectionStatus.Should().Be(SectionStatus.Completed);
    }

    [Fact]
    public async Task Resubmit_QueryIsNull_InitializesQueryAndSucceeds()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.CaseManagementWorkItemId = Guid.NewGuid();
                a.Query = null;
            }
        );
        _factory
            .MockCaseWorkingAdapter.ResumeFromQueryAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(ResumeFromQueryResult.Resumed));

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
            new ResubmitRequest
            {
                FullName = "Jane",
                Email = "jane@example.com",
                Role = "Manager",
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.ApplicationStatus.Should().Be(ApplicationStatus.Updated);
        body.Query.Should().NotBeNull();
        body.Query!.QuerySubmissions.Should().ContainSingle();
    }

    [Fact]
    public async Task Resubmit_CaseManagementPushesStatusChangeDuringAdapterCall_SucceedsAndKeepsBothWritersChanges()
    {
        // RA-519 regression: ManagementBe's resume-from-query handling can synchronously call
        // back into this service's own case-management/{workItemId}/status webhook while this
        // endpoint is still awaiting ResumeFromQueryAsync. That webhook does its own
        // read-modify-write against the very same document. Before RA-519, Resubmit's own persist
        // was a whole-document replace (guarded only by the RA-516 Version field) — so once the
        // webhook moved the document's Version on, Resubmit's own write (still working off its
        // pre-webhook-read copy) was rejected outright and this endpoint 500'd, even though
        // ManagementBe's transition and the webhook's own Mongo write had both already succeeded.
        // This proves Resubmit's own write now survives that race instead of failing.
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.CaseManagementWorkItemId = workItemId;
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = ["business-plan"],
                };
            }
        );

        _factory
            .MockCaseWorkingAdapter.ResumeFromQueryAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                // Simulates ManagementBe's synchronous push-back into this service's own webhook,
                // interleaved between Resubmit's read and its own persist.
                using var webhookRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"/api/v1/accreditation-applications/case-management/{workItemId}/status"
                )
                {
                    Content = JsonContent.Create(
                        new StatusChangedFromCaseManagementRequest
                        {
                            ToStateId = "duly-made",
                            ActionId = "some-action",
                            OccurredAt = DateTime.UtcNow,
                        },
                        options: JsonOptions
                    ),
                };
                var webhookResponse = await _client.SendAsync(
                    webhookRequest,
                    TestContext.Current.CancellationToken
                );
                webhookResponse.StatusCode.Should().Be(HttpStatusCode.OK);
                return ResumeFromQueryResult.Resumed;
            });

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
            new ResubmitRequest
            {
                FullName = "Jane",
                Email = "jane@example.com",
                Role = "Manager",
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response
            .StatusCode.Should()
            .Be(
                HttpStatusCode.OK,
                "the endpoint's own persist must survive the interleaved webhook write instead of 500ing"
            );
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        // Resubmit's own fields landed...
        body!.ApplicationStatus.Should().Be(ApplicationStatus.Updated);
        body.Query!.QueriedSectionKeys.Should().BeEmpty();
        body.Query.QuerySubmissions.Should().ContainSingle();
        body.BusinessPlan.SectionStatus.Should().Be(SectionStatus.NotStarted);

        // ...and re-fetching independently (rather than trusting the in-memory response object)
        // confirms it actually persisted.
        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!.ApplicationStatus.Should().Be(ApplicationStatus.Updated);
        stored.Query!.QuerySubmissions.Should().ContainSingle();
        stored.Query.QueriedSectionKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task Resubmit_SectionPatchedDuringTheCaseManagementCall_SnapshotsOnlyWhatWasSent()
    {
        // RA-884 D3: a determination's close restores the queried sections from the newest snapshot as
        // "what Case Management was last sent", so the snapshot must be the copy actually sent - an edit
        // landing while the resume-from-query call is in flight never reached Case Management.
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.CaseManagementWorkItemId = workItemId;
                a.BusinessPlan.OtherPercent = 100;
                a.BusinessPlan.OtherDetail = "as sent";
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = ["business-plan"],
                };
            }
        );

        int? sentOtherPercent = null;
        _factory
            .MockCaseWorkingAdapter.ResumeFromQueryAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async call =>
            {
                sentOtherPercent = call.Arg<AccreditationApplicationModel>().BusinessPlan.OtherPercent;
                var patch = await _client.PatchAsJsonAsync(
                    $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/business-plan",
                    new PatchBusinessPlanRequest
                    {
                        NewMarketsPercent = 100,
                        OtherPercent = 0,
                        NewMarketsDetail = "edited after sending",
                        OtherDetail = "edited after sending",
                    },
                    TestContext.Current.CancellationToken
                );
                patch.StatusCode.Should().Be(HttpStatusCode.OK);
                return ResumeFromQueryResult.Resumed;
            });

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
            new ResubmitRequest { FullName = "Jane", Email = "jane@example.com", Role = "Manager" },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sentOtherPercent.Should().Be(100);
        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        var snapshot = stored!.BusinessPlan.Versions.Should().ContainSingle().Subject;
        snapshot.OtherPercent.Should().Be(100);
        snapshot.NewMarketsPercent.Should().BeNull();
        snapshot.NewMarketsDetail.Should().BeNull();
        snapshot.OtherDetail.Should().Be("as sent");
        // The edit itself is kept on the live section; only the snapshot is what was sent.
        stored.BusinessPlan.NewMarketsPercent.Should().Be(100);
        stored.BusinessPlan.OtherDetail.Should().Be("edited after sending");

        AccreditationApplicationSections
            .RestoreLastSent(stored, OperatorSection.BusinessPlan)
            .Should()
            .BeTrue();
        stored.BusinessPlan.OtherPercent.Should().Be(100);
        stored.BusinessPlan.NewMarketsPercent.Should().BeNull();
        stored.BusinessPlan.NewMarketsDetail.Should().BeNull();
        stored.BusinessPlan.OtherDetail.Should().Be("as sent");
    }

    [Fact]
    public async Task Resubmit_TwoConcurrentRequestsBothReadQueried_SecondFailsInsteadOfDuplicatingQuerySubmission()
    {
        // RA-519 review follow-up (tomhalley): ManagementBe's resume-from-query handling treats a
        // second concurrent resume as an idempotent-replay success once the work item has already
        // left 'queried', so both requests' own adapter calls can return IsSuccess == true even
        // though only one of them can legitimately win. Without a write-time guard, both would
        // then $push their own QuerySubmission, duplicating the regulator-facing audit trail - the
        // targeted-update migration's own version guard can't catch this (see
        // AccreditationApplicationPersistence.UpdateFieldsAsync's doc comment), so this proves the
        // dedicated guardFilter does instead.
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = ["business-plan"],
                };
            }
        );

        var callCount = 0;
        _factory
            .MockCaseWorkingAdapter.ResumeFromQueryAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Simulates a second, genuinely concurrent Resubmit request that reads the
                    // same pre-write state, gets its own idempotent-replay success from
                    // ManagementBe, and completes its own persist before this (the outer) call's
                    // persist runs.
                    var secondResponse = await _client.PostAsJsonAsync(
                        $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
                        new ResubmitRequest
                        {
                            FullName = "Second",
                            Email = "second@example.com",
                            Role = "Manager",
                        },
                        cancellationToken: TestContext.Current.CancellationToken
                    );
                    secondResponse
                        .StatusCode.Should()
                        .Be(
                            HttpStatusCode.OK,
                            "the nested, genuinely-first-to-persist request must succeed"
                        );
                }
                return ResumeFromQueryResult.Resumed;
            });

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
            new ResubmitRequest
            {
                FullName = "First",
                Email = "first@example.com",
                Role = "Manager",
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response
            .StatusCode.Should()
            .Be(
                HttpStatusCode.Conflict,
                "the outer request's own write-time guard must reject it once the nested request already cleared QueriedSectionKeys"
            );

        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!
            .Query!.QuerySubmissions.Should()
            .ContainSingle("only the winning request's submission should be recorded, not both");
    }

    // --- Withdraw ---

    [Fact]
    public async Task Withdraw_ApplicationNotFound_Returns404()
    {
        Reset();
        var request = new WithdrawRequest { Reason = "No longer required" };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{ObjectId.GenerateNewId()}/withdraw",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Withdraw_QueriedSectionAlreadyResolved_LeavesItsStatusUntouched()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.BusinessPlan.SectionStatus = SectionStatus.Completed;
                a.BusinessPlan.NewInfrastructurePercent = 10;
                a.BusinessPlan.PriceSupportPercent = 10;
                a.BusinessPlan.BusinessCollectionsPercent = 20;
                a.BusinessPlan.CommunicationsPercent = 20;
                a.BusinessPlan.NewMarketsPercent = 20;
                a.BusinessPlan.NewUsesPercent = 20;
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = ["business-plan"],
                };
            }
        );
        _factory
            .MockCaseWorkingAdapter.WithdrawApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(WithdrawResult.Succeeded));

        var request = new WithdrawRequest { Reason = "No longer required" };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/withdraw",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.ApplicationStatus.Should().Be(ApplicationStatus.Withdrawn);
        body.BusinessPlan.SectionStatus.Should().Be(SectionStatus.Completed);
    }

    [Fact]
    public async Task Withdraw_QueriedSectionKeysContainsUnknownKey_IgnoresUnknownKeyAndSucceeds()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = ["business-plan", "not-a-real-key"],
                };
            }
        );
        _factory
            .MockCaseWorkingAdapter.WithdrawApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(WithdrawResult.Succeeded));

        var request = new WithdrawRequest { Reason = "No longer required" };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/withdraw",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.ApplicationStatus.Should().Be(ApplicationStatus.Withdrawn);
        body.BusinessPlan.SectionStatus.Should().NotBe(SectionStatus.Queried);
    }

    [Fact]
    public async Task Withdraw_QueryIsNullWhileQueried_InitializesQueryAndSucceeds()
    {
        Reset();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.Query = null;
            }
        );
        _factory
            .MockCaseWorkingAdapter.WithdrawApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(WithdrawResult.Succeeded));

        var request = new WithdrawRequest { Reason = "No longer required" };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/withdraw",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.ApplicationStatus.Should().Be(ApplicationStatus.Withdrawn);
        body.Query.Should().NotBeNull();
        body.Query!.QueriedSectionKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task Withdraw_CaseManagementPushesStatusChangeDuringAdapterCall_SucceedsAndKeepsBothWritersChanges()
    {
        // RA-519: Withdraw has the identical read-mutate-whole-document-replace shape as Resubmit
        // and is equally vulnerable to the same race - it's only not observed in production today
        // because ManagementBe happens not to push withdrawn transitions back synchronously, which
        // is an implementation detail of another repo, not something this endpoint should rely on.
        // This test forces the race deliberately to prove Withdraw is now structurally safe too.
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.CaseManagementWorkItemId = workItemId;
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = ["business-plan"],
                };
            }
        );

        _factory
            .MockCaseWorkingAdapter.WithdrawApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                // Simulates ManagementBe's synchronous push-back into this service's own webhook,
                // interleaved between Withdraw's read and its own persist.
                using var webhookRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"/api/v1/accreditation-applications/case-management/{workItemId}/status"
                )
                {
                    Content = JsonContent.Create(
                        new StatusChangedFromCaseManagementRequest
                        {
                            ToStateId = "duly-made",
                            ActionId = "some-action",
                            OccurredAt = DateTime.UtcNow,
                        },
                        options: JsonOptions
                    ),
                };
                var webhookResponse = await _client.SendAsync(
                    webhookRequest,
                    TestContext.Current.CancellationToken
                );
                webhookResponse.StatusCode.Should().Be(HttpStatusCode.OK);
                return WithdrawResult.Succeeded;
            });

        var request = new WithdrawRequest { Reason = "No longer required" };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/withdraw",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response
            .StatusCode.Should()
            .Be(
                HttpStatusCode.OK,
                "the endpoint's own persist must survive the interleaved webhook write instead of 500ing"
            );
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.ApplicationStatus.Should().Be(ApplicationStatus.Withdrawn);
        body.WithdrawalReason.Should().Be("No longer required");
        body.Query!.QueriedSectionKeys.Should().BeEmpty();
        body.BusinessPlan.SectionStatus.Should().Be(SectionStatus.NotStarted);

        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!.ApplicationStatus.Should().Be(ApplicationStatus.Withdrawn);
        stored.WithdrawalReason.Should().Be("No longer required");
        stored.Query!.QueriedSectionKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task Withdraw_TwoConcurrentRequestsBothReadNonWithdrawn_SecondFailsInsteadOfDoubleProcessing()
    {
        // RA-519 review follow-up (tomhalley): same duplicate-request race as Resubmit's matching
        // test above - two concurrent Withdraw requests both reading a non-Withdrawn status before
        // either persists. Without a write-time guard, the second would silently re-apply its own
        // (potentially different) WithdrawalReason over the first's.
        Reset();
        var app = SeedApplication(status: ApplicationStatus.Submitted);

        var callCount = 0;
        _factory
            .MockCaseWorkingAdapter.WithdrawApplicationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                callCount++;
                if (callCount == 1)
                {
                    var secondResponse = await _client.PostAsJsonAsync(
                        $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/withdraw",
                        new WithdrawRequest { Reason = "Second concurrent withdraw" },
                        cancellationToken: TestContext.Current.CancellationToken
                    );
                    secondResponse
                        .StatusCode.Should()
                        .Be(
                            HttpStatusCode.OK,
                            "the nested, genuinely-first-to-persist request must succeed"
                        );
                }
                return WithdrawResult.Succeeded;
            });

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/withdraw",
            new WithdrawRequest { Reason = "First concurrent withdraw" },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response
            .StatusCode.Should()
            .Be(
                HttpStatusCode.Conflict,
                "the outer request's own write-time guard must reject it once the nested request already withdrew the application"
            );

        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!.ApplicationStatus.Should().Be(ApplicationStatus.Withdrawn);
        stored
            .WithdrawalReason.Should()
            .Be(
                "Second concurrent withdraw",
                "the winning (nested) request's reason must be the one persisted, not overwritten by the rejected outer request"
            );
    }

    // --- QueryFromCaseManagement: X-Correlation-Id header present branch ---

    [Fact]
    public async Task QueryFromCaseManagement_WithCorrelationIdHeader_Succeeds()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        SeedApplication(
            status: ApplicationStatus.Submitted,
            configure: a => a.CaseManagementWorkItemId = workItemId
        );

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/accreditation-applications/case-management/{workItemId}/query"
        )
        {
            Content = JsonContent.Create(
                new { queryNote = "note", sectionKeys = new[] { "business-plan" } }
            ),
        };
        httpRequest.Headers.Add("X-Correlation-Id", "corr-abc-123");

        var response = await _client.SendAsync(httpRequest, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.ApplicationStatus.Should().Be(ApplicationStatus.Queried);
    }

    [Fact]
    public async Task QueryFromCaseManagement_ValidationFailureWithCorrelationIdHeader_Returns400()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        SeedApplication(configure: a => a.CaseManagementWorkItemId = workItemId);

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/accreditation-applications/case-management/{workItemId}/query"
        )
        {
            Content = JsonContent.Create(
                new { queryNote = "note", sectionKeys = new[] { "not-a-real-key" } }
            ),
        };
        httpRequest.Headers.Add("X-Correlation-Id", "corr-def-456");

        var response = await _client.SendAsync(httpRequest, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // --- StatusChangedFromCaseManagement: unmapped toStateId branch ---

    [Fact]
    public async Task StatusChangedFromCaseManagement_UnmappedState_IsNoOpForStatusButUpdatesWatermark()
    {
        // "unmapped-future-state" has no entry in CaseManagementStatusMapping.StatusPushMap, so
        // mappedStatus is null: the terminal-status guard and the approve/reject legality check
        // must both be skipped (short-circuited), ApplicationStatus must not change, but the
        // ordering watermark must still be updated.
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedApplication(
            status: ApplicationStatus.Submitted,
            configure: a => a.CaseManagementWorkItemId = workItemId
        );
        var occurredAt = DateTime.UtcNow;

        var request = new StatusChangedFromCaseManagementRequest
        {
            ToStateId = "unmapped-future-state",
            ActionId = "some-future-action",
            OccurredAt = occurredAt,
        };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/case-management/{workItemId}/status",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!.ApplicationStatus.Should().Be(ApplicationStatus.Submitted);
        stored.CaseManagementStatusUpdatedAt.Should().Be(occurredAt);
    }

    [Fact]
    public async Task StatusChangedFromCaseManagement_UnmappedStateFromTerminalStatus_StillReturnsOkAndLeavesStatusUnchanged()
    {
        // Even from a terminal status, an unmapped push must not be rejected: the terminal guard
        // only fires when mappedStatus is not null, so an unmapped push is exempt and only the
        // watermark should move.
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedApplication(
            status: ApplicationStatus.Withdrawn,
            configure: a => a.CaseManagementWorkItemId = workItemId
        );
        var occurredAt = DateTime.UtcNow;

        var request = new StatusChangedFromCaseManagementRequest
        {
            ToStateId = "unmapped-future-state",
            ActionId = "some-future-action",
            OccurredAt = occurredAt,
        };
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/case-management/{workItemId}/status",
            request,
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!.ApplicationStatus.Should().Be(ApplicationStatus.Withdrawn);
        stored.CaseManagementStatusUpdatedAt.Should().Be(occurredAt);
    }

    [Fact]
    public async Task StatusChangedFromCaseManagement_WithCorrelationIdHeader_Succeeds()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        SeedApplication(
            status: ApplicationStatus.Submitted,
            configure: a => a.CaseManagementWorkItemId = workItemId
        );

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/accreditation-applications/case-management/{workItemId}/status"
        )
        {
            Content = JsonContent.Create(
                new StatusChangedFromCaseManagementRequest
                {
                    ToStateId = "duly-made",
                    ActionId = "duly-made-transition",
                    OccurredAt = DateTime.UtcNow,
                },
                options: JsonOptions
            ),
        };
        httpRequest.Headers.Add("X-Correlation-Id", "corr-ghi-789");

        var response = await _client.SendAsync(httpRequest, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
            JsonOptions,
            cancellationToken: TestContext.Current.CancellationToken
        );
        body!.ApplicationStatus.Should().Be(ApplicationStatus.DulyMade);
    }

    // --- RA-884: a determination made whilst a query is open closes the query ---

    private AccreditationApplicationModel SeedQueriedApplication(Guid workItemId) =>
        SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.CaseManagementWorkItemId = workItemId;
                a.CaseManagementStatusUpdatedAt = DateTime.UtcNow.AddMinutes(-10);
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                // Case Management issues the number before its approved push (RA-927).
                a.AccreditationReference = "A26ER5000260001ST";
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = ["business-plan"],
                };
            }
        );

    private Task<HttpResponseMessage> PushStatusAsync(
        Guid workItemId,
        string toStateId,
        string actionId,
        DateTime occurredAt
    ) =>
        _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/case-management/{workItemId}/status",
            new StatusChangedFromCaseManagementRequest
            {
                ToStateId = toStateId,
                ActionId = actionId,
                OccurredAt = occurredAt,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

    [Fact]
    public async Task StatusChangedFromCaseManagement_AwaitingDecisionFromQueried_ClosesTheQuery()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedApplication(workItemId);

        var response = await PushStatusAsync(
            workItemId,
            "awaiting-decision",
            "close-query-for-determination",
            DateTime.UtcNow
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!.ApplicationStatus.Should().Be(ApplicationStatus.AwaitingDecision);
        stored.Query!.QueriedSectionKeys.Should().BeEmpty();
        stored.Query.QueryNote.Should().Be("clarify");
        stored.BusinessPlan.SectionStatus.Should().NotBe(SectionStatus.Queried);
    }

    [Fact]
    public async Task Resubmit_AfterTheQueryWasClosedByDetermination_Returns409WithoutCallingCaseManagement()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedApplication(workItemId);
        (
            await PushStatusAsync(
                workItemId,
                "awaiting-decision",
                "close-query-for-determination",
                DateTime.UtcNow
            )
        ).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
            new ResubmitRequest { FullName = "Jane", Email = "jane@example.com", Role = "Manager" },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await _factory
            .MockCaseWorkingAdapter.DidNotReceiveWithAnyArgs()
            .ResumeFromQueryAsync(default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PatchSection_AfterTheQueryWasClosedByDetermination_Returns409()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedApplication(workItemId);
        (
            await PushStatusAsync(
                workItemId,
                "awaiting-decision",
                "close-query-for-determination",
                DateTime.UtcNow
            )
        ).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await _client.PatchAsJsonAsync(
            $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/business-plan",
            new { },
            cancellationToken: TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("approved", ApplicationStatus.Approved)]
    [InlineData("rejected", ApplicationStatus.Rejected)]
    public async Task StatusChangedFromCaseManagement_DecisionAfterTheQueryWasClosedByDetermination_Succeeds(
        string toStateId,
        ApplicationStatus expected
    )
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedApplication(workItemId);
        var closedAt = DateTime.UtcNow;
        (
            await PushStatusAsync(workItemId, "awaiting-decision", "close-query-for-determination", closedAt)
        ).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await PushStatusAsync(
            workItemId,
            toStateId,
            "confirm-contact",
            closedAt.AddMinutes(1)
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!.ApplicationStatus.Should().Be(expected);
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("rejected")]
    public async Task StatusChangedFromCaseManagement_DecisionWhileStillQueried_Returns409AndKeepsTheQueryOpen(
        string toStateId
    )
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedApplication(workItemId);

        var response = await PushStatusAsync(workItemId, toStateId, "confirm-contact", DateTime.UtcNow);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var stored = await _factory.FakePersistence.GetByIdAsync(
            "org-123",
            app.Id!.Value.ToString()
        );
        stored!.ApplicationStatus.Should().Be(ApplicationStatus.Queried);
        stored.Query!.QueriedSectionKeys.Should().Equal("business-plan");
        stored.BusinessPlan.SectionStatus.Should().Be(SectionStatus.Queried);
    }

    // --- RA-884: the operator's unsent query changes are discarded when a determination closes the query ---

    private static readonly DateTime SubmittedAt = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ResubmittedAt = new(2026, 4, 1, 9, 0, 0, DateTimeKind.Utc);

    private static AccreditationApplicationFile SamplingFile(string fileId) =>
        new()
        {
            FileId = fileId,
            Filename = $"{fileId}.pdf",
            ContentType = "application/pdf",
            UploadedByUserId = "user-1",
            ScanStatus = FileScanStatus.Clean,
            S3Key = $"sampling/{fileId}",
        };

    private static OverseasSiteModel Site(int siteId, string name, params string[] besFileIds) =>
        new()
        {
            SiteId = siteId,
            OrsId = $"00{siteId}",
            SiteName = name,
            Selected = true,
            BesEvidence = new BesEvidenceModel
            {
                BesEvidenceUploads =
                [
                    .. besFileIds.Select(id => new BesEvidenceFileModel
                    {
                        FileId = id,
                        Filename = $"{id}.pdf",
                        S3Key = $"bes/{id}",
                        ScanStatus = "Clean",
                    }),
                ],
            },
        };

    private AccreditationApplicationModel SeedQueriedOn(
        Guid workItemId,
        string[] sectionKeys,
        Action<AccreditationApplicationModel> configure
    ) =>
        SeedApplication(
            status: ApplicationStatus.Queried,
            configure: a =>
            {
                a.CaseManagementWorkItemId = workItemId;
                a.CaseManagementStatusUpdatedAt = DateTime.UtcNow.AddMinutes(-10);
                a.Query = new AccreditationApplicationQuery
                {
                    QueryNote = "clarify",
                    QueriedSectionKeys = [.. sectionKeys],
                };
                configure(a);
            }
        );

    private async Task<AccreditationApplicationModel> CloseQueryByDeterminationAsync(
        Guid workItemId,
        AccreditationApplicationModel app
    )
    {
        (
            await PushStatusAsync(
                workItemId,
                "awaiting-decision",
                "close-query-for-determination",
                DateTime.UtcNow
            )
        ).StatusCode.Should().Be(HttpStatusCode.OK);
        return (await _factory.FakePersistence.GetByIdAsync("org-123", app.Id!.Value.ToString()))!;
    }

    // Review F11: only Case Management's close action closes the query. Another awaiting-decision push landing on an
    // application still Queried here (an earlier push lost) must not put back content Case Management did receive.
    [Fact]
    public async Task StatusChangedFromCaseManagement_AwaitingDecisionByAnotherAction_DoesNotCloseTheQuery()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedOn(
            workItemId,
            ["business-plan"],
            a =>
            {
                a.BusinessPlan.NewInfrastructurePercent = 90;
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.BusinessPlan.Versions =
                [
                    new BusinessPlanSnapshot { NewInfrastructurePercent = 10, VersionedAt = SubmittedAt },
                ];
            }
        );

        (
            await PushStatusAsync(workItemId, "awaiting-decision", "submit-for-decision", DateTime.UtcNow)
        ).StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = (await _factory.FakePersistence.GetByIdAsync("org-123", app.Id!.Value.ToString()))!;
        stored.BusinessPlan.NewInfrastructurePercent.Should().Be(90);
        stored.BusinessPlan.SectionStatus.Should().Be(SectionStatus.Queried);
        stored.Query!.QueriedSectionKeys.Should().Equal("business-plan");
    }

    [Fact]
    public async Task StatusChangedFromCaseManagement_QueryClosedByDetermination_PutsTheQueriedSectionsBackAsLastSent()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedOn(
            workItemId,
            ["business-plan", "authority-to-issue", "sampling-and-inspection-plan"],
            a =>
            {
                a.BusinessPlan.NewInfrastructurePercent = 90;
                a.BusinessPlan.NewInfrastructureDetail = "unsent";
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
                a.BusinessPlan.Versions =
                [
                    new BusinessPlanSnapshot { NewInfrastructurePercent = 10, VersionedAt = SubmittedAt },
                    new BusinessPlanSnapshot
                    {
                        NewInfrastructurePercent = 60,
                        NewInfrastructureDetail = "sent on resubmit",
                        VersionedAt = ResubmittedAt,
                    },
                ];
                a.Prns.PlannedTonnageBand = PlannedTonnageBand.Over10000;
                a.Prns.Authorisers = [new PrnsAuthoriser { FullName = "Unsent", Email = "unsent@example.com" }];
                a.Prns.SectionStatus = SectionStatus.Queried;
                a.Prns.Versions =
                [
                    new PrnsSnapshot
                    {
                        PlannedTonnageBand = PlannedTonnageBand.UpTo500,
                        Authorisers = [new PrnsAuthoriser { FullName = "Sent", Email = "sent@example.com" }],
                        VersionedAt = SubmittedAt,
                    },
                ];
                a.SamplingPlan.Files = [SamplingFile("sent"), SamplingFile("unsent")];
                a.SamplingPlan.SectionStatus = SectionStatus.Queried;
                a.SamplingPlan.Versions =
                [
                    new SamplingPlanSnapshot { Files = [SamplingFile("sent")], VersionedAt = SubmittedAt },
                ];
            }
        );

        var stored = await CloseQueryByDeterminationAsync(workItemId, app);

        stored.BusinessPlan.NewInfrastructurePercent.Should().Be(60);
        stored.BusinessPlan.NewInfrastructureDetail.Should().Be("sent on resubmit");
        stored.Prns.PlannedTonnageBand.Should().Be(PlannedTonnageBand.UpTo500);
        stored.Prns.Authorisers.Select(x => x.FullName).Should().Equal("Sent");
        stored.SamplingPlan.Files.Select(f => f.FileId).Should().Equal("sent");
        stored.BusinessPlan.SectionStatus.Should().NotBe(SectionStatus.Queried);
        stored.Prns.SectionStatus.Should().NotBe(SectionStatus.Queried);
        stored.SamplingPlan.SectionStatus.Should().NotBe(SectionStatus.Queried);
    }

    [Fact]
    public async Task StatusChangedFromCaseManagement_QueryClosedByDetermination_PutsTheOverseasSitesBackAsLastSent()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var entityId = ObjectId.GenerateNewId();
        var app = SeedQueriedOn(
            workItemId,
            ["overseas-reprocessing-sites"],
            a =>
            {
                a.IsExporter = true;
                var edited = Site(1, "Unsent Name", "bes-1");
                edited.OverseasSiteEntityId = entityId;
                a.OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [edited, Site(2, "Added in the response")],
                    SectionStatus = SectionStatus.Queried,
                    Versions =
                    [
                        new OverseasSitesSnapshot { Sites = [Site(1, "Sent Name", "bes-1")], VersionedAt = SubmittedAt },
                    ],
                };
            }
        );

        var stored = await CloseQueryByDeterminationAsync(workItemId, app);

        var site = stored.OverseasSites!.Sites.Should().ContainSingle().Subject;
        site.SiteName.Should().Be("Sent Name");
        site.OverseasSiteEntityId.Should().Be(entityId);
        stored.OverseasSites.SectionStatus.Should().Be(SectionStatus.Completed);
    }

    [Fact]
    public async Task StatusChangedFromCaseManagement_QueryClosedByDetermination_PutsTheBesEvidenceBackAsLastSent()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedOn(
            workItemId,
            ["broadly-equivalent-standards"],
            a =>
            {
                a.IsExporter = true;
                a.OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [Site(1, "Site", "bes-sent", "bes-unsent")],
                    SectionStatus = SectionStatus.Completed,
                    Versions =
                    [
                        new OverseasSitesSnapshot { Sites = [Site(1, "Site", "bes-sent")], VersionedAt = SubmittedAt },
                    ],
                };
                a.BesEvidence = new AccreditationApplicationBesEvidence
                {
                    SectionStatus = SectionStatus.Queried,
                    Versions = [new BesEvidenceSnapshot { VersionedAt = SubmittedAt }],
                };
            }
        );

        var stored = await CloseQueryByDeterminationAsync(workItemId, app);

        stored
            .OverseasSites!.Sites.Single()
            .BesEvidence!.BesEvidenceUploads.Select(f => f.FileId)
            .Should()
            .Equal("bes-sent");
    }

    // BES evidence is sent as the sites' evidence, but its own snapshot holds no content: once BES evidence has been
    // resubmitted on its own, after the last copy of the sites, what was sent is not known, so it is left as it is.
    [Fact]
    public async Task StatusChangedFromCaseManagement_QueryClosedByDetermination_LeavesBesEvidenceResubmittedSinceTheLastCopyOfTheSites()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedOn(
            workItemId,
            ["broadly-equivalent-standards"],
            a =>
            {
                a.IsExporter = true;
                a.OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [Site(1, "Site", "bes-sent", "bes-later")],
                    SectionStatus = SectionStatus.Completed,
                    Versions =
                    [
                        new OverseasSitesSnapshot { Sites = [Site(1, "Site", "bes-sent")], VersionedAt = SubmittedAt },
                    ],
                };
                a.BesEvidence = new AccreditationApplicationBesEvidence
                {
                    SectionStatus = SectionStatus.Queried,
                    Versions =
                    [
                        new BesEvidenceSnapshot { VersionedAt = SubmittedAt },
                        new BesEvidenceSnapshot { VersionedAt = ResubmittedAt },
                    ],
                };
            }
        );

        var stored = await CloseQueryByDeterminationAsync(workItemId, app);

        stored
            .OverseasSites!.Sites.Single()
            .BesEvidence!.BesEvidenceUploads.Select(f => f.FileId)
            .Should()
            .Equal("bes-sent", "bes-later");
        stored.ApplicationStatus.Should().Be(ApplicationStatus.AwaitingDecision);
    }

    // RA-903: the overseas sites and BES evidence are answered as a pair, so a query naming only one of them lets the
    // operator change both. A determination's close discards the unsent changes to both and releases both statuses.
    [Fact]
    public async Task StatusChangedFromCaseManagement_QueryClosedByDetermination_OnlyBesEvidenceQueried_PutsTheOverseasSitesBackToo()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedOn(
            workItemId,
            ["broadly-equivalent-standards"],
            a =>
            {
                a.IsExporter = true;
                a.OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [Site(1, "Unsent Name", "bes-sent"), Site(2, "Added in the response", "bes-2")],
                    SectionStatus = SectionStatus.InProgress,
                    Versions =
                    [
                        new OverseasSitesSnapshot { Sites = [Site(1, "Sent Name", "bes-sent")], VersionedAt = SubmittedAt },
                    ],
                };
                a.BesEvidence = new AccreditationApplicationBesEvidence
                {
                    SectionStatus = SectionStatus.Queried,
                    Versions = [new BesEvidenceSnapshot { VersionedAt = SubmittedAt }],
                };
            }
        );

        var stored = await CloseQueryByDeterminationAsync(workItemId, app);

        var site = stored.OverseasSites!.Sites.Should().ContainSingle().Subject;
        site.SiteName.Should().Be("Sent Name");
        site.BesEvidence!.BesEvidenceUploads.Select(f => f.FileId).Should().Equal("bes-sent");
        stored.OverseasSites.SectionStatus.Should().Be(SectionStatus.Completed);
        stored.BesEvidence!.SectionStatus.Should().Be(SectionStatus.Completed);
        stored.Query!.QueriedSectionKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task StatusChangedFromCaseManagement_QueryClosedByDetermination_OnlyOverseasSitesQueried_PutsTheBesEvidenceBackToo()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedOn(
            workItemId,
            ["overseas-reprocessing-sites"],
            a =>
            {
                a.IsExporter = true;
                a.OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [Site(1, "Site", "bes-sent", "bes-unsent")],
                    SectionStatus = SectionStatus.Queried,
                    Versions =
                    [
                        new OverseasSitesSnapshot { Sites = [Site(1, "Site", "bes-sent")], VersionedAt = SubmittedAt },
                    ],
                };
                a.BesEvidence = new AccreditationApplicationBesEvidence
                {
                    SectionStatus = SectionStatus.InProgress,
                    Versions = [new BesEvidenceSnapshot { VersionedAt = SubmittedAt }],
                };
            }
        );

        var stored = await CloseQueryByDeterminationAsync(workItemId, app);

        stored
            .OverseasSites!.Sites.Single()
            .BesEvidence!.BesEvidenceUploads.Select(f => f.FileId)
            .Should()
            .Equal("bes-sent");
        stored.OverseasSites.SectionStatus.Should().Be(SectionStatus.Completed);
        stored.BesEvidence!.SectionStatus.Should().Be(SectionStatus.Completed);
    }

    [Fact]
    public async Task StatusChangedFromCaseManagement_QueryClosedByDetermination_BothOfThePairQueried_PutsBothBack()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedOn(
            workItemId,
            ["overseas-reprocessing-sites", "broadly-equivalent-standards"],
            a =>
            {
                a.IsExporter = true;
                a.OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [Site(1, "Unsent Name", "bes-sent", "bes-unsent")],
                    SectionStatus = SectionStatus.Queried,
                    Versions =
                    [
                        new OverseasSitesSnapshot { Sites = [Site(1, "Sent Name", "bes-sent")], VersionedAt = SubmittedAt },
                    ],
                };
                a.BesEvidence = new AccreditationApplicationBesEvidence
                {
                    SectionStatus = SectionStatus.Queried,
                    Versions = [new BesEvidenceSnapshot { VersionedAt = SubmittedAt }],
                };
            }
        );

        var stored = await CloseQueryByDeterminationAsync(workItemId, app);

        var site = stored.OverseasSites!.Sites.Should().ContainSingle().Subject;
        site.SiteName.Should().Be("Sent Name");
        site.BesEvidence!.BesEvidenceUploads.Select(f => f.FileId).Should().Equal("bes-sent");
        stored.OverseasSites.SectionStatus.Should().Be(SectionStatus.Completed);
        stored.BesEvidence!.SectionStatus.Should().Be(SectionStatus.Completed);
    }

    // A resubmit sends and copies both of the pair together, so a later query's close puts both back as that
    // resubmit sent them.
    [Fact]
    public async Task StatusChangedFromCaseManagement_QueryClosedByDeterminationAfterAPairResubmit_PutsBothBackAsResubmitted()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedOn(
            workItemId,
            ["broadly-equivalent-standards"],
            a =>
            {
                a.IsExporter = true;
                a.OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [Site(1, "Sent on resubmit", "bes-resubmitted")],
                    SectionStatus = SectionStatus.InProgress,
                    Versions =
                    [
                        new OverseasSitesSnapshot
                        {
                            Sites = [Site(1, "Sent at submit", "bes-submitted")],
                            VersionedAt = SubmittedAt,
                        },
                    ],
                };
                a.BesEvidence = new AccreditationApplicationBesEvidence
                {
                    SectionStatus = SectionStatus.Queried,
                    Versions = [new BesEvidenceSnapshot { VersionedAt = SubmittedAt }],
                };
            }
        );
        _factory
            .MockCaseWorkingAdapter.ResumeFromQueryAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(ResumeFromQueryResult.Resumed));
        (
            await _client.PostAsJsonAsync(
                $"/api/v1/accreditation-applications/org-123/{app.Id!.Value}/resubmit",
                new ResubmitRequest { FullName = "Jane", Email = "jane@example.com", Role = "Manager" },
                cancellationToken: TestContext.Current.CancellationToken
            )
        ).StatusCode.Should().Be(HttpStatusCode.OK);

        // Queried again on the BES evidence only, and the operator changes the sites without sending them.
        var requeried = (await _factory.FakePersistence.GetByIdAsync("org-123", app.Id!.Value.ToString()))!;
        requeried.ApplicationStatus = ApplicationStatus.Queried;
        requeried.CaseManagementStatusUpdatedAt = DateTime.UtcNow.AddMinutes(-1);
        requeried.Query!.QueriedSectionKeys = ["broadly-equivalent-standards"];
        requeried.BesEvidence!.SectionStatus = SectionStatus.Queried;
        requeried.OverseasSites!.SectionStatus = SectionStatus.InProgress;
        requeried.OverseasSites.Sites = [Site(1, "Unsent Name", "bes-unsent")];
        await _factory.FakePersistence.UpsertAsync(requeried);

        var stored = await CloseQueryByDeterminationAsync(workItemId, app);

        var site = stored.OverseasSites!.Sites.Should().ContainSingle().Subject;
        site.SiteName.Should().Be("Sent on resubmit");
        site.BesEvidence!.BesEvidenceUploads.Select(f => f.FileId).Should().Equal("bes-resubmitted");
        stored.OverseasSites.SectionStatus.Should().Be(SectionStatus.Completed);
        stored.BesEvidence!.SectionStatus.Should().Be(SectionStatus.Completed);
    }

    // An application with no copy of what it sent (submitted before snapshots were kept) is left as it is.
    [Fact]
    public async Task StatusChangedFromCaseManagement_QueryClosedByDetermination_LeavesASectionWithNoCopyOfWhatWasSent()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedOn(
            workItemId,
            ["business-plan"],
            a =>
            {
                a.BusinessPlan.NewInfrastructurePercent = 90;
                a.BusinessPlan.SectionStatus = SectionStatus.Queried;
            }
        );

        var stored = await CloseQueryByDeterminationAsync(workItemId, app);

        stored.BusinessPlan.NewInfrastructurePercent.Should().Be(90);
        stored.ApplicationStatus.Should().Be(ApplicationStatus.AwaitingDecision);
    }

    // RA-884: duly made whilst queried is pushed as a queried -> queried self-loop. An application records nothing
    // from a duly-made push but its status, so it stays Queried with its query open.
    [Fact]
    public async Task StatusChangedFromCaseManagement_DulyMakeWhilstQueried_KeepsTheApplicationQueried()
    {
        Reset();
        var workItemId = Guid.NewGuid();
        var app = SeedQueriedApplication(workItemId);

        var response = await PushStatusAsync(workItemId, "queried", "duly-make-during-query", DateTime.UtcNow);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await _factory.FakePersistence.GetByIdAsync("org-123", app.Id!.Value.ToString());
        stored!.ApplicationStatus.Should().Be(ApplicationStatus.Queried);
        stored.Query!.QueriedSectionKeys.Should().Equal("business-plan");
        stored.BusinessPlan.SectionStatus.Should().Be(SectionStatus.Queried);
    }
}
