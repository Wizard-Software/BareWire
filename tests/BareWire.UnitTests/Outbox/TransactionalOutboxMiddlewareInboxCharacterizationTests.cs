using System.Buffers;
using AwesomeAssertions;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Transport;
using BareWire.Outbox;
using BareWire.Outbox.EntityFramework;
using BareWire.Outbox.EntityFramework.Internal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Outbox;

/// <summary>
/// Characterization tests that pin how <see cref="TransactionalOutboxMiddleware"/> reacts to the inbox lock result
/// with a real inbox store (in-memory and EF Core on SQLite) and a real SQLite outbox: a held lock and an already
/// processed entry both set <see cref="WellKnownItemKeys.InboxFiltered"/> and skip the handler.
/// </summary>
/// <remarks>
/// The held-lock test pins current behaviour, not desired behaviour: an active but unprocessed claim is filtered and
/// the delivery is acknowledged, so when a first attempt crashes before its claim expires the redelivery is
/// acknowledged without being processed.
/// </remarks>
public sealed class TransactionalOutboxMiddlewareInboxCharacterizationTests : IAsyncLifetime
{
    public const string InMemory = "InMemory";
    public const string EfSqlite = "EfSqlite";

    private const string EndpointName = "test-endpoint";

    private SqliteConnection _connection = null!;
    private OutboxDbContext _dbContext = null!;
    private EfCoreOutboxStore _outboxStore = null!;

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

