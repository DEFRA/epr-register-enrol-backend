using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: an alignment's new IDs written to the legacy applications: every changed site, and its undo copies, guarded
// on each application's version.
public sealed class OrsIdLegacyWriterTests : IDisposable
{
    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _factory;
    private readonly AccreditationApplicationPersistence _persistence;

    public OrsIdLegacyWriterTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ors_id_legacy_writer");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new AccreditationApplicationPersistence(_factory, NullLoggerFactory.Instance);
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OverseasSiteModel Site(int siteId, string? orsId, params string[] previousOrsIds) =>
        new()
        {
            SiteId = siteId,
            OrsId = orsId,
            SiteName = $"Site {siteId}",
            PreviousSites = [.. previousOrsIds.Select(id => new OverseasSiteModel { SiteId = siteId, OrsId = id, SiteName = "Before" })],
        };

    private async Task<AccreditationApplicationModel> ApplicationAsync(int year, params OverseasSiteModel[] sites)
    {
        var application = new AccreditationApplicationModel
        {
            OrganisationId = "org-1",
            RegistrationId = "reg-1",
            MaterialType = MaterialType.Plastic,
            Year = year,
            OverseasSites = new AccreditationApplicationOverseasSites { Sites = [.. sites] },
        };
        await _persistence.CreateAsync(application);
        return await ReloadAsync(application);
    }

    private async Task<AccreditationApplicationModel> ReloadAsync(AccreditationApplicationModel application) =>
        (await _persistence.GetByIdAsync("org-1", application.Id!.Value.ToString()))!;

    private static Dictionary<string, string> NewIds(params (string Old, string New)[] changes) =>
        changes.ToDictionary(c => c.Old, c => c.New);

    [Fact]
    public async Task WriteAsync_RewritesEveryChangedSiteAndItsUndoCopies_InEveryApplication()
    {
        var y2026 = await ApplicationAsync(2026, Site(7, "007"), Site(2, "002"));
        var y2027 = await ApplicationAsync(2027, Site(7, "007", "007"), Site(3, null));

        await OrsIdLegacyWriter.WriteAsync(_persistence, [y2026, y2027], NewIds(("007", "003")), null, Ct);

        var after2026 = await ReloadAsync(y2026);
        var after2027 = await ReloadAsync(y2027);
        after2026.OverseasSites!.Sites.Select(s => s.OrsId).Should().Equal("003", "002");
        after2027.OverseasSites!.Sites.Select(s => s.OrsId).Should().Equal("003", null);
        after2027.OverseasSites.Sites[0].PreviousSites.Single().OrsId.Should().Be("003");
        after2026.OverseasSites.Sites[0].SiteId.Should().Be(7);
        after2026.Version.Should().Be(y2026.Version + 1);
    }

    [Fact]
    public async Task WriteAsync_SwapsTwoSitesIds_InOneApplication()
    {
        var application = await ApplicationAsync(2027, Site(1, "001"), Site(2, "002"));

        await OrsIdLegacyWriter.WriteAsync(_persistence, [application], NewIds(("001", "002"), ("002", "001")), null, Ct);

        (await ReloadAsync(application)).OverseasSites!.Sites.Select(s => s.OrsId).Should().Equal("002", "001");
    }

    [Fact]
    public async Task WriteAsync_LeavesAnApplicationWithNothingToChangeAlone()
    {
        var application = await ApplicationAsync(2027, Site(2, "002"));

        await OrsIdLegacyWriter.WriteAsync(_persistence, [application], NewIds(("007", "003")), null, Ct);

        (await ReloadAsync(application)).Version.Should().Be(application.Version);
    }

    // RA-867 review: applications written before RA-516 have no version field at all, and the alignment exists
    // mostly to correct such historical data.
    [Fact]
    public async Task WriteAsync_CorrectsAnApplicationStoredWithNoVersionField()
    {
        var application = await ApplicationAsync(2026, Site(7, "007"));
        await _factory
            .GetCollection<MongoDB.Bson.BsonDocument>("accreditationApplications")
            .UpdateOneAsync(
                Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_id", application.Id!.Value),
                Builders<MongoDB.Bson.BsonDocument>.Update.Unset("version"),
                cancellationToken: Ct
            );
        var unversioned = await ReloadAsync(application);

        await OrsIdLegacyWriter.WriteAsync(_persistence, [unversioned], NewIds(("007", "003")), null, Ct);

        (await ReloadAsync(application)).OverseasSites!.Sites.Single().OrsId.Should().Be("003");
    }

    [Fact]
    public async Task WriteAsync_RefusesAConcurrentChange_AndWritesNothingToThatApplication()
    {
        var application = await ApplicationAsync(2027, Site(7, "007"));
        await _persistence.UpdateFieldsAsync(
            application.Id!.Value,
            null,
            Builders<AccreditationApplicationModel>.Update.Set(a => a.OrganisationName, "Moved on"),
            cancellationToken: Ct
        );

        var write = () => OrsIdLegacyWriter.WriteAsync(_persistence, [application], NewIds(("007", "003")), null, Ct);

        (await write.Should().ThrowAsync<OrsIdAlignmentRefusedException>()).Which.Problem.Code.Should().Be("concurrent_change");
        (await ReloadAsync(application)).OverseasSites!.Sites.Single().OrsId.Should().Be("007");
    }
}
