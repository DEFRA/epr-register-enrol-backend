using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Config;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Endpoints;

// RA-928: the manage page's "apply for <year> accreditation" banner offers only a year the seed
// will start. The years and the Start/Continue choice are the frontend's (RA-765): this year, then
// next year; Continue for a Saved or Started application; Start when the year has no live one. A
// year is offered only when ReaccreditationRule makes it a re-accreditation (a numbered approval
// held here for an earlier year).
public class ReaccreditationOfferEndpointTests : IClassFixture<AccreditationApplicationTestFactory>
{
    private const string OrganisationId = "org-123";
    private const string RegistrationId = "reg-1";
    private const int ThisYear = 2027;

    private readonly AccreditationApplicationTestFactory _factory;

    public ReaccreditationOfferEndpointTests(AccreditationApplicationTestFactory factory)
    {
        _factory = factory;
        _factory.FakePersistence.Clear();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void HeldHere(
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
            AccreditationReference =
                status == ApplicationStatus.Approved ? $"A{year % 100:D2}R0001230042PL" : null,
            CreatedAt = DateTime.UtcNow,
        };
        configure?.Invoke(app);
        _factory.FakePersistence.Seed(app);
    }

    // The backend's clock is in ThisYear unless a test says otherwise.
    private async Task<HttpResponseMessage> GetOffer(
        int clockYear = ThisYear,
        int currentYearOverride = 0,
        string materialType = "Plastic",
        string registrationId = RegistrationId
    )
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            [FeatureFlags.CurrentYearOverrideKey] =
                                currentYearOverride.ToString(),
                        }
                    )
            );
            builder.ConfigureTestServices(services =>
                services.AddSingleton<TimeProvider>(
                    new FakeTimeProvider(new DateTimeOffset(clockYear, 6, 1, 9, 0, 0, TimeSpan.Zero))
                )
            );
        });
        return await factory
            .CreateClient()
            .GetAsync(
                $"/api/v1/accreditation-applications/{OrganisationId}/{registrationId}/{materialType}/reaccreditation-offer",
                Ct
            );
    }

    private static async Task<JsonElement> Offer(HttpResponseMessage response)
    {
        response
            .StatusCode.Should()
            .Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.TryGetProperty("offer", out var offer).Should().BeTrue("offer is always present");
        return offer;
    }

    private static async Task ShouldOffer(HttpResponseMessage response, int year, string action)
    {
        var offer = await Offer(response);
        offer.ValueKind.Should().Be(JsonValueKind.Object);
        offer.GetProperty("year").GetInt32().Should().Be(year);
        offer.GetProperty("action").GetString().Should().Be(action);
    }

    private static async Task ShouldOfferNothing(HttpResponseMessage response) =>
        (await Offer(response)).ValueKind.Should().Be(JsonValueKind.Null);

    // --- Start -------------------------------------------------------------------------------

    [Fact]
    public async Task Last_years_numbered_approval_offers_to_start_this_year()
    {
        HeldHere(ThisYear - 1);

        await ShouldOffer(await GetOffer(), ThisYear, "Start");
    }

    // A lapse (RA-765): the approval held here can be from any earlier year.
    [Fact]
    public async Task An_older_numbered_approval_offers_to_start_this_year()
    {
        HeldHere(ThisYear - 3);

        await ShouldOffer(await GetOffer(), ThisYear, "Start");
    }

    [Theory]
    [InlineData(ApplicationStatus.Withdrawn)]
    [InlineData(ApplicationStatus.Rejected)]
    public async Task A_year_whose_only_application_is_not_live_is_offered_to_start(
        ApplicationStatus notLive
    )
    {
        HeldHere(ThisYear - 1);
        HeldHere(ThisYear, notLive);

        await ShouldOffer(await GetOffer(), ThisYear, "Start");
    }

    // --- Continue ----------------------------------------------------------------------------

    [Theory]
    [InlineData(ApplicationStatus.Saved)]
    [InlineData(ApplicationStatus.Started)]
    public async Task This_years_unsubmitted_application_is_offered_to_continue(
        ApplicationStatus draft
    )
    {
        HeldHere(ThisYear - 1);
        HeldHere(ThisYear, draft);

        await ShouldOffer(await GetOffer(), ThisYear, "Continue");
    }

    // The application the seed would return: the newest live one.
    [Fact]
    public async Task The_newest_live_application_decides_continue()
    {
        HeldHere(ThisYear - 1);
        HeldHere(
            ThisYear,
            ApplicationStatus.Submitted,
            a => a.CreatedAt = DateTime.UtcNow.AddDays(-1)
        );
        HeldHere(ThisYear, ApplicationStatus.Saved);

        await ShouldOffer(await GetOffer(), ThisYear, "Continue");
    }

    // --- next year ---------------------------------------------------------------------------

    [Theory]
    [InlineData(ApplicationStatus.Submitted)]
    [InlineData(ApplicationStatus.DulyMade)]
    [InlineData(ApplicationStatus.Queried)]
    [InlineData(ApplicationStatus.Updated)]
    [InlineData(ApplicationStatus.AwaitingDecision)]
    public async Task This_years_submitted_application_offers_to_start_next_year(
        ApplicationStatus submitted
    )
    {
        HeldHere(ThisYear - 1);
        HeldHere(ThisYear, submitted);

        await ShouldOffer(await GetOffer(), ThisYear + 1, "Start");
    }

    // ext-test's case: the 2027 accreditation was approved here, so 2028 is offered.
    [Fact]
    public async Task This_years_numbered_approval_offers_to_start_next_year()
    {
        HeldHere(ThisYear);

        await ShouldOffer(await GetOffer(), ThisYear + 1, "Start");
    }

    [Fact]
    public async Task Next_years_unsubmitted_application_is_offered_to_continue()
    {
        HeldHere(ThisYear);
        HeldHere(ThisYear + 1, ApplicationStatus.Started);

        await ShouldOffer(await GetOffer(), ThisYear + 1, "Continue");
    }

    // --- no offer ----------------------------------------------------------------------------

    // ReEx alone could seed a first application, but the banner never offers one.
    [Fact]
    public async Task Nothing_held_here_offers_nothing()
    {
        await ShouldOfferNothing(await GetOffer());
    }

    [Theory]
    [InlineData(ApplicationStatus.Withdrawn)]
    [InlineData(ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Submitted)]
    public async Task An_earlier_application_never_approved_offers_nothing(ApplicationStatus status)
    {
        HeldHere(ThisYear - 1, status);

        await ShouldOfferNothing(await GetOffer());
    }

    // Approved before RA-927: the seed refuses (409), so the banner doesn't offer it.
    [Fact]
    public async Task A_numberless_latest_approval_offers_nothing()
    {
        HeldHere(ThisYear - 2);
        HeldHere(ThisYear - 1, configure: a => a.AccreditationReference = null);

        await ShouldOfferNothing(await GetOffer());
    }

    // This year can't be started (approved); next year renews this year's numberless approval.
    [Fact]
    public async Task This_years_numberless_approval_offers_nothing()
    {
        HeldHere(ThisYear - 1);
        HeldHere(ThisYear, configure: a => a.AccreditationReference = null);

        await ShouldOfferNothing(await GetOffer());
    }

    [Theory]
    [InlineData(ApplicationStatus.Submitted)]
    [InlineData(ApplicationStatus.Approved)]
    public async Task Live_applications_for_both_years_offer_nothing(ApplicationStatus status)
    {
        HeldHere(ThisYear - 1);
        HeldHere(ThisYear, status);
        HeldHere(ThisYear + 1, status);

        await ShouldOfferNothing(await GetOffer());
    }

    [Fact]
    public async Task An_approval_for_another_registration_or_material_offers_nothing()
    {
        HeldHere(ThisYear - 1, configure: a => a.RegistrationId = "reg-2");
        HeldHere(ThisYear - 1, configure: a => a.MaterialType = MaterialType.Steel);

        await ShouldOfferNothing(await GetOffer());
    }

    // --- current year override --------------------------------------------------------------

    // The clock is a year behind the override; without it, ThisYear - 1 would be offered (see below).
    [Fact]
    public async Task The_current_year_override_moves_the_years_offered()
    {
        HeldHere(ThisYear - 2);

        await ShouldOffer(
            await GetOffer(clockYear: ThisYear - 1, currentYearOverride: ThisYear),
            ThisYear,
            "Start"
        );
    }

    // Without the override the clock's year (ThisYear - 1) is offered: it has no live application.
    [Fact]
    public async Task Without_the_override_the_clocks_year_is_offered()
    {
        HeldHere(ThisYear - 2);

        await ShouldOffer(await GetOffer(clockYear: ThisYear - 1), ThisYear - 1, "Start");
    }

    // --- bad input, as the seed --------------------------------------------------------------

    [Fact]
    public async Task An_unknown_material_is_a_bad_request()
    {
        (await GetOffer(materialType: "glass_re_melt"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("undefined")]
    [InlineData("null")]
    public async Task An_unset_registration_id_is_a_bad_request(string registrationId)
    {
        (await GetOffer(registrationId: registrationId))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_material_is_matched_whatever_its_case()
    {
        HeldHere(ThisYear - 1);

        await ShouldOffer(await GetOffer(materialType: "plastic"), ThisYear, "Start");
    }
}
