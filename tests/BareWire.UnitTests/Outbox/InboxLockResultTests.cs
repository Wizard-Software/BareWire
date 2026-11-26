#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask<T> is a known false positive
using AwesomeAssertions;
using BareWire.Outbox;
using BareWire.Outbox.EntityFramework;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Outbox;

/// <summary>
/// Pins the three-valued <see cref="InboxLockResult"/> contract of <see cref="IInboxStore.TryLockAsync"/> across the
/// in-memory store, the EF Core non-atomic fallback path (SQLite + PostgreSQL dialect) and the EF Core atomic re-lock
/// path (SQLite with a dialect whose provider name matches), plus the re-lock SQL boundary and the filter behaviour.
/// </summary>
public sealed class InboxLockResultTests : IAsyncLifetime
{
    public const string InMemory = "InMemory";
    public const string EfSqlite = "EfSqlite";
    public const string EfSqliteAtomic = "EfSqliteAtomic";

    private const string ConsumerType = "consumer";
    private const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    private SqliteConnection _connection = null!;
    private OutboxDbContext _dbContext = null!;

    public static TheoryData<string> StoreKinds => new() { InMemory, EfSqlite, EfSqliteAtomic };

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();

        DbContextOptions<OutboxDbContext> options = new DbContextOptionsBuilder<OutboxDbContext>()
            .UseSqlite(_connection)
            .Options;
        _dbContext = new OutboxDbContext(options);
        await _dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _dbContext.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private IInboxStore CreateStore(string kind) => kind switch
    {
        InMemory => new InMemoryInboxStore(),
        EfSqlite => new EfCoreInboxStore(_dbContext, new PostgresInboxSqlDialect()),
        EfSqliteAtomic => new EfCoreInboxStore(_dbContext, new SqliteAtomicDialect()),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenNoEntryExists_ReturnsAcquired(string kind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IInboxStore store = CreateStore(kind);

        InboxLockResult result = await store.TryLockAsync(Guid.NewGuid(), ConsumerType, TimeSpan.FromMinutes(5), ct);

        result.Should().Be(InboxLockResult.Acquired);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenUnprocessedClaimActive_ReturnsActiveClaim(string kind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct))
            .Should().Be(InboxLockResult.Acquired);

        InboxLockResult second = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct);

