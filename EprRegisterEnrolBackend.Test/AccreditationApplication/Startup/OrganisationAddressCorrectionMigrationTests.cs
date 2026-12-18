using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using MongoDB.Bson;
using MongoDB.Driver;
using RunResult = EprRegisterEnrolBackend.AccreditationApplication.Startup.OrganisationAddressCorrectionMigration.RunResult;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Startup;

// RA-883: runs against the real ephemeral mongod so the guarded updates and the lookups are
// exercised exactly as production runs them.
public sealed class OrganisationAddressCorrectionMigrationTests : IDisposable
{
    private const string OldAddress = "71-75 Shelton Street, Covent Garden, LONDON, London, WC2H 9JQ";
    private const string OldPostcode = "WC2H 9JQ";
    private const string NewAddress = "40 Ada Lewis House, 1 Dalmeny Avenue, London, N7 0LD";
    private const string NewPostcode = "N7 0LD";
    private const string ReExId = "reex-500038";
    private const string ApplicationsCollection = "accreditationApplications";

    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _factory;
    private readonly AccreditationApplicationPersistence _persistence;
    private readonly OrganisationPersistence _organisations;
    private readonly IMongoCollection<BsonDocument> _raw;
    private readonly IMongoCollection<BsonDocument> _rawOrganisations;
    private readonly CapturingLogger<OrganisationAddressCorrectionMigration> _logger = new();

    public OrganisationAddressCorrectionMigrationTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ra883");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new AccreditationApplicationPersistence(
            _factory,
            NullLoggerFactory.Instance
        );
        _organisations = new OrganisationPersistence(_factory, NullLoggerFactory.Instance);
        _raw = _factory.GetCollection<BsonDocument>(ApplicationsCollection);
        _rawOrganisations = _factory.GetCollection<BsonDocument>(
            DomainModelCollections.Organisations
        );
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static AccreditationApplicationModel Application(
        int? orgId = 500038,
        string? address = OldAddress,
        string? postcode = OldPostcode,
        int year = 2027,
        string reExId = ReExId,
        ApplicationStatus status = ApplicationStatus.Approved
    ) =>
        new()
        {
            OrganisationId = reExId,
            OrgId = orgId,
            OrganisationName = "Exim Routes UK Ltd",
            CompanyRegisteredAddress = address,
            CompanyRegisterAddressPostcode = postcode,
            IsUkRegisteredAddress = true,
            Year = year,
            MaterialType = MaterialType.Paper,
            ApplicationStatus = status,
            ApplicationReference = $"APP-{Guid.NewGuid():N}",
            RegistrationReference = "R27EX5000380041PA",
            AccreditationReference = "A27EX5000380041PA",
            DateLastEdited = new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc),
            CaseManagementReference = "CASE-500038",
        };

    private async Task<ObjectId> SeedAsync(AccreditationApplicationModel app)
    {
        await _persistence.CreateAsync(app);
        return app.Id!.Value;
    }

    private async Task<ObjectId> SeedOrganisationAsync(
        string? formatted = OldAddress,
        PostalAddress? registered = null,
        PostalAddress? address = null,
        string reExId = ReExId,
        int? number = 500038,
        bool postcodeOnly = true
    )
    {
        var organisation = new OrganisationEntity
        {
            Id = ObjectId.GenerateNewId(),
            ReExOrganisationId = reExId,
            OrganisationNumber = number,
            Name = "Exim Routes UK Ltd",
            FormattedRegisteredAddress = formatted,
            RegisteredAddress =
                registered ?? (postcodeOnly ? new PostalAddress { Postcode = OldPostcode } : null),
            Address = address,
            UpdatedAt = new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc),
        };
        await _factory
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .InsertOneAsync(organisation, cancellationToken: TestContext.Current.CancellationToken);
        return organisation.Id;
    }

    private static PostalAddress FullOld() =>
        new()
        {
            Line1 = "71-75 Shelton Street",
            Line2 = "Covent Garden",
            TownOrCity = "LONDON",
            Region = "London",
            Postcode = OldPostcode,
        };

    // The targets - applications for two different years, one still a draft with no OrgId yet -
    // plus records that must never change: another organisation's application holding the same
    // old address text, and another organisation's domain record.
    private async Task<(ObjectId Y2027, ObjectId Y2026, ObjectId Draft, ObjectId Other)> SeedOldStateAsync()
    {
        var y2027 = await SeedAsync(Application());
        var y2026 = await SeedAsync(Application(year: 2026, status: ApplicationStatus.Submitted));
        var draft = await SeedAsync(Application(orgId: null, status: ApplicationStatus.Saved));
        var other = await SeedAsync(Application(orgId: 500039, reExId: "reex-500039"));
        await SeedOrganisationAsync(reExId: "reex-500039", number: 500039);
        return (y2027, y2026, draft, other);
    }

    private OrganisationAddressCorrectionMigration CreateMigration(
        bool enabled,
        bool apply = false,
        string? confirmedBy = "A Reviewer",
        bool registerPersistence = true,
        bool registerOrganisations = true,
        IAccreditationApplicationPersistence? applications = null,
        bool legacyWrites = true
    )
    {
        var services = new ServiceCollection();
        if (registerPersistence)
            services.AddSingleton<IAccreditationApplicationPersistence>(
                applications ?? _persistence
            );
        if (registerOrganisations)
            services.AddSingleton(_organisations);
        services.AddSingleton<IMongoDbClientFactory>(_factory);
        services.AddSingleton(Options.Create(new DomainModelConfig { LegacyWrites = legacyWrites }));
        return new OrganisationAddressCorrectionMigration(
            services.BuildServiceProvider(),
            Options.Create(
                new OrganisationAddressCorrectionOptions
                {
                    Enabled = enabled,
                    Apply = apply,
                    SpotCheckConfirmedBy = confirmedBy,
                }
            ),
            _logger
        );
    }

    private static Task<RunResult> RunAsync(OrganisationAddressCorrectionMigration migration) =>
        migration.RunAsync(TestContext.Current.CancellationToken);

    private async Task<List<BsonDocument>> SnapshotAsync()
    {
        var all = new List<BsonDocument>();
        foreach (var collection in new[] { _raw, _rawOrganisations })
            all.AddRange(
                await collection
                    .Find(FilterDefinition<BsonDocument>.Empty)
                    .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
                    .ToListAsync(TestContext.Current.CancellationToken)
            );
        return all;
    }

    private async Task<AccreditationApplicationModel> LoadAsync(ObjectId id) =>
        await _factory
            .GetCollection<AccreditationApplicationModel>(ApplicationsCollection)
            .Find(a => a.Id == id)
            .FirstAsync(TestContext.Current.CancellationToken);

    private static async Task<BsonDocument> ReadRawAsync(
        IMongoCollection<BsonDocument> collection,
        ObjectId id
    ) =>
        await collection
            .Find(Builders<BsonDocument>.Filter.Eq("_id", id))
            .FirstAsync(TestContext.Current.CancellationToken);

    private IEnumerable<string> Logged(LogLevel level) =>
        _logger.Entries.Where(e => e.LogLevel == level).Select(e => e.Message);

    private async Task AssertAbortsWithoutWritingAsync(string expectedError)
    {
        var before = await SnapshotAsync();

        var result = await RunAsync(CreateMigration(enabled: true, apply: true));

        result.Should().Be(RunResult.Aborted);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error).Should().Contain(m => m.Contains(expectedError));
        Logged(LogLevel.Error).Should().Contain(m => m.Contains("nothing has been written"));
        Logged(LogLevel.Information).Should().NotContain(m => m.Contains("APPLIED"));
    }

    [Fact]
    public async Task Disabled_is_a_no_op_that_never_resolves_the_persistence()
    {
        await SeedOldStateAsync();
        await SeedOrganisationAsync();
        var before = await SnapshotAsync();

        // No persistence registered: resolving it would throw.
        var result = await RunAsync(
            CreateMigration(enabled: false, apply: true, registerPersistence: false)
        );

        result.Should().Be(RunResult.Disabled);
        (await SnapshotAsync()).Should().Equal(before);
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Dry_run_logs_each_planned_correction_and_writes_nothing()
    {
        var (y2027, y2026, draft, _) = await SeedOldStateAsync();
        var organisation = await SeedOrganisationAsync();
        var before = await SnapshotAsync();

        var result = await RunAsync(CreateMigration(enabled: true, apply: false));

        result.Should().Be(RunResult.DryRun);
        (await SnapshotAsync()).Should().Equal(before);
        var planned = Logged(LogLevel.Information)
            .Where(m => m.Contains($"\"{OldAddress}\" -> \"{NewAddress}\""))
            .ToList();
        planned.Should().HaveCount(4).And.OnlyContain(m => m.Contains("DRY RUN"));
        planned.Should().ContainSingle(m => m.Contains(y2027.ToString()));
        planned.Should().ContainSingle(m => m.Contains(y2026.ToString()));
        planned.Should().ContainSingle(m => m.Contains(draft.ToString()));
        planned.Should().ContainSingle(m => m.Contains(organisation.ToString()));
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    [Fact]
    public async Task Apply_without_a_named_reviewer_stays_a_dry_run()
    {
        await SeedOldStateAsync();
        await SeedOrganisationAsync();
        var before = await SnapshotAsync();

        var result = await RunAsync(
            CreateMigration(enabled: true, apply: true, confirmedBy: " ")
        );

        result.Should().Be(RunResult.DryRun);
        (await SnapshotAsync()).Should().Equal(before);
        Logged(LogLevel.Error).Should().Contain(m => m.Contains("SpotCheckConfirmedBy"));
    }

    [Fact]
    public async Task Apply_corrects_the_address_and_postcode_on_every_year_and_the_domain_organisation()
    {
        var (y2027, y2026, draft, other) = await SeedOldStateAsync();
        var organisation = await SeedOrganisationAsync();

        var result = await RunAsync(CreateMigration(enabled: true, apply: true));

        result.Should().Be(RunResult.Applied);
        foreach (var id in new[] { y2027, y2026, draft })
        {
            var stored = await LoadAsync(id);
            stored!.CompanyRegisteredAddress.Should().Be(NewAddress);
            stored.CompanyRegisterAddressPostcode.Should().Be(NewPostcode);
        }

        var org = await ReadRawAsync(_rawOrganisations, organisation);
        org["formattedRegisteredAddress"].AsString.Should().Be(NewAddress);
        org["registeredAddress"]["postcode"].AsString.Should().Be(NewPostcode);
        Logged(LogLevel.Information)
            .Should()
            .Contain(m => m.Contains("APPLIED") && m.Contains("A Reviewer"));

        // Another organisation holding the same old text is not this organisation's to change.
        var untouched = await LoadAsync(other);
        untouched!.CompanyRegisteredAddress.Should().Be(OldAddress);
    }

    [Fact]
    public async Task Apply_changes_the_address_fields_and_nothing_else()
    {
        var (y2027, _, _, _) = await SeedOldStateAsync();
        var before = await LoadAsync(y2027);

        await RunAsync(CreateMigration(enabled: true, apply: true));

        var after = await LoadAsync(y2027);
        after!.CompanyRegisteredAddress.Should().Be(NewAddress);
        after.CompanyRegisterAddressPostcode.Should().Be(NewPostcode);
        after.OrganisationName.Should().Be(before!.OrganisationName);
        after.ApplicationStatus.Should().Be(before.ApplicationStatus);
        after.RegistrationReference.Should().Be(before.RegistrationReference);
        after.AccreditationReference.Should().Be(before.AccreditationReference);
        after.DateLastEdited.Should().Be(before.DateLastEdited);
        after.IsUkRegisteredAddress.Should().Be(before.IsUkRegisteredAddress);
        after.CaseManagementReference.Should().Be(before.CaseManagementReference);
    }

    [Fact]
    public async Task Running_it_again_after_an_apply_changes_nothing()
    {
        await SeedOldStateAsync();
        await SeedOrganisationAsync();
        await RunAsync(CreateMigration(enabled: true, apply: true));
        var afterFirst = await SnapshotAsync();
        _logger.Entries.Clear();

        var result = await RunAsync(CreateMigration(enabled: true, apply: true));

        result.Should().Be(RunResult.Applied);
        (await SnapshotAsync()).Should().Equal(afterFirst);
        Logged(LogLevel.Information).Should().Contain(m => m.Contains("already holds"));
        Logged(LogLevel.Information).Should().NotContain(m => m.Contains("APPLIED"));
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    [Fact]
    public async Task A_record_already_holding_the_new_address_is_skipped_and_the_rest_are_corrected()
    {
        var corrected = await SeedAsync(Application(address: NewAddress, postcode: NewPostcode));
        var pending = await SeedAsync(Application(year: 2026));
        var beforeCorrected = await ReadRawAsync(_raw, corrected);

        var result = await RunAsync(CreateMigration(enabled: true, apply: true));

        result.Should().Be(RunResult.Applied);
        (await ReadRawAsync(_raw, corrected)).Should().Equal(beforeCorrected);
        (await LoadAsync(pending))!
            .CompanyRegisteredAddress.Should()
            .Be(NewAddress);
    }

    [Fact]
    public async Task An_application_holding_no_address_is_left_alone()
    {
        var empty = await SeedAsync(
            Application(address: null, postcode: null, status: ApplicationStatus.Saved)
        );
        await SeedAsync(Application());
        var beforeEmpty = await ReadRawAsync(_raw, empty);

        var result = await RunAsync(CreateMigration(enabled: true, apply: true));

        result.Should().Be(RunResult.Applied);
        (await ReadRawAsync(_raw, empty)).Should().Equal(beforeEmpty);
    }

    [Fact]
    public async Task Stray_spaces_in_the_stored_address_still_match()
    {
        var spaced = await SeedAsync(
            Application(address: "71-75  Shelton Street, Covent Garden,  LONDON, London, WC2H 9JQ ")
        );

        var result = await RunAsync(CreateMigration(enabled: true, apply: true));

        result.Should().Be(RunResult.Applied);
        (await LoadAsync(spaced))!
            .CompanyRegisteredAddress.Should()
            .Be(NewAddress);
    }

    [Fact]
    public async Task A_postcode_only_domain_organisation_keeps_that_shape_with_the_new_postcode()
    {
        await SeedAsync(Application());
        var organisation = await SeedOrganisationAsync(postcodeOnly: true);

        await RunAsync(CreateMigration(enabled: true, apply: true));

        var org = await ReadRawAsync(_rawOrganisations, organisation);
        org["registeredAddress"]["postcode"].AsString.Should().Be(NewPostcode);
        org["registeredAddress"].AsBsonDocument.Names.Should().NotContain("line1");
    }

    [Fact]
    public async Task A_fully_structured_domain_organisation_is_rewritten_in_full()
    {
        await SeedAsync(Application());
        var organisation = await SeedOrganisationAsync(registered: FullOld());

        await RunAsync(CreateMigration(enabled: true, apply: true));

        var stored = await _factory
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .Find(o => o.Id == organisation)
            .FirstAsync(TestContext.Current.CancellationToken);
        stored.FormattedRegisteredAddress.Should().Be(NewAddress);
        stored.RegisteredAddress.Should().BeEquivalentTo(
            new PostalAddress
            {
                Line1 = "40 Ada Lewis House",
                Line2 = "1 Dalmeny Avenue",
                TownOrCity = "London",
                Region = null,
                Postcode = NewPostcode,
                Country = "England",
            }
        );
    }

    [Fact]
    public async Task Without_a_domain_model_the_applications_are_still_corrected()
    {
        var id = await SeedAsync(Application());

        var result = await RunAsync(
            CreateMigration(enabled: true, apply: true, registerOrganisations: false)
        );

        result.Should().Be(RunResult.Applied);
        (await LoadAsync(id))!
            .CompanyRegisteredAddress.Should()
            .Be(NewAddress);
        Logged(LogLevel.Information).Should().Contain(m => m.Contains("no domain model organisation"));
    }

    [Fact]
    public async Task Aborts_when_an_application_holds_an_address_that_is_neither_old_nor_new()
    {
        await SeedAsync(Application());
        await SeedAsync(Application(year: 2026, address: "1 Somewhere Else, Leeds, LS1 1AA"));

        await AssertAbortsWithoutWritingAsync("1 Somewhere Else");
    }

    [Fact]
    public async Task Aborts_when_an_application_holds_the_old_address_with_another_postcode()
    {
        await SeedAsync(Application(postcode: "LS1 1AA"));

        await AssertAbortsWithoutWritingAsync("LS1 1AA");
    }

    [Fact]
    public async Task Aborts_when_the_applications_hold_different_ReEx_organisation_ids()
    {
        await SeedAsync(Application());
        await SeedAsync(Application(year: 2026, reExId: "reex-somebody-else"));

        await AssertAbortsWithoutWritingAsync("different ReEx organisation ids");
    }

    [Fact]
    public async Task Aborts_when_an_application_under_the_same_ReEx_organisation_holds_another_OrgId()
    {
        await SeedAsync(Application());
        await SeedAsync(Application(orgId: 500099, year: 2026));

        await AssertAbortsWithoutWritingAsync("500099");
    }

    [Fact]
    public async Task Aborts_when_no_application_holds_either_address()
    {
        await SeedAsync(Application(address: null, postcode: null));

        await AssertAbortsWithoutWritingAsync("none of its");
    }

    [Fact]
    public async Task Aborts_when_there_is_no_application_at_all()
    {
        await AssertAbortsWithoutWritingAsync("no application");
    }

    [Fact]
    public async Task Aborts_when_the_domain_organisation_holds_another_address()
    {
        await SeedAsync(Application());
        await SeedOrganisationAsync(formatted: "9 Other Road, Leeds, LS1 1AA");

        await AssertAbortsWithoutWritingAsync("9 Other Road");
    }

    [Fact]
    public async Task Aborts_when_the_domain_organisation_holds_the_old_address_in_its_other_address()
    {
        await SeedAsync(Application());
        await SeedOrganisationAsync(address: FullOld());

        await AssertAbortsWithoutWritingAsync("Address [71-75 Shelton Street");
    }

    [Fact]
    public async Task Aborts_when_two_domain_organisations_match()
    {
        await SeedAsync(Application());
        // One matches by ReEx organisation id, the other by number: two documents, so refuse.
        await SeedOrganisationAsync(number: null);
        await SeedOrganisationAsync(reExId: "reex-other", number: 500038);

        await AssertAbortsWithoutWritingAsync("expected at most one");
    }

    [Fact]
    public async Task Hosted_start_runs_the_correction_in_the_background()
    {
        var id = await SeedAsync(Application());
        using var migration = CreateMigration(enabled: true, apply: true);

        await migration.StartAsync(TestContext.Current.CancellationToken);
        await migration.ExecuteTask!;

        (await LoadAsync(id)).CompanyRegisteredAddress.Should().Be(NewAddress);
    }

    [Fact]
    public async Task Hosted_start_logs_a_failure_instead_of_crashing_the_host()
    {
        // No persistence registered, so resolving it throws: the host must carry on.
        using var migration = CreateMigration(
            enabled: true,
            apply: true,
            registerPersistence: false
        );

        await migration.StartAsync(TestContext.Current.CancellationToken);
        await migration.ExecuteTask!;

        Logged(LogLevel.Error).Should().Contain(m => m.Contains("failed"));
    }

    // The real persistence for the lookups, but the guarded write answers (and optionally does
    // something first) as it would if the record had changed between planning and writing.
    private IAccreditationApplicationPersistence PersistenceWhoseWrites(
        Func<Task>? beforeWrite = null,
        bool miss = false
    )
    {
        var persistence = Substitute.For<IAccreditationApplicationPersistence>();
        persistence
            .GetByOrgIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                _persistence.GetByOrgIdAsync(call.ArgAt<int>(0), call.ArgAt<CancellationToken>(1))
            );
        persistence
            .GetByOrganisationAsync(Arg.Any<string>())
            .Returns(call => _persistence.GetByOrganisationAsync(call.ArgAt<string>(0)));
        persistence
            .UpdateFieldsAsync(
                Arg.Any<ObjectId>(),
                Arg.Any<FilterDefinition<AccreditationApplicationModel>?>(),
                Arg.Any<UpdateDefinition<AccreditationApplicationModel>>(),
                Arg.Any<IClientSessionHandle?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async call =>
            {
                if (beforeWrite is not null)
                {
                    await beforeWrite();
                }

                return miss
                    ? null
                    : await _persistence.UpdateFieldsAsync(
                        call.ArgAt<ObjectId>(0),
                        call.ArgAt<FilterDefinition<AccreditationApplicationModel>?>(1),
                        call.ArgAt<UpdateDefinition<AccreditationApplicationModel>>(2),
                        call.ArgAt<IClientSessionHandle?>(3),
                        call.ArgAt<CancellationToken>(4)
                    );
            });
        return persistence;
    }

    [Fact]
    public async Task An_application_that_changed_after_planning_is_reported_and_not_counted_as_written()
    {
        var id = await SeedAsync(Application());

        var result = await RunAsync(
            CreateMigration(
                enabled: true,
                apply: true,
                registerOrganisations: false,
                applications: PersistenceWhoseWrites(miss: true)
            )
        );

        result.Should().Be(RunResult.Applied);
        Logged(LogLevel.Error).Should().Contain(m => m.Contains("no longer holds"));
        Logged(LogLevel.Information).Should().NotContain(m => m.Contains("APPLIED"));
        (await LoadAsync(id)).CompanyRegisteredAddress.Should().Be(OldAddress);
    }

    [Fact]
    public async Task A_domain_organisation_that_changed_after_planning_is_not_overwritten()
    {
        var application = await SeedAsync(Application());
        var organisation = await SeedOrganisationAsync();
        const string edited = "5 Edited Close, Leeds, LS1 1AA";

        // The organisation is edited after planning, between the application writes and its own.
        var result = await RunAsync(
            CreateMigration(
                enabled: true,
                apply: true,
                applications: PersistenceWhoseWrites(async () =>
                    await _rawOrganisations.UpdateOneAsync(
                        Builders<BsonDocument>.Filter.Eq("_id", organisation),
                        Builders<BsonDocument>.Update.Set("formattedRegisteredAddress", edited),
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                )
            )
        );

        result.Should().Be(RunResult.Applied);
        (await LoadAsync(application)).CompanyRegisteredAddress.Should().Be(NewAddress);
        (await ReadRawAsync(_rawOrganisations, organisation))["formattedRegisteredAddress"]
            .AsString.Should()
            .Be(edited);
        Logged(LogLevel.Error).Should().Contain(m => m.Contains("domain model organisation") && m.Contains("no longer holds"));
    }

    [Fact]
    public async Task Aborts_when_the_domain_organisation_found_by_number_is_another_ReEx_organisation()
    {
        await SeedAsync(Application());
        await SeedOrganisationAsync(reExId: "reex-not-ours", number: 500038);

        await AssertAbortsWithoutWritingAsync("reex-not-ours");
    }

    [Fact]
    public async Task Aborts_when_an_application_holds_a_postcode_but_no_address()
    {
        await SeedAsync(Application());
        await SeedAsync(Application(year: 2026, address: null, postcode: OldPostcode));

        await AssertAbortsWithoutWritingAsync("and postcode \"WC2H 9JQ\"");
    }

    [Fact]
    public async Task Aborts_when_the_domain_organisation_holds_a_postcode_only_address_with_another_postcode()
    {
        await SeedAsync(Application());
        await SeedOrganisationAsync(registered: new PostalAddress { Postcode = "ZZ9 9ZZ" });

        await AssertAbortsWithoutWritingAsync("ZZ9 9ZZ");
    }

    [Fact]
    public async Task Aborts_when_the_domain_organisation_holds_a_structured_address_that_is_neither_old_nor_new()
    {
        await SeedAsync(Application());
        await SeedOrganisationAsync(
            registered: new PostalAddress { Line1 = "1 Elsewhere Road", Postcode = OldPostcode }
        );

        await AssertAbortsWithoutWritingAsync("1 Elsewhere Road");
    }

    [Fact]
    public async Task Apply_leaves_every_other_field_of_the_documents_as_they_were()
    {
        var application = await SeedAsync(Application());
        var organisation = await SeedOrganisationAsync(registered: FullOld());
        var beforeApplication = await ReadRawAsync(_raw, application);
        var beforeOrganisation = await ReadRawAsync(_rawOrganisations, organisation);

        await RunAsync(CreateMigration(enabled: true, apply: true));

        // The address fields, and the version and timestamp every guarded update bumps, are the
        // only differences: nothing else on either document moved.
        string[] applicationChanged =
        [
            "companyRegisteredAddress",
            "companyRegisterAddressPostcode",
            "version",
            "updatedAt",
        ];
        Without(await ReadRawAsync(_raw, application), applicationChanged)
            .Should()
            .Equal(Without(beforeApplication, applicationChanged));
        string[] organisationChanged = ["formattedRegisteredAddress", "registeredAddress"];
        Without(await ReadRawAsync(_rawOrganisations, organisation), organisationChanged)
            .Should()
            .Equal(Without(beforeOrganisation, organisationChanged));
    }

    private static BsonDocument Without(BsonDocument document, string[] names)
    {
        var copy = document.DeepClone().AsBsonDocument;
        foreach (var name in names)
        {
            copy.Remove(name);
        }

        return copy;
    }

    [Fact]
    public async Task Aborts_when_the_domain_organisation_found_by_ReEx_id_holds_another_number()
    {
        await SeedAsync(Application());
        await SeedOrganisationAsync(number: 500099);

        await AssertAbortsWithoutWritingAsync("number 500099");
    }

    [Fact]
    public async Task Aborts_when_the_old_address_is_held_in_a_postcode_only_other_address()
    {
        await SeedAsync(Application());
        await SeedOrganisationAsync(address: new PostalAddress { Postcode = OldPostcode });

        await AssertAbortsWithoutWritingAsync("WC2H 9JQ | ]");
    }

    [Fact]
    public async Task Running_it_again_after_an_apply_on_a_fully_structured_organisation_changes_nothing()
    {
        await SeedAsync(Application());
        await SeedOrganisationAsync(registered: FullOld());
        await RunAsync(CreateMigration(enabled: true, apply: true));
        var afterFirst = await SnapshotAsync();
        _logger.Entries.Clear();

        var result = await RunAsync(CreateMigration(enabled: true, apply: true));

        result.Should().Be(RunResult.Applied);
        (await SnapshotAsync()).Should().Equal(afterFirst);
        Logged(LogLevel.Information).Should().NotContain(m => m.Contains("APPLIED"));
        Logged(LogLevel.Error).Should().BeEmpty();
    }

    [Fact]
    public async Task An_organisation_with_no_formatted_address_is_not_given_one()
    {
        await SeedAsync(Application());
        var organisation = await SeedOrganisationAsync(formatted: null);

        var result = await RunAsync(CreateMigration(enabled: true, apply: true));

        result.Should().Be(RunResult.Applied);
        var stored = await ReadRawAsync(_rawOrganisations, organisation);
        stored.GetValue("formattedRegisteredAddress", BsonNull.Value).IsBsonNull.Should().BeTrue();
        stored["registeredAddress"]["postcode"].AsString.Should().Be(NewPostcode);
    }

    [Fact]
    public async Task The_guarded_organisation_write_changes_nothing_when_the_formatted_address_differs()
    {
        var organisation = await SeedOrganisationAsync();
        var before = await ReadRawAsync(_rawOrganisations, organisation);

        var changed = await _organisations.CorrectRegisteredAddressAsync(
            organisation,
            "5 Edited Close, Leeds, LS1 1AA",
            NewAddress,
            new PostalAddress { Postcode = NewPostcode },
            TestContext.Current.CancellationToken
        );

        changed.Should().BeFalse();
        (await ReadRawAsync(_rawOrganisations, organisation)).Should().Equal(before);
    }

    [Fact]
    public async Task The_guarded_organisation_write_with_no_expected_address_sets_only_the_structured_one()
    {
        var organisation = await SeedOrganisationAsync(formatted: null);

        var changed = await _organisations.CorrectRegisteredAddressAsync(
            organisation,
            null,
            null,
            new PostalAddress { Postcode = NewPostcode },
            TestContext.Current.CancellationToken
        );

        changed.Should().BeTrue();
        var stored = await ReadRawAsync(_rawOrganisations, organisation);
        stored.GetValue("formattedRegisteredAddress", BsonNull.Value).IsBsonNull.Should().BeTrue();
        stored["registeredAddress"]["postcode"].AsString.Should().Be(NewPostcode);
    }

    [Fact]
    public async Task The_dry_run_and_the_applied_log_name_the_stored_values_and_the_fields_set()
    {
        await SeedAsync(Application(address: NewAddress, postcode: OldPostcode));

        await RunAsync(CreateMigration(enabled: true, apply: true));

        // The address was already new: the log must say only the postcode changes, not "old -> new" for the address.
        Logged(LogLevel.Information)
            .Should()
            .Contain(m =>
                m.Contains("APPLIED")
                && m.Contains($"address \"{NewAddress}\" -> \"{NewAddress}\"")
                && m.Contains($"postcode \"{OldPostcode}\" -> \"{NewPostcode}\"")
            );
    }

    [Fact]
    public async Task Legacy_writes_off_skips_the_application_writes_and_still_corrects_the_organisation()
    {
        var application = await SeedAsync(Application());
        var organisation = await SeedOrganisationAsync();
        var before = await ReadRawAsync(_raw, application);

        var result = await RunAsync(CreateMigration(enabled: true, apply: true, legacyWrites: false));

        result.Should().Be(RunResult.Applied);
        (await ReadRawAsync(_raw, application)).Should().Equal(before);
        (await ReadRawAsync(_rawOrganisations, organisation))["formattedRegisteredAddress"]
            .AsString.Should()
            .Be(NewAddress);
        Logged(LogLevel.Information).Should().Contain(m => m.Contains("legacy writes are off"));
    }
}
