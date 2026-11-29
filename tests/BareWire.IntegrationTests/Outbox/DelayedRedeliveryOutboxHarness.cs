using System.Buffers;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Globalization;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Observability;
using BareWire.Outbox;
using BareWire.Outbox.EntityFramework;
using BareWire.Serialization.Json;
using BareWire.Transport.InMemory;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using BareWire.Transport.RabbitMQ.Topology;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using RabbitMQ.Client;

// BareWire and RabbitMQ.Client both expose an ExchangeType; the topology API uses BareWire's.
using ExchangeType = BareWire.Abstractions.ExchangeType;

namespace BareWire.IntegrationTests.Outbox;

// ── Messages ─────────────────────────────────────────────────────────────────

/// <summary>The business command the delayed redelivery scenarios publish and consume.</summary>
/// <param name="OrderId">Identifies the order; the probe keys every observation by this value.</param>
public sealed record DelayedRedeliveryOrder(Guid OrderId);

/// <summary>
/// The business effect a consumer publishes through the transactional outbox. Exactly one of these per order is the
/// "no loss, no duplicate" evidence.
/// </summary>
/// <param name="OrderId">The order the effect belongs to.</param>
public sealed record DelayedRedeliveryEffectRecorded(Guid OrderId);

// ── Manual clock ─────────────────────────────────────────────────────────────

/// <summary>
/// A <see cref="TimeProvider"/> whose time only moves when a test calls <see cref="Advance"/>. It is handed ONLY to
/// the in-memory delayed redelivery scheduler (never registered in the container), so the stage backoff, the runner,
/// the outbox dispatcher and the inbox store keep running on real time.
/// </summary>
/// <remarks>
/// The scheduler creates a timer disarmed (<see cref="Timeout.InfiniteTimeSpan"/>), arms it with
/// <see cref="ITimer.Change"/> and disposes it from inside its own callback. Hence: all timers live in one list
/// guarded by one lock; <see cref="Advance"/> moves the time and snapshots the due armed timers under the lock, then
/// disarms them and invokes the callbacks OUTSIDE the lock (a callback may create new timers or dispose itself);
/// <see cref="ITimer.Change"/> and <see cref="ITimer.Dispose"/> are idempotent. A timer armed with a zero due time
/// fires on the next <see cref="Advance"/> call (of any size, including <see cref="TimeSpan.Zero"/>). Periodic
/// timers are not supported.
/// </remarks>
internal sealed class ManualDelayedRedeliveryClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now;

    /// <summary>Initializes the clock at <paramref name="start"/>.</summary>
    /// <param name="start">The instant <see cref="GetUtcNow"/> reports until the first <see cref="Advance"/>.</param>
    public ManualDelayedRedeliveryClock(DateTimeOffset start) => _now = start;

    /// <summary>Gets the number of armed (non-infinite due time) timers that have not been disposed.</summary>
    public int ArmedTimers
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count(t => t.DueAt is not null);
            }
        }
    }

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    /// <inheritdoc />
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);

        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>
    /// Moves the clock forward and fires every armed timer whose due time has been reached, in due-time order.
    /// Callbacks run on the calling thread, outside the lock.
    /// </summary>
    /// <param name="by">How far to move the clock. Must not be negative.</param>
    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);

        List<ManualTimer> due;
        lock (_gate)
        {
            _now += by;
            due = [.. _timers.Where(t => t.DueAt is { } at && at <= _now).OrderBy(t => t.DueAt)];
            foreach (ManualTimer timer in due)
            {
                timer.DueAt = null;
            }
        }

        foreach (ManualTimer timer in due)
        {
            timer.Fire();
        }
    }

    private bool ChangeTimer(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan && period != TimeSpan.Zero)
        {
            throw new NotSupportedException("Periodic timers are not supported by the manual clock.");
        }

        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(dueTime, TimeSpan.Zero);
        }

        lock (_gate)
        {
            if (timer.Disposed)
            {
                return false;
            }

            timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime;
            return true;
        }
    }

    private void RemoveTimer(ManualTimer timer)
    {
        lock (_gate)
        {
            timer.Disposed = true;
            timer.DueAt = null;
            _timers.Remove(timer);
        }
    }

    private sealed class ManualTimer(ManualDelayedRedeliveryClock clock, TimerCallback callback, object? state)
        : ITimer
    {
        // Both are guarded by the clock's lock.
        internal DateTimeOffset? DueAt { get; set; }

        internal bool Disposed { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => clock.ChangeTimer(this, dueTime, period);

        public void Dispose() => clock.RemoveTimer(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        internal void Fire() => callback(state);
    }
}

// ── Database fault ───────────────────────────────────────────────────────────

/// <summary>
/// An EF Core command interceptor that fails every command while armed, with a SQLite error that stands for an
/// unreachable database. It sits on the outbox <c>DbContext</c> only; the harness's own admin queries use a separate
/// context and are never faulted.
/// </summary>
internal sealed class SwitchableDbFaultInterceptor : DbCommandInterceptor
{
    private volatile bool _armed;
    private int _faultedCommands;

    /// <summary>Gets the number of commands that were failed so far.</summary>
    public int FaultedCommands => Volatile.Read(ref _faultedCommands);

    /// <summary>Starts failing every command.</summary>
    public void Arm() => _armed = true;

    /// <summary>Stops failing commands.</summary>
    public void Disarm() => _armed = false;

    /// <inheritdoc />
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        ThrowIfArmed();
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfArmed();
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        ThrowIfArmed();
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfArmed();
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        ThrowIfArmed();
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfArmed();
        return ValueTask.FromResult(result);
    }

    private void ThrowIfArmed()
    {
        if (!_armed)
        {
            return;
        }

        Interlocked.Increment(ref _faultedCommands);
        throw new SqliteException("database unavailable (test fault)", 10);
    }
}

// ── Probe ────────────────────────────────────────────────────────────────────

/// <summary>What <see cref="ItemsSnapshotMiddleware"/> saw on one delivery.</summary>
/// <param name="Headers">A copy of <c>MessageContext.Headers</c>.</param>
/// <param name="HasDelayedRedeliveryActiveItem">Whether <c>MessageContext.Items</c> holds the runner's active marker.</param>
/// <param name="HasRedeliveredItem">Whether <c>MessageContext.Items</c> holds the transport's redelivered marker.</param>
/// <param name="DelayedRedeliveryActiveItemType">Full type name of the active marker value, or null when absent.</param>
/// <param name="RedeliveredItemType">Full type name of the redelivered marker value, or null when absent.</param>
internal sealed record ItemsSnapshot(
    IReadOnlyDictionary<string, string> Headers,
    bool HasDelayedRedeliveryActiveItem,
    bool HasRedeliveredItem,
    string? DelayedRedeliveryActiveItemType,
    string? RedeliveredItemType);

