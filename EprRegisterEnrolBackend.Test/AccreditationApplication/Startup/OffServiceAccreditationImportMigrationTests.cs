using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Seeding;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Migration = EprRegisterEnrolBackend.AccreditationApplication.Startup.OffServiceAccreditationImportMigration;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Startup;

// RA-930: a 2027 accreditation approved off service is imported from the data ReEx holds, as an approved application,
// the domain model's records and a pre-approved case. Against the real ephemeral mongod, so the application is written
// and found as it is in production; ReEx, Case Management and the domain model writer are fakes at their boundaries.
public sealed class OffServiceAccreditationImportMigrationTests : IDisposable
{
    private const string ReExOrganisationId = "65f0c0ffee0000000000aa01";
    private const string ReExRegistrationId = "65f0c0ffee0000000000bb01";
    private const int OrganisationNumber = 500930;
    private const string RegistrationNumber = "R27EX5009300001PL";
    private const string AccreditationNumber = "A27EX5009300001PL";
    private const string Reviewer = "A Reviewer";
    private const string OrganisationName = "Off Service Exporter Ltd";
    private const string SubmitterEmail = "someone@example.com";
    private static readonly DateOnly ValidFrom = new(2027, 1, 1);
    private static readonly Guid WorkItemId = Guid.Parse("0f9e4c5a-9a3b-4d8e-8b1a-930000000001");

    private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("ra930");
    private readonly TestMongoDbClientFactory _factory;
    private readonly AccreditationApplicationPersistence _persistence;
    private readonly IReExApiAdapter _reEx = Substitute.For<IReExApiAdapter>();
    private readonly ICaseWorkingApiAdapter _caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
    private readonly ISeedDualWriter _seedDualWriter = Substitute.For<ISeedDualWriter>();
    private readonly CapturingLogger<Migration> _logger = new();

    public OffServiceAccreditationImportMigrationTests(MongoIntegrationFixture fixture)
    {
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new AccreditationApplicationPersistence(_factory, NullLoggerFactory.Instance);
        ReExHolds();
        CaseManagementImports();
        DualWriterStamps();
    }

    private static readonly MongoDB.Bson.ObjectId StampedRegistrationEntityId = MongoDB.Bson.ObjectId.Parse("65f0c0ffee0000000000ee01");

    // As the real seed dual writer does when it succeeds: it stamps the domain model's registration id onto the
    // application in Mongo (StampDomainModelForeignKeysAsync).
    private void DualWriterStamps() =>
        _seedDualWriter
            .WriteAsync(Arg.Any<SeedDualWrite>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                _factory
                    .GetCollection<AccreditationApplicationModel>("accreditationApplications")
                    .UpdateOneAsync(
                        MongoDB.Driver.Builders<AccreditationApplicationModel>.Filter.Eq(
                            a => a.Id,
                            call.Arg<SeedDualWrite>().Application.Id
                        ),
                        MongoDB.Driver.Builders<AccreditationApplicationModel>.Update.Set(
                            a => a.RegistrationEntityId,
                            StampedRegistrationEntityId
                        )
                    )
            );

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OffServiceAccreditationEntry Entry(
        string? reExOrganisationId = ReExOrganisationId,
        int? organisationNumber = OrganisationNumber,
        string? registrationNumber = RegistrationNumber,
        string? accreditationNumber = AccreditationNumber,
        string? material = "Plastic"
    ) =>
        new()
        {
            ReExOrganisationId = reExOrganisationId,
            OrganisationNumber = organisationNumber,
            RegistrationNumber = registrationNumber,
            AccreditationNumber = accreditationNumber,
            Material = material,
        };

    private static OverseasSiteModel ApprovedSite() =>
        new()
        {
            SiteId = 1,
            OrsId = "093",
            SiteName = "Rotterdam Reprocessing",
            Country = "Netherlands",
            Selected = true,
        };

