using System.Diagnostics.Metrics;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: the alignment as a whole: checked, written to legacy and the model in one transaction with Case Management
// last, kept by request id, and either all of it or none of it.
public sealed class OrsIdAlignmentServiceTests : IDisposable
{
    private const string Number = "R27ER5000270036PL";
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000002";
    private static readonly Guid WorkItem2026 = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a26");
    private static readonly Guid WorkItem2027 = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a27");
    private static readonly OrsIdAlignmentUser Alice = new("alice-1", "Alice Example");

    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _factory;
    private readonly AccreditationApplicationPersistence _applications;
    private readonly ApplicationGroupStores _stores;
    private readonly ICaseWorkingApiAdapter _caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
    private readonly TestClock _clock = new(new DateTime(2026, 12, 11, 3, 0, 0, DateTimeKind.Utc));

    public OrsIdAlignmentServiceTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ors_id_service");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _applications = new AccreditationApplicationPersistence(_factory, NullLoggerFactory.Instance);
        var logs = NullLoggerFactory.Instance;
        _stores = new ApplicationGroupStores(
            new OrganisationPersistence(_factory, logs),
            new RegistrationPersistence(_factory, logs, _clock),
            new OverseasSitePersistence(_factory, logs, _clock),
            new ApplicationVersionPersistence(_factory, logs, _clock),
            new AccreditationPersistence(_factory, logs, _clock),
            new MigrationConflictPersistence(_factory, logs),
            new InterimSiteRenumberingPersistence(_factory, logs)
        );
        StubCaseManagement();
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Configured once, in the constructor: stubbing the substitute again would call this with a null argument.
    private bool _caseManagementApplies = true;
    private Guid[] _caseManagementUpdatesAnyway = [];

    private void CaseManagementAnswers(bool applied, params Guid[] updated)
    {
        _caseManagementApplies = applied;
        _caseManagementUpdatesAnyway = updated;
    }

    private void StubCaseManagement() =>
        _caseWorking
            .CorrectOrsIdsAsync(default!, default!, default, default)
            .ReturnsForAnyArgs(call =>
                _caseManagementApplies
                    ? new CaseManagementOrsIdResult(true, [.. call.Arg<CaseManagementOrsIdCorrection>().WorkItems.Select(w => w.WorkItemId)], null)
                    : new CaseManagementOrsIdResult(false, _caseManagementUpdatesAnyway, "Case Management answered 409.")
            );

    // Runs the work in the real unit of work, then fails, as the commit does when it throws after the work returned:
    // the unit of work rolls everything back and answers 500.
    private sealed class CommitFailsUnitOfWork(IDualWriteUnitOfWork inner) : IDualWriteUnitOfWork
    {
        public Task<IResult> RunAsync(
            string operation,
            string applicationId,
            Func<IClientSessionHandle?, CancellationToken, Task<IResult>> work,
            CancellationToken cancellationToken = default
        ) =>
            inner.RunAsync(
                operation,
                applicationId,
                async (session, token) =>
                {
                    await work(session, token);
                    throw new InvalidOperationException("The commit failed.");
                },
                cancellationToken
            );
    }

    private DualWriteUnitOfWork DualWrites() =>
        new(
            _factory,
            new ApplicationGroupMigrator(_applications, _stores, _clock),
            new ApplicationModelSync(_applications, _stores, _clock, NullLogger<ApplicationModelSync>.Instance),
            new DualWriteMetrics(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()),
            NullLogger<DualWriteUnitOfWork>.Instance
        );

    private OrsIdAlignmentService Service(
        bool dualWrite = true,
        bool legacyWrites = true,
        bool commitFails = false,
        IChangeRequestPersistence? changeRequests = null
    )
    {
        IDualWriteUnitOfWork unitOfWork = dualWrite ? DualWrites() : new LegacyOnlyUnitOfWork();
        if (commitFails)
        {
            unitOfWork = new CommitFailsUnitOfWork(unitOfWork);
        }
        return new OrsIdAlignmentService(
            new OrsIdRegistrationReader(
                _applications,
                changeRequests,
                new RegistrationVersionStore(() => _stores.Registrations, _factory, _clock),
                new OverseasSiteVersionStore(() => _stores.OverseasSites, _factory, _clock)
            ),
            unitOfWork,
            new OrsIdAlignmentWriters(
                _applications,
                changeRequests,
                new OrsIdModelWriter(_stores),
                new OrsIdAlignmentRecordStore(_factory, NullLoggerFactory.Instance)
            ),
            _caseWorking,
            Options.Create(new DomainModelConfig { DualWrite = dualWrite, LegacyWrites = legacyWrites }),
            _clock,
            NullLogger<OrsIdAlignmentService>.Instance
        );
    }