        _outboxStore = new EfCoreOutboxStore(
            _dbContext,
            new OutboxInstanceId("test-instance"),
            new PostgresOutboxSqlDialect(),
            new OutboxOptions());
    }

    public async ValueTask DisposeAsync()
    {
        await _dbContext.DisposeAsync();
        await _connection.DisposeAsync();
    }

    // The EF Core store shares the middleware's DbContext so its marker write joins the local SQLite transaction.
    private IInboxStore CreateStore(string kind) => kind switch
    {
        InMemory => new InMemoryInboxStore(),
        EfSqlite => new EfCoreInboxStore(_dbContext, new PostgresInboxSqlDialect()),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    // A negative lock timeout is reachable here because the InboxFilter constructor does not validate the options.
    private TransactionalOutboxMiddleware CreateMiddleware(IInboxStore inboxStore, TimeSpan? inboxLockTimeout = null)
    {
        var inboxFilter = new InboxFilter(
            inboxStore,
            new OutboxOptions
            {
                InboxLockTimeout = inboxLockTimeout ?? TimeSpan.FromMinutes(5),
                InboxRetention = TimeSpan.FromDays(7)
            },
            NullLogger<InboxFilter>.Instance);

        return new TransactionalOutboxMiddleware(
            _dbContext,
            _outboxStore,
            inboxFilter,
            NullLogger<TransactionalOutboxMiddleware>.Instance,
            new OutboxTransactionMode(useAmbientTransaction: false));
    }

    private static MessageContext CreateContext(Guid messageId) =>
        new(
            messageId,
            new Dictionary<string, string> { ["BW-MessageType"] = "OrderCreated" },
            ReadOnlySequence<byte>.Empty,
            Substitute.For<IServiceProvider>(),
            endpointName: EndpointName);

    private static NextMiddleware PublishOneMessage(Action onInvoked) => _ =>
    {
        onInvoked();
        TransactionalOutboxMiddleware.Current!.Add(new OutboundMessage(
            "payments.requested",
            new Dictionary<string, string>(),
            "{\"amount\":100}"u8.ToArray(),
            "application/json"));
        return Task.CompletedTask;
    };

    private async Task<int> CountOutboxRowsAsync()
    {
        _dbContext.ChangeTracker.Clear();
        return await _dbContext.Set<OutboxMessage>().CountAsync(TestContext.Current.CancellationToken);
    }

    private async Task<DateTimeOffset?> ReadProcessedAtAsync(Guid messageId)
    {
        InboxMessage row = await _dbContext.Set<InboxMessage>()
            .AsNoTracking()
            .SingleAsync(
                m => m.MessageId == messageId && m.ConsumerType == EndpointName,
                TestContext.Current.CancellationToken);
        return row.ProcessedAt;
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task InvokeAsync_WhenLockAlreadyHeld_SetsInboxFilteredAndSkipsHandler(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, EndpointName, TimeSpan.FromMinutes(5), ct) == InboxLockResult.Acquired).Should().BeTrue();
        TransactionalOutboxMiddleware middleware = CreateMiddleware(store);
        MessageContext context = CreateContext(messageId);
        int handlerCalls = 0;

        // Act
        await middleware.InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        // Assert
        context.Items.TryGetValue(WellKnownItemKeys.InboxFiltered, out object? filtered).Should().BeTrue();
        filtered.Should().Be(
            true,
            "current behaviour: an unprocessed active claim is filtered and acknowledged; "
            + "a crashed first attempt loses the message");
        handlerCalls.Should().Be(0);
        (await CountOutboxRowsAsync()).Should().Be(0);
        if (kind == EfSqlite)
        {
            (await ReadProcessedAtAsync(messageId)).Should().BeNull("the claim was never processed");
        }
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task InvokeAsync_WhenLockAcquired_DoesNotSetInboxFiltered(string kind)
    {
        // Arrange
        TransactionalOutboxMiddleware middleware = CreateMiddleware(CreateStore(kind));
        Guid messageId = Guid.NewGuid();
        MessageContext context = CreateContext(messageId);
        int handlerCalls = 0;

        // Act
        await middleware.InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        // Assert
        context.Items.ContainsKey(WellKnownItemKeys.InboxFiltered).Should().BeFalse();
        handlerCalls.Should().Be(1);
        (await CountOutboxRowsAsync()).Should().Be(1);
        if (kind == EfSqlite)
        {
            (await ReadProcessedAtAsync(messageId)).Should().NotBeNull();
        }
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task InvokeAsync_WhenMessageAlreadyProcessed_SetsInboxFilteredOnRedelivery(string kind)
    {
        // Arrange — a negative lock timeout makes every claim expire at once, so the redelivery meets an
        // expired but processed entry and only the processed marker can filter it.
        TransactionalOutboxMiddleware middleware = CreateMiddleware(CreateStore(kind), TimeSpan.FromMinutes(-1));
        Guid messageId = Guid.NewGuid();
        int handlerCalls = 0;
        await middleware.InvokeAsync(CreateContext(messageId), PublishOneMessage(() => handlerCalls++));
        if (kind == EfSqlite)
        {
            (await ReadProcessedAtAsync(messageId)).Should().NotBeNull();
        }

        MessageContext redelivery = CreateContext(messageId);

        // Act
        await middleware.InvokeAsync(redelivery, PublishOneMessage(() => handlerCalls++));

        // Assert
        redelivery.Items.TryGetValue(WellKnownItemKeys.InboxFiltered, out object? filtered).Should().BeTrue();
        filtered.Should().Be(true, "the processed entry is recognised although its claim has expired");
        handlerCalls.Should().Be(1);
        (await CountOutboxRowsAsync()).Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task InvokeAsync_WhenPreviousAttemptExpiredUnprocessed_ProcessesAgain(string kind)
    {
        // Arrange
        IInboxStore store = CreateStore(kind);
        Guid messageId = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;
        (await store.TryLockAsync(messageId, EndpointName, TimeSpan.FromMinutes(-1), ct) == InboxLockResult.Acquired).Should().BeTrue();
        TransactionalOutboxMiddleware middleware = CreateMiddleware(store);
        MessageContext context = CreateContext(messageId);
        int handlerCalls = 0;

        // Act
        await middleware.InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        // Assert
        context.Items.ContainsKey(WellKnownItemKeys.InboxFiltered).Should().BeFalse();
        handlerCalls.Should().Be(1);
        (await CountOutboxRowsAsync()).Should().Be(1);
        if (kind == EfSqlite)
        {
            (await ReadProcessedAtAsync(messageId)).Should().NotBeNull();
        }
        else
        {
            (await store.TryLockAsync(messageId, EndpointName, TimeSpan.FromMinutes(-1), ct) == InboxLockResult.Acquired)
                .Should().BeFalse("the in-memory entry was marked processed by the middleware");
        }
    }
}
