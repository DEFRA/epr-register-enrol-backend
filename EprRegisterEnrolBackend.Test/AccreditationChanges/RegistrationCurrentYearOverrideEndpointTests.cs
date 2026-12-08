using System.Net;
using System.Net.Http.Json;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// A test environment whose data is all for next year sets the current year override: while the backend clock is still
// in 2026 (the factory pins it), a registration-only operator's view and new drafts take the override's year.
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    private const string NextYear = "2027";

    [Fact]
    public async Task CurrentYearOverride_TheViewIsForTheOverridesYear()
    {
        using var factory = Factory(currentYearOverride: NextYear);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        var view = await GetView(client);

        view.GetProperty("year").GetInt32().Should().Be(2027);
    }

    [Fact]
    public async Task CurrentYearOverride_ANewDraftIsForTheOverridesYear()
    {
        using var factory = Factory(currentYearOverride: NextYear);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        var response = await client.PostAsJsonAsync(NewSitesPath, new { siteName = "Lisbon Plastics" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await StoredDraft(factory))!.Year.Should().Be(2027);
    }
}
