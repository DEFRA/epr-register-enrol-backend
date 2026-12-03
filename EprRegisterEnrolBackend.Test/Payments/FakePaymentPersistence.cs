using EprRegisterEnrolBackend.Payments;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.Payments;

// An in-memory payments store for endpoint tests. It enforces the same two rules the Mongo indexes do (one open
// attempt and one paid payment per change request item) and the optimistic version check; PaymentPersistenceTests
// proves the real indexes against a real server. Like Mongo, it stores and hands out copies, so a change the
// endpoint never saves never reaches the store.
public sealed class FakePaymentPersistence : IPaymentPersistence
{
    private readonly List<PaymentRecord> _payments = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<PaymentRecord> All
    {
        get
        {
            lock (_lock)
                return [.. _payments.Select(Copy)];
        }
    }

    public void Seed(PaymentRecord payment)
    {
        lock (_lock)
            _payments.Add(Copy(payment));
    }

    public Task<bool> InsertAsync(PaymentRecord payment, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (Clashes(payment))
                return Task.FromResult(false);
            _payments.Add(Copy(payment));
            return Task.FromResult(true);
        }
    }

    public Task<PaymentRecord?> GetByReturnTokenHashAsync(string tokenHash, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(_payments.Where(p => p.GovUkPay?.ReturnTokenHash == tokenHash).Select(Copy).FirstOrDefault());
    }

    public Task<PaymentRecord?> GetAsync(string paymentId, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(_payments.Where(p => p.PaymentId == paymentId).Select(Copy).FirstOrDefault());
    }

    public Task<List<PaymentRecord>> ListForItemsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(
                _payments
                    .Where(p => p.Applications.Exists(a => itemIds.Contains(a.Legacy.ItemId)))
                    .OrderByDescending(p => p.CreatedAt)
                    .Select(Copy)
                    .ToList()
            );
    }

    /// <summary>How many of the next updates are refused, as a lost write would be.</summary>
    public int RefuseUpdates { get; set; }

    public Task<bool> UpdateAsync(PaymentRecord payment, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (RefuseUpdates > 0)
            {
                RefuseUpdates--;
                return Task.FromResult(false);
            }
            var stored = _payments.FindIndex(p => p.PaymentId == payment.PaymentId);
            if (stored < 0 || _payments[stored].Version != payment.Version || Clashes(payment))
                return Task.FromResult(false);
            payment.Version++;
            payment.UpdatedAt = DateTime.UtcNow;
            _payments[stored] = Copy(payment);
            return Task.FromResult(true);
        }
    }

    public Task<List<PaymentRecord>> ListNeedingFollowUpAsync(
        DateTime openBefore,
        int limit,
        CancellationToken ct = default
    )
    {
        lock (_lock)
            return Task.FromResult(
                _payments
                    .Where(p =>
                        p.Method == PaymentMethod.GovUkPay
                        && (
                            (!p.Finished && p.UpdatedAt < openBefore)
                            || (
                                p.Paid
                                && p.Applications.Exists(a =>
                                    a.WorkItemId is not null
                                    && a.CaseManagementNotifiedAt is null
                                    && a.CaseManagementRejectedAt is null
                                )
                            )
                        )
                    )
                    .OrderBy(p => p.UpdatedAt)
                    .Take(limit)
                    .Select(Copy)
                    .ToList()
            );
    }

    public Task DeferFollowUpAsync(string paymentId, long version, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var stored = _payments.Find(p => p.PaymentId == paymentId && p.Version == version);
            if (stored is not null)
                stored.UpdatedAt = DateTime.UtcNow;
            return Task.CompletedTask;
        }
    }

    public Task<(List<PaymentRecord> Items, long Total)> PageAsync(
        FilterDefinition<PaymentRecord> filter,
        long skip,
        int limit,
        TimeSpan? maxTime,
        CancellationToken ct = default
    ) => throw new NotSupportedException("The admin search is tested against Mongo.");

    public Task<BsonDocument?> GetStoredAsync(string paymentId, TimeSpan? maxTime, CancellationToken ct = default) =>
        throw new NotSupportedException("The admin search is tested against Mongo.");

    private static PaymentRecord Copy(PaymentRecord payment) =>
        BsonSerializer.Deserialize<PaymentRecord>(payment.ToBsonDocument());

    private bool Clashes(PaymentRecord payment)
    {
        var items = payment.Applications.Select(a => a.Legacy.ItemId).ToHashSet();
        return _payments.Exists(other =>
            other.PaymentId != payment.PaymentId
            && other.Applications.Exists(a => items.Contains(a.Legacy.ItemId))
            && ((payment.Paid && other.Paid) || (!payment.Finished && !other.Finished))
        );
    }
}
