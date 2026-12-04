using AwesomeAssertions;
using BareWire.Outbox;
using BareWire.Outbox.EntityFramework;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BareWire.UnitTests.Outbox;

/// <summary>
/// Characterization tests that pin the current deduplication behaviour of <see cref="InMemoryInboxStore"/> and
/// <see cref="EfCoreInboxStore"/> (on SQLite) with the same scenarios, so a later change to the lock contract is
/// checked against what the stores do today rather than what they were meant to do.
/// </summary>
/// <remarks>
/// <para>
/// Known difference not pinned by a test: at the exact instant <c>ExpiresAt == now</c> the in-memory store re-locks
/// (<c>ExpiresAt &lt;= now</c>) while the EF Core store refuses (it re-locks only when <c>ExpiresAt &lt; now</c>).
/// Both stores read the system clock inside the call, so that instant cannot be reached deterministically; the tests
/// pin the boundary only on its strict sides.
/// </para>
/// <para>
/// Known difference pinned by a test: <c>MarkProcessedAsync</c> without a prior lock creates a processed entry in
/// the in-memory store (a later lock is refused) but updates no row in the EF Core store (a later lock succeeds).
/// </para>
/// <para>
/// The EF Core cases run on SQLite, so they exercise only the non-atomic read-then-update fallback path, not the
/// provider-specific atomic re-lock statement.
/// </para>
/// </remarks>
public sealed class InboxStoreCharacterizationTests : IAsyncLifetime
{
    public const string InMemory = "InMemory";
    public const string EfSqlite = "EfSqlite";

    private const string ConsumerType = "consumer";

    private SqliteConnection _connection = null!;
    private OutboxDbContext _dbContext = null!;

    public static TheoryData<string> StoreKinds => new() { InMemory, EfSqlite };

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
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private async Task<DateTimeOffset?> ReadProcessedAtAsync(Guid messageId)
    {
        InboxMessage row = await _dbContext.Set<InboxMessage>()
            .AsNoTracking()
            .SingleAsync(
                m => m.MessageId == messageId && m.ConsumerType == ConsumerType,
                TestContext.Current.CancellationToken);
        return row.ProcessedAt;
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenNoEntryExists_ReturnsTrue(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Act
        bool acquired = await store.TryLockAsync(Guid.NewGuid(), ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        acquired.Should().BeTrue("no entry exists for the message yet");
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenActiveLockHeld_ReturnsFalse(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired).Should().BeTrue();

        // Act
        bool second = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        second.Should().BeFalse("an active, unprocessed lock is held by the first attempt");
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenLockExpiredAndUnprocessed_ReturnsTrue(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(-1), ct) == InboxLockResult.Acquired).Should().BeTrue();

        // Act
        bool reLocked = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        reLocked.Should().BeTrue("an expired, unprocessed claim may be taken over by a new attempt");
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenLockExpiresInFuture_ReturnsFalse(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(1), ct) == InboxLockResult.Acquired).Should().BeTrue();

        // Act
        bool second = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        second.Should().BeFalse("a claim that expires in the future is still active");
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_AfterReLock_HoldsNewLock(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(-1), ct) == InboxLockResult.Acquired).Should().BeTrue();
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired).Should().BeTrue();

        // Act
        bool third = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        third.Should().BeFalse("the re-lock replaced the expired claim with a fresh, active one");
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenProcessedAndExpired_ReturnsFalse(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(-1), ct) == InboxLockResult.Acquired).Should().BeTrue();
        await store.MarkProcessedAsync(messageId, ConsumerType, ct);

        // Act
        bool reLocked = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        reLocked.Should().BeFalse("a processed entry is recognised even after its claim has expired");
        if (kind == EfSqlite)
        {
            (await ReadProcessedAtAsync(messageId)).Should().NotBeNull();
        }
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_WhenProcessedAndActive_ReturnsFalse(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired).Should().BeTrue();
        await store.MarkProcessedAsync(messageId, ConsumerType, ct);

        // Act
        bool second = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        second.Should().BeFalse("the entry is processed and its claim is still active");
        if (kind == EfSqlite)
        {
            (await ReadProcessedAtAsync(messageId)).Should().NotBeNull();
        }
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryLockAsync_ForDifferentConsumerType_IsIndependent(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, "a", TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired).Should().BeTrue();

        // Act
        bool other = await store.TryLockAsync(messageId, "b", TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        other.Should().BeTrue("the lock key is the pair of message id and consumer type");
    }

    [Fact]
    public async Task TryLockAsync_InMemory_WhenLockTimeoutIsZero_ReLocks()
    {
        // Arrange
        IInboxStore store = CreateStore(InMemory);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, ConsumerType, TimeSpan.Zero, ct) == InboxLockResult.Acquired).Should().BeTrue();

        // Act
        bool reLocked = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        // The second call reads a later clock value, so this pins the side after the boundary, not equality.
        reLocked.Should().BeTrue("a zero lock timeout leaves a claim that is already expired on the next call");
    }

    [Fact]
    public async Task MarkProcessedAsync_WithoutPriorLock_InMemoryBlocksLaterLock()
    {
        // Arrange
        IInboxStore store = CreateStore(InMemory);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        await store.MarkProcessedAsync(messageId, ConsumerType, ct);

        // Act
        bool acquired = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        acquired.Should().BeFalse("the in-memory store creates a processed entry when none exists");
    }

    [Fact]
    public async Task MarkProcessedAsync_WithoutPriorLock_EfCoreAllowsLaterLock()
    {
        // Arrange
        IInboxStore store = CreateStore(EfSqlite);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        await store.MarkProcessedAsync(messageId, ConsumerType, ct);

        // Act
        bool acquired = await store.TryLockAsync(messageId, ConsumerType, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired;

        // Assert
        acquired.Should().BeTrue("the EF Core store updates no row when none exists, so the later lock inserts one");
        (await ReadProcessedAtAsync(messageId)).Should().BeNull();
    }
}