        second.Should().Be(InboxLockResult.ActiveClaim);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenProcessedAndClaimActive_ReturnsProcessed(string kind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct))
            .Should().Be(InboxLockResult.Acquired);
        await store.MarkProcessedAsync(messageId, ConsumerType, ct);

        InboxLockResult second = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct);

        second.Should().Be(InboxLockResult.Processed);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenProcessedAndClaimExpired_ReturnsProcessed(string kind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(-1), ct))
            .Should().Be(InboxLockResult.Acquired);
        await store.MarkProcessedAsync(messageId, ConsumerType, ct);

        InboxLockResult second = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct);

        second.Should().Be(InboxLockResult.Processed);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenUnprocessedClaimExpired_ReturnsAcquired(string kind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(-1), ct))
            .Should().Be(InboxLockResult.Acquired);

        InboxLockResult second = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct);

        second.Should().Be(InboxLockResult.Acquired);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_AfterReLock_ReturnsActiveClaim(string kind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(-1), ct))
            .Should().Be(InboxLockResult.Acquired);
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct))
            .Should().Be(InboxLockResult.Acquired);

        InboxLockResult third = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct);

        third.Should().Be(InboxLockResult.ActiveClaim);
    }

    [Fact]
    public void InboxLockResult_Default_IsNotAValidOutcome()
    {
        InboxLockResult value = default;

        Enum.IsDefined(value).Should().BeFalse();
        ((int)InboxLockResult.Acquired).Should().Be(1);
        ((int)InboxLockResult.Processed).Should().Be(2);
        ((int)InboxLockResult.ActiveClaim).Should().Be(3);
    }

    [Theory]
    [InlineData("Postgres")]
    [InlineData("InterfaceDefault")]
    public void GetReLockSql_UsesInclusiveExpiryBoundary(string dialectKind)
    {
        IInboxSqlDialect dialect = dialectKind switch
        {
            "Postgres" => new PostgresInboxSqlDialect(),
            "InterfaceDefault" => new DefaultBodyDialect(),
            _ => throw new ArgumentOutOfRangeException(nameof(dialectKind), dialectKind, null),
        };
        DateTimeOffset now = DateTimeOffset.UtcNow;

        FormattableString sql = dialect.GetReLockSql(Guid.NewGuid(), ConsumerType, now, now.AddMinutes(5));

        sql.Format.Should().Contain("\"ExpiresAt\" <= {3}");
        sql.Format.Should().NotContain("\"ExpiresAt\" < {");
        sql.GetArgument(3).Should().Be(now);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TryLockWithResultAsync_ReturnsStoreResult(int storeResult)
    {
        var result = (InboxLockResult)storeResult;
        InboxFilter filter = CreateFilter(result, out InboxDiagnostics diagnostics);

        InboxLockResult actual = await filter.TryLockWithResultAsync(
            Guid.NewGuid(), ConsumerType, "tag", TestContext.Current.CancellationToken);

        actual.Should().Be(result);
        diagnostics.DuplicateCount.Should().Be(result == InboxLockResult.Acquired ? 0 : 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(99)]
    public async Task TryLockWithResultAsync_WhenNotAcquired_RecordsDuplicate(int storeResult)
    {
        var result = (InboxLockResult)storeResult;
        InboxFilter filter = CreateFilter(result, out InboxDiagnostics diagnostics);

        InboxLockResult actual = await filter.TryLockWithResultAsync(
            Guid.NewGuid(), ConsumerType, "tag", TestContext.Current.CancellationToken);

        actual.Should().Be(result);
        diagnostics.DuplicateCount.Should().Be(1);
    }

    [Fact]
    public async Task TryLockAsync_WhenStoreReturnsDefault_ReturnsFalseAndRecordsDuplicate()
    {
        InboxFilter filter = CreateFilter(default, out InboxDiagnostics diagnostics);

        bool acquired = await filter.TryLockAsync(
            Guid.NewGuid(), ConsumerType, "tag", TestContext.Current.CancellationToken);

        acquired.Should().BeFalse();
        diagnostics.DuplicateCount.Should().Be(1);
    }

    private static InboxFilter CreateFilter(InboxLockResult storeResult, out InboxDiagnostics diagnostics)
    {
        IInboxStore store = Substitute.For<IInboxStore>();
        store
            .TryLockAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(storeResult));
        diagnostics = new InboxDiagnostics();
        return new InboxFilter(store, OutboxOptions.Default, NullLogger<InboxFilter>.Instance, diagnostics);
    }

    /// <summary>
    /// Runs the dialect-provided SQL on SQLite: the provider name matches the active provider, so the
    /// store takes the atomic re-lock path instead of the read-then-update fallback.
    /// </summary>
    private sealed class SqliteAtomicDialect : IInboxSqlDialect
    {
        private readonly PostgresInboxSqlDialect _inner = new();

        public string ProviderName => SqliteProviderName;

        public FormattableString GetUpsertSql(
            Guid messageId, string consumerType, DateTimeOffset receivedAt, DateTimeOffset expiresAt)
            => _inner.GetUpsertSql(messageId, consumerType, receivedAt, expiresAt);

        public FormattableString GetReLockSql(
            Guid messageId, string consumerType, DateTimeOffset now, DateTimeOffset newExpiresAt)
            => _inner.GetReLockSql(messageId, consumerType, now, newExpiresAt);
    }

    /// <summary>Inherits the interface's default <c>GetReLockSql</c> body.</summary>
    private sealed class DefaultBodyDialect : IInboxSqlDialect
    {
        public FormattableString GetUpsertSql(
            Guid messageId, string consumerType, DateTimeOffset receivedAt, DateTimeOffset expiresAt)
            => $"SELECT 1";
    }
}
