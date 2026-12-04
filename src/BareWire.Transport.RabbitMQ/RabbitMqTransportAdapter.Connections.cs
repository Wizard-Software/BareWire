using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using BareWire.Transport.RabbitMQ.Internal;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace BareWire.Transport.RabbitMQ;

// The adapter owns two broker connections so that a publish-side block (broker flow control raises
// connection.blocked for the whole connection) never throttles consumption or acknowledgements:
//   - the consume connection (_connection): consumer channels, topology and settlement;
//   - the publish connection (_publishConnection): every publication, including the durable park.
// Both are built by the same factory logic (RabbitMqConnectionFactoryBuilder), so credentials, TLS and recovery
// settings are identical; only the client-provided name differs.
internal sealed partial class RabbitMqTransportAdapter
{
    internal const string ConsumeConnectionName = "BareWire-consume";
    internal const string PublishConnectionName = "BareWire-publish";

    internal const string PublishConnectionOpenTimeoutMessage =
        "Opening the RabbitMQ publish connection did not complete within DelayedRedeliveryConfirmTimeout.";

    // Upper bound on how long DisposeAsync waits for connection closes: the longest one (connection-close token
    // plus the dispose step).
    // A property, not a static field: static initializers of partial files run in an unspecified order.
    private static TimeSpan PendingCloseWaitTimeout => ConnectionCloseTokenTimeout + ShutdownStepTimeout;

    private readonly SemaphoreSlim _publishConnectionLock = new(1, 1);

    // Background closes of replaced and late publish connections. DisposeAsync waits for them (bounded), so no
    // connection of this adapter outlives it.
    private readonly ConcurrentDictionary<Task, byte> _pendingConnectionCloses = new();

    private IConnection? _publishConnection;

    // One block gate per publish connection, keyed by the connection object: a replaced connection has its own gate,
    // so the blocked state of an old connection never leaks into its successor.
    private readonly ConditionalWeakTable<IConnection, PublishBlockGate> _publishBlockGates = new();

    // 1 once the publish connection has been opened; read and written through Volatile.
    private int _publishConnectionOpenedOnce;

    // The single place that builds a factory for either connection: URI, recovery, credentials, TLS, client name.
    private ConnectionFactory BuildConnectionFactory(string clientProvidedName)
    {
        ConnectionFactory factory =
            RabbitMqConnectionFactoryBuilder.Build(_options, clientProvidedName, out bool amqpsWithoutTlsConfig);

        if (amqpsWithoutTlsConfig)
        {
            LogAmqpsWithoutTlsConfig();
        }

        return factory;
    }

    // Subscribes the shutdown and recovery log handlers, tagged with the connection name.
    private void AttachConnectionLogging(IConnection connection, string connectionName)
    {
        connection.ConnectionShutdownAsync += (_, args) =>
        {
            LogConnectionShutdown(connectionName, args.Cause?.ToString() ?? "unknown", args.ReplyText ?? string.Empty);
            return Task.CompletedTask;
        };

        connection.RecoverySucceededAsync += (_, _) =>
        {
            LogRecoverySucceeded(connectionName);
            return Task.CompletedTask;
        };
    }

    // Tracks connection.blocked / connection.unblocked of the publish connection. A block is broker flow control, so
    // SendBatchAsync waits on the gate instead of failing. The gate is also released when the connection shuts down or
    // recovers (a recovered connection is a new socket and is not blocked), so no waiter can outlive its connection.
    private void AttachPublishBlockHandling(IConnection connection)
    {
        PublishBlockGate gate = _publishBlockGates.GetOrCreateValue(connection);

        connection.ConnectionBlockedAsync += (_, args) =>
        {
            if (gate.TryBlock())
            {
                LogPublishConnectionBlocked(args.Reason);
            }

            return Task.CompletedTask;
        };

        connection.ConnectionUnblockedAsync += (_, _) =>
        {
            if (gate.TryUnblock())
            {
                LogPublishConnectionUnblocked();
            }

            return Task.CompletedTask;
        };

        connection.ConnectionShutdownAsync += (_, _) =>
        {
            gate.TryUnblock();
            return Task.CompletedTask;
        };

        connection.RecoverySucceededAsync += (_, _) =>
        {
            gate.TryUnblock();
            return Task.CompletedTask;
        };
    }

    // Waits while the broker blocks the publish connection. Only the caller's token (shutdown) and the adapter's own
    // dispose end the wait early; nothing else bounds it, because the broker decides when the alarm clears.
    private async Task WaitForPublishUnblockAsync(PublishBlockGate gate, CancellationToken cancellationToken)
    {
        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeToken);