/// <summary>
/// Thread-safe collector shared (as a DI singleton) by every test consumer, the sink consumers and the snapshot
/// middleware. Every observation is keyed by the order id (or, for snapshots, the message id).
/// </summary>
internal sealed class DelayedRedeliveryEffectProbe
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, int> _attempts = [];
    private readonly Dictionary<Guid, List<(string? Count, string? Deferrals)>> _headersSeen = [];
    private readonly Dictionary<Guid, IReadOnlyDictionary<string, string>> _lastHeaders = [];
    private readonly Dictionary<Guid, int> _effects = [];
    private readonly Dictionary<Guid, int> _deadLettered = [];
    private readonly Dictionary<Guid, (string? Count, string? Deferrals)> _deadLetterHeaders = [];
    private readonly Dictionary<Guid, List<ItemsSnapshot>> _snapshots = [];

    /// <summary>Gets how many times a business consumer ran for the order (successful or not).</summary>
    public int AttemptsOf(Guid orderId)
    {
        lock (_gate)
        {
            return _attempts.GetValueOrDefault(orderId);
        }
    }

    /// <summary>Gets the delayed redelivery counters the business consumer saw, one entry per delivery, in order.</summary>
    public IReadOnlyList<(string? Count, string? Deferrals)> HeadersSeenBy(Guid orderId)
    {
        lock (_gate)
        {
            return _headersSeen.TryGetValue(orderId, out List<(string?, string?)>? seen) ? [.. seen] : [];
        }
    }

    /// <summary>Gets how many effect events for the order reached the sink queue.</summary>
    public int EffectsReceived(Guid orderId)
    {
        lock (_gate)
        {
            return _effects.GetValueOrDefault(orderId);
        }
    }

    /// <summary>Gets how many dead-lettered copies of the order reached the DLQ sink.</summary>
    public int DeadLettered(Guid orderId)
    {
        lock (_gate)
        {
            return _deadLettered.GetValueOrDefault(orderId);
        }
    }

    /// <summary>Gets the delayed redelivery counters on the last dead-lettered copy of the order.</summary>
    public (string? Count, string? Deferrals) DeadLetterHeaders(Guid orderId)
    {
        lock (_gate)
        {
            return _deadLetterHeaders.GetValueOrDefault(orderId);
        }
    }

    /// <summary>Gets the snapshots <see cref="ItemsSnapshotMiddleware"/> took for the message id, in order.</summary>
    public IReadOnlyList<ItemsSnapshot> SnapshotsOf(Guid messageId)
    {
        lock (_gate)
        {
            return _snapshots.TryGetValue(messageId, out List<ItemsSnapshot>? list) ? [.. list] : [];
        }
    }

    /// <summary>Gets a copy of the headers the business consumer saw on its last delivery of the order.</summary>
    public IReadOnlyDictionary<string, string> ConsumerHeadersOf(Guid orderId)
    {
        lock (_gate)
        {
            return _lastHeaders.TryGetValue(orderId, out IReadOnlyDictionary<string, string>? headers)
                ? headers
                : new Dictionary<string, string>();
        }
    }

    /// <summary>Records one business consumer delivery and returns its 1-based attempt number.</summary>
    internal int RecordAttempt(Guid orderId, IReadOnlyDictionary<string, string> headers)
    {
        lock (_gate)
        {
            int attempt = _attempts.GetValueOrDefault(orderId) + 1;
            _attempts[orderId] = attempt;

            headers.TryGetValue(DelayedRedeliveryHeaders.Count, out string? count);
            headers.TryGetValue(DelayedRedeliveryHeaders.Deferrals, out string? deferrals);
            if (!_headersSeen.TryGetValue(orderId, out List<(string?, string?)>? seen))
            {
                _headersSeen[orderId] = seen = [];
            }

            seen.Add((count, deferrals));
            _lastHeaders[orderId] = new Dictionary<string, string>(headers, StringComparer.Ordinal);
            return attempt;
        }
    }

    /// <summary>Records one effect event received by the sink.</summary>
    internal void RecordEffectReceived(Guid orderId)
    {
        lock (_gate)
        {
            _effects[orderId] = _effects.GetValueOrDefault(orderId) + 1;
        }
    }

    /// <summary>Records one dead-lettered copy received by the DLQ sink.</summary>
    internal void RecordDeadLetter(Guid orderId, IReadOnlyDictionary<string, string> headers)
    {
        lock (_gate)
        {
            _deadLettered[orderId] = _deadLettered.GetValueOrDefault(orderId) + 1;
            headers.TryGetValue(DelayedRedeliveryHeaders.Count, out string? count);
            headers.TryGetValue(DelayedRedeliveryHeaders.Deferrals, out string? deferrals);
            _deadLetterHeaders[orderId] = (count, deferrals);
        }
    }

    /// <summary>Records a snapshot taken by the middleware.</summary>
    internal void RecordSnapshot(Guid messageId, ItemsSnapshot snapshot)
    {
        lock (_gate)
        {
            if (!_snapshots.TryGetValue(messageId, out List<ItemsSnapshot>? list))
            {
                _snapshots[messageId] = list = [];
            }

            list.Add(snapshot);
        }
    }
}

/// <summary>
/// A test middleware, registered as a DI <c>IMessageMiddleware</c> ahead of the transactional outbox middleware, that
/// records a copy of <c>MessageContext.Headers</c> and which well-known item keys <c>MessageContext.Items</c> holds
/// when the delivery enters the consume pipeline (exactly what the runner wrote, before the outbox middleware ran),
/// then forwards unchanged. It runs OUTSIDE the transactional outbox middleware, so it also sees a delivery the
/// inbox gate then filters as a duplicate.
/// </summary>
/// <remarks>
/// Reading <c>Items</c> allocates the (empty) dictionary lazily when no framework code had; nothing is written to it.
/// </remarks>
internal sealed class ItemsSnapshotMiddleware(DelayedRedeliveryEffectProbe probe) : IMessageMiddleware
{
    /// <inheritdoc />
    public Task InvokeAsync(MessageContext context, NextMiddleware nextMiddleware)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(nextMiddleware);

        bool hasActive = context.Items.TryGetValue(WellKnownItemKeys.DelayedRedeliveryActive, out object? active);
        bool hasRedelivered = context.Items.TryGetValue(WellKnownItemKeys.Redelivered, out object? redelivered);

        probe.RecordSnapshot(
            context.MessageId,
            new ItemsSnapshot(
                new Dictionary<string, string>(context.Headers, StringComparer.Ordinal),
                hasActive,
                hasRedelivered,
                hasActive ? active?.GetType().FullName ?? "null" : null,
                hasRedelivered ? redelivered?.GetType().FullName ?? "null" : null));

