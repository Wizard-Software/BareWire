// NSubstitute's Returns() for ValueTask-returning mocks triggers CA2012 as a known false positive.
// The ValueTask is consumed internally by NSubstitute and never double-consumed.
#pragma warning disable CA2012

using System.Buffers;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Transport;
using BareWire.Outbox;
using BareWire.Outbox.EntityFramework;
using BareWire.Outbox.EntityFramework.Internal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Outbox;

/// <summary>
/// Pins the delayed-redelivery gate of <see cref="TransactionalOutboxMiddleware"/>: on an endpoint with an active
/// delayed-redelivery stage a redelivered copy that meets an active, unprocessed inbox claim is deferred with
/// <see cref="InboxClaimActiveException"/> instead of being acknowledged, and a message with an empty id skips the
/// inbox. Endpoints without the stage keep today's behaviour.
/// </summary>
public sealed class TransactionalOutboxMiddlewareDelayedRedeliveryGateTests : IAsyncLifetime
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

    private IInboxStore CreateStore(string kind) => kind switch
    {
        InMemory => new InMemoryInboxStore(),
        EfSqlite => new EfCoreInboxStore(_dbContext, new PostgresInboxSqlDialect()),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private TransactionalOutboxMiddleware CreateMiddleware(
        IInboxStore store,
        EmptyMessageIdWarningGate? gate = null,
        ILogger<TransactionalOutboxMiddleware>? logger = null,
        InboxDiagnostics? diagnostics = null)
    {
        var inboxFilter = new InboxFilter(
            store,
            new OutboxOptions
            {
                InboxLockTimeout = TimeSpan.FromMinutes(5),
                InboxRetention = TimeSpan.FromDays(7),
            },
            NullLogger<InboxFilter>.Instance,
            diagnostics);

        return new TransactionalOutboxMiddleware(
            _dbContext,
            _outboxStore,
            inboxFilter,
            logger ?? NullLogger<TransactionalOutboxMiddleware>.Instance,
            new OutboxTransactionMode(useAmbientTransaction: false),
            emptyMessageIdWarningGate: gate);
    }

    private static MessageContext CreateContext(
        Guid id,
        string endpointName = EndpointName,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var headers = new Dictionary<string, string> { ["BW-MessageType"] = "OrderCreated" };
        if (extraHeaders is not null)
        {
            foreach (KeyValuePair<string, string> header in extraHeaders)
            {
                headers[header.Key] = header.Value;
            }
        }

        return new MessageContext(
            id,
            headers,
            ReadOnlySequence<byte>.Empty,
            Substitute.For<IServiceProvider>(),
            endpointName: endpointName);
    }

    private static Dictionary<string, string> Count(string value) =>
        new() { [DelayedRedeliveryHeaders.Count] = value };

    private static void MarkRedeliveryEndpoint(MessageContext context, object? redelivered = null, bool setRedelivered = false)
    {
        context.Items[WellKnownItemKeys.DelayedRedeliveryActive] = true;
        if (setRedelivered)
        {
            context.Items[WellKnownItemKeys.Redelivered] = redelivered;
        }
    }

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

    private static async Task HoldActiveClaimAsync(IInboxStore store, Guid id)
    {
        InboxLockResult result = await store.TryLockAsync(
            id, EndpointName, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);
        result.Should().Be(InboxLockResult.Acquired);
    }

    private static async Task HoldProcessedEntryAsync(IInboxStore store, Guid id)
    {
        await HoldActiveClaimAsync(store, id);
        await store.MarkProcessedAsync(id, EndpointName, TestContext.Current.CancellationToken);
    }

    // ---- G: the gate on an active claim ----

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task InvokeAsync_RedeliveryEndpointCopyWithCountOnActiveClaim_ThrowsInboxClaimActiveException(string kind)
    {
        IInboxStore store = CreateStore(kind);
        var diagnostics = new InboxDiagnostics();
        Guid id = Guid.NewGuid();
        await HoldActiveClaimAsync(store, id);
        MessageContext context = CreateContext(id, extraHeaders: Count("1"));
        MarkRedeliveryEndpoint(context);
        int handlerCalls = 0;

        var logger = new CapturingLogger();
        TransactionalOutboxMiddleware middleware = CreateMiddleware(store, logger: logger, diagnostics: diagnostics);
        Func<Task> act = () => middleware.InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        InboxClaimActiveException ex = (await act.Should().ThrowAsync<InboxClaimActiveException>()).Which;
        ex.MessageId.Should().Be(id.ToString("D"));
        ex.EndpointName.Should().Be(EndpointName);
        handlerCalls.Should().Be(0);
        context.Items.ContainsKey(WellKnownItemKeys.InboxFiltered).Should().BeFalse();
        diagnostics.DuplicateCount.Should().Be(0);
        context.Items.ContainsKey(WellKnownItemKeys.RetryAttemptStarting).Should().BeFalse();
        _dbContext.Database.CurrentTransaction.Should().BeNull();
        (await CountOutboxRowsAsync()).Should().Be(0);
        logger.Entries.Count(e => e.Message.Contains("still active; deferring")).Should().Be(1);
        logger.Entries.Count(e => e.Message.Contains("Discarding transactional outbox buffer")).Should().Be(0);
        logger.Entries.Count(e => e.Message.Contains("retry-attempt callback")).Should().Be(0);

        // The same middleware instance and DbContext still process the next message (nothing left locked).
        int nextCalls = 0;
        await middleware.InvokeAsync(CreateContext(Guid.NewGuid()), PublishOneMessage(() => nextCalls++));
        nextCalls.Should().Be(1);
        (await CountOutboxRowsAsync()).Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task InvokeAsync_RedeliveryEndpointRedeliveredOnActiveClaim_ThrowsInboxClaimActiveException(string kind)
    {
        IInboxStore store = CreateStore(kind);
        var diagnostics = new InboxDiagnostics();
        Guid id = Guid.NewGuid();
        await HoldActiveClaimAsync(store, id);
        MessageContext context = CreateContext(id);
        MarkRedeliveryEndpoint(context, redelivered: true, setRedelivered: true);
        int handlerCalls = 0;

        var logger = new CapturingLogger();
        TransactionalOutboxMiddleware middleware = CreateMiddleware(store, logger: logger, diagnostics: diagnostics);
        Func<Task> act = () => middleware.InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        InboxClaimActiveException ex = (await act.Should().ThrowAsync<InboxClaimActiveException>()).Which;
        ex.MessageId.Should().Be(id.ToString("D"));
        ex.EndpointName.Should().Be(EndpointName);
        handlerCalls.Should().Be(0);
        context.Items.ContainsKey(WellKnownItemKeys.InboxFiltered).Should().BeFalse();
        diagnostics.DuplicateCount.Should().Be(0);
        context.Items.ContainsKey(WellKnownItemKeys.RetryAttemptStarting).Should().BeFalse();
        _dbContext.Database.CurrentTransaction.Should().BeNull();
        (await CountOutboxRowsAsync()).Should().Be(0);
        logger.Entries.Count(e => e.Message.Contains("still active; deferring")).Should().Be(1);
        logger.Entries.Count(e => e.Message.Contains("Discarding transactional outbox buffer")).Should().Be(0);
        logger.Entries.Count(e => e.Message.Contains("retry-attempt callback")).Should().Be(0);

        int nextCalls = 0;
        await middleware.InvokeAsync(CreateContext(Guid.NewGuid()), PublishOneMessage(() => nextCalls++));
        nextCalls.Should().Be(1);
        (await CountOutboxRowsAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    public async Task InvokeAsync_RedeliveryEndpointFirstDeliveryOnActiveClaim_AcksAsDuplicate(string? count)
    {
        IInboxStore store = new InMemoryInboxStore();
        var diagnostics = new InboxDiagnostics();
        Guid id = Guid.NewGuid();
        await HoldActiveClaimAsync(store, id);
        MessageContext context = CreateContext(id, extraHeaders: count is null ? null : Count(count));
        MarkRedeliveryEndpoint(context);
        int handlerCalls = 0;

        await CreateMiddleware(store, diagnostics: diagnostics)
            .InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        context.Items[WellKnownItemKeys.InboxFiltered].Should().Be(true);
        handlerCalls.Should().Be(0);
        diagnostics.DuplicateCount.Should().Be(1);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("")]
    [InlineData("000")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("+1")]
    [InlineData("1\0")]
    [InlineData("١")]
    [InlineData("１")]
    public async Task InvokeAsync_RedeliveryEndpointUnusableCount_TreatedAsZero(string count)
    {
        IInboxStore store = new InMemoryInboxStore();
        var diagnostics = new InboxDiagnostics();
        Guid id = Guid.NewGuid();
        await HoldActiveClaimAsync(store, id);
        MessageContext context = CreateContext(id, extraHeaders: Count(count));
        MarkRedeliveryEndpoint(context);
        int handlerCalls = 0;

        await CreateMiddleware(store, diagnostics: diagnostics)
            .InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        context.Items[WellKnownItemKeys.InboxFiltered].Should().Be(true);
        handlerCalls.Should().Be(0);
        diagnostics.DuplicateCount.Should().Be(1);
    }

    [Theory]
    [InlineData("9999999999")]
    [InlineData("99999999999")]
    [InlineData("007")]
    public async Task InvokeAsync_RedeliveryEndpointLargeOrPaddedCount_ThrowsInboxClaimActiveException(string count)
    {
        IInboxStore store = new InMemoryInboxStore();
        var diagnostics = new InboxDiagnostics();
        Guid id = Guid.NewGuid();
        await HoldActiveClaimAsync(store, id);
        MessageContext context = CreateContext(id, extraHeaders: Count(count));
        MarkRedeliveryEndpoint(context);

        Func<Task> act = () => CreateMiddleware(store, diagnostics: diagnostics)
            .InvokeAsync(context, PublishOneMessage(() => { }));

        await act.Should().ThrowAsync<InboxClaimActiveException>();
        diagnostics.DuplicateCount.Should().Be(0);
    }

    public static IEnumerable<object?[]> NotTrueValues =>
    [
        [false],
        ["true"],
        [1],
        [null],
    ];

    [Theory]
    [MemberData(nameof(NotTrueValues))]
    public async Task InvokeAsync_RedeliveryEndpointRedeliveredNotTrue_TreatedAsFirstDelivery(object? redelivered)
    {
        IInboxStore store = new InMemoryInboxStore();
        Guid id = Guid.NewGuid();
        await HoldActiveClaimAsync(store, id);
        MessageContext context = CreateContext(id);
        MarkRedeliveryEndpoint(context, redelivered, setRedelivered: true);

        await CreateMiddleware(store).InvokeAsync(context, PublishOneMessage(() => { }));

        context.Items[WellKnownItemKeys.InboxFiltered].Should().Be(true);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("redelivered")]
    [InlineData("both")]
    public async Task InvokeAsync_EndpointWithoutRedeliveryCopyOnActiveClaim_AcksAsDuplicate(string signal)
    {
        IInboxStore store = new InMemoryInboxStore();
        var diagnostics = new InboxDiagnostics();
        Guid id = Guid.NewGuid();
        await HoldActiveClaimAsync(store, id);
        bool withCount = signal is "count" or "both";
        bool withRedelivered = signal is "redelivered" or "both";
        MessageContext context = CreateContext(id, extraHeaders: withCount ? Count("3") : null);
        if (withRedelivered)
        {
            context.Items[WellKnownItemKeys.Redelivered] = true;
        }

        int handlerCalls = 0;
        await CreateMiddleware(store, diagnostics: diagnostics)
            .InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        context.Items[WellKnownItemKeys.InboxFiltered].Should().Be(true);
        handlerCalls.Should().Be(0);
        diagnostics.DuplicateCount.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(NotTrueValues))]
    public async Task InvokeAsync_DelayedRedeliveryActiveNotTrue_AcksAsDuplicate(object? active)
    {
        IInboxStore store = new InMemoryInboxStore();
        var diagnostics = new InboxDiagnostics();
        Guid id = Guid.NewGuid();
        await HoldActiveClaimAsync(store, id);
        MessageContext context = CreateContext(id, extraHeaders: Count("2"));
        context.Items[WellKnownItemKeys.DelayedRedeliveryActive] = active;

        await CreateMiddleware(store, diagnostics: diagnostics).InvokeAsync(context, PublishOneMessage(() => { }));

        context.Items[WellKnownItemKeys.InboxFiltered].Should().Be(true);
        diagnostics.DuplicateCount.Should().Be(1);
    }

    [Fact]
    public async Task InvokeAsync_DelayedRedeliveryKeysOnWire_AreIgnored()
    {
        IInboxStore store = new InMemoryInboxStore();
        Guid id = Guid.NewGuid();
        await HoldActiveClaimAsync(store, id);
        MessageContext context = CreateContext(
            id,
            extraHeaders: new Dictionary<string, string>
            {
                [WellKnownItemKeys.DelayedRedeliveryActive] = "true",
                [WellKnownItemKeys.Redelivered] = "true",
                [DelayedRedeliveryHeaders.Count] = "2",
            });

        await CreateMiddleware(store).InvokeAsync(context, PublishOneMessage(() => { }));

        context.Items[WellKnownItemKeys.InboxFiltered].Should().Be(true);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task InvokeAsync_RedeliveryEndpointCopyOnProcessedEntry_AcksAsDuplicate(string kind)
    {
        IInboxStore store = CreateStore(kind);
        var diagnostics = new InboxDiagnostics();
        Guid id = Guid.NewGuid();
        await HoldProcessedEntryAsync(store, id);
        MessageContext context = CreateContext(id, extraHeaders: Count("2"));
        MarkRedeliveryEndpoint(context);
        int handlerCalls = 0;

        await CreateMiddleware(store, diagnostics: diagnostics)
            .InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        context.Items[WellKnownItemKeys.InboxFiltered].Should().Be(true);
        handlerCalls.Should().Be(0);
        diagnostics.DuplicateCount.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task InvokeAsync_RedeliveryEndpointCopyAcquiresLock_ProcessesAndMarksProcessed(string kind)
    {
        IInboxStore store = CreateStore(kind);
        Guid id = Guid.NewGuid();
        MessageContext context = CreateContext(id, extraHeaders: Count("1"));
        MarkRedeliveryEndpoint(context);
        int handlerCalls = 0;

        await CreateMiddleware(store).InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        handlerCalls.Should().Be(1);
        (await CountOutboxRowsAsync()).Should().Be(1);
        context.Items.ContainsKey(WellKnownItemKeys.InboxFiltered).Should().BeFalse();
        (await store.TryLockAsync(id, EndpointName, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken))
            .Should().Be(InboxLockResult.Processed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public async Task InvokeAsync_RedeliveryEndpointUnknownLockResult_FailsClosedAsDuplicate(int rawResult)
    {
        IInboxStore store = Substitute.For<IInboxStore>();
        store
            .TryLockAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult((InboxLockResult)rawResult));
        MessageContext context = CreateContext(Guid.NewGuid(), extraHeaders: Count("1"));
        MarkRedeliveryEndpoint(context);
        int handlerCalls = 0;

        await CreateMiddleware(store).InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        handlerCalls.Should().Be(0);
        context.Items[WellKnownItemKeys.InboxFiltered].Should().Be(true);
    }

    // ---- E: Guid.Empty on a redelivery endpoint ----

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task InvokeAsync_RedeliveryEndpointEmptyMessageId_ProcessesWithoutInboxClaim(string kind)
    {
        IInboxStore store = CreateStore(kind);
        MessageContext context = CreateContext(Guid.Empty);
        MarkRedeliveryEndpoint(context);
        int handlerCalls = 0;

        await CreateMiddleware(store).InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        handlerCalls.Should().Be(1);
        (await CountOutboxRowsAsync()).Should().Be(1);
        context.Items.ContainsKey(WellKnownItemKeys.InboxFiltered).Should().BeFalse();
        if (kind == EfSqlite)
        {
            (await _dbContext.Set<InboxMessage>().CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
        }

        (await store.TryLockAsync(Guid.Empty, EndpointName, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken))
            .Should().Be(InboxLockResult.Acquired);
    }

    [Fact]
    public async Task InvokeAsync_RedeliveryEndpointEmptyMessageId_NeverCallsTryLock()
    {
        var store = new CountingInboxStore();
        var diagnostics = new InboxDiagnostics();
        MessageContext context = CreateContext(Guid.Empty);
        MarkRedeliveryEndpoint(context);

        await CreateMiddleware(store, diagnostics: diagnostics).InvokeAsync(context, PublishOneMessage(() => { }));

        store.TryLockCalls.Should().Be(0);
        diagnostics.DuplicateCount.Should().Be(0);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("redelivered")]
    public async Task InvokeAsync_RedeliveryEndpointEmptyMessageIdWithCopySignals_ProcessesWithoutClaim(string signal)
    {
        var store = new CountingInboxStore();
        MessageContext context = CreateContext(Guid.Empty, extraHeaders: signal == "count" ? Count("2") : null);
        MarkRedeliveryEndpoint(context, redelivered: true, setRedelivered: signal == "redelivered");
        int handlerCalls = 0;

        await CreateMiddleware(store).InvokeAsync(context, PublishOneMessage(() => handlerCalls++));

        handlerCalls.Should().Be(1);
        store.TryLockCalls.Should().Be(0);
    }

    [Fact]
    public async Task InvokeAsync_RedeliveryEndpointTwoEmptyMessageIds_BothProcessed()
    {
        TransactionalOutboxMiddleware middleware = CreateMiddleware(new InMemoryInboxStore());
        int handlerCalls = 0;

        for (int i = 0; i < 2; i++)
        {
            MessageContext context = CreateContext(Guid.Empty);
            MarkRedeliveryEndpoint(context);
            await middleware.InvokeAsync(context, PublishOneMessage(() => handlerCalls++));
            context.Items.ContainsKey(WellKnownItemKeys.InboxFiltered).Should().BeFalse();
        }

        handlerCalls.Should().Be(2);
        (await CountOutboxRowsAsync()).Should().Be(2);
    }

    [Fact]
    public async Task InvokeAsync_RedeliveryEndpointEmptyMessageId_LogsWarningOncePerEndpointThenDebug()
    {
        var gate = new EmptyMessageIdWarningGate();
        var logger = new CapturingLogger();
        TransactionalOutboxMiddleware middleware = CreateMiddleware(new InMemoryInboxStore(), gate, logger);

        foreach (string endpoint in new[] { "ep-a", "ep-a", "ep-b" })
        {
            MessageContext context = CreateContext(Guid.Empty, endpointName: endpoint);
            MarkRedeliveryEndpoint(context);
            await middleware.InvokeAsync(context, PublishOneMessage(() => { }));
        }

        List<CapturingLogger.Entry> relevant = logger.Entries
            .Where(e => e.Message.Contains("without a valid MessageId"))
            .ToList();
        relevant.Count(e => e.Level == LogLevel.Warning).Should().Be(2);
        relevant.Count(e => e.Level == LogLevel.Debug).Should().Be(1);
    }

    [Fact]
    public async Task InvokeAsync_EndpointWithoutRedeliveryEmptyMessageId_KeepsInboxDeduplication()
    {
        var store = new CountingInboxStore();
        var logger = new CapturingLogger();
        TransactionalOutboxMiddleware middleware = CreateMiddleware(store, logger: logger);
        int handlerCalls = 0;

        MessageContext first = CreateContext(Guid.Empty);
        await middleware.InvokeAsync(first, PublishOneMessage(() => handlerCalls++));
        MessageContext second = CreateContext(Guid.Empty);
        await middleware.InvokeAsync(second, PublishOneMessage(() => handlerCalls++));

        handlerCalls.Should().Be(1);
        first.Items.ContainsKey(WellKnownItemKeys.InboxFiltered).Should().BeFalse();
        second.Items[WellKnownItemKeys.InboxFiltered].Should().Be(true);
        store.TryLockCalls.Should().Be(2);
        logger.Entries.Count(e => e.Message.Contains("without a valid MessageId")).Should().Be(0);
    }

    // ---- F: the warning gate ----

    [Fact]
    public void TryEnterFirstWarning_SameEndpointTwice_ReturnsTrueThenFalse()
    {
        var gate = new EmptyMessageIdWarningGate();

        gate.TryEnterFirstWarning("ep").Should().BeTrue();
        gate.TryEnterFirstWarning("ep").Should().BeFalse();
    }

    [Fact]
    public void TryEnterFirstWarning_DifferentEndpoints_ReturnsTrueForEach()
    {
        var gate = new EmptyMessageIdWarningGate();

        gate.TryEnterFirstWarning("ep-a").Should().BeTrue();
        gate.TryEnterFirstWarning("ep-b").Should().BeTrue();
    }

    // ---- D: DI singleton ----

    [Fact]
    public async Task AddBareWireOutbox_MiddlewaresInTwoScopes_ShareOneEmptyMessageIdWarningGate()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBareWireOutbox(configureDbContext: o => o.UseSqlite("DataSource=:memory:"));
        await using ServiceProvider provider = services.BuildServiceProvider();

        await using AsyncServiceScope first = provider.CreateAsyncScope();
        await using AsyncServiceScope second = provider.CreateAsyncScope();
        EmptyMessageIdWarningGate firstGate = first.ServiceProvider.GetServices<IMessageMiddleware>()
            .OfType<TransactionalOutboxMiddleware>().Single().EmptyMessageIdWarningGate;
        EmptyMessageIdWarningGate secondGate = second.ServiceProvider.GetServices<IMessageMiddleware>()
            .OfType<TransactionalOutboxMiddleware>().Single().EmptyMessageIdWarningGate;

        firstGate.Should().BeSameAs(secondGate);
        firstGate.Should().BeSameAs(provider.GetRequiredService<EmptyMessageIdWarningGate>());
    }

    // ---- I: InboxFilter additions ----

    [Fact]
    public async Task TryLockUnrecordedAsync_ActiveClaim_DoesNotRecordDuplicate()
    {
        var store = new InMemoryInboxStore();
        var diagnostics = new InboxDiagnostics();
        InboxFilter filter = CreateFilter(store, diagnostics);
        Guid id = Guid.NewGuid();
        CancellationToken ct = TestContext.Current.CancellationToken;

        (await filter.TryLockUnrecordedAsync(id, EndpointName, ct)).Should().Be(InboxLockResult.Acquired);
        (await filter.TryLockUnrecordedAsync(id, EndpointName, ct)).Should().Be(InboxLockResult.ActiveClaim);

        diagnostics.DuplicateCount.Should().Be(0);
    }

    [Fact]
    public void RecordDuplicate_NonAcquired_IncrementsDuplicateCount()
    {
        var diagnostics = new InboxDiagnostics();
        InboxFilter filter = CreateFilter(new InMemoryInboxStore(), diagnostics);

        filter.RecordDuplicate(Guid.NewGuid(), InboxLockResult.ActiveClaim, EndpointName);
        filter.RecordDuplicate(Guid.NewGuid(), InboxLockResult.Processed, EndpointName);

        diagnostics.DuplicateCount.Should().Be(2);
    }

    [Fact]
    public void RecordDuplicate_Acquired_DoesNothing()
    {
        var diagnostics = new InboxDiagnostics();
        InboxFilter filter = CreateFilter(new InMemoryInboxStore(), diagnostics);

        filter.RecordDuplicate(Guid.NewGuid(), InboxLockResult.Acquired, EndpointName);

        diagnostics.DuplicateCount.Should().Be(0);
    }

    private static InboxFilter CreateFilter(IInboxStore store, InboxDiagnostics diagnostics) =>
        new(store, OutboxOptions.Default, NullLogger<InboxFilter>.Instance, diagnostics);

    // ---- helpers ----

    private sealed class CapturingLogger : ILogger<TransactionalOutboxMiddleware>
    {
        public List<Entry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add(new Entry(logLevel, formatter(state, exception)));

        public sealed record Entry(LogLevel Level, string Message);
    }

    private sealed class CountingInboxStore : IInboxStore
    {
        private readonly InMemoryInboxStore _inner = new();

        public int TryLockCalls { get; private set; }

        public ValueTask<InboxLockResult> TryLockAsync(
            Guid messageId,
            string consumerType,
            TimeSpan lockTimeout,
            CancellationToken cancellationToken = default)
        {
            TryLockCalls++;
            return _inner.TryLockAsync(messageId, consumerType, lockTimeout, cancellationToken);
        }

        public ValueTask MarkProcessedAsync(
            Guid messageId,
            string consumerType,
            CancellationToken cancellationToken = default)
            => _inner.MarkProcessedAsync(messageId, consumerType, cancellationToken);

        public ValueTask CleanupAsync(
            TimeSpan retention,
            CancellationToken cancellationToken = default)
            => _inner.CleanupAsync(retention, cancellationToken);
    }
}