    private static ReExAccreditationDto Accreditation(
        string accreditationNumber = AccreditationNumber,
        int organisationNumber = OrganisationNumber,
        List<OverseasSiteModel>? sites = null
    ) =>
        new()
        {
            AccreditationId = "65f0c0ffee0000000000cc01",
            AccreditationNumber = accreditationNumber,
            OrganisationId = ReExOrganisationId,
            OrganisationNumber = organisationNumber,
            OrganisationName = OrganisationName,
            MaterialType = MaterialType.Plastic,
            Year = 2027,
            ValidFrom = ValidFrom,
            AccreditationStatus = "approved",
            AccreditationMaterial = "plastic",
            RegistrationReference = RegistrationNumber,
            RegistrationStatus = RegistrationStatus.Approved,
            IsExporter = true,
            Nation = Nation.Wales,
            OverseasSites = sites ?? [ApprovedSite()],
            Prns = new ReExPrnsDto { PlannedTonnageBand = PlannedTonnageBand.UpTo5000 },
            SubmitterContactDetails = new SubmitterContactDetailsDto { FullName = "A Person", Email = SubmitterEmail },
        };

    private void ReExHolds(ReExAccreditationDto? accreditation = null, int organisationNumber = OrganisationNumber)
    {
        _reEx
            .GetRegistrationByNumberAsync(ReExOrganisationId, RegistrationNumber, Arg.Any<CancellationToken>())
            .Returns(
                ReExResult<ReExRegistration>.Success(
                    new ReExRegistration(
                        new RegistrationHolder(OrganisationName, ReExOrganisationId, organisationNumber, "approved"),
                        ReExRegistrationId,
                        RegistrationNumber,
                        MaterialType.Plastic,
                        null,
                        true,
                        null
                    ),
                    200
                )
            );
        _reEx
            .GetAccreditationAsync(
                ReExOrganisationId,
                ReExRegistrationId,
                MaterialType.Plastic,
                2027,
                OverseasSitesNotFound.NoSites
            )
            .Returns(ReExResult<ReExAccreditationDto>.Success(accreditation ?? Accreditation(), 200));
    }

    private void CaseManagementImports() =>
        _caseWorking
            .ImportOffServiceAccreditationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<OffServiceCaseImport>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(OffServiceCaseImportResult.Imported("AP-930", WorkItemId));

    private Migration Create(
        bool enabled = true,
        bool apply = false,
        string? confirmedBy = null,
        IAccreditationApplicationPersistence? persistence = null,
        params OffServiceAccreditationEntry[] entries
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(persistence ?? _persistence);
        services.AddSingleton(_reEx);
        services.AddSingleton(_caseWorking);
        services.AddSingleton(_seedDualWriter);
        services.AddSingleton<EprRegisterEnrolBackend.DomainModel.DualWrite.IDualWriteUnitOfWork>(_unitOfWork);
        return new Migration(
            services.BuildServiceProvider(),
            Options.Create(
                new OffServiceAccreditationImportOptions
                {
                    Enabled = enabled,
                    Apply = apply,
                    SpotCheckConfirmedBy = confirmedBy,
                    Accreditations = entries.Length > 0 ? [.. entries] : [Entry()],
                }
            ),
            _logger
        );
    }

    private Migration Applying(params OffServiceAccreditationEntry[] entries) =>
        Create(apply: true, confirmedBy: Reviewer, entries: entries);

