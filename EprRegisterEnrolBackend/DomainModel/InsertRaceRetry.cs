using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel;

/// <summary>
/// Runs work in one transaction, retrying the whole transaction when it loses an insert race. A concurrent writer
/// can commit a first version between our read and our insert, so a partial unique index rejects ours; the retry
/// reads it. <c>WithTransactionAsync</c> already retries transient errors (write conflicts while the rival
/// transaction is still open); this covers the duplicate key once the rival has committed.
/// </summary>
internal static class InsertRaceRetry
{
    public const int MaxAttempts = 3;

    /// <param name="onRetry">Called with the failed attempt's number before each retry, to log it.</param>
    public static async Task<T> RunInTransactionAsync<T>(
        IMongoDbClientFactory clientFactory,
        Func<IClientSessionHandle, CancellationToken, Task<T>> work,
        Action<int> onRetry,
        CancellationToken cancellationToken
    )
    {
        using var session = await clientFactory
            .GetClient()
            .StartSessionAsync(cancellationToken: cancellationToken);
        var attempt = 0;
        while (true)
        {
            attempt++;
            try
            {
                // RA-941: the caller's token goes to the work, not to WithTransactionAsync. The driver aborts with the
                // token it is given, so a cancelled one skipped the abort and left the transaction, and its locks, open
                // on the server until mongod expired it 60 s later. Mongo commands in the transaction run under the
                // transaction's token, so they now finish rather than stop part way (the work's other awaits still
                // stop). The check before returning keeps a cancelled caller from committing: it throws inside the
                // transaction, so the driver aborts it, uncancelled, and rethrows.
                return await session.WithTransactionAsync(
                    async (transaction, _) =>
                    {
                        var result = await work(transaction, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        return result;
                    },
                    DomainModelTransactions.Options,
                    CancellationToken.None
                );
            }
            catch (MongoException ex) when (attempt < MaxAttempts && MongoErrors.IsDuplicateKey(ex))
            {
                onRetry(attempt);
            }
        }
    }
}