        return nextMiddleware(context);
    }
}

// ── Metrics ──────────────────────────────────────────────────────────────────

/// <summary>
/// A <see cref="MeterListener"/> owned by one host (never global or static) that records the delayed redelivery
/// instruments and the inbox duplicates counter of THAT host's <see cref="IMeterFactory"/>, narrowed to one endpoint.
/// </summary>
internal sealed class DelayedRedeliveryMetricsRecorder : IDisposable
{
    /// <summary>Instrument name of <c>barewire.messages.redelivery_scheduled</c>.</summary>
    internal const string Scheduled = "barewire.messages.redelivery_scheduled";

    /// <summary>Instrument name of <c>barewire.messages.redelivery_exhausted</c>.</summary>
    internal const string Exhausted = "barewire.messages.redelivery_exhausted";

    /// <summary>Instrument name of <c>barewire.messages.redelivery_failed</c>.</summary>
    internal const string Failed = "barewire.messages.redelivery_failed";

    /// <summary>Instrument name of <c>barewire.messages.redelivery_deferred</c>.</summary>
    internal const string Deferred = "barewire.messages.redelivery_deferred";

    /// <summary>Instrument name of <c>barewire.inbox.duplicates</c> (tag <c>consumer_type</c>).</summary>
    internal const string InboxDuplicates = "barewire.inbox.duplicates";

    private const string MeterName = "BareWire";

    private static readonly string[] InstrumentNames = [Scheduled, Exhausted, Failed, Deferred, InboxDuplicates];

    private readonly string _endpointName;
    private readonly IMeterFactory _meterFactory;
    private readonly ConcurrentQueue<Measurement> _measurements = new();
    private readonly MeterListener _listener = new();
    private bool _started;
    private bool _disposed;

    /// <summary>Creates a recorder for one endpoint; call <see cref="Start"/> before the first publication.</summary>
    /// <param name="endpointName">The endpoint (or inbox consumer type) name measurements are narrowed to.</param>
    /// <param name="meterFactory">The meter factory of the host whose instruments are observed.</param>
    internal DelayedRedeliveryMetricsRecorder(string endpointName, IMeterFactory meterFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointName);
        ArgumentNullException.ThrowIfNull(meterFactory);

        _endpointName = endpointName;
        _meterFactory = meterFactory;
    }

    /// <summary>
    /// Starts listening. An instrument that already exists is replayed to the listener, but a measurement taken
    /// before this call is never delivered, so the host calls it before the first publication.
    /// </summary>
    internal void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == MeterName
                && ReferenceEquals(instrument.Meter.Scope, _meterFactory)
                && Array.IndexOf(InstrumentNames, instrument.Name) >= 0)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };

        _listener.SetMeasurementEventCallback<long>(OnMeasurement);
        _listener.Start();
    }

    /// <summary>
    /// Sums the measurements of <paramref name="instrument"/> for this endpoint whose tags match every supplied
    /// filter (a filter left <see langword="null"/> is ignored).
    /// </summary>
    /// <param name="instrument">One of the instrument-name constants of this type.</param>
    /// <param name="reason">The <c>reason</c> tag, if filtered.</param>
    /// <param name="errorType">The <c>error_type</c> tag, if filtered.</param>
    /// <param name="level">The <c>level</c> tag, if filtered.</param>
    internal long Count(string instrument, string? reason = null, string? errorType = null, int? level = null)
    {
        ArgumentNullException.ThrowIfNull(instrument);

        long total = 0;
        foreach (Measurement m in _measurements)
        {
            if (m.Instrument == instrument
                && (reason is null || m.Reason == reason)
                && (errorType is null || m.ErrorType == errorType)
                && (level is null || m.Level == level))
            {
                total += m.Value;
            }
        }

        return total;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _listener.Dispose();
    }

    private void OnMeasurement(
        Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        string? owner = null;
        string? reason = null;
        string? errorType = null;
        int? level = null;
        string ownerTag = instrument.Name == InboxDuplicates ? "consumer_type" : "endpoint";

        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (tag.Key == ownerTag)
            {
                owner = tag.Value?.ToString();
            }
            else if (tag.Key == "reason")
            {
                reason = tag.Value?.ToString();
            }
            else if (tag.Key == "error_type")
            {
                errorType = tag.Value?.ToString();
            }
            else if (tag.Key == "level" && tag.Value is not null)
            {
                level = Convert.ToInt32(tag.Value, CultureInfo.InvariantCulture);
            }
        }

        if (string.Equals(owner, _endpointName, StringComparison.Ordinal))
        {
            _measurements.Enqueue(new Measurement(instrument.Name, value, reason, errorType, level));
        }
    }

    private sealed record Measurement(string Instrument, long Value, string? Reason, string? ErrorType, int? Level);
}

// ── Log capture ──────────────────────────────────────────────────────────────

/// <summary>One captured log entry; <see cref="Message"/> already contains the exception text, if any.</summary>
internal sealed record DelayedRedeliveryCapturedLog(string Category, LogLevel Level, string Message);

/// <summary>A thread-safe logger provider that keeps every entry of one host in memory.</summary>
internal sealed class DelayedRedeliveryLogCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<DelayedRedeliveryCapturedLog> _logs = new();

    /// <summary>Gets a snapshot of the captured entries.</summary>
    public IReadOnlyList<DelayedRedeliveryCapturedLog> Logs => [.. _logs];

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _logs);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<DelayedRedeliveryCapturedLog> logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);

            string message = formatter(state, exception);
            if (exception is not null)
            {
                message = $"{message} {exception}";
            }

            logs.Enqueue(new DelayedRedeliveryCapturedLog(category, logLevel, message));
        }
    }
}

// ── Consumers ────────────────────────────────────────────────────────────────

