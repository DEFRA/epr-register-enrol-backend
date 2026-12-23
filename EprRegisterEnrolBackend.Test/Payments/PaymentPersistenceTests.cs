using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.Payments;

// RA-600: the payments collection against a real (ephemeral) server: that it is created, and the unique indexes that
// stop an application being paid twice or two attempts running at once, which a fake can't prove.
public sealed class PaymentPersistenceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestMongoDbClientFactory _factory;
    private readonly string _databaseName;
    private readonly PaymentPersistence _persistence;

    public PaymentPersistenceTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("payments");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new PaymentPersistence(_factory, NullLoggerFactory.Instance);
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static readonly Guid ItemA = Guid.NewGuid();
    private static readonly Guid ItemB = Guid.NewGuid();

    private static PaymentRecord Payment(
        bool finished,
        bool paid,
        DateTime? createdAt = null,
        string? token = null,
        params Guid[] items
    ) =>
        new()
        {
            PaymentId = Guid.NewGuid().ToString(),
            OrganisationId = "50019",
            Purpose = "OrsChange",
            Regulator = new PaymentRegulator { Code = "EA", Nation = "GB-ENG" },
            Applications =
            [
                .. items.Select(item => new PaymentApplication
                {
                    Legacy = new PaymentLegacyLink { RequestId = "request-1", ItemId = item },
                    ChargePence = 32800,
                }),
            ],
            Method = PaymentMethod.GovUkPay,
            Status = paid ? PaymentStatus.Succeeded : finished ? PaymentStatus.Declined : PaymentStatus.Created,
            Finished = finished,
            Paid = paid,
            GovUkPay = new GovUkPayDetails { Account = "test", ReturnTokenHash = token ?? $"sha256:{Guid.NewGuid()}" },
            CreatedAt = createdAt ?? DateTime.UtcNow,
            UpdatedAt = createdAt ?? DateTime.UtcNow,
        };

    [Fact]
    public void Creates_the_payments_collection_when_it_is_missing()
    {
        var names = _factory.GetClient().GetDatabase(_databaseName).ListCollectionNames(cancellationToken: Ct).ToList(Ct);

        names.Should().Contain(PaymentPersistence.CollectionName);
    }

    [Fact]
    public void Leaves_an_existing_payments_collection_as_it_is()
    {
        var again = () => new PaymentPersistence(_factory, NullLoggerFactory.Instance);

        again.Should().NotThrow();
    }

    [Fact]
    public async Task Refuses_a_second_open_attempt_for_an_item()
    {
        (await _persistence.InsertAsync(Payment(finished: false, paid: false, items: [ItemA, ItemB]), Ct))
            .Should()
            .BeTrue();

        (await _persistence.InsertAsync(Payment(finished: false, paid: false, items: [ItemB]), Ct)).Should().BeFalse();
        (await _persistence.InsertAsync(Payment(finished: true, paid: false, items: [ItemB]), Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Refuses_a_second_paid_payment_for_an_item_on_insert_and_on_update()
    {
        (await _persistence.InsertAsync(Payment(finished: true, paid: true, items: [ItemA]), Ct)).Should().BeTrue();
        (await _persistence.InsertAsync(Payment(finished: true, paid: true, items: [ItemA]), Ct)).Should().BeFalse();

        var other = Payment(finished: false, paid: false, items: [ItemA]);
        (await _persistence.InsertAsync(other, Ct)).Should().BeTrue();
        other.Finished = true;
        other.Paid = true;
        var readVersion = other.Version;

        (await _persistence.UpdateAsync(other, Ct)).Should().BeFalse();
        other.Version.Should().Be(readVersion);
    }

    [Fact]
    public async Task Updates_only_from_the_version_it_read()
    {
        var payment = Payment(finished: false, paid: false, items: [ItemA]);
        await _persistence.InsertAsync(payment, Ct);
        var stale = (await _persistence.ListForItemsAsync([ItemA], Ct)).Single();

        payment.Status = PaymentStatus.InProgress;
        (await _persistence.UpdateAsync(payment, Ct)).Should().BeTrue();
        payment.Version.Should().Be(1);

        stale.Status = PaymentStatus.Error;
        (await _persistence.UpdateAsync(stale, Ct)).Should().BeFalse();
        (await _persistence.ListForItemsAsync([ItemA], Ct)).Single().Status.Should().Be(PaymentStatus.InProgress);
    }

    [Fact]
    public async Task Finds_by_return_token_and_lists_an_items_payments_newest_first()
    {
        var older = Payment(finished: true, paid: false, createdAt: DateTime.UtcNow.AddMinutes(-10), items: [ItemA]);
        var newer = Payment(finished: true, paid: false, token: "sha256:mine", items: [ItemA, ItemB]);
        await _persistence.InsertAsync(older, Ct);
        await _persistence.InsertAsync(newer, Ct);

        (await _persistence.GetByReturnTokenHashAsync("sha256:mine", Ct))!.PaymentId.Should().Be(newer.PaymentId);
        (await _persistence.GetByReturnTokenHashAsync("sha256:none", Ct)).Should().BeNull();
        (await _persistence.ListForItemsAsync([ItemA], Ct)).Select(p => p.PaymentId)
            .Should()
            .Equal(newer.PaymentId, older.PaymentId);
        (await _persistence.ListForItemsAsync([ItemB], Ct)).Should().ContainSingle();
        (await _persistence.ListForItemsAsync([ItemA, ItemB], Ct)).Select(p => p.PaymentId)
            .Should()
            .Equal(newer.PaymentId, older.PaymentId);
    }

    [Fact]
    public async Task Pages_and_reads_a_payment_as_stored()
    {
        var payment = Payment(finished: true, paid: false, items: [ItemA]);
        await _persistence.InsertAsync(payment, Ct);

        var (items, total) = await _persistence.PageAsync(
            Builders<PaymentRecord>.Filter.Empty,
            0,
            10,
            TimeSpan.FromSeconds(5),
            Ct
        );
        total.Should().Be(1);
        items.Single().PaymentId.Should().Be(payment.PaymentId);

        var stored = await _persistence.GetStoredAsync(payment.PaymentId, TimeSpan.FromSeconds(5), Ct);
        stored!["status"].AsString.Should().Be("Declined");
        (await _persistence.GetStoredAsync("missing", null, Ct)).Should().BeNull();
    }

    // RA-920: why the service cancelled an attempt is stored by name, and an older one with no reason reads as null.
    [Fact]
    public async Task Stores_the_cancel_reason_by_name()
    {
        var cancelled = Payment(finished: true, paid: false, items: [ItemA]);
        cancelled.GovUkPay!.CancelRequestedAt = DateTime.UtcNow;
        cancelled.GovUkPay.CancelReason = CancelReason.BankTransfer;
        var older = Payment(finished: true, paid: false, items: [ItemB]);
        await _persistence.InsertAsync(cancelled, Ct);
        await _persistence.InsertAsync(older, Ct);

        var stored = await _persistence.GetStoredAsync(cancelled.PaymentId, TimeSpan.FromSeconds(5), Ct);
        stored!["govUkPay"]["cancelReason"].AsString.Should().Be("BankTransfer");
        var read = await _persistence.GetAsync(cancelled.PaymentId, Ct);
        read!.GovUkPay!.CancelReason.Should().Be(CancelReason.BankTransfer);
        (await _persistence.GetAsync(older.PaymentId, Ct))!.GovUkPay!.CancelReason.Should().BeNull();
    }

    // RA-720 (F29): the follow-up's query as the driver translates it, not as the fake writes it again in LINQ.
    [Fact]
    public async Task Lists_card_payments_needing_follow_up_oldest_change_first()
    {
        var now = DateTime.UtcNow;
        PaymentRecord At(bool finished, bool paid, TimeSpan age)
        {
            var payment = Payment(finished, paid, createdAt: now - age, items: [Guid.NewGuid()]);
            payment.Applications[0].WorkItemId = Guid.NewGuid();
            return payment;
        }
        var openOld = At(finished: false, paid: false, TimeSpan.FromMinutes(20));
        var openRecent = At(finished: false, paid: false, TimeSpan.FromMinutes(1));
        var paidNotTold = At(finished: true, paid: true, TimeSpan.FromMinutes(30));
        var told = At(finished: true, paid: true, TimeSpan.FromMinutes(40));
        told.Applications[0].CaseManagementNotifiedAt = now;
        var rejected = At(finished: true, paid: true, TimeSpan.FromMinutes(40));
        rejected.Applications[0].CaseManagementRejectedAt = now;
        var paidNoWorkItem = At(finished: true, paid: true, TimeSpan.FromMinutes(40));
        paidNoWorkItem.Applications[0].WorkItemId = null;
        var declined = At(finished: true, paid: false, TimeSpan.FromMinutes(40));
        var offlineOpen = At(finished: false, paid: false, TimeSpan.FromMinutes(40));
        offlineOpen.Method = PaymentMethod.Offline;
        foreach (var payment in new[] { openOld, openRecent, paidNotTold, told, rejected, paidNoWorkItem, declined, offlineOpen })
            (await _persistence.InsertAsync(payment, Ct)).Should().BeTrue();

        var listed = await _persistence.ListNeedingFollowUpAsync(now - TimeSpan.FromMinutes(5), 10, Ct);

        listed.Select(p => p.PaymentId).Should().Equal(paidNotTold.PaymentId, openOld.PaymentId);
        (await _persistence.ListNeedingFollowUpAsync(now - TimeSpan.FromMinutes(5), 1, Ct)).Select(p => p.PaymentId)
            .Should()
            .Equal(paidNotTold.PaymentId);
    }

    [Fact]
    public async Task Deferring_a_follow_up_moves_it_to_the_back_without_changing_its_version()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var persistence = new PaymentPersistence(_factory, NullLoggerFactory.Instance, clock);
        var now = clock.GetUtcNow().UtcDateTime;
        var first = Payment(finished: false, paid: false, createdAt: now.AddMinutes(-30), items: [Guid.NewGuid()]);
        var second = Payment(finished: false, paid: false, createdAt: now.AddMinutes(-20), items: [Guid.NewGuid()]);
        await persistence.InsertAsync(first, Ct);
        await persistence.InsertAsync(second, Ct);
        clock.Advance(TimeSpan.FromMinutes(10));

        await persistence.DeferFollowUpAsync(first.PaymentId, first.Version + 1, Ct); // a stale version: no change
        await persistence.DeferFollowUpAsync(first.PaymentId, first.Version, Ct);

        var cutoff = clock.GetUtcNow().UtcDateTime.AddMinutes(1);
        (await persistence.ListNeedingFollowUpAsync(cutoff, 10, Ct)).Select(p => p.PaymentId)
            .Should()
            .Equal(second.PaymentId, first.PaymentId);
        var stored = (await persistence.GetAsync(first.PaymentId, Ct))!;
        stored.Version.Should().Be(first.Version);
        stored.Finished.Should().BeFalse();
    }

    [Fact]
    public async Task The_follow_up_query_uses_its_index()
    {
        var indexes = await (
            await _factory.GetClient().GetDatabase(_databaseName).GetCollection<BsonDocument>(PaymentPersistence.CollectionName)
                .Indexes.ListAsync(Ct)
        ).ToListAsync(Ct);
        var index = indexes.Single(i => i["name"] == PaymentPersistence.FollowUpIndex);
        index["key"].AsBsonDocument.Should().BeEquivalentTo(new BsonDocument("updatedAt", 1));

        var plan = await _factory
            .GetClient()
            .GetDatabase(_databaseName)
            .RunCommandAsync<BsonDocument>(
                new BsonDocument
                {
                    {
                        "explain",
                        new BsonDocument
                        {
                            { "find", PaymentPersistence.CollectionName },
                            {
                                "filter",
                                new BsonDocument
                                {
                                    { "method", "GovUkPay" },
                                    { "$or", new BsonArray { new BsonDocument("finished", false), new BsonDocument("paid", true) } },
                                }
                            },
                            { "sort", new BsonDocument("updatedAt", 1) },
                            { "limit", 100 },
                        }
                    },
                },
                cancellationToken: Ct
            );

        plan["queryPlanner"]["winningPlan"].ToJson().Should().Contain(PaymentPersistence.FollowUpIndex);
    }
}