    private static OverseasSiteModel Site(int siteId, string orsId) =>
        new() { SiteId = siteId, OrsId = orsId, SiteName = $"Site {orsId}", Country = "France" };

    private async Task SeedAsync(string? registrationId = ReExRegistrationId)
    {
        foreach (var (year, workItem) in new[] { (2026, WorkItem2026), (2027, WorkItem2027) })
        {
            await SeedApplicationAsync(year, ApplicationStatus.Approved, $"AP{year}", workItem, registrationId, Site(7, "007"), Site(2, "002"));
        }
    }

    private async Task SeedApplicationAsync(
        int year,
        ApplicationStatus status,
        string reference,
        Guid workItem,
        string? registrationId,
        params OverseasSiteModel[] sites
    ) =>
        (await _applications.CreateAsync(
            new AccreditationApplicationModel
            {
                OrganisationId = "6512a0f0c0ffee0000000001",
                RegistrationId = registrationId,
                OrgId = 999999,
                OrganisationName = "Test Exporter Ltd",
                Nation = Nation.England,
                Year = year,
                MaterialType = MaterialType.Plastic,
                ApplicationStatus = status,
                ApplicationReference = reference,
                RegistrationReference = Number,
                CaseManagementWorkItemId = workItem,
                OverseasSites = new AccreditationApplicationOverseasSites { Sites = [.. sites] },
            }
        )).Should().NotBeNull();

    private static OrsIdAlignmentRequest Request(string requestId, params (string From, string? To)[] pairs) =>
        new(requestId, [.. pairs.Select(p => new OrsIdPair(p.From, p.To))], "Admin data correction");

    private static string NewRequestId() => Guid.NewGuid().ToString();

    private async Task<List<string?>> LegacyOrsIdsAsync() =>
        [.. (await _applications.GetByRegistrationReferenceAsync(Number, null, Ct)).SelectMany(a => a.OverseasSites!.Sites).Select(s => s.OrsId)];

    private async Task<List<string?>> ModelOrsIdsAsync() =>
        [.. (await _stores.OverseasSites.Versions.FindAllCurrentAsync(Builders<OverseasSiteEntity>.Filter.Empty, cancellationToken: Ct)).Select(o => o.OrsId).Order()];

