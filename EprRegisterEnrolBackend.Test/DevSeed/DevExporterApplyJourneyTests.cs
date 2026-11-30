using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EprRegisterEnrolBackend.Test.DevSeed;

// RA-765: the manage page and the apply page find a registration by its number, and starting an application refreshes
// that registration from ReEx. Driven through the real host, dev seed, stub ReEx and dual-write, so a refresh that
// changes what the dev seed wrote fails here rather than as a 404 on those pages.
public sealed class DevExporterApplyJourneyTests(MongoIntegrationFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every registration the dev seed accredits, with the year, as an offset from the clock's, to apply for.
    public static TheoryData<int, bool, int> Registrations()
    {
        var registrations = new TheoryData<int, bool, int>();
        foreach (var org in DevExporterOrg.All)
        {
            if (org.Applications.Count > 0)
                registrations.Add(org.OrgId, false, SeedableYearOffset(org));
            if (org.Reprocessor is not null)
                registrations.Add(org.OrgId, true, 1);
        }
        return registrations;
    }

    // The first year from this one with no live application, as a live one is returned rather than seeded. It is the
    // year the banner offers, except that 50027 has applied for both, so is offered none.
    private static int SeedableYearOffset(DevExporterOrg org) =>
        Enumerable
            .Range(0, 3)
            .First(offset =>
                org.Applications.All(a =>
                    a.YearOffset != offset || a.Status is ApplicationStatus.Rejected or ApplicationStatus.Withdrawn
                )
            );

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task StartingAnApplication_KeepsTheRegistrationFoundByItsNumber(
        int orgId,
        bool reprocessor,
        int yearOffset
    )
    {
        var org = DevExporterOrg.Find(orgId)!;
        var thisYear = DateTime.UtcNow.Year;
        var number = reprocessor
            ? org.Reprocessor!.RegistrationNumberFor(thisYear)
            : org.RegistrationNumberFor(thisYear);
        var registrationId = reprocessor ? org.Reprocessor!.RegistrationId : org.RegistrationId;
        var material = reprocessor ? org.Reprocessor!.Material : DevExporterOrg.Material;
        var process = reprocessor ? org.Reprocessor!.GlassRecyclingProcess : null;
        using var factory = Factory();
        using var client = factory.CreateClient();
        // The host starts without waiting for its dev seed.
        await factory
            .Services.GetServices<IHostedService>()
            .OfType<DevExporterAccreditationSeedService>()
            .Single()
            .ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var before = await StatusByNumber(client, orgId, number);
        using var seeded = await client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/{orgId}/{registrationId}/{material}/seed",
            new { year = thisYear + yearOffset },
            Ct
        );
        var after = await StatusByNumber(client, orgId, number);

        seeded.StatusCode.Should().Be(HttpStatusCode.Created, await seeded.Content.ReadAsStringAsync(Ct));
        before.GetProperty("registrationId").GetString().Should().Be(registrationId.ToString());
        GlassProcess(before).Should().Be(process is null ? null : "glass_re_melt");
        after.GetRawText().Should().Be(before.GetRawText());
        // Without a refresh the number could not have changed, and this would prove nothing.
        var registration = await factory
            .Services.GetRequiredService<RegistrationVersionStore>()
            .FindCurrentByReExRegistrationIdAsync(registrationId.ToString(), Ct);
        registration!.Version.Should().BeGreaterThan(1);
    }

    private EphemeralMongoTestFactory Factory() =>
        new(
            fixture,
            "dev_exporter_apply",
            Environments.Development,
            new Dictionary<string, string?>
            {
                [DevExporterAccreditationSeedService.ConfigKey] = "true",
                [FeatureFlags.InYearChangesEnabledKey] = "true",
                ["DomainModel:ExpandEnabled"] = "true",
                ["DomainModel:DualWriteSeed"] = "true",
            }
        );

    private static async Task<JsonElement> StatusByNumber(HttpClient client, int orgId, string number)
    {
        using var response = await client.GetAsync(
            $"/api/v1/registrations/by-number/{number}/status?organisationId={orgId}",
            Ct
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"registration {number} should be found");
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static string? GlassProcess(JsonElement status) =>
        status.TryGetProperty("glassRecyclingProcess", out var process) ? process.GetString() : null;
}