/// <summary>Fails its first attempt for an order; later attempts publish the business effect.</summary>
internal sealed class FailingOnceConsumer(DelayedRedeliveryEffectProbe probe) : IConsumer<DelayedRedeliveryOrder>
{
    /// <inheritdoc />
    public async Task ConsumeAsync(ConsumeContext<DelayedRedeliveryOrder> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Guid orderId = context.Message.OrderId;
        int attempt = probe.RecordAttempt(orderId, context.Headers);
        if (attempt == 1)
        {
            throw new InvalidOperationException("Simulated first-attempt failure (test fault).");
        }

        await context.PublishAsync(new DelayedRedeliveryEffectRecorded(orderId), context.CancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Publishes the business effect and THEN fails on its first attempt, so the consume transaction (and the buffered
/// effect) must roll back; later attempts succeed.
/// </summary>
internal sealed class PartialWriteConsumer(DelayedRedeliveryEffectProbe probe) : IConsumer<DelayedRedeliveryOrder>
{
    /// <inheritdoc />
    public async Task ConsumeAsync(ConsumeContext<DelayedRedeliveryOrder> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Guid orderId = context.Message.OrderId;
        int attempt = probe.RecordAttempt(orderId, context.Headers);

        await context.PublishAsync(new DelayedRedeliveryEffectRecorded(orderId), context.CancellationToken)
            .ConfigureAwait(false);

        if (attempt == 1)
        {
            throw new InvalidOperationException("Simulated failure after a partial write (test fault).");
        }
    }
}

/// <summary>Never fails: records the attempt and publishes the business effect.</summary>
internal sealed class AlwaysSucceedingConsumer(DelayedRedeliveryEffectProbe probe) : IConsumer<DelayedRedeliveryOrder>
{
    /// <inheritdoc />
    public async Task ConsumeAsync(ConsumeContext<DelayedRedeliveryOrder> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Guid orderId = context.Message.OrderId;
        probe.RecordAttempt(orderId, context.Headers);

        await context.PublishAsync(new DelayedRedeliveryEffectRecorded(orderId), context.CancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>Terminal consumer of the effect queue; counts what reached it.</summary>
internal sealed class EffectSinkConsumer(DelayedRedeliveryEffectProbe probe) : IConsumer<DelayedRedeliveryEffectRecorded>
{
    /// <inheritdoc />
    public Task ConsumeAsync(ConsumeContext<DelayedRedeliveryEffectRecorded> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        probe.RecordEffectReceived(context.Message.OrderId);
        return Task.CompletedTask;
    }
}

/// <summary>Terminal consumer of the dead-letter queue; records the order and its delayed redelivery counters.</summary>
internal sealed class DeadLetterSinkConsumer(DelayedRedeliveryEffectProbe probe) : IConsumer<DelayedRedeliveryOrder>
{
    /// <inheritdoc />
    public Task ConsumeAsync(ConsumeContext<DelayedRedeliveryOrder> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        probe.RecordDeadLetter(context.Message.OrderId, context.Headers);
        return Task.CompletedTask;
    }
}

// ── Scenario ─────────────────────────────────────────────────────────────────

/// <summary>Which business consumer the endpoint under test runs.</summary>
internal enum DelayedRedeliveryConsumerKind
{
    /// <summary>Fails the first attempt, then publishes the effect (<see cref="FailingOnceConsumer"/>).</summary>
    FailingOnce,

    /// <summary>Publishes the effect, then fails the first attempt (<see cref="PartialWriteConsumer"/>).</summary>
    PartialWrite,

    /// <summary>Always publishes the effect (<see cref="AlwaysSucceedingConsumer"/>).</summary>
    AlwaysSucceeding,
}

/// <summary>Which transport a host runs on.</summary>
internal enum DelayedRedeliveryTransportKind
{
    /// <summary>The in-process transport with a manual delayed redelivery clock.</summary>
    InMemory,

    /// <summary>A real RabbitMQ broker (Aspire fixture).</summary>
    RabbitMq,
}

/// <summary>
/// Names (all with a per-instance Guid suffix) and options of one scenario. Use a <c>with</c> expression to change
/// options; the suffix is preserved so names stay stable for the scenario.
/// </summary>
internal sealed record DelayedRedeliveryScenario
{
    /// <summary>Gets the unique suffix shared by every name below.</summary>
    public string Suffix { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>Gets the endpoint queue under test; also the inbox <c>ConsumerType</c> and the metric endpoint tag.</summary>
    public string EndpointName => $"dr-endpoint-{Suffix}";

    /// <summary>Gets the fanout exchange orders are published to.</summary>
    public string OrdersExchange => $"dr-orders-{Suffix}";

    /// <summary>Gets the fanout exchange effects are published to.</summary>
    public string EffectsExchange => $"dr-effects-{Suffix}";

    /// <summary>Gets the queue the effect sink consumes.</summary>
    public string EffectsQueue => $"dr-effects-q-{Suffix}";

    /// <summary>Gets the dead-letter exchange of the endpoint queue.</summary>
    public string DeadLetterExchange => $"dr-dlx-{Suffix}";

    /// <summary>Gets the dead-letter queue.</summary>
    public string DeadLetterQueue => $"dr-dlq-{Suffix}";

    /// <summary>Gets the delayed redelivery levels (whole seconds so the RabbitMQ level queues exist).</summary>
    public IReadOnlyList<TimeSpan> Intervals { get; init; } = [TimeSpan.FromSeconds(6)];

    /// <summary>Gets the business consumer of the endpoint under test.</summary>
    public DelayedRedeliveryConsumerKind Consumer { get; init; } = DelayedRedeliveryConsumerKind.FailingOnce;

    /// <summary>
    /// Gets whether the endpoint calls <c>UseDelayedRedelivery</c> (and, on RabbitMQ, declares the level queues).
    /// Off for the endpoint-without-redelivery gate scenario.
    /// </summary>
    public bool DelayedRedeliveryEnabled { get; init; } = true;

    /// <summary>Gets the outbox inbox claim lifetime; the minimum level interval is this plus max(5 s, 10 %).</summary>
    public TimeSpan InboxLockTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the outbox inbox retention, or <see langword="null"/> for the library default.</summary>
    public TimeSpan? InboxRetention { get; init; }
}

// ── Host ─────────────────────────────────────────────────────────────────────

/// <summary>
/// Hosts a real <c>BareWireBus</c> (in-memory or RabbitMQ), the production transactional outbox/inbox over a SQLite
/// file, a switchable database fault, a manual delayed redelivery clock (in-memory only), a business probe, a metrics
/// recorder and a log capture, for the Outbox + delayed redelivery scenarios. Construct via <see cref="StartAsync"/>
/// and dispose via <c>await using</c>; the dispatcher is NOT running until <see cref="StartDispatcher"/>.
/// </summary>
/// <remarks>
/// <para>
/// The container is built without a generic host, so hosted services (dispatcher, schema initializer) never run;
/// the harness creates the schema itself and runs one <c>OutboxDispatcher</c> on demand. The RabbitMQ connection
/// string is used only to configure the transport and to open the raw publish/cleanup connections; it is never
/// logged, never part of a failure message and never exposed by this type.
/// </para>
/// <para>
/// Admin SQL (<see cref="SetInboxClaimExpiryAsync"/>, <see cref="InsertActiveInboxClaimAsync"/>, the row counts)
/// runs on a separate <c>DbContext</c> without the fault interceptor, so it works while the fault is armed.
/// </para>
/// </remarks>
internal sealed class DelayedRedeliveryOutboxHost : IAsyncDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private readonly ServiceProvider _provider;
    private readonly IBusControl _busControl;
    private readonly DelayedRedeliveryScenario _scenario;
    private readonly DelayedRedeliveryLogCapture _logs;
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly string? _rabbitMqConnectionString;
    private OutboxDispatcher? _dispatcher;
    private bool _busStarted;
    private bool _disposed;

    private DelayedRedeliveryOutboxHost(
        ServiceProvider provider,
        IBusControl busControl,
        DelayedRedeliveryScenario scenario,
        DelayedRedeliveryTransportKind kind,
        ManualDelayedRedeliveryClock? clock,
        SwitchableDbFaultInterceptor fault,
        DelayedRedeliveryEffectProbe probe,
        DelayedRedeliveryMetricsRecorder metrics,
        DelayedRedeliveryLogCapture logs,
        OutboxOptions options,
        string dbPath,
        string connectionString,
        string? rabbitMqConnectionString)
    {
        _provider = provider;
        _busControl = busControl;
        _scenario = scenario;
        Kind = kind;
        Clock = clock;
        Fault = fault;
        Probe = probe;
        Metrics = metrics;
        _logs = logs;
        Options = options;
        _dbPath = dbPath;
        _connectionString = connectionString;
        _rabbitMqConnectionString = rabbitMqConnectionString;
    }

    /// <summary>Gets the transport this host runs on.</summary>
    internal DelayedRedeliveryTransportKind Kind { get; }

    /// <summary>Gets the bus's publish surface.</summary>
    internal IBus Bus => _busControl;

    /// <summary>Gets the container of the host — resolve any service (for example the transport adapter) from it.</summary>
    internal IServiceProvider Services => _provider;

    /// <summary>Gets the manual delayed redelivery clock; <see langword="null"/> on RabbitMQ (real time).</summary>
    internal ManualDelayedRedeliveryClock? Clock { get; }

    /// <summary>Gets the switchable database fault.</summary>
    internal SwitchableDbFaultInterceptor Fault { get; }

    /// <summary>Gets the business probe.</summary>
    internal DelayedRedeliveryEffectProbe Probe { get; }

    /// <summary>Gets the metrics recorder narrowed to this host's endpoint.</summary>
    internal DelayedRedeliveryMetricsRecorder Metrics { get; }

    /// <summary>Gets the outbox options the host was built with.</summary>
    internal OutboxOptions Options { get; }

    /// <summary>Gets the endpoint queue name; it is also the inbox <c>ConsumerType</c>.</summary>
    internal string EndpointName => _scenario.EndpointName;

    /// <summary>Gets the RabbitMQ adapter (the S6 seam lives on it); <see langword="null"/> on the in-memory transport.</summary>
    internal RabbitMqTransportAdapter? RabbitMqAdapter => _provider.GetService<ITransportAdapter>() as RabbitMqTransportAdapter;

    /// <summary>Gets the in-memory adapter; <see langword="null"/> on RabbitMQ.</summary>
    internal InMemoryTransportAdapter? InMemoryAdapter => _provider.GetService<ITransportAdapter>() as InMemoryTransportAdapter;

    /// <summary>
    /// Builds the container, starts the bus and returns the running host. Everything built so far is disposed when
    /// the start fails (for example on a configuration error), and the failure is rethrown.
    /// </summary>
    /// <param name="kind">The transport to run on.</param>
    /// <param name="rabbitMqConnectionString">The broker connection string; required for <c>RabbitMq</c>.</param>
    /// <param name="scenario">Names and options of the scenario.</param>
    /// <param name="cancellationToken">A long-lived token for the bus (consume loops run while it is not cancelled).</param>
    internal static async Task<DelayedRedeliveryOutboxHost> StartAsync(
        DelayedRedeliveryTransportKind kind,
        string? rabbitMqConnectionString,
        DelayedRedeliveryScenario scenario,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        if (kind == DelayedRedeliveryTransportKind.RabbitMq)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rabbitMqConnectionString);
        }

        string dbPath = Path.Combine(Path.GetTempPath(), $"barewire-dr-{Guid.NewGuid():N}.db");
        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            DefaultTimeout = 30,
            Pooling = false,
        }.ToString();

        var probe = new DelayedRedeliveryEffectProbe();
        var fault = new SwitchableDbFaultInterceptor();
        var logs = new DelayedRedeliveryLogCapture();
        var clock = kind == DelayedRedeliveryTransportKind.InMemory
            ? new ManualDelayedRedeliveryClock(DateTimeOffset.UtcNow)
            : null;

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Information));
        services.AddMetrics();
        services.AddBareWireJsonSerializer();
        services.AddSingleton(probe);

        RegisterTransport(services, kind, rabbitMqConnectionString, scenario, clock);

        services.AddBareWire(_ => { });
        services.AddBareWireObservability(o => o.EnableOpenTelemetry = false);

        // The endpoint runner runs every DI-registered IMessageMiddleware of the consume scope in registration
        // order (first = outermost), ahead of its own retry/dead-letter chain. IBusConfigurator.AddMiddleware<T>()
        // feeds a different (outbound/inbound pipeline) chain that the receive endpoint runner does not run, so the
        // snapshot middleware is registered here — BEFORE AddBareWireOutbox, which makes it the outermost one: it
        // sees every delivery, including the ones the inbox gate then filters.
        services.AddScoped<IMessageMiddleware, ItemsSnapshotMiddleware>();
        services.AddBareWireOutbox(
            o => o.UseSqlite(connectionString).AddInterceptors(fault),
            c =>
            {
                c.InboxLockTimeout = scenario.InboxLockTimeout;
                if (scenario.InboxRetention is { } retention)
                {
                    c.InboxRetention = retention;
                }

                c.AllowNonAtomicProvider = true;
            });

        services.AddTransient<FailingOnceConsumer>();
        services.AddTransient<PartialWriteConsumer>();
        services.AddTransient<AlwaysSucceedingConsumer>();
        services.AddTransient<EffectSinkConsumer>();
        services.AddTransient<DeadLetterSinkConsumer>();

        ServiceProvider provider = services.BuildServiceProvider();
        DelayedRedeliveryMetricsRecorder? metrics = null;
        DelayedRedeliveryOutboxHost? host = null;

        try
        {
            // The listener starts before the bus exists and long before the first publication — a measurement taken
            // before Start() is never seen.
            metrics = new DelayedRedeliveryMetricsRecorder(
                scenario.EndpointName, provider.GetRequiredService<IMeterFactory>());
            metrics.Start();

            host = new DelayedRedeliveryOutboxHost(
                provider,
                provider.GetRequiredService<IBusControl>(),
                scenario,
                kind,
                clock,
                fault,
                probe,
                metrics,
                logs,
                provider.GetRequiredService<OutboxOptions>(),
                dbPath,
                connectionString,
                rabbitMqConnectionString);

            await host.InitializeDatabaseAsync(cancellationToken).ConfigureAwait(false);
            await host._busControl.StartAsync(cancellationToken).ConfigureAwait(false);
            host._busStarted = true;
            return host;
        }
        catch
        {
            if (host is not null)
            {
                await host.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                metrics?.Dispose();
                await provider.DisposeAsync().ConfigureAwait(false);
                SqliteConnection.ClearAllPools();
                DeleteBestEffort(dbPath);
                DeleteBestEffort(dbPath + "-wal");
                DeleteBestEffort(dbPath + "-shm");
            }

            throw;
        }
    }

    /// <summary>
    /// Starts a host exactly like <see cref="StartAsync"/>, but returns the start failure instead of throwing it; a
    /// host that did start is disposed again straight away. Cancellation of <paramref name="cancellationToken"/> is
    /// not a start failure and propagates.
    /// </summary>
    /// <returns>The exception the start threw, or <see langword="null"/> when the host started.</returns>
    internal static async Task<Exception?> TryStartAsync(
        DelayedRedeliveryTransportKind kind,
        string? rabbitMqConnectionString,
        DelayedRedeliveryScenario scenario,
        CancellationToken cancellationToken)
    {
        DelayedRedeliveryOutboxHost host;
        try
        {
            host = await StartAsync(kind, rabbitMqConnectionString, scenario, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The failed start has already cleaned up after itself (see StartAsync); the caller asserts on ex.
            return ex;
        }

        await host.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Constructs and starts a real <c>OutboxDispatcher</c> against this host's bus adapter and store. Call it once,
    /// after <see cref="SwitchableDbFaultInterceptor.Disarm"/> when the scenario armed the fault.
    /// </summary>
    internal void StartDispatcher()
    {
        if (_dispatcher is not null)
        {
            throw new InvalidOperationException("StartDispatcher may only be called once per host.");
        }

        _dispatcher = new OutboxDispatcher(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<ITransportAdapter>(),
            Options,
            _provider.GetRequiredService<ILogger<OutboxDispatcher>>(),
            StartedLifetime(),
            TimeProvider.System,
            _provider.GetRequiredService<IMeterFactory>());

        // OutboxDispatcher.StartAsync only registers an ApplicationStarted callback and returns a completed Task;
        // the lifetime's token is already cancelled, so the callback (which schedules the polling loop) runs
        // synchronously during Register(). No blocking.
        _dispatcher.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Publishes a <see cref="DelayedRedeliveryOrder"/> through the bus with <c>message-id</c> set to
    /// <paramref name="messageId"/> (honoured by the bus), so the test knows the inbox key.
    /// </summary>
    /// <param name="orderId">The order id.</param>
    /// <param name="messageId">The message id, i.e. the inbox key.</param>
    /// <param name="extraHeaders">Optional extra headers; they are merged under the <c>message-id</c> header.</param>
    /// <param name="ct">Cancels the publish.</param>
    internal Task PublishOrderAsync(
        Guid orderId, Guid messageId, IReadOnlyDictionary<string, string>? extraHeaders, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (extraHeaders is not null)
        {
            foreach ((string key, string value) in extraHeaders)
            {
                headers[key] = value;
            }
        }

        headers["message-id"] = messageId.ToString("D");
        return Bus.PublishAsync(new DelayedRedeliveryOrder(orderId), headers, ct);
    }

    /// <summary>
    /// Publishes an order straight to the broker with <c>RabbitMQ.Client</c> (bypassing the bus, so the forged
    /// headers reach the consumer exactly as an outside publisher would send them). RabbitMQ only.
    /// </summary>
    /// <param name="orderId">The order id.</param>
    /// <param name="messageId">The AMQP <c>message-id</c> (the inbox key).</param>
    /// <param name="headers">The AMQP headers to attach, as plain strings.</param>
    /// <param name="ct">Cancels the publish.</param>
    internal async Task PublishRawRabbitMqOrderAsync(
        Guid orderId, Guid messageId, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(headers);
        if (_rabbitMqConnectionString is null)
        {
            throw new InvalidOperationException("Raw publishing is available on the RabbitMQ transport only.");
        }

        var body = new ArrayBufferWriter<byte>();
        _provider.GetRequiredService<IMessageSerializer>().Serialize(new DelayedRedeliveryOrder(orderId), body);

        var amqpHeaders = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach ((string key, string value) in headers)
        {
            amqpHeaders[key] = value;
        }

        var properties = new BasicProperties
        {
            MessageId = messageId.ToString("D"),
            Type = nameof(DelayedRedeliveryOrder),
            ContentType = "application/json",
            Headers = amqpHeaders,
        };

        var factory = new ConnectionFactory { Uri = new Uri(_rabbitMqConnectionString), AutomaticRecoveryEnabled = false };
        await using IConnection connection = await factory.CreateConnectionAsync(ct).ConfigureAwait(false);
        await using IChannel channel = await connection
            .CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                ct)
            .ConfigureAwait(false);

        await channel.BasicPublishAsync(
                _scenario.OrdersExchange,
                routingKey: string.Empty,
                mandatory: false,
                basicProperties: properties,
                body: body.WrittenMemory,
                cancellationToken: ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sets <c>ExpiresAt</c> of the inbox row <c>(messageId, endpoint)</c> — the emulation of a claim held by an
    /// instance whose clock is ahead — and asserts that exactly one row changed.
    /// </summary>
    /// <param name="messageId">The inbox <c>MessageId</c>.</param>
    /// <param name="expiresAt">The new expiry; pass a UTC value.</param>
    /// <param name="ct">Cancels the command.</param>
    internal async Task SetInboxClaimExpiryAsync(Guid messageId, DateTimeOffset expiresAt, CancellationToken ct)
    {
        string consumerType = EndpointName;
        await using OutboxDbContext db = CreateAdminContext();

        int changed = await db.Database
            .ExecuteSqlInterpolatedAsync(
                $"UPDATE InboxMessages SET ExpiresAt = {expiresAt} WHERE MessageId = {messageId} AND ConsumerType = {consumerType}",
                ct)
            .ConfigureAwait(false);

        changed.Should().Be(1, "exactly the inbox row of the message on the endpoint under test must change");
    }

    /// <summary>
    /// Inserts an active, unprocessed inbox claim for <c>(messageId, endpoint)</c> (<c>ExpiresAt = now + 1 h</c>)
    /// and asserts that exactly one row was inserted.
    /// </summary>
    /// <param name="messageId">The inbox <c>MessageId</c>.</param>
    /// <param name="ct">Cancels the command.</param>
    internal async Task InsertActiveInboxClaimAsync(Guid messageId, CancellationToken ct)
    {
        string consumerType = EndpointName;
        DateTimeOffset receivedAt = DateTimeOffset.UtcNow;
        DateTimeOffset expiresAt = receivedAt.AddHours(1);
        await using OutboxDbContext db = CreateAdminContext();

        int inserted = await db.Database
            .ExecuteSqlInterpolatedAsync(
                $"INSERT INTO InboxMessages (MessageId, ConsumerType, ReceivedAt, ProcessedAt, ExpiresAt) VALUES ({messageId}, {consumerType}, {receivedAt}, NULL, {expiresAt})",
                ct)
            .ConfigureAwait(false);

        inserted.Should().Be(1, "exactly one active inbox claim row must be inserted");
    }

    /// <summary>Counts every row of the outbox table (the host publishes one order per scenario).</summary>
    /// <param name="ct">Cancels the query.</param>
    internal async Task<int> OutboxRowCountAsync(CancellationToken ct)
    {
        await using OutboxDbContext db = CreateAdminContext();
        return await db.OutboxMessages.AsNoTracking().CountAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads <c>ProcessedAt</c> of the inbox row <c>(messageId, endpoint)</c>; <see langword="null"/> when the row is
    /// missing or not processed yet.
    /// </summary>
    /// <param name="messageId">The inbox <c>MessageId</c>.</param>
    /// <param name="ct">Cancels the query.</param>
    internal async Task<DateTimeOffset?> InboxProcessedAtAsync(Guid messageId, CancellationToken ct)
    {
        string consumerType = EndpointName;
        await using OutboxDbContext db = CreateAdminContext();
        return await db.InboxMessages
            .AsNoTracking()
            .Where(m => m.MessageId == messageId && m.ConsumerType == consumerType)
            .Select(m => m.ProcessedAt)
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Returns whether a log entry at or above <paramref name="level"/> contains <paramref name="fragment"/>.</summary>
    internal bool HasLog(LogLevel level, string fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        return _logs.Logs.Any(l => l.Level >= level && l.Message.Contains(fragment, StringComparison.Ordinal));
    }

    /// <summary>
    /// Returns every <c>Error</c>-or-worse entry from the framework categories (consumer, endpoint runner, delayed
    /// redelivery stage, outbox middleware, ...), excluding the RabbitMQ transport category whose connection noise is
    /// not what the scenarios assert on.
    /// </summary>
    internal IReadOnlyList<string> ErrorLogs() =>
    [
        .. _logs.Logs
            .Where(l => l.Level >= LogLevel.Error
                && l.Category.StartsWith("BareWire.", StringComparison.Ordinal)
                && !l.Category.StartsWith("BareWire.Transport.RabbitMQ", StringComparison.Ordinal))
            .Select(l => $"{l.Category}: {l.Message}"),
    ];

    /// <summary>
    /// Waits until the manual clock holds an armed timer, then advances it by <paramref name="by"/>. Never advances
    /// an unarmed clock. In-memory only.
    /// </summary>
    /// <param name="by">How far to advance.</param>
    /// <param name="timeout">How long to wait for an armed timer.</param>
    /// <param name="ct">Cancels the wait.</param>
    internal async Task AdvanceClockWhenArmedAsync(TimeSpan by, TimeSpan timeout, CancellationToken ct)
    {
        ManualDelayedRedeliveryClock clock = Clock
            ?? throw new InvalidOperationException("The manual clock is available on the in-memory transport only.");

        bool armed = await WaitUntilAsync(() => clock.ArmedTimers >= 1, timeout, ct).ConfigureAwait(false);
        if (!armed)
        {
            throw new TimeoutException($"No delayed redelivery timer was armed within {timeout}.");
        }

        clock.Advance(by);
    }

    /// <summary>Polls <paramref name="condition"/> every 25 ms until it is true or <paramref name="timeout"/> elapses.</summary>
    /// <returns>Whether the condition became true.</returns>
    internal static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(condition);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);

        try
        {
            while (!condition())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), linkedCts.Token).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            // Timed out — the caller's own assertion reports the unmet condition.
            return false;
        }
    }

    /// <summary>
    /// Stops the dispatcher and the bus (each bounded to 10 s), disposes the metrics, the container and the log
    /// capture, best-effort deletes the broker objects of the scenario (RabbitMQ) and the temporary database files.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Each teardown step sits in its own finally chain, so a throw in an earlier step never skips the release
        // of the metrics listener, the container, the broker objects or the database files.
        try
        {
            try
            {
                try
                {
                    await StopDispatcherAsync().ConfigureAwait(false);
                }
                finally
                {
                    await StopBusAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    Metrics.Dispose();
                }
                finally
                {
                    await _provider.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                if (_rabbitMqConnectionString is not null)
                {
                    await CleanUpBrokerAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                DeleteBestEffort(_dbPath);
                DeleteBestEffort(_dbPath + "-wal");
                DeleteBestEffort(_dbPath + "-shm");
            }
        }
    }

    private async Task StopDispatcherAsync()
    {
        if (_dispatcher is null)
        {
            return;
        }

        try
        {
            // OutboxDispatcher.StopAsync ignores the token it receives and awaits its polling task, so the
            // bound is applied here.
            await _dispatcher.StopAsync(CancellationToken.None).WaitAsync(StopTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A hung dispatcher stop must not hang the test run.
        }
        finally
        {
            await _dispatcher.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task StopBusAsync()
    {
        if (!_busStarted)
        {
            return;
        }

        try
        {
            using var stopCts = new CancellationTokenSource(StopTimeout);
            await _busControl.StopAsync(stopCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Best-effort shutdown bound for teardown.
        }
        catch (TimeoutException)
        {
            // Same bound, surfaced as a timeout.
        }
    }

    // ── Setup ────────────────────────────────────────────────────────────────

    private static void RegisterTransport(
        IServiceCollection services,
        DelayedRedeliveryTransportKind kind,
        string? rabbitMqConnectionString,
        DelayedRedeliveryScenario scenario,
        ManualDelayedRedeliveryClock? clock)
    {
        if (kind == DelayedRedeliveryTransportKind.InMemory)
        {
            // The internal overload hands the manual clock to the delayed redelivery scheduler only.
            BareWire.Transport.InMemory.ServiceCollectionExtensions.AddBareWireInMemory(
                services,
                t =>
                {
                    t.MapExchange<DelayedRedeliveryOrder>(scenario.OrdersExchange);
                    t.MapExchange<DelayedRedeliveryEffectRecorded>(scenario.EffectsExchange);
                    t.ConfigureTopology(topology => ConfigureTopology(topology, scenario, declareLevelQueues: false));
                    ConfigureEndpoints(t.ReceiveEndpoint, scenario);
                },
                clock);
            return;
        }

        services.AddBareWireRabbitMq(rmq =>
        {
            rmq.Host(rabbitMqConnectionString!);
            rmq.MapExchange<DelayedRedeliveryOrder>(scenario.OrdersExchange);
            rmq.MapExchange<DelayedRedeliveryEffectRecorded>(scenario.EffectsExchange);
            rmq.ConfigureTopology(topology => ConfigureTopology(topology, scenario, declareLevelQueues: true));
            ConfigureEndpoints(rmq.ReceiveEndpoint, scenario);
        });
    }

    private static void ConfigureTopology(
        BareWire.Abstractions.Topology.ITopologyConfigurator topology,
        DelayedRedeliveryScenario scenario,
        bool declareLevelQueues)
    {
        topology.DeclareExchange(scenario.OrdersExchange, ExchangeType.Fanout, durable: false);
        topology.DeclareExchange(scenario.EffectsExchange, ExchangeType.Fanout, durable: false);
        topology.DeclareExchange(scenario.DeadLetterExchange, ExchangeType.Fanout, durable: false);

        topology.DeclareQueue(
            scenario.EndpointName,
            durable: false,
            autoDelete: false,
            configure: q => q.DeadLetterExchange(scenario.DeadLetterExchange));
        topology.DeclareQueue(scenario.EffectsQueue, durable: false, autoDelete: false);
        topology.DeclareQueue(scenario.DeadLetterQueue, durable: false, autoDelete: false);

        topology.BindExchangeToQueue(scenario.OrdersExchange, scenario.EndpointName, string.Empty);
        topology.BindExchangeToQueue(scenario.EffectsExchange, scenario.EffectsQueue, string.Empty);
        topology.BindExchangeToQueue(scenario.DeadLetterExchange, scenario.DeadLetterQueue, string.Empty);

        if (declareLevelQueues && scenario.DelayedRedeliveryEnabled)
        {
            topology.DeclareDelayedRedelivery(scenario.EndpointName, [.. scenario.Intervals]);
        }
    }

    private static void ConfigureEndpoints(
        Action<string, Action<IReceiveEndpointConfigurator>> receiveEndpoint, DelayedRedeliveryScenario scenario)
    {
        receiveEndpoint(
            scenario.EndpointName,
            e =>
            {
                switch (scenario.Consumer)
                {
                    case DelayedRedeliveryConsumerKind.FailingOnce:
                        e.Consumer<FailingOnceConsumer, DelayedRedeliveryOrder>();
                        break;
                    case DelayedRedeliveryConsumerKind.PartialWrite:
                        e.Consumer<PartialWriteConsumer, DelayedRedeliveryOrder>();
                        break;
                    default:
                        e.Consumer<AlwaysSucceedingConsumer, DelayedRedeliveryOrder>();
                        break;
                }

                if (scenario.DelayedRedeliveryEnabled)
                {
                    e.UseDelayedRedelivery(r => r.Intervals([.. scenario.Intervals]));
                }
            });

        receiveEndpoint(scenario.EffectsQueue, e => e.Consumer<EffectSinkConsumer, DelayedRedeliveryEffectRecorded>());
        receiveEndpoint(scenario.DeadLetterQueue, e => e.Consumer<DeadLetterSinkConsumer, DelayedRedeliveryOrder>());
    }

    private async Task InitializeDatabaseAsync(CancellationToken ct)
    {
        // journal_mode=WAL is persisted in the database file and applies to every later connection, so setting it
        // once before the schema is created covers every scoped OutboxDbContext connection of this host.
        await using (var pragmaConnection = new SqliteConnection(_connectionString))
        {
            await pragmaConnection.OpenAsync(ct).ConfigureAwait(false);

            await using (SqliteCommand walCommand = pragmaConnection.CreateCommand())
            {
                walCommand.CommandText = "PRAGMA journal_mode=WAL;";
                await walCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (SqliteCommand syncCommand = pragmaConnection.CreateCommand())
            {
                syncCommand.CommandText = "PRAGMA synchronous=NORMAL;";
                await syncCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await using AsyncServiceScope scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxDbContext>()
            .Database.EnsureCreatedAsync(ct).ConfigureAwait(false);
    }

    // A context without the fault interceptor: admin reads and writes keep working while the fault is armed.
    private OutboxDbContext CreateAdminContext() =>
        new(new DbContextOptionsBuilder<OutboxDbContext>().UseSqlite(_connectionString).Options);

    private async Task CleanUpBrokerAsync()
    {
        // Best-effort on a fresh connection; never masks the test outcome. The connection string is not logged.
        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var factory = new ConnectionFactory
            {
                Uri = new Uri(_rabbitMqConnectionString!),
                AutomaticRecoveryEnabled = false,
            };

            await using IConnection connection = await factory.CreateConnectionAsync(cleanupCts.Token)
                .ConfigureAwait(false);
            await using IChannel channel = await connection.CreateChannelAsync(cancellationToken: cleanupCts.Token)
                .ConfigureAwait(false);

            var queues = new List<string>
            {
                _scenario.EndpointName,
                _scenario.EffectsQueue,
                _scenario.DeadLetterQueue,
            };
            queues.AddRange(_scenario.Intervals.Select(i => DelayedRedeliveryQueueName.Format(_scenario.EndpointName, i)));

            foreach (string queue in queues)
            {
                await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false, cancellationToken: cleanupCts.Token)
                    .ConfigureAwait(false);
            }

            foreach (string exchange in new[]
            {
                _scenario.OrdersExchange,
                _scenario.EffectsExchange,
                _scenario.DeadLetterExchange,
            })
            {
                await channel.ExchangeDeleteAsync(exchange, ifUnused: false, cancellationToken: cleanupCts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cleanupCts.IsCancellationRequested)
        {
            // The cleanup bound elapsed: a slow broker must not fail a test that already passed.
            TestContext.Current.SendDiagnosticMessage(
                $"Broker cleanup of scenario '{_scenario.Suffix}' timed out");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TestContext.Current.SendDiagnosticMessage(
                $"Broker cleanup of scenario '{_scenario.Suffix}' failed: {ex.GetType().Name}");
        }
    }

    private static void DeleteBestEffort(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup only — a file the OS still has locked is not a test failure.
        }
        catch (UnauthorizedAccessException)
        {
            // Same rationale as above.
        }
    }

    // A lifetime whose ApplicationStarted has already fired, so the dispatcher loop starts as soon as StartDispatcher
    // calls StartAsync.
    private static IHostApplicationLifetime StartedLifetime()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(new CancellationToken(canceled: true));
        return lifetime;
    }
}