    private static async Task<(int Status, JsonElement Body)> ExecuteAsync(IResult result)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider() };
        var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        body.Position = 0;
        var json = body.Length == 0 ? default : await JsonSerializer.DeserializeAsync<JsonElement>(body);
        return (context.Response.StatusCode, json);
    }

    private async Task<(int Status, JsonElement Body)> AlignAsync(OrsIdAlignmentRequest request, bool dryRun = false, OrsIdAlignmentService? service = null) =>
        await ExecuteAsync(await (service ?? Service()).AlignAsync(Number, request, Alice, dryRun, Ct));

    private static IEnumerable<string?> ErrorCodes(JsonElement body) =>
        body.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("code").GetString());

    [Fact]
    public async Task AlignAsync_CorrectsLegacyTheModelAndCaseManagement_AndSaysWhatChanged()
    {
        await SeedAsync();

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", "003")));

        status.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("changed").GetBoolean().Should().BeTrue();
        body.GetProperty("dryRun").GetBoolean().Should().BeFalse();
        var pair = body.GetProperty("pairs").EnumerateArray().Single();
        pair.GetProperty("to").GetString().Should().Be("003");
        pair.GetProperty("outcome").GetString().Should().Be("corrected");
        pair.GetProperty("years").EnumerateArray().Select(y => y.GetInt32()).Should().Equal(2026, 2027);
        (await LegacyOrsIdsAsync()).Should().Equal("003", "002", "003", "002");
        (await ModelOrsIdsAsync()).Should().Equal("002", "003");
        await _caseWorking.Received(1).CorrectOrsIdsAsync(
            Arg.Is<CaseManagementOrsIdCorrection>(c =>
                c.Reason == "Admin data correction"
                && c.Source == "Re/Ex admin"
                && c.WorkItems.Select(w => w.WorkItemId).SequenceEqual(new[] { WorkItem2026, WorkItem2027 })
                && c.WorkItems.All(w => w.Sites.Single() == new CaseManagementOrsIdSite("7", "007", "003"))
            ),
            "alice-1",
            "Alice Example",
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task AlignAsync_DryRun_SaysWhatWouldChange_AndChangesNothing()
    {
        await SeedAsync();

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", null)), dryRun: true);

        status.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        body.GetProperty("pairs").EnumerateArray().Single().GetProperty("to").GetString().Should().Be("003");
        (await LegacyOrsIdsAsync()).Should().Equal("007", "002", "007", "002");
        await _caseWorking.DidNotReceiveWithAnyArgs().CorrectOrsIdsAsync(default!, default!, default, Ct);
    }

    [Fact]
    public async Task AlignAsync_SameRequestAgain_ChangesNothing_AndReturnsTheOriginalResult()
    {
        await SeedAsync();
        var request = Request(NewRequestId(), ("007", "003"));
        await AlignAsync(request);
        _caseWorking.ClearReceivedCalls();

        var (status, body) = await AlignAsync(request);

        status.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("changed").GetBoolean().Should().BeFalse();
        body.GetProperty("pairs").EnumerateArray().Single().GetProperty("to").GetString().Should().Be("003");
        await _caseWorking.DidNotReceiveWithAnyArgs().CorrectOrsIdsAsync(default!, default!, default, Ct);
    }

    [Fact]
    public async Task AlignAsync_SameRequestIdWithADifferentBody_IsRefused()
    {
        await SeedAsync();
        var requestId = NewRequestId();
        await AlignAsync(Request(requestId, ("007", "003")));

        var (status, body) = await AlignAsync(Request(requestId, ("002", "004")));

        status.Should().Be(StatusCodes.Status422UnprocessableEntity);
        ErrorCodes(body).Should().Equal("request_id_reused");
    }

    [Fact]
    public async Task AlignAsync_CaseManagementRefuses_ChangesNothing_AndPutsBackEveryWorkItemItWasSent()
    {
        await SeedAsync();
        CaseManagementAnswers(applied: false, updated: WorkItem2026);

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", "003")));

        status.Should().Be(StatusCodes.Status502BadGateway);
        ErrorCodes(body).Should().Equal("case_management_update_failed");
        (await LegacyOrsIdsAsync()).Should().Equal("007", "002", "007", "002");
        (await ModelOrsIdsAsync()).Should().NotContain("003");
        await _caseWorking.Received(1).CorrectOrsIdsAsync(
            Arg.Is<CaseManagementOrsIdCorrection>(c =>
                c.WorkItems.Select(w => w.WorkItemId).SequenceEqual(new[] { WorkItem2026, WorkItem2027 })
                && c.WorkItems.All(w => w.Sites.Single() == new CaseManagementOrsIdSite("7", "003", "007"))
            ),
            "alice-1",
            "Alice Example",
            Arg.Any<CancellationToken>()
        );
    }

    // RA-867 review: Case Management may have applied its part even when its answer is lost (a timeout), so a
    // refusal puts back every work item it was sent. A site already as it was is left unchanged there.
    [Fact]
    public async Task AlignAsync_CaseManagementTimesOut_PutsBackEveryWorkItemItWasSent()
    {
        await SeedAsync();
        CaseManagementAnswers(applied: false);

        var (status, _) = await AlignAsync(Request(NewRequestId(), ("007", "003")));

        status.Should().Be(StatusCodes.Status502BadGateway);
        await _caseWorking.Received(1).CorrectOrsIdsAsync(
            Arg.Is<CaseManagementOrsIdCorrection>(c => c.WorkItems.Count == 2 && c.WorkItems.All(w => w.Sites.Single().ToOrsId == "007")),
            "alice-1",
            "Alice Example",
            // Put back with a token that cannot be cancelled, whatever the caller's said.
            Arg.Is<CancellationToken>(token => !token.CanBeCanceled)
        );
    }

    // RA-867 review: if the caller gives up after Case Management applied its part, the transaction rolls back and
    // Case Management is put back, whatever the caller's token says.
    [Fact]
    public async Task AlignAsync_CancelledAfterCaseManagementApplied_PutsCaseManagementBack()
    {
        await SeedAsync();
        using var cancel = new CancellationTokenSource();
        _caseWorking
            .When(c =>
                c.CorrectOrsIdsAsync(
                    Arg.Is<CaseManagementOrsIdCorrection>(x => x.WorkItems.All(w => w.Sites.Single().ToOrsId == "003")),
                    Arg.Any<string>(),
                    Arg.Any<string?>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(_ => cancel.Cancel());

        var align = () => Service().AlignAsync(Number, Request(NewRequestId(), ("007", "003")), Alice, false, cancel.Token);

        await align.Should().ThrowAsync<OperationCanceledException>();
        (await LegacyOrsIdsAsync()).Should().Equal("007", "002", "007", "002");
        await _caseWorking.Received(1).CorrectOrsIdsAsync(
            Arg.Is<CaseManagementOrsIdCorrection>(c => c.WorkItems.Count == 2 && c.WorkItems.All(w => w.Sites.Single().ToOrsId == "007")),
            "alice-1",
            "Alice Example",
            // Put back with a token that cannot be cancelled, whatever the caller's said.
            Arg.Is<CancellationToken>(token => !token.CanBeCanceled)
        );
    }

    // RA-867 review: a request id already applied for one registration is not an answer for another.
    [Fact]
    public async Task AlignAsync_SameRequestForAnotherRegistration_IsRefused()
    {
        await SeedAsync();
        var request = Request(NewRequestId(), ("007", "003"));
        await AlignAsync(request);

        var (status, body) = await ExecuteAsync(await Service().AlignAsync("R27ER9999999999PL", request, Alice, false, Ct));

        status.Should().Be(StatusCodes.Status422UnprocessableEntity);
        ErrorCodes(body).Should().Equal("request_id_reused");
    }

    private static readonly Guid EndedWorkItem = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a28");

    private Task SeedEndedApplicationAsync(int year, ApplicationStatus status, params OverseasSiteModel[] sites) =>
        SeedApplicationAsync(year, status, $"AP{year}-ended", EndedWorkItem, ReExRegistrationId, sites);

    private Task SeedLive2027Async(params OverseasSiteModel[] sites) =>
        SeedApplicationAsync(2027, ApplicationStatus.Approved, "AP2027", WorkItem2027, ReExRegistrationId, sites);

    [Theory]
    [InlineData(ApplicationStatus.Withdrawn, "Site 007")]
    [InlineData(ApplicationStatus.Withdrawn, "Another site")]
    [InlineData(ApplicationStatus.Rejected, "Site 007")]
    [InlineData(ApplicationStatus.Rejected, "Another site")]
    public async Task AlignAsync_CorrectsTheLiveApplication_WhateverAnEndedOneOfTheYearHoldsUnderTheId(
        ApplicationStatus ended,
        string siteOnEnded
    )
    {
        var onEnded = Site(7, "007");
        onEnded.SiteName = siteOnEnded;
        await SeedEndedApplicationAsync(2027, ended, onEnded);
        await SeedLive2027Async(Site(9, "007"));
        var request = Request(NewRequestId(), ("007", "012"));

        var (dryRunStatus, _) = await AlignAsync(request, dryRun: true);
        var (status, body) = await AlignAsync(request);

        dryRunStatus.Should().Be(StatusCodes.Status200OK);
        status.Should().Be(StatusCodes.Status200OK);
        var pair = body.GetProperty("pairs").EnumerateArray().Single();
        pair.GetProperty("siteName").GetString().Should().Be("Site 007");
        pair.GetProperty("years").EnumerateArray().Select(y => y.GetInt32()).Should().Equal(2027);
        body.GetProperty("warnings").GetArrayLength().Should().Be(0);
        body.GetProperty("applications").EnumerateArray().Select(a => a.GetProperty("applicationReference").GetString()).Should().Equal("AP2027");
        (await ModelOrsIdsAsync()).Should().Equal("012");
        CaseManagementCalls().Should().ContainSingle().Which.WorkItems.Should().BeEquivalentTo(
            [new CaseManagementOrsIdWorkItem(WorkItem2027, [new CaseManagementOrsIdSite("9", "007", "012")])]
        );
    }

    // The model holds one ORS per ID for the registration, and the sync creates one for an ID it does not find.
    [Fact]
    public async Task AlignAsync_KeepsAnEndedApplicationsCopyInStepWithTheModel_SoItsSyncCreatesNoOrs()
    {
        await SeedApplicationAsync(2026, ApplicationStatus.Approved, "AP2026", WorkItem2026, ReExRegistrationId, Site(7, "007"));
        await SeedEndedApplicationAsync(2027, ApplicationStatus.Withdrawn, Site(7, "007"));

        var (status, _) = await AlignAsync(Request(NewRequestId(), ("007", "012")));

        status.Should().Be(StatusCodes.Status200OK);
        (await LegacyOrsIdsAsync()).Should().Equal("012", "012");
        var ended = (await _applications.GetByRegistrationReferenceAsync(Number, null, Ct)).Single(a => a.Year == 2027);
        await DualWrites().RunAsync("AnyWrite", ended.Id.ToString()!, (_, _) => Task.FromResult(Results.Ok()), Ct);
        (await ModelOrsIdsAsync()).Should().Equal("012");
    }

    // The model is migrated and synced from one application, and reaches the others by the registration id it holds.
    [Fact]
    public async Task AlignAsync_CorrectsTheModel_WhenTheLatestApplicationIsWithdrawnAndHoldsNoRegistrationId()
    {
        await SeedApplicationAsync(2026, ApplicationStatus.Approved, "AP2026", WorkItem2026, ReExRegistrationId, Site(7, "007"));
        await SeedApplicationAsync(2027, ApplicationStatus.Withdrawn, "AP2027-ended", EndedWorkItem, null, Site(7, "007"));

        var (status, _) = await AlignAsync(Request(NewRequestId(), ("007", "012")));

        status.Should().Be(StatusCodes.Status200OK);
        (await LegacyOrsIdsAsync()).Should().Equal("012", "012");
        (await ModelOrsIdsAsync()).Should().Equal("012");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlignAsync_FindsNoOrs_WhenEveryApplicationHasEnded(bool dryRun)
    {
        await SeedEndedApplicationAsync(2027, ApplicationStatus.Withdrawn, Site(7, "007"));

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", "012")), dryRun);

        status.Should().Be(StatusCodes.Status409Conflict);
        ErrorCodes(body).Should().Equal("stale_ors_id");
        (await LegacyOrsIdsAsync()).Should().Equal("007");
        CaseManagementCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlignAsync_RefusesAnIdOnTwoLiveApplicationsOfOneYear(bool dryRun)
    {
        await SeedLive2027Async(Site(7, "007"));
        await SeedApplicationAsync(2027, ApplicationStatus.Submitted, "AP2027-second", WorkItem2026, ReExRegistrationId, Site(7, "007"));

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", "012")), dryRun);

        status.Should().Be(StatusCodes.Status409Conflict);
        ErrorCodes(body).Should().Equal("ambiguous_ors_id");
        (await LegacyOrsIdsAsync()).Should().Equal("007", "007");
        CaseManagementCalls().Should().BeEmpty();
    }

    // RA-867 review: Case Management only ever received an application's selected sites, so a deselected site's
    // correction is not sent to that application's work item. Legacy is still corrected.
    [Fact]
    public async Task AlignAsync_SendsCaseManagementOnlyTheSitesEachApplicationSelected()
    {
        await SeedAsync();
        var y2027 = (await _applications.GetByRegistrationReferenceAsync(Number, null, Ct)).Single(a => a.Year == 2027);
        await _applications.UpdateFieldsAsync(
            y2027.Id!.Value,
            null,
            Builders<AccreditationApplicationModel>.Update.Set("overseasSites.sites.0.selected", false),
            cancellationToken: Ct
        );

        var (status, _) = await AlignAsync(Request(NewRequestId(), ("007", "003")));

        status.Should().Be(StatusCodes.Status200OK);
        (await LegacyOrsIdsAsync()).Should().Equal("003", "002", "003", "002");
        await _caseWorking.Received(1).CorrectOrsIdsAsync(
            Arg.Is<CaseManagementOrsIdCorrection>(c => c.WorkItems.Single().WorkItemId == WorkItem2026),
            "alice-1",
            "Alice Example",
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task AlignAsync_RefusesARequestTheCheckerRejects_WithEveryProblem()
    {
        await SeedAsync();

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("009", "003"), ("007", "002")));

        status.Should().Be(StatusCodes.Status409Conflict);
        ErrorCodes(body).Should().BeEquivalentTo(["stale_ors_id"]);
        (await LegacyOrsIdsAsync()).Should().Equal("007", "002", "007", "002");
    }

    [Fact]
    public async Task AlignAsync_IsNotFound_ForANumberNoApplicationHolds()
    {
        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", "003")));

        status.Should().Be(StatusCodes.Status404NotFound);
        ErrorCodes(body).Should().Equal("registration_not_found");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AlignAsync_IsUnavailable_UnlessDualWriteAndLegacyWritesAreOn(bool dualWrite, bool legacyWrites)
    {
        await SeedAsync();

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", "003")), service: Service(dualWrite, legacyWrites));

        status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        ErrorCodes(body).Should().Equal("alignment_unavailable");
        (await LegacyOrsIdsAsync()).Should().Equal("007", "002", "007", "002");
    }

    [Theory]
    [InlineData("not-a-guid", "Admin data correction", "invalid_request_id")]
    [InlineData("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01", " ", "reason_required")]
    public async Task AlignAsync_RefusesAMalformedRequest(string requestId, string reason, string code)
    {
        var (status, body) = await AlignAsync(new OrsIdAlignmentRequest(requestId, [new OrsIdPair("007", "003")], reason));

        status.Should().Be(StatusCodes.Status400BadRequest);
        ErrorCodes(body).Should().Equal(code);
    }

    [Fact]
    public async Task AlignAsync_CommitFailsAfterCaseManagementApplied_PutsCaseManagementBack()
    {
        await SeedAsync();

        var (status, _) = await AlignAsync(
            Request(NewRequestId(), ("007", "003")),
            service: Service(commitFails: true)
        );

        status.Should().Be(StatusCodes.Status500InternalServerError);
        await _caseWorking.Received(1).CorrectOrsIdsAsync(
            Arg.Is<CaseManagementOrsIdCorrection>(c =>
                c.WorkItems.Count == 2 && c.WorkItems.All(w => w.Sites.Single() == new CaseManagementOrsIdSite("7", "003", "007"))
            ),
            "alice-1",
            "Alice Example",
            Arg.Any<CancellationToken>()
        );
    }

    // Every correction sent to Case Management so far, in order.
    private List<CaseManagementOrsIdCorrection> CaseManagementCalls() =>
        [
            .. _caseWorking
                .ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(ICaseWorkingApiAdapter.CorrectOrsIdsAsync))
                .Select(c => (CaseManagementOrsIdCorrection)c.GetArguments()[0]!),
        ];

    // RA-867 review: each call carries its own id, prefixed with the alignment's, and a put-back names the call it
    // undoes, so Case Management can refuse a slow original afterwards.
    [Fact]
    public async Task AlignAsync_GivesEachCaseManagementCallItsOwnId_AndAPutBackNamesTheCallItUndoes()
    {
        await SeedAsync();
        CaseManagementAnswers(applied: false);
        var requestId = NewRequestId();

        await AlignAsync(Request(requestId, ("007", "003")));

        var calls = CaseManagementCalls();
        calls.Should().HaveCount(2);
        calls[0].RequestId.Should().StartWith(requestId + ".").And.HaveLength(requestId.Length + 33);
        calls[0].ReversalOf.Should().BeNull();
        calls[1].ReversalOf.Should().Be(calls[0].RequestId);
        calls[1].RequestId.Should().NotBe(calls[0].RequestId).And.StartWith(requestId + ".");
        calls.Should().OnlyContain(c => c.RequestId!.Length <= 100);
    }

    // RA-867 review (Chris): Case Management is unreachable, so the put-back marks the call as reversed on every work
    // item; Re/Ex then resends the same request, as the 502 tells it to. The resend must be a call Case Management has
    // not marked, or it would answer "unchanged" and Reg-Accred would commit IDs Case Management never took.
    [Fact]
    public async Task AlignAsync_AResendAfterAPutBack_IsANewCallThatCaseManagementApplies()
    {
        await SeedAsync();
        CaseManagementAnswers(applied: false);
        var requestId = NewRequestId();
        var (firstStatus, _) = await AlignAsync(Request(requestId, ("007", "003")));
        CaseManagementAnswers(applied: true);

        var (resendStatus, body) = await AlignAsync(Request(requestId, ("007", "003")));

        firstStatus.Should().Be(StatusCodes.Status502BadGateway);
        resendStatus.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("changed").GetBoolean().Should().BeTrue();
        var calls = CaseManagementCalls();
        var markedReversed = calls.Where(c => c.ReversalOf is not null).Select(c => c.ReversalOf).ToHashSet();
        var resend = calls[^1];
        resend.ReversalOf.Should().BeNull();
        resend.RequestId.Should().StartWith(requestId + ".");
        markedReversed.Should().NotContain(resend.RequestId);
        (await LegacyOrsIdsAsync()).Should().Equal("003", "002", "003", "002");
    }

    // RA-867 review: the dry run runs the domain model's checks too, so it answers as the real run does.
    [Fact]
    public async Task AlignAsync_DryRun_RefusesAnIdTheModelHoldsThatLegacyDoesNot_AsTheRealRunDoes()
    {
        await SeedAsync();
        await AlignAsync(Request(NewRequestId(), ("007", "006")));
        var registration = (await _stores.Registrations.Versions.FindCurrentAsync(
            Builders<RegistrationEntity>.Filter.Eq(r => r.ReExRegistrationId, ReExRegistrationId),
            cancellationToken: Ct
        ))!;
        await _stores.OverseasSites.Versions.InsertAsync(
            new OverseasSiteEntity { RegistrationId = registration.EntityId, OrsId = "005", Status = OverseasSiteStatus.Proposed },
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );
        var request = Request(NewRequestId(), ("006", "005"));

        var (dryStatus, dryBody) = await AlignAsync(request, dryRun: true);
        var (realStatus, realBody) = await AlignAsync(request);

        dryStatus.Should().Be(StatusCodes.Status409Conflict);
        ErrorCodes(dryBody).Should().Equal("ors_id_taken");
        realStatus.Should().Be(dryStatus);
        ErrorCodes(realBody).Should().Equal(ErrorCodes(dryBody));
    }

    [Fact]
    public async Task AlignAsync_DryRun_PassesARegistrationTheModelDoesNotHoldYet()
    {
        await SeedAsync();

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", "003")), dryRun: true);

        status.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("dryRun").GetBoolean().Should().BeTrue();
    }

    // RA-867 review: with the model on, applications with no Re/Ex registration id cannot be matched to it, so the
    // alignment is refused rather than changing legacy and Case Management alone.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlignAsync_RefusesAnApplicationGroupWithNoReExRegistrationId(bool dryRun)
    {
        await SeedAsync(registrationId: null);

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", "003")), dryRun);

        status.Should().Be(StatusCodes.Status409Conflict);
        ErrorCodes(body).Should().Equal("registration_id_missing");
        (await LegacyOrsIdsAsync()).Should().Equal("007", "002", "007", "002");
        await _caseWorking.DidNotReceiveWithAnyArgs().CorrectOrsIdsAsync(default!, default!, default, Ct);
    }

    // RA-867 review: a granted new ORS's change-request item is rewritten in Reg-Accred, so Case Management's copy is
    // corrected too; a new ORS still in flight is neither.
    [Fact]
    public async Task AlignAsync_CorrectsTheCaseManagementWorkItemOfAGrantedNewOrs_ButNotOneStillInFlight()
    {
        await SeedAsync();
        var grantedItem = Guid.NewGuid();
        var inFlightItem = Guid.NewGuid();
        var changeRequest = new AccreditationChangeRequest
        {
            OrganisationId = "6512a0f0c0ffee0000000001",
            RegistrationId = ReExRegistrationId,
            MaterialType = MaterialType.Plastic,
            Year = 2027,
            Sites =
            [
                new ChangeRequestSite
                {
                    ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
                    SiteId = 90,
                    SiteName = "Granted",
                    OrsId = "007",
                    Status = ChangeItemStatus.Approved,
                    CaseManagementWorkItemId = grantedItem,
                },
                new ChangeRequestSite
                {
                    ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
                    SiteId = 91,
                    SiteName = "In flight",
                    OrsId = "012",
                    Status = ChangeItemStatus.Submitted,
                    CaseManagementWorkItemId = inFlightItem,
                },
            ],
        };
        var requests = Substitute.For<IChangeRequestPersistence>();
        requests.ListForRegistrationAsync("6512a0f0c0ffee0000000001", ReExRegistrationId, MaterialType.Plastic, Arg.Any<CancellationToken>())
            .Returns([changeRequest]);
        requests.UpdateAsync(default!, Ct, default).ReturnsForAnyArgs(true);

        var (status, _) = await AlignAsync(Request(NewRequestId(), ("007", "003")), service: Service(changeRequests: requests));

        status.Should().Be(StatusCodes.Status200OK);
        await _caseWorking.Received(1).CorrectOrsIdsAsync(
            Arg.Is<CaseManagementOrsIdCorrection>(c =>
                c.WorkItems.Any(w => w.WorkItemId == grantedItem && w.Sites.Single() == new CaseManagementOrsIdSite("90", "007", "003"))
                && c.WorkItems.All(w => w.WorkItemId != inFlightItem)
            ),
            "alice-1",
            "Alice Example",
            Arg.Any<CancellationToken>()
        );
    }

    // RA-867 review: a work item listed twice has its sites merged, not the second listing dropped.
    [Fact]
    public async Task AlignAsync_MergesTheSitesOfAWorkItemListedTwice()
    {
        await SeedAsync();
        var shared = Guid.NewGuid();
        ChangeRequestSite Update(int siteId, string orsId) =>
            new()
            {
                ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
                SiteId = siteId,
                SiteName = $"Site {orsId}",
                OrsId = orsId,
                Status = ChangeItemStatus.Approved,
                CaseManagementWorkItemId = shared,
            };
        var changeRequest = new AccreditationChangeRequest
        {
            OrganisationId = "6512a0f0c0ffee0000000001",
            RegistrationId = ReExRegistrationId,
            MaterialType = MaterialType.Plastic,
            Year = 2027,
            Sites = [Update(7, "007"), Update(2, "002")],
        };
        var requests = Substitute.For<IChangeRequestPersistence>();
        requests.ListForRegistrationAsync("6512a0f0c0ffee0000000001", ReExRegistrationId, MaterialType.Plastic, Arg.Any<CancellationToken>())
            .Returns([changeRequest]);
        requests.UpdateAsync(default!, Ct, default).ReturnsForAnyArgs(true);

        var (status, _) = await AlignAsync(
            Request(NewRequestId(), ("007", "003"), ("002", "004")),
            service: Service(changeRequests: requests)
        );

        status.Should().Be(StatusCodes.Status200OK);
        var sent = CaseManagementCalls().Single().WorkItems.Where(w => w.WorkItemId == shared).ToList();
        sent.Should().ContainSingle();
        sent[0].Sites.Should().BeEquivalentTo(
            [new CaseManagementOrsIdSite("7", "007", "003"), new CaseManagementOrsIdSite("2", "002", "004")]
        );
    }

    [Fact]
    public async Task AlignAsync_IsAmbiguous_WhenTheNumbersApplicationsBelongToTwoRegistrations()
    {
        await SeedAsync();
        await _applications.CreateAsync(
            new AccreditationApplicationModel
            {
                OrganisationId = "6512a0f0c0ffee0000000001",
                RegistrationId = "6512a0f0c0ffee0000000099",
                MaterialType = MaterialType.Plastic,
                Year = 2028,
                RegistrationReference = Number,
            }
        );

        var (status, body) = await AlignAsync(Request(NewRequestId(), ("007", "003")), dryRun: true);

        status.Should().Be(StatusCodes.Status409Conflict);
        ErrorCodes(body).Should().Equal("registration_ambiguous");
    }

    [Fact]
    public async Task AlignAsync_RefusesAReasonOverTheLimit()
    {
        var (status, body) = await AlignAsync(
            new OrsIdAlignmentRequest(NewRequestId(), [new OrsIdPair("007", "003")], new string('r', OrsIdAlignmentService.MaxReasonLength + 1))
        );

        status.Should().Be(StatusCodes.Status400BadRequest);
        ErrorCodes(body).Should().Equal("reason_too_long");
    }

    [Fact]
    public async Task AlignAsync_RefusesANullPair()
    {
        var (status, body) = await AlignAsync(new OrsIdAlignmentRequest(NewRequestId(), [null], "Admin data correction"));

        status.Should().Be(StatusCodes.Status400BadRequest);
        ErrorCodes(body).Should().Equal("pairs_required");
    }

    [Fact]
    public async Task AlignAsync_RefusesARequestWithNoPairs()
    {
        var (status, body) = await AlignAsync(new OrsIdAlignmentRequest(NewRequestId(), [], "Admin data correction"));

        status.Should().Be(StatusCodes.Status400BadRequest);
        ErrorCodes(body).Should().Equal("pairs_required");
    }
}
