using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.ReEx;
using FluentAssertions;
using MongoDB.Bson;
using NSubstitute;
using NSubstitute.ClearExtensions;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Endpoints;

// RA-765/RA-928: seeding year Y for a registration with an approval held here (the latest Approved
// application for the same organisation, registration and material before Y) is a re-accreditation:
// it copies the registration's ReEx accreditation, whichever earlier year it is from, as ReEx keeps
// one per registration. With no approval held here it is a first application, from ReEx's
// accreditation for Y-1 only. An approval held here without an accreditation number (approved
// before RA-927) can't be renewed, so seeding is refused.
public class SeedFromLatestGrantedAccreditationEndpointTests
    : IClassFixture<AccreditationApplicationTestFactory>
{
    private const string OrganisationId = "org-123";
    private const string RegistrationId = "reg-1";
    private const int Year = 2029;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly AccreditationApplicationTestFactory _factory;
    private readonly HttpClient _client;

    public SeedFromLatestGrantedAccreditationEndpointTests(
        AccreditationApplicationTestFactory factory
    )
    {
        _factory = factory;
        _client = factory.CreateClient();
        _factory.FakePersistence.Clear();
        _factory.MockReExAdapter.ClearSubstitute(ClearOptions.All);
        // ReEx holds nothing unless a test says it holds an accreditation.
        ReExGives(
            ReExResult<ReExAccreditationDto>.Fail(
                new ReExError(ReExErrorKind.NotFound, "No accreditation for year"),
                404
            ),
            validFromYear: null
        );
    }

    private static string NumberFor(int year) => $"A{year % 100:D2}ER0001230042PL";

    // ReEx's one accreditation for the registration, valid from validFromYear (any year when null),
    // answering the exact-year lookup and the earlier-year lookup as the real adapter does.
    private void ReExGives(ReExResult<ReExAccreditationDto> result, int? validFromYear)
    {
        _factory
            .MockReExAdapter.GetAccreditationAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<MaterialType>(),
                Arg.Is<int>(year => validFromYear == null || year == validFromYear),
                Arg.Any<OverseasSitesNotFound>()
            )
            .Returns(Task.FromResult(result));
        _factory
            .MockReExAdapter.GetAccreditationBeforeAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<MaterialType>(),
                Arg.Is<int>(before => validFromYear == null || validFromYear < before)
            )
            .Returns(Task.FromResult(result));
    }

    private void ReExHolds(int year) =>
        ReExGives(
            ReExResult<ReExAccreditationDto>.Success(
                new ReExAccreditationDto
                {
                    RegistrationStatus = RegistrationStatus.Approved,
                    AccreditationId = $"reex-acc-{year}",
                    AccreditationNumber = NumberFor(year),
                    OrganisationId = OrganisationId,
                    MaterialType = MaterialType.Plastic,
                    Year = year,
                    OrganisationName = "Lapsed Ltd",
                    // The accreditation-number endpoint needs one to issue a number.
                    RegistrationReference = "R26ER0001239999PL",
                    OverseasSites = [],
                },
                200
            ),
            year
        );

    private void ReExFails(int year) =>
        ReExGives(
            ReExResult<ReExAccreditationDto>.Fail(
                new ReExError(ReExErrorKind.ServerError, "ReEx is down"),
                502
            ),
            year
        );

    private AccreditationApplicationModel HeldHere(
        int year,
        ApplicationStatus status = ApplicationStatus.Approved,
        Action<AccreditationApplicationModel>? configure = null
    )
    {
        var app = new AccreditationApplicationModel
        {
            Id = ObjectId.GenerateNewId(),
            OrganisationId = OrganisationId,
            RegistrationId = RegistrationId,
            MaterialType = MaterialType.Plastic,
            Year = year,
            ApplicationStatus = status,
            AccreditationReference = NumberFor(year),
        };
        configure?.Invoke(app);
        _factory.FakePersistence.Seed(app);
        return app;
    }

    private void HeldHereWithoutANumber(int year) =>
        HeldHere(year, configure: a => a.AccreditationReference = null);

    private Task<HttpResponseMessage> PostSeed() =>
        _client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/{OrganisationId}/{RegistrationId}/Plastic/seed",
            new SeedRequest { Year = Year },
            cancellationToken: TestContext.Current.CancellationToken
        );

    private static async Task<AccreditationApplicationModel> Created(HttpResponseMessage response)
    {
        response
            .StatusCode.Should()
            .Be(
                HttpStatusCode.Created,
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
            );
        return (
            await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
                JsonOptions,
                TestContext.Current.CancellationToken
            )
        )!;
    }

    private static void ShouldBeSeededFrom(AccreditationApplicationModel created, int sourceYear)
    {
        created.Year.Should().Be(Year);
        created.SourceYear.Should().Be(sourceYear);
        created.SourceReExAccreditationId.Should().Be($"reex-acc-{sourceYear}");
        created
            .LastYearsAccreditationNumber.Should()
            .BeEquivalentTo(
                new AccreditationNumberForYearModel
                {
                    Year = sourceYear,
                    AccreditationNumber = NumberFor(sourceYear),
                }
            );
    }

    private async Task NothingIsCreated(string because)
    {
        (await _factory.FakePersistence.GetByOrganisationAsync(OrganisationId))
            .Should()
            .OnlyContain(a => a.Year < Year, because);
    }

    // --- re-accreditation: a numbered approval is held here --------------------------------------

    // (a) ReEx keeps the accreditation the approval held here was seeded from.
    [Fact]
    public async Task Last_years_approval_held_here_seeds_from_ReEx_s_accreditation_for_the_year_before()
    {
        HeldHere(Year - 1);
        ReExHolds(Year - 2);

        ShouldBeSeededFrom(await Created(await PostSeed()), Year - 2);
    }

    // (b)
    [Fact]
    public async Task Last_years_approval_held_here_seeds_from_ReEx_s_accreditation_for_last_year()
    {
        HeldHere(Year - 1);
        ReExHolds(Year - 1);

        ShouldBeSeededFrom(await Created(await PostSeed()), Year - 1);
    }

    [Fact]
    public async Task A_lapsed_accreditation_seeds_from_ReEx_s_accreditation_whichever_earlier_year_it_is_from()
    {
        HeldHere(Year - 2);
        ReExHolds(Year - 3);

        ShouldBeSeededFrom(await Created(await PostSeed()), Year - 3);
    }

    [Fact]
    public async Task A_lapsed_accreditation_seeds_from_ReEx_s_accreditation_from_after_it()
    {
        HeldHere(Year - 2);
        ReExHolds(Year - 1);

        ShouldBeSeededFrom(await Created(await PostSeed()), Year - 1);
    }

    [Fact]
    public async Task ReEx_s_accreditation_for_the_year_itself_is_not_a_source()
    {
        HeldHere(Year - 1);
        ReExHolds(Year);

        var response = await PostSeed();

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await NothingIsCreated("ReEx holds no accreditation from an earlier year");
    }

    [Fact]
    public async Task When_ReEx_holds_no_earlier_accreditation_seeding_fails_as_before()
    {
        HeldHere(Year - 2);

        var response = await PostSeed();

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await NothingIsCreated("only the earlier approval is held");
    }

    [Fact]
    public async Task When_ReEx_fails_seeding_returns_502()
    {
        HeldHere(Year - 1);
        ReExFails(Year - 2);

        var response = await PostSeed();

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    // AC6: it still renews last year's number approved here, not the older one ReEx holds.
    [Fact]
    public async Task Seeded_from_the_year_before_last_it_is_a_continuous_renewal_of_last_years_approval()
    {
        HeldHere(Year - 1);
        ReExHolds(Year - 2);
        var seeded = await PostSeed();
        seeded.StatusCode.Should().Be(HttpStatusCode.Created);
        var applicationId = (
            await seeded.Content.ReadFromJsonAsync<JsonElement>(
                TestContext.Current.CancellationToken
            )
        )
            .GetProperty("applicationId")
            .GetString();

        var response = await _client.PostAsync(
            $"/api/v1/accreditation-applications/{OrganisationId}/{applicationId}/accreditation-number",
            content: null,
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (
            await response.Content.ReadFromJsonAsync<AccreditationApplicationModel>(
                JsonOptions,
                TestContext.Current.CancellationToken
            )
        )!
            .AccreditationReference.Should()
            .Be(NumberFor(Year), "last year's number carried on to this year");
    }

    // --- not allowed: the latest approval held here has no number --------------------------------

    // (c)
    [Fact]
    public async Task An_approval_held_here_without_a_number_is_refused_without_asking_ReEx()
    {
        HeldHereWithoutANumber(Year - 1);
        ReExHolds(Year - 1);

        var response = await PostSeed();

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await NothingIsCreated("the approval can't be renewed without its number");
        _factory.MockReExAdapter.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_latest_approval_held_here_decides_when_it_has_no_number()
    {
        HeldHere(Year - 3);
        HeldHereWithoutANumber(Year - 2);
        ReExHolds(Year - 1);

        (await PostSeed()).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task The_latest_approval_held_here_decides_when_it_has_a_number()
    {
        HeldHereWithoutANumber(Year - 3);
        HeldHere(Year - 2);
        ReExHolds(Year - 2);

        ShouldBeSeededFrom(await Created(await PostSeed()), Year - 2);
    }

    // --- first application: nothing approved held here -------------------------------------------

    // (d)
    [Fact]
    public async Task With_nothing_held_here_seeds_from_last_years_ReEx_accreditation_as_before()
    {
        ReExHolds(Year - 1);

        ShouldBeSeededFrom(await Created(await PostSeed()), Year - 1);
    }

    // (d)
    [Fact]
    public async Task With_nothing_held_here_an_earlier_ReEx_accreditation_is_not_a_source()
    {
        ReExHolds(Year - 2);

        var response = await PostSeed();

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await NothingIsCreated("a first application needs last year's accreditation");
    }

    // Only an Approved application counts; anything else leaves it a first application.
    [Theory]
    [InlineData(ApplicationStatus.Withdrawn)]
    [InlineData(ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Submitted)]
    public async Task An_earlier_application_that_was_not_approved_leaves_it_a_first_application(
        ApplicationStatus status
    )
    {
        HeldHere(Year - 1, status);
        ReExHolds(Year - 1);

        ShouldBeSeededFrom(await Created(await PostSeed()), Year - 1);
    }

    [Theory]
    [InlineData(ApplicationStatus.Withdrawn)]
    [InlineData(ApplicationStatus.Rejected)]
    public async Task An_earlier_application_that_was_not_approved_does_not_make_an_earlier_ReEx_year_a_source(
        ApplicationStatus status
    )
    {
        HeldHere(Year - 1, status);
        ReExHolds(Year - 2);

        (await PostSeed()).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_approval_for_another_registration_or_material_is_not_held_here()
    {
        HeldHere(Year - 1, configure: a => a.RegistrationId = "reg-other");
        HeldHere(
            Year - 1,
            configure: a =>
            {
                a.MaterialType = MaterialType.Steel;
                a.AccreditationReference = null;
            }
        );
        ReExHolds(Year - 2);

        (await PostSeed()).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task With_no_accreditation_anywhere_seeding_fails_as_before()
    {
        var response = await PostSeed();

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _factory.FakePersistence.GetByOrganisationAsync(OrganisationId))
            .Should()
            .BeEmpty();
    }

    // --- a live application ----------------------------------------------------------------------

    // (f) AC7: returned unchanged, before the rule or ReEx are consulted.
    [Fact]
    public async Task A_live_application_for_the_year_is_returned_unchanged()
    {
        HeldHereWithoutANumber(Year - 1);
        var live = HeldHere(
            Year,
            ApplicationStatus.Saved,
            a => a.AccreditationReference = null
        );

        var response = await PostSeed();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (
            await response.Content.ReadFromJsonAsync<JsonElement>(
                TestContext.Current.CancellationToken
            )
        )
            .GetProperty("applicationId")
            .GetString()
            .Should()
            .Be(live.Id.ToString());
        _factory.MockReExAdapter.ReceivedCalls().Should().BeEmpty();
    }
}
