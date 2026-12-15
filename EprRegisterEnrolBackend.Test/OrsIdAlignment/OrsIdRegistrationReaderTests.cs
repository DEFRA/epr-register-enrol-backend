using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.AccreditationApplication.Endpoints;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: what an ORS ID alignment reads about a registration: every year's sites, the new ORSs on open change
// requests, and the discarded ORSs in the domain model.
public sealed class OrsIdRegistrationReaderTests : IDisposable
{
    private const string Number = "R27ER5000270036PL";
    private const string RegistrationId = "reg-1";

    private static readonly TestClock Clock = new(new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc));

    private readonly TestMongoDbClientFactory _mongo;
    private readonly string _databaseName;
    private readonly RegistrationVersionStore _registrations;
    private readonly OverseasSiteVersionStore _overseasSites;
    private readonly FakeAccreditationApplicationPersistence _applications = new();
    private readonly IChangeRequestPersistence _requests = Substitute.For<IChangeRequestPersistence>();

    public OrsIdRegistrationReaderTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ors_id_reader");
        _mongo = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _registrations = new RegistrationVersionStore(() => null, _mongo, Clock);
        _overseasSites = new OverseasSiteVersionStore(() => null, _mongo, Clock);
        _requests.ListForRegistrationAsync(default!, default!, default, default).ReturnsForAnyArgs([]);
    }

    public void Dispose() => _mongo.GetClient().DropDatabase(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private OrsIdRegistrationReader Reader(bool inYearChanges = true) =>
        new(_applications, inYearChanges ? _requests : null, _registrations, _overseasSites);

    private async Task<AccreditationApplicationModel> ApplicationAsync(
        int year,
        string? registrationId = RegistrationId,
        params OverseasSiteModel[] sites
    ) => await ApplicationAsync(year, ApplicationStatus.Saved, registrationId, sites);

    private async Task<AccreditationApplicationModel> ApplicationAsync(
        int year,
        ApplicationStatus status,
        string? registrationId,
        params OverseasSiteModel[] sites
    )
    {
        var application = new AccreditationApplicationModel
        {
            ApplicationStatus = status,
            OrganisationId = "org-1",
            RegistrationId = registrationId,
            RegistrationReference = Number,
            MaterialType = MaterialType.Plastic,
            Year = year,
            OverseasSites = new AccreditationApplicationOverseasSites { Sites = [.. sites] },
        };
        await _applications.CreateAsync(application);
        return application;
    }

    private static OverseasSiteModel Site(int siteId, string? orsId) =>
        new() { SiteId = siteId, OrsId = orsId, SiteName = $"Site {siteId}", Country = "France" };

    private static ChangeRequestSite NewSite(string? orsId, ChangeItemStatus status, string? reference) =>
        new()
        {
            ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
            SiteId = 90,
            SiteName = "New site",
            OrsId = orsId,
            Status = status,
            CaseManagementReference = reference,
        };

    private static AccreditationChangeRequest ChangeRequest(params ChangeRequestSite[] sites) =>
        new()
        {
            OrganisationId = "org-1",
            RegistrationId = RegistrationId,
            MaterialType = MaterialType.Plastic,
            Year = 2027,
            Sites = [.. sites],
        };

    private async Task<ObjectId> ModelRegistrationAsync(string reExRegistrationId = RegistrationId) =>
        (
            await _registrations.Versions.InsertAsync(
                new RegistrationEntity
                {
                    ReExRegistrationId = reExRegistrationId,
                    RegistrationNumber = Number,
                    Material = MaterialType.Plastic,
                },
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            )
        ).EntityId;

    private Task<OverseasSiteEntity> ModelOrsAsync(ObjectId registration, string orsId, OverseasSiteStatus status) =>
        _overseasSites.Versions.InsertAsync(
            new OverseasSiteEntity { RegistrationId = registration, OrsId = orsId, Status = status },
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );

    [Fact]
    public async Task ReadAsync_IsNotFound_WhenNoApplicationHoldsTheNumber()
    {
        var lookup = await Reader().ReadAsync(Number, null, Ct);

        lookup.Outcome.Should().Be(OrsIdRegistrationLookupOutcome.NotFound);
        lookup.Registration.Should().BeNull();
    }

    [Fact]
    public async Task ReadAsync_IsAmbiguous_WhenTheNumbersApplicationsBelongToTwoRegistrations()
    {
        await ApplicationAsync(2026, "reg-1");
        await ApplicationAsync(2027, "reg-2");

        var lookup = await Reader().ReadAsync(Number, null, Ct);

        lookup.Outcome.Should().Be(OrsIdRegistrationLookupOutcome.Ambiguous);
    }

    [Fact]
    public async Task ReadAsync_ReadsEveryYearsSites_WithTheirApplication()
    {
        var y2026 = await ApplicationAsync(2026, sites: [Site(1, "001")]);
        var y2027 = await ApplicationAsync(2027, sites: [Site(1, "001"), Site(2, null)]);

        var lookup = await Reader().ReadAsync(Number, null, Ct);

        lookup.Outcome.Should().Be(OrsIdRegistrationLookupOutcome.Found);
        var registration = lookup.Registration!;
        registration.RegistrationId.Should().Be(RegistrationId);
        registration.Applications.Select(a => a.Id).Should().Equal(y2026.Id, y2027.Id);
        registration.Holdings.Sites.Should().BeEquivalentTo(
            [
                new OrsSiteRecord(y2026.Id.ToString()!, 2026, 1, "001", "Site 1", "France"),
                new OrsSiteRecord(y2027.Id.ToString()!, 2027, 1, "001", "Site 1", "France"),
                new OrsSiteRecord(y2027.Id.ToString()!, 2027, 2, null, "Site 2", "France"),
            ]
        );
    }

    [Fact]
    public async Task ReadAsync_ReadsOnlyTheIds_OfWithdrawnAndRejectedApplications()
    {
        await ApplicationAsync(2027, ApplicationStatus.Withdrawn, RegistrationId, Site(1, "001"), Site(2, null));
        await ApplicationAsync(2027, ApplicationStatus.Rejected, RegistrationId, Site(1, "008"));
        var live = await ApplicationAsync(2027, ApplicationStatus.Approved, RegistrationId, Site(1, "001"));

        var registration = (await Reader().ReadAsync(Number, null, Ct)).Registration!;

        registration.Holdings.Sites.Should().Equal(
            new OrsSiteRecord(live.Id.ToString()!, 2027, 1, "001", "Site 1", "France")
        );
        registration.Holdings.NotLiveIds.Should().BeEquivalentTo("001", "008");
        registration.Applications.Should().HaveCount(3);
        registration.LiveApplications.Select(a => a.Id).Should().Equal(live.Id);
    }

    [Fact]
    public async Task ReadAsync_ReadsTheNewOrssOnOpenChangeRequests_AsPending()
    {
        await ApplicationAsync(2027, sites: [Site(1, "001")]);
        var open = ChangeRequest(
            NewSite("012", ChangeItemStatus.Submitted, "IYC-ORS-2027-0042"),
            NewSite("013", ChangeItemStatus.Approved, "IYC-ORS-2027-0043"),
            NewSite(null, ChangeItemStatus.InProgress, null)
        );
        var closed = ChangeRequest(NewSite("014", ChangeItemStatus.Rejected, "IYC-ORS-2027-0044"));
        _requests.ListForRegistrationAsync("org-1", RegistrationId, MaterialType.Plastic, Arg.Any<CancellationToken>())
            .Returns([open, closed]);

        var registration = (await Reader().ReadAsync(Number, null, Ct)).Registration!;

        registration.Holdings.Pending.Should().Equal(new PendingOrs("IYC-ORS-2027-0042", "012"));
        // Closed requests are history in Reg-Accred, but their Case Management work items still hold the ID.
        registration.ChangeRequests.Should().Equal(open, closed);
    }

    [Fact]
    public async Task ReadAsync_ReadsTheRegistrationsDiscardedOrss_FromTheDomainModel()
    {
        await ApplicationAsync(2027, sites: [Site(1, "001")]);
        var registration = await ModelRegistrationAsync();
        var discarded = await ModelOrsAsync(registration, "009", OverseasSiteStatus.Discarded);
        await ModelOrsAsync(registration, "001", OverseasSiteStatus.Active);
        await ModelOrsAsync(await ModelRegistrationAsync("reg-other"), "010", OverseasSiteStatus.Discarded);

        var lookup = await Reader().ReadAsync(Number, null, Ct);

        lookup.Registration!.Holdings.Discarded.Should().Equal(new DiscardedOrs(discarded.EntityId.ToString(), "009"));
    }

    [Fact]
    public async Task ReadAsync_NamesAPendingOrsByItsSubmission_OrItsItem_WhenItHasNoCaseManagementReference()
    {
        await ApplicationAsync(2027, sites: [Site(1, "001")]);
        var bySubmission = ChangeRequest(NewSite("012", ChangeItemStatus.Submitted, null));
        bySubmission.SubmissionReference = "SUB-2027-0007";
        var unsubmittedSite = NewSite("013", ChangeItemStatus.InProgress, null);
        var byItem = ChangeRequest(unsubmittedSite);
        _requests.ListForRegistrationAsync("org-1", RegistrationId, MaterialType.Plastic, Arg.Any<CancellationToken>())
            .Returns([bySubmission, byItem]);

        var registration = (await Reader().ReadAsync(Number, null, Ct)).Registration!;

        registration.Holdings.Pending.Should().Equal(
            new PendingOrs("SUB-2027-0007", "012"),
            new PendingOrs(unsubmittedSite.ItemId.ToString(), "013")
        );
    }

    [Fact]
    public async Task ReadAsync_ReadsNoDiscardedOrss_WhenTheDomainModelHasNoSuchRegistration()
    {
        await ApplicationAsync(2027, sites: [Site(1, "001")]);
        await ModelOrsAsync(await ModelRegistrationAsync("reg-other"), "010", OverseasSiteStatus.Discarded);

        var registration = (await Reader().ReadAsync(Number, null, Ct)).Registration!;

        registration.Holdings.Discarded.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadAsync_ReadsOnlyTheSites_WhenNoApplicationHoldsARegistrationId()
    {
        await ApplicationAsync(2027, registrationId: null, sites: [Site(1, "001")]);

        var registration = (await Reader().ReadAsync(Number, null, Ct)).Registration!;

        registration.RegistrationId.Should().BeNull();
        registration.Holdings.Sites.Should().ContainSingle();
        registration.Holdings.Discarded.Should().BeEmpty();
        await _requests.DidNotReceiveWithAnyArgs().ListForRegistrationAsync(default!, default!, default, Ct);
    }

    [Fact]
    public async Task ReadAsync_ReadsNoChangeRequests_WithInYearChangesOff()
    {
        await ApplicationAsync(2027, sites: [Site(1, "001")]);

        var registration = (await Reader(inYearChanges: false).ReadAsync(Number, null, Ct)).Registration!;

        registration.Holdings.Pending.Should().BeEmpty();
    }
}
