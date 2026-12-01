using EprRegisterEnrolBackend.Payments;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.Payments;

// An in-memory payments store for endpoint tests. It enforces the same two rules the Mongo indexes do (one open
// attempt and one paid payment per change request item) and the optimistic version check; PaymentPersistenceTests
// proves the real indexes against a real server.
public sealed class FakePaymentPersistence : IPaymentPersistence
{
    private readonly List<PaymentRecord> _payments = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<PaymentRecord> All
    {
        get
        {
            lock (_lock)
                return [.. _payments];
        }
    }

    public void Seed(PaymentRecord payment)
    {
        lock (_lock)
            _payments.Add(payment);
    }

    public Task<bool> InsertAsync(PaymentRecord payment, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (Clashes(payment))
                return Task.FromResult(false);
            _payments.Add(payment);
            return Task.FromResult(true);
        }
    }

    public Task<PaymentRecord?> GetByReturnTokenHashAsync(string tokenHash, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(_payments.FirstOrDefault(p => p.GovUkPay?.ReturnTokenHash == tokenHash));
    }

    public Task<PaymentRecord?> GetAsync(string paymentId, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(_payments.FirstOrDefault(p => p.PaymentId == paymentId));
    }

    public Task<List<PaymentRecord>> ListForItemAsync(Guid itemId, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(
                _payments
                    .Where(p => p.Applications.Exists(a => a.Legacy.ItemId == itemId))
                    .OrderByDescending(p => p.CreatedAt)
                    .ToList()
            );
    }

    public Task<bool> UpdateAsync(PaymentRecord payment, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var stored = _payments.FindIndex(p => p.PaymentId == payment.PaymentId);
            if (stored < 0 || _payments[stored].Version != payment.Version || Clashes(payment))
                return Task.FromResult(false);
            payment.Version++;
            payment.UpdatedAt = DateTime.UtcNow;
            _payments[stored] = payment;
            return Task.FromResult(true);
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
