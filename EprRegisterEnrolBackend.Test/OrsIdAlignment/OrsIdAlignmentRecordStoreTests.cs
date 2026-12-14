using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: applied alignments are kept by request id, inside the alignment's transaction, so a resend is recognised.
public sealed class OrsIdAlignmentRecordStoreTests : IDisposable
{
    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _factory;
    private readonly OrsIdAlignmentRecordStore _store;

    public OrsIdAlignmentRecordStoreTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ors_id_records");
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _store = new OrsIdAlignmentRecordStore(_factory, NullLoggerFactory.Instance);
    }

    public void Dispose() => _factory.GetClient().DropDatabase(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OrsIdAlignmentRecord Record(string requestId) =>
        new()
        {
            RequestId = requestId,
            RegistrationNumber = "R27ER5000270036PL",
            BodyHash = "hash",
            ResultJson = """{"changed":true}""",
            AppliedAt = new DateTime(2026, 12, 11, 2, 0, 0, DateTimeKind.Utc),
            AppliedBy = "alice-1",
        };

    [Fact]
    public async Task GetAsync_FindsNothing_ForARequestNeverApplied()
    {
        (await _store.GetAsync("never", null, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task InsertAsync_KeepsTheRecord_WhenItsTransactionCommits()
    {
        using var session = await _factory.GetClient().StartSessionAsync(cancellationToken: Ct);
        await session.WithTransactionAsync(
            async (s, token) =>
            {
                await _store.InsertAsync(Record("req-1"), s, token);
                return true;
            },
            cancellationToken: Ct
        );

        (await _store.GetAsync("req-1", null, Ct)).Should().BeEquivalentTo(Record("req-1"));
    }

    [Fact]
    public async Task InsertAsync_KeepsNothing_WhenItsTransactionAborts()
    {
        using var session = await _factory.GetClient().StartSessionAsync(cancellationToken: Ct);
        session.StartTransaction();
        await _store.InsertAsync(Record("req-2"), session, Ct);
        await session.AbortTransactionAsync(Ct);

        (await _store.GetAsync("req-2", null, Ct)).Should().BeNull();
    }
}
