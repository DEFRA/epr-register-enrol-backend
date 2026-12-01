using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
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
}