    // A persistence at its database boundary that finds nothing and writes as told, for the writes Mongo won't refuse.
    private static IAccreditationApplicationPersistence PersistenceThatWrites(bool create, bool update)
    {
        var persistence = Substitute.For<IAccreditationApplicationPersistence>();
        persistence
            .GetByAccreditationReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<AccreditationApplicationModel>());
        persistence
            .CreateAsync(Arg.Any<AccreditationApplicationModel>())
            .Returns(call =>
            {
                var application = call.Arg<AccreditationApplicationModel>();
                application.Id ??= MongoDB.Bson.ObjectId.GenerateNewId();
                return create ? application : null;
            });
        persistence
            .UpdateFieldsAsync(
                Arg.Any<MongoDB.Bson.ObjectId>(),
                Arg.Any<MongoDB.Driver.FilterDefinition<AccreditationApplicationModel>?>(),
                Arg.Any<MongoDB.Driver.UpdateDefinition<AccreditationApplicationModel>>(),
                Arg.Any<MongoDB.Driver.IClientSessionHandle?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
                update
                    ? new AccreditationApplicationModel
                    {
                        OrganisationId = ReExOrganisationId,
                        RegistrationId = ReExRegistrationId,
                        MaterialType = MaterialType.Plastic,
                        Year = 2027,
                    }
                    : null
            );
        return persistence;
    }

    private async Task<List<AccreditationApplicationModel>> ImportedAsync() =>
        [.. await _persistence.GetByAccreditationReferenceAsync(AccreditationNumber, Ct)];

    private IEnumerable<string> Errors =>
        _logger.Entries.Where(e => e.LogLevel == LogLevel.Error).Select(e => e.Message);

    private Task<AccreditationApplicationModel?> SeedLiveApplicationAsync(ApplicationStatus status, string? accreditationReference = null) =>
        _persistence.CreateAsync(
            new AccreditationApplicationModel
            {
                OrganisationId = ReExOrganisationId,
                RegistrationId = ReExRegistrationId,
                MaterialType = MaterialType.Plastic,
                Year = 2027,
                ApplicationStatus = status,
                AccreditationReference = accreditationReference,
            }
        );

    [Fact]
    public async Task Disabled_does_nothing()
    {
        var summary = await Create(enabled: false, apply: true, confirmedBy: Reviewer).RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary());
        _reEx.ReceivedCalls().Should().BeEmpty();
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dry_run_reads_ReEx_and_writes_nothing()
    {
        var summary = await Create().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Imported: 1));
        (await ImportedAsync()).Should().BeEmpty();
        _caseWorking.ReceivedCalls().Should().BeEmpty();
        _seedDualWriter.ReceivedCalls().Should().BeEmpty();
        _logger.Entries.Select(e => e.Message).Should().Contain(m => m.Contains("DRY RUN") && m.Contains(AccreditationNumber));
    }

    [Fact]
    public async Task Apply_without_a_reviewer_stays_a_dry_run_and_says_so()
    {
        await Create(apply: true).RunAsync(Ct);

        (await ImportedAsync()).Should().BeEmpty();
        Errors.Should().Contain(m => m.Contains("SpotCheckConfirmedBy"));
    }

    [Fact]
    public async Task Apply_creates_the_accreditation_approved_for_2027_as_ReEx_holds_it()
    {
        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Imported: 1));
        var application = (await ImportedAsync()).Should().ContainSingle().Subject;
        application.ApplicationStatus.Should().Be(ApplicationStatus.Approved);
        application.Year.Should().Be(2027);
        application.AccreditationReference.Should().Be(AccreditationNumber);
        application.AccreditedFrom.Should().Be(ValidFrom);
        application.CaseManagementStatusUpdatedAt.Should().Be(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        application.OrganisationId.Should().Be(ReExOrganisationId);
        application.RegistrationId.Should().Be(ReExRegistrationId);
        application.OrgId.Should().Be(OrganisationNumber);
        application.RegistrationReference.Should().Be(RegistrationNumber);
        application.MaterialType.Should().Be(MaterialType.Plastic);
        application.Nation.Should().Be(Nation.Wales);
        application.OrganisationName.Should().Be(OrganisationName);
        application.Prns!.PlannedTonnageBand.Should().Be(PlannedTonnageBand.UpTo5000);
    }

    [Fact]
    public async Task The_accreditation_carries_no_charge_payment_or_previous_number()
    {
        await Applying().RunAsync(Ct);

        var application = (await ImportedAsync()).Single();
        application.PaymentReference.Should().BeNull();
        application.LastYearsAccreditationNumber.Should().BeNull();
    }

    [Fact]
    public async Task An_exporter_s_approved_overseas_sites_are_imported_with_their_ORS_IDs()
    {
        await Applying().RunAsync(Ct);

        var site = (await ImportedAsync()).Single().OverseasSites!.Sites.Should().ContainSingle().Subject;
        site.OrsId.Should().Be("093");
        site.Selected.Should().BeTrue();
    }

    [Fact]
    public async Task An_exporter_with_no_approved_sites_is_still_imported()
    {
        ReExHolds(Accreditation(sites: []));

        var summary = await Applying().RunAsync(Ct);

        summary.Imported.Should().Be(1);
        (await ImportedAsync()).Single().OverseasSites!.Sites.Should().BeEmpty();
    }

    [Fact]
    public async Task Apply_writes_the_domain_model_s_records_as_a_seed_does()
    {
        await Applying().RunAsync(Ct);

        var application = (await ImportedAsync()).Single();
        await _seedDualWriter
            .Received(1)
            .WriteAsync(
                Arg.Is<SeedDualWrite>(s =>
                    s.ReExOrganisationId == ReExOrganisationId
                    && s.ReExRegistrationId == ReExRegistrationId
                    && s.Material == MaterialType.Plastic
                    && s.ReEx.AccreditationNumber == AccreditationNumber
                    && s.Application.Id == application.Id
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Apply_creates_the_pre_approved_case_and_links_it_to_the_accreditation()
    {
        await Applying().RunAsync(Ct);

        var application = (await ImportedAsync()).Single();
        application.ApplicationReference.Should().Be("AP-930");
        application.CaseManagementWorkItemId.Should().Be(WorkItemId);
        await _caseWorking
            .Received(1)
            .ImportOffServiceAccreditationAsync(
                Arg.Is<AccreditationApplicationModel>(a => a.Id == application.Id),
                Arg.Is<OffServiceCaseImport>(i =>
                    i.AccreditationNumber == AccreditationNumber && i.AccreditationStartDate == ValidFrom
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Running_again_creates_nothing_more()
    {
        await Applying().RunAsync(Ct);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, AlreadyImported: 1));
        (await ImportedAsync()).Should().ContainSingle();
        await _caseWorking
            .Received(1)
            .ImportOffServiceAccreditationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<OffServiceCaseImport>(),
                Arg.Any<CancellationToken>()
            );
        await _seedDualWriter.Received(1).WriteAsync(Arg.Any<SeedDualWrite>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_case_Case_Management_could_not_create_is_created_on_the_next_run()
    {
        _caseWorking
            .ImportOffServiceAccreditationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<OffServiceCaseImport>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                OffServiceCaseImportResult.NotImported("Case Management could not be reached."),
                OffServiceCaseImportResult.Imported("AP-930", WorkItemId)
            );

        var first = await Applying().RunAsync(Ct);
        var second = await Applying().RunAsync(Ct);

        first.Should().Be(new Migration.RunSummary(Entries: 1, Imported: 1, CaseFailed: 1));
        second.Should().Be(new Migration.RunSummary(Entries: 1, CaseCreated: 1));
        var application = (await ImportedAsync()).Should().ContainSingle().Subject;
        application.CaseManagementWorkItemId.Should().Be(WorkItemId);
        Errors.Should().Contain(m => m.Contains(AccreditationNumber) && m.Contains("case"));
    }

    [Fact]
    public async Task A_registration_ReEx_cannot_find_is_skipped()
    {
        _reEx
            .GetRegistrationByNumberAsync(ReExOrganisationId, RegistrationNumber, Arg.Any<CancellationToken>())
            .Returns(ReExResult<ReExRegistration>.Fail(new ReExError(ReExErrorKind.NotFound, "not found"), 404));

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, ReExErrors: 1));
        (await ImportedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_accreditation_ReEx_does_not_hold_for_2027_is_skipped()
    {
        _reEx
            .GetAccreditationAsync(ReExOrganisationId, ReExRegistrationId, MaterialType.Plastic, 2027, OverseasSitesNotFound.NoSites)
            .Returns(ReExResult<ReExAccreditationDto>.Fail(new ReExError(ReExErrorKind.NotFound, "no 2027"), 404));

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, ReExErrors: 1));
        (await ImportedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_accreditation_number_ReEx_does_not_hold_is_skipped()
    {
        ReExHolds(Accreditation(accreditationNumber: "A27EX5009300009PL"));

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        (await ImportedAsync()).Should().BeEmpty();
        Errors.Should().Contain(m => m.Contains(AccreditationNumber));
    }

    [Fact]
    public async Task An_organisation_number_ReEx_does_not_hold_is_skipped()
    {
        ReExHolds(organisationNumber: 500999);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        (await ImportedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_2027_application_the_operator_already_started_blocks_the_import()
    {
        await SeedLiveApplicationAsync(ApplicationStatus.Saved);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Conflicts: 1));
        (await ImportedAsync()).Should().BeEmpty();
        _caseWorking.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_accreditation_number_another_application_holds_blocks_the_import()
    {
        await _persistence.CreateAsync(
            new AccreditationApplicationModel
            {
                OrganisationId = "65f0c0ffee0000000000aa99",
                RegistrationId = "65f0c0ffee0000000000bb99",
                MaterialType = MaterialType.Plastic,
                Year = 2027,
                ApplicationStatus = ApplicationStatus.Approved,
                AccreditationReference = AccreditationNumber,
            }
        );

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Conflicts: 1));
        (await ImportedAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Two_imported_copies_of_one_accreditation_block_the_import_and_say_so()
    {
        // The race the class warns about: two instances both found nothing and both created.
        await SeedLiveApplicationAsync(ApplicationStatus.Approved, AccreditationNumber);
        await SeedLiveApplicationAsync(ApplicationStatus.Approved, AccreditationNumber);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Conflicts: 1));
        (await ImportedAsync()).Should().HaveCount(2);
        _caseWorking.ReceivedCalls().Should().BeEmpty();
        Errors.Should().Contain(m => m.Contains("imported-copies=2"));
    }

    [Fact]
    public async Task Each_imported_application_s_id_comes_from_its_accreditation_number()
    {
        await Applying().RunAsync(Ct);

        var application = (await ImportedAsync()).Single();
        application.Id.Should().Be(Migration.ApplicationIdFor(AccreditationNumber));
        Migration.ApplicationIdFor(AccreditationNumber.ToLowerInvariant()).Should().Be(application.Id!.Value);
        Migration.ApplicationIdFor("A27EX5009300002PL").Should().NotBe(application.Id!.Value);
    }

    [Fact]
    public async Task An_accreditation_another_instance_imports_at_the_same_moment_is_imported_once()
    {
        // Both instances found nothing; the other one's insert won, so this one's insert of the same _id is refused.
        var persistence = PersistenceThatWrites(create: false, update: true);
        var winner = new AccreditationApplicationModel
        {
            Id = Migration.ApplicationIdFor(AccreditationNumber),
            OrganisationId = ReExOrganisationId,
            RegistrationId = ReExRegistrationId,
            MaterialType = MaterialType.Plastic,
            Year = 2027,
            ApplicationStatus = ApplicationStatus.Approved,
            AccreditationReference = AccreditationNumber,
        };
        persistence
            .GetByIdAsync(ReExOrganisationId, winner.Id.ToString()!, Arg.Any<MongoDB.Driver.IClientSessionHandle?>())
            .Returns(winner);

        var summary = await Create(apply: true, confirmedBy: Reviewer, persistence: persistence).RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, AlreadyImported: 1));
        _caseWorking.ReceivedCalls().Should().BeEmpty();
        _seedDualWriter.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Two_instances_applying_at_once_import_the_accreditation_once()
    {
        var results = await Task.WhenAll(Applying().RunAsync(Ct), Applying().RunAsync(Ct));

        var application = (await ImportedAsync()).Should().ContainSingle().Subject;
        application.CaseManagementWorkItemId.Should().Be(WorkItemId);
        results.Sum(r => r.Imported).Should().Be(1);
        results.Sum(r => r.WriteFailed).Should().Be(0);
    }

    [Fact]
    public async Task An_accreditation_without_an_organisation_name_is_skipped_before_anything_is_written()
    {
        // Case Management refuses a case with no organisation name, so the application would be stranded without one.
        var accreditation = Accreditation();
        accreditation.OrganisationName = " ";
        ReExHolds(accreditation);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        (await ImportedAsync()).Should().BeEmpty();
        Errors.Should().Contain(m => m.Contains("no organisation name"));
    }

    public static TheoryData<OffServiceAccreditationEntry> IncompleteEntries =>
        new()
        {
            Entry(reExOrganisationId: null),
            Entry(organisationNumber: null),
            Entry(registrationNumber: " "),
            Entry(accreditationNumber: ""),
            Entry(material: "Unobtainium"),
        };

    [Theory]
    [MemberData(nameof(IncompleteEntries))]
    public async Task An_incomplete_entry_is_skipped_without_asking_ReEx(OffServiceAccreditationEntry entry)
    {
        var summary = await Applying(entry).RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, InvalidEntries: 1));
        _reEx.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task One_entry_failing_does_not_stop_the_others()
    {
        var summary = await Applying(Entry(reExOrganisationId: null), Entry()).RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 2, Imported: 1, InvalidEntries: 1));
        (await ImportedAsync()).Should().ContainSingle();
    }

    // As DomainModel:DualWrite's legacy-only unit of work, but it records each write path run through it.
    private sealed class RecordingUnitOfWork : EprRegisterEnrolBackend.DomainModel.DualWrite.IDualWriteUnitOfWork
    {
        public List<(string Operation, string ApplicationId)> Runs { get; } = [];

        public Task<Microsoft.AspNetCore.Http.IResult> RunAsync(
            string operation,
            string applicationId,
            Func<MongoDB.Driver.IClientSessionHandle?, CancellationToken, Task<Microsoft.AspNetCore.Http.IResult>> work,
            CancellationToken cancellationToken = default
        )
        {
            Runs.Add((operation, applicationId));
            return work(null, cancellationToken);
        }
    }

    private readonly RecordingUnitOfWork _unitOfWork = new();

    [Fact]
    public async Task Linking_the_case_is_dual_written_so_the_domain_model_holds_it_too()
    {
        // The model's application holds the case reference and id as the legacy one does. Written outside the unit of
        // work, the legacy document alone would get them (it syncs the model after the write, or rolls both back).
        await Applying().RunAsync(Ct);

        var application = (await ImportedAsync()).Single();
        _unitOfWork.Runs.Should().ContainSingle().Which.Should().Be(
            (Migration.LinkCaseOperation, application.Id.ToString()!)
        );
    }

    [Fact]
    public async Task Linking_the_case_keeps_the_domain_model_links_the_seed_wrote()
    {
        await Applying().RunAsync(Ct);

        var application = (await ImportedAsync()).Single();
        application.CaseManagementWorkItemId.Should().Be(WorkItemId);
        application.RegistrationEntityId.Should().Be(StampedRegistrationEntityId);
    }

    [Fact]
    public async Task A_domain_model_write_that_did_not_finish_is_written_on_the_next_run()
    {
        // The writer never throws: a failure leaves the application without its domain model registration id.
        _seedDualWriter
            .WriteAsync(Arg.Any<SeedDualWrite>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await Applying().RunAsync(Ct);
        DualWriterStamps();

        await Applying().RunAsync(Ct);

        await _seedDualWriter.Received(2).WriteAsync(Arg.Any<SeedDualWrite>(), Arg.Any<CancellationToken>());
        (await ImportedAsync()).Single().RegistrationEntityId.Should().Be(StampedRegistrationEntityId);
    }

    // An import found again without its case: its application, with its domain model records, and Case Management
    // hands back the case; but the guarded link finds the application already holding a case.
    private IAccreditationApplicationPersistence PersistenceWhereTheCaseIsAlreadyLinkedTo(Guid storedWorkItemId)
    {
        var persistence = PersistenceThatWrites(create: true, update: false);
        AccreditationApplicationModel Imported(Guid? workItemId) =>
            new()
            {
                Id = Migration.ApplicationIdFor(AccreditationNumber),
                OrganisationId = ReExOrganisationId,
                RegistrationId = ReExRegistrationId,
                MaterialType = MaterialType.Plastic,
                Year = 2027,
                ApplicationStatus = ApplicationStatus.Approved,
                AccreditationReference = AccreditationNumber,
                RegistrationEntityId = StampedRegistrationEntityId,
                CaseManagementWorkItemId = workItemId,
            };
        persistence
            .GetByAccreditationReferenceAsync(AccreditationNumber, Arg.Any<CancellationToken>())
            .Returns([Imported(null)]);
        persistence
            .GetByIdAsync(ReExOrganisationId, Arg.Any<string>(), Arg.Any<MongoDB.Driver.IClientSessionHandle?>())
            .Returns(Imported(storedWorkItemId));
        return persistence;
    }

    [Fact]
    public async Task A_case_another_instance_linked_first_counts_as_already_imported()
    {
        var summary = await Create(apply: true, confirmedBy: Reviewer, persistence: PersistenceWhereTheCaseIsAlreadyLinkedTo(WorkItemId))
            .RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, AlreadyImported: 1));
        Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task An_application_linked_to_another_case_is_reported_as_not_linked()
    {
        var otherWorkItemId = Guid.Parse("0f9e4c5a-9a3b-4d8e-8b1a-930000000099");

        var summary = await Create(apply: true, confirmedBy: Reviewer, persistence: PersistenceWhereTheCaseIsAlreadyLinkedTo(otherWorkItemId))
            .RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, WriteFailed: 1));
        Errors.Should().Contain(m => m.Contains("not linked"));
    }

    [Fact]
    public async Task A_dry_run_of_an_import_without_its_domain_model_records_says_it_would_write_them()
    {
        _seedDualWriter
            .WriteAsync(Arg.Any<SeedDualWrite>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await Applying().RunAsync(Ct);

        await Create().RunAsync(Ct);

        await _seedDualWriter.Received(1).WriteAsync(Arg.Any<SeedDualWrite>(), Arg.Any<CancellationToken>());
        _logger.Entries.Should().Contain(e => e.Message.Contains("DRY RUN") && e.Message.Contains("would write them"));
    }

    // The adapter defaults a regulator it cannot map to England. The case would be routed there, and management-be
    // cannot tell (England is a known nation), so the import refuses it, in the dry run as on Apply.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_registration_whose_regulator_ReEx_does_not_give_is_skipped(bool apply)
    {
        var accreditation = Accreditation();
        accreditation.NationDefaulted = true;
        ReExHolds(accreditation);

        var summary = await Create(apply: apply, confirmedBy: apply ? Reviewer : null).RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        (await ImportedAsync()).Should().BeEmpty();
        _caseWorking.ReceivedCalls().Should().BeEmpty();
        Errors.Should().Contain(m => m.Contains("no regulator nation"));
    }

    [Fact]
    public async Task An_accreditation_ReEx_does_not_hold_as_approved_is_skipped()
    {
        var accreditation = Accreditation();
        accreditation.AccreditationStatus = "suspended";
        ReExHolds(accreditation);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        (await ImportedAsync()).Should().BeEmpty();
        Errors.Should().Contain(m => m.Contains("accreditation status suspended"));
    }

    [Fact]
    public async Task A_registration_ReEx_does_not_hold_as_approved_is_skipped()
    {
        var accreditation = Accreditation();
        accreditation.RegistrationStatus = RegistrationStatus.Created;
        ReExHolds(accreditation);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        (await ImportedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_accreditation_of_another_material_is_skipped()
    {
        var accreditation = Accreditation();
        accreditation.AccreditationMaterial = "glass";
        ReExHolds(accreditation);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        Errors.Should().Contain(m => m.Contains("accreditation material glass"));
    }

    [Fact]
    public async Task A_registration_whose_material_ReEx_does_not_give_is_skipped()
    {
        _reEx
            .GetRegistrationByNumberAsync(ReExOrganisationId, RegistrationNumber, Arg.Any<CancellationToken>())
            .Returns(
                ReExResult<ReExRegistration>.Success(
                    new ReExRegistration(
                        new RegistrationHolder(OrganisationName, ReExOrganisationId, OrganisationNumber, "approved"),
                        ReExRegistrationId,
                        RegistrationNumber,
                        null,
                        null,
                        true,
                        null
                    ),
                    200
                )
            );

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        await _reEx.DidNotReceiveWithAnyArgs().GetAccreditationAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_registration_of_another_material_is_skipped()
    {
        var summary = await Applying(Entry(material: "Glass")).RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        (await ImportedAsync()).Should().BeEmpty();
        // Found out from the registration, so ReEx is never asked for a Glass accreditation.
        await _reEx
            .DidNotReceiveWithAnyArgs()
            .GetAccreditationAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task An_accreditation_without_a_valid_from_date_is_skipped()
    {
        var accreditation = Accreditation();
        accreditation.ValidFrom = null;
        ReExHolds(accreditation);

        var summary = await Applying().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, Mismatched: 1));
        Errors.Should().Contain(m => m.Contains("validFrom"));
    }

    [Fact]
    public async Task ReEx_failing_part_way_is_counted_and_the_other_entries_still_run()
    {
        const string OtherOrganisationId = "65f0c0ffee0000000000aa02";
        _reEx
            .GetRegistrationByNumberAsync(OtherOrganisationId, RegistrationNumber, Arg.Any<CancellationToken>())
            .Returns<ReExResult<ReExRegistration>>(_ => throw new HttpRequestException("reset"));

        var summary = await Applying(Entry(reExOrganisationId: OtherOrganisationId), Entry()).RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 2, Imported: 1, WriteFailed: 1));
        Errors.Should().Contain(m => m.Contains("HttpRequestException") && m.Contains("re-run"));
    }

    [Fact]
    public async Task A_dry_run_of_an_import_without_its_case_says_it_would_create_the_case()
    {
        _caseWorking
            .ImportOffServiceAccreditationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<OffServiceCaseImport>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(OffServiceCaseImportResult.NotImported("Case Management could not be reached."));
        await Applying().RunAsync(Ct);

        var summary = await Create().RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, CaseCreated: 1));
        await _caseWorking
            .Received(1)
            .ImportOffServiceAccreditationAsync(
                Arg.Any<AccreditationApplicationModel>(),
                Arg.Any<OffServiceCaseImport>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task An_application_that_could_not_be_written_is_counted_and_gets_no_case()
    {
        var summary = await Create(apply: true, confirmedBy: Reviewer, persistence: PersistenceThatWrites(create: false, update: true))
            .RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, WriteFailed: 1));
        _caseWorking.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_case_that_could_not_be_linked_is_counted_for_a_re_run()
    {
        var summary = await Create(apply: true, confirmedBy: Reviewer, persistence: PersistenceThatWrites(create: true, update: false))
            .RunAsync(Ct);

        summary.Should().Be(new Migration.RunSummary(Entries: 1, WriteFailed: 1));
        Errors.Should().Contain(m => m.Contains("not linked"));
    }

    [Fact]
    public async Task A_cancelled_run_stops_and_says_how_far_it_got()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var run = () => Applying().RunAsync(cancelled.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        _logger.Entries.Should().Contain(e => e.LogLevel == LogLevel.Warning && e.Message.Contains("cancelled part-way"));
        (await ImportedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Started_as_a_hosted_service_it_runs_the_import()
    {
        var migration = Applying();

        await migration.StartAsync(Ct);
        await migration.ExecuteTask!;

        (await ImportedAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Settings_that_cannot_be_read_do_not_stop_the_host()
    {
        var options = Substitute.For<IOptions<OffServiceAccreditationImportOptions>>();
        options.Value.Returns(_ => throw new InvalidOperationException("bad value 500930"));
        var migration = new Migration(new ServiceCollection().BuildServiceProvider(), options, _logger);

        await migration.StartAsync(Ct);
        await migration.ExecuteTask!;

        Errors.Should().ContainSingle(m => m.Contains("settings could not be read") && !m.Contains("bad value"));
    }

    [Fact]
    public async Task A_run_that_fails_does_not_stop_the_host()
    {
        var migration = new Migration(
            new ServiceCollection().BuildServiceProvider(),
            Options.Create(new OffServiceAccreditationImportOptions { Enabled = true, Accreditations = [Entry()] }),
            _logger
        );

        await migration.StartAsync(Ct);
        await migration.ExecuteTask!;

        Errors.Should().ContainSingle(m => m.Contains("off-service import failed"));
    }

    [Fact]
    public async Task The_logs_carry_no_names_or_contact_details()
    {
        await Applying().RunAsync(Ct);

        var text = string.Join("\n", _logger.Entries.Select(e => e.Message));
        text.Should().NotContain(OrganisationName).And.NotContain(SubmitterEmail).And.NotContain(Reviewer);
    }
}