        try
        {
            await gate.WaitUntilUnblockedAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(GetType().FullName);
        }
    }

    // True when a failure of the publish step belongs to a block: the connection is blocked now or went through a
    // block while the step ran (the client then fails the open channel request or the confirm wait of a connection
    // whose socket the broker stopped reading). Such a failure is retried inside SendBatchAsync after the unblock.
    // Invariant: the retry needs a block transition. While the connection is unblocked it holds only when the block
    // count differs from the value read before the step, and each pass of the SendBatchAsync loop re-reads that
    // value, so a persistent failure on an unblocked connection is rethrown to the bus (and its attempt cap).
    private bool IsCausedByPublishBlock(
        Exception failure, PublishBlockGate? gate, long blockCountBefore, CancellationToken cancellationToken) =>
        gate is not null
        && failure is not ObjectDisposedException
        && !cancellationToken.IsCancellationRequested
        && Volatile.Read(ref _disposed) == 0
        && (gate.IsBlocked || gate.BlockCount != blockCountBefore);

    // Fast path: the open publish connection, synchronously and without allocating a task per batch.
    private ValueTask<IConnection> EnsurePublishConnectedAsync(bool boundOpen, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (Volatile.Read(ref _publishConnection) is { IsOpen: true } open)
        {
            return new ValueTask<IConnection>(open);
        }

        return EnsurePublishConnectedSlowAsync(boundOpen, cancellationToken);
    }

    // The bus start needs to know whether THIS call opened the connection (only that one is closed when the start
    // fails). The owner is decided by the call that opens and publishes it, never by a snapshot taken before.
    private ValueTask<(IConnection Connection, bool OpenedByThisCall)> EnsurePublishConnectedForStartAsync(
        bool boundOpen, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (Volatile.Read(ref _publishConnection) is { IsOpen: true } open)
        {
            return new ValueTask<(IConnection Connection, bool OpenedByThisCall)>((open, false));
        }

        return EnsurePublishConnectedSlowCoreAsync(boundOpen, cancellationToken);
    }

    private async ValueTask<IConnection> EnsurePublishConnectedSlowAsync(
        bool boundOpen, CancellationToken cancellationToken) =>
        (await EnsurePublishConnectedSlowCoreAsync(boundOpen, cancellationToken).ConfigureAwait(false)).Connection;

    // boundOpen, or any reopen, limits the lock wait and the open to DelayedRedeliveryConfirmTimeout. The first open
    // from SendBatchAsync stays unbounded (as before the split). Failures map in this order: the caller's
    // cancellation passes through as OperationCanceledException, a dispose becomes ObjectDisposedException, an
    // elapsed limit becomes TimeoutException; anything else is rethrown unchanged. OpenedByThisCall is true only
    // for the branch that opened and published the connection itself.
    private async ValueTask<(IConnection Connection, bool OpenedByThisCall)> EnsurePublishConnectedSlowCoreAsync(
        bool boundOpen, CancellationToken cancellationToken)
    {
        bool bounded = boundOpen || Volatile.Read(ref _publishConnectionOpenedOnce) != 0;

        // The limit source exists only on this slow path; the fast path allocates nothing.
        using CancellationTokenSource? limit = bounded
            ? new CancellationTokenSource(_options.DelayedRedeliveryConfirmTimeout, _timeProvider)
            : null;
        using CancellationTokenSource linked = limit is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeToken, limit.Token);

        try
        {
            await _publishConnectionLock.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            if (MapOpenFailure(ex, limit, cancellationToken) is { } mapped)
            {
                throw mapped;
            }

            throw;
        }

        try
        {
            // Re-check after acquiring the lock — the adapter may have been disposed or another caller may have
            // connected while this one waited.
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (Volatile.Read(ref _publishConnection) is { IsOpen: true } existing)
            {
                return (existing, false);
            }

            // Built only now, so the factory (and a client certificate it loads) is not created for a caller that
            // never needs it.
            ConnectionFactory factory = BuildConnectionFactory(PublishConnectionName);

            IConnection connection = await OpenPublishConnectionAsync(
                    factory, limit, cancellationToken, linked.Token)
                .ConfigureAwait(false);

            AttachConnectionLogging(connection, PublishConnectionName);
            AttachPublishBlockHandling(connection);

            // Publish, then re-check. Pairs with the CompareExchange on _disposed and the Interlocked.Exchange on
            // _publishConnection in DisposeAsync: whichever side runs second takes the connection out of the field
            // and closes it, so there is exactly one owner and none is leaked.
            IConnection? replaced = Interlocked.Exchange(ref _publishConnection, connection);
            if (replaced is not null)
            {
                CloseReplacedConnectionInBackground(replaced);
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                if (Interlocked.CompareExchange(ref _publishConnection, null, connection) == connection)
                {
                    await CloseAndDisposeConnectionAsync(connection).ConfigureAwait(false);
                }

                throw new ObjectDisposedException(GetType().FullName);
            }

            Volatile.Write(ref _publishConnectionOpenedOnce, 1);
            LogPublishConnectionEstablished(connection.Endpoint.HostName, connection.Endpoint.Port);
            return (connection, true);
        }
        finally
        {
            _publishConnectionLock.Release();
        }
    }

    // Awaits the CreateConnection seam bounded by linkedToken and maps failures (see EnsurePublishConnectedSlowAsync).
    // When the wait is abandoned (the token fired before the seam finished, or right after it delivered), the seam's
    // task is ALWAYS handed to CloseLateConnectionAsync, also when it already completed successfully: an open
    // connection must never bypass both the field and the close.
    private async Task<IConnection> OpenPublishConnectionAsync(
        ConnectionFactory factory,
        CancellationTokenSource? limit,
        CancellationToken callerToken,
        CancellationToken linkedToken)
    {
        Task<IConnection>? openTask = null;
        try
        {
            openTask = CreateConnection(factory, linkedToken);

            IConnection connection = await openTask.WaitAsync(linkedToken).ConfigureAwait(false);

            // A token that fired while the seam ran wins over a connection delivered at the same moment; the
            // delivered connection is closed below instead of being used past the limit or a dispose.
            linkedToken.ThrowIfCancellationRequested();

            return connection;
        }
        catch (Exception ex)
        {
            if (openTask is not null)
            {
                if (!openTask.IsCompleted || openTask.IsCompletedSuccessfully)
                {
                    TrackPendingClose(CloseLateConnectionAsync(openTask));
                }
                else
                {
                    ObserveAbandoned(openTask);
                }
            }

            if (MapOpenFailure(ex, limit, callerToken) is { } mapped)
            {
                throw mapped;
            }

            throw;
        }
    }

    // Order matters: the caller's own cancellation first, then a dispose, then the limit. Null means the failure
    // matches none of the three tokens and the caller rethrows the original exception.
    private Exception? MapOpenFailure(Exception failure, CancellationTokenSource? limit, CancellationToken callerToken)
    {
        if (callerToken.IsCancellationRequested)
        {
            return null;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return new ObjectDisposedException(GetType().FullName);
        }

        if (limit is { IsCancellationRequested: true })
        {
            return new TimeoutException(PublishConnectionOpenTimeoutMessage, failure);
        }

        return null;
    }

    // Hands the replaced connection to a tracked background close, so the close runs outside the publish lock.
    private void CloseReplacedConnectionInBackground(IConnection replaced) =>
        TrackPendingClose(Task.Run(async () =>
        {
            try
            {
                await CloseAndDisposeConnectionAsync(replaced).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogReplacedConnectionCloseError(ex);
            }
        }));

    // Never throws: closes a connection the seam delivers after the caller stopped waiting.
    private async Task CloseLateConnectionAsync(Task<IConnection> pendingOpen)
    {
        try
        {
            IConnection late = await pendingOpen.ConfigureAwait(false);
            await CloseAndDisposeConnectionAsync(late).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The seam honoured the token after all: no connection exists.
        }
        catch (Exception ex)
        {
            // Type only: the message of a connection failure can carry the broker URI.
            LogLatePublishConnectionOpenFailed(ex.GetType().Name);
        }
    }

    private void TrackPendingClose(Task closeTask)
    {
        // Added before the removal continuation is attached, so a task that is already complete is still removed.
        _pendingConnectionCloses[closeTask] = 0;
        _ = closeTask.ContinueWith(
            static (task, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(task, out _),
            _pendingConnectionCloses,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "RabbitMQ publish connection established to {Host}:{Port}.")]
    private partial void LogPublishConnectionEstablished(string host, int port);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The broker blocked the RabbitMQ publish connection (reason: {Reason}). "
                  + "Publishing waits until the broker unblocks it.")]
    private partial void LogPublishConnectionBlocked(string reason);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "The broker unblocked the RabbitMQ publish connection. Publishing resumes.")]
    private partial void LogPublishConnectionUnblocked();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closing a replaced RabbitMQ publish connection failed.")]
    private partial void LogReplacedConnectionCloseError(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Opening the RabbitMQ publish connection failed after the caller stopped waiting ({ExceptionType}).")]
    private partial void LogLatePublishConnectionOpenFailed(string exceptionType);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Disposing the adapter stopped waiting for RabbitMQ connection closes still in progress.")]
    private partial void LogPendingCloseWaitTimedOut();
}
