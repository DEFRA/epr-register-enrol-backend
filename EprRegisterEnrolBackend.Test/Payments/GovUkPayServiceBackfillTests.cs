using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using RunResult = EprRegisterEnrolBackend.Payments.GovUkPayServiceBackfill.RunResult;

namespace EprRegisterEnrolBackend.Test.Payments;

// RA-860: card payments stored before each recorded its GOV.UK Pay service. Raw documents, as the pre-RA-860 code
// wrote them, against the real (ephemeral) server, so the backfill's own filter and update are what is tested.
public sealed class GovUkPayServiceBackfillTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _factory;
    private readonly IMongoCollection<BsonDocument> _raw;
    private readonly CapturingLogger<GovUkPayServiceBackfill> _logger = new();

    public GovUkPayServiceBackfillTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ra860_backfill");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _raw = _factory.GetCollection<BsonDocument>(PaymentPersistence.CollectionName);
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private GovUkPayServiceBackfill Backfill(bool enabled = true, bool apply = true) =>
        new(
            _factory,
            Options.Create(new GovUkPayServiceBackfillOptions { Enabled = enabled, Apply = apply }),
            _logger
        );

    // A payment as stored: a card payment's govUkPay block has a service only from RA-860 on.
    private static BsonDocument Payment(string id, string method, string? service = null, bool hasService = false)
    {
        var payment = new BsonDocument
        {
            { "_id", id },
            { "version", 3L },
            { "organisationId", "50039" },
            { "method", method },
            { "updatedAt", new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc) },
        };
        if (method == nameof(PaymentMethod.GovUkPay))
        {
            var govUkPay = new BsonDocument { { "paymentId", $"gp-{id}" }, { "account", "test" } };
            if (hasService)
                govUkPay["service"] = service is null ? BsonNull.Value : service;
            payment["govUkPay"] = govUkPay;
        }
        else
            payment["govUkPay"] = BsonNull.Value;
        return payment;
    }

    private async Task SeedAsync() =>
        await _raw.InsertManyAsync(
            [
                Payment("legacy-card", nameof(PaymentMethod.GovUkPay)),
                Payment("null-service-card", nameof(PaymentMethod.GovUkPay), service: null, hasService: true),
                Payment("welsh-card", nameof(PaymentMethod.GovUkPay), service: "NRW", hasService: true),
                Payment("bank-transfer", nameof(PaymentMethod.Offline)),
            ],
            cancellationToken: Ct
        );

    private async Task<BsonDocument> StoredAsync(string id) =>
        await _raw.Find(Builders<BsonDocument>.Filter.Eq("_id", id)).SingleAsync(Ct);

    private async Task<BsonValue?> ServiceAsync(string id) =>
        (await StoredAsync(id))["govUkPay"] is BsonDocument govUkPay && govUkPay.TryGetValue("service", out var service)
            ? service
            : null;

    [Fact]
    public async Task Does_nothing_when_off()
    {
        await SeedAsync();

        var outcome = await Backfill(enabled: false).RunAsync(Ct);

        outcome.Result.Should().Be(RunResult.Disabled);
        (await ServiceAsync("legacy-card")).Should().BeNull();
    }

    [Fact]
    public async Task A_dry_run_counts_the_card_payments_with_no_service_and_writes_nothing()
    {
        await SeedAsync();

        var outcome = await Backfill(apply: false).RunAsync(Ct);

        outcome.Should().Be(new GovUkPayServiceBackfill.Outcome(RunResult.DryRun, 2));
        (await ServiceAsync("legacy-card")).Should().BeNull();
        (await StoredAsync("legacy-card"))["version"].AsInt64.Should().Be(3);
    }

    [Fact]
    public async Task Sets_the_England_service_on_card_payments_with_none_and_bumps_their_version()
    {
        await SeedAsync();

        var outcome = await Backfill().RunAsync(Ct);

        outcome.Should().Be(new GovUkPayServiceBackfill.Outcome(RunResult.Applied, 2));
        foreach (var id in new[] { "legacy-card", "null-service-card" })
        {
            (await ServiceAsync(id))!.AsString.Should().Be("EA");
            (await StoredAsync(id))["version"].AsInt64.Should().Be(4, "a copy read before the backfill can't be saved over it");
        }
        (await StoredAsync("legacy-card"))["updatedAt"]
            .ToUniversalTime()
            .Should()
            .Be(new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task Leaves_a_recorded_service_and_offline_payments_alone()
    {
        await SeedAsync();

        await Backfill().RunAsync(Ct);

        (await ServiceAsync("welsh-card"))!.AsString.Should().Be("NRW");
        (await StoredAsync("welsh-card"))["version"].AsInt64.Should().Be(3);
        (await StoredAsync("bank-transfer"))["govUkPay"].IsBsonNull.Should().BeTrue();
    }

    [Fact]
    public async Task Running_it_again_finds_nothing_more_to_do()
    {
        await SeedAsync();
        await Backfill().RunAsync(Ct);

        var again = await Backfill().RunAsync(Ct);

        again.Payments.Should().Be(0);
    }
}
