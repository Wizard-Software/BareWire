using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ.Internal;
using BareWire.Transport.RabbitMQ.Topology;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace BareWire.Transport.RabbitMQ;

// The topology validation of the transport start hook. The part that needs no broker (configuration errors,
// warnings) runs before any connection opens; the part that asks the broker (version, passive declare of the level
// queues the bus does not deploy) runs on the consume connection once it is open. Everything here goes over AMQP:
// a passive declare of a missing queue closes its channel, so every check gets a throw-away channel and the publish
// channel with its confirms is never touched.
internal sealed partial class RabbitMqTransportAdapter
{
    private const string TopologyProbeFailedMessage =
        "Verifying the delayed-redelivery level queues on the RabbitMQ broker failed; the bus did not start.";

    private const string TopologyProbeCancelledMessage =
        "Verifying the delayed-redelivery level queues on the RabbitMQ broker was cancelled.";

    // Seam for tests: true when the queue exists (passive declare on its own channel), false on 404 NOT_FOUND.
    // Declared here with a null default so the constructor stays unchanged; null means DefaultQueueExistsAsync,
    // an instance method because it needs _timeProvider, which a property initializer cannot reach.
    internal Func<IConnection, string, CancellationToken, Task<bool>>? QueueExistsAsync { get; set; }

    // Returns null when the context carries no schedules (it does not come from the bus) or nothing requires a
    // fail-fast start. Needs no I/O, so it runs before the first connection opens; the warnings are logged here.
    private DelayedRedeliveryStartupPlan? EvaluateStartTopology(TransportStartContext context)
    {
        if (context.DelayedRedeliverySchedules is null || !context.FailFastRequired)
        {
            return null;
        }

        DelayedRedeliveryStartupPlan plan =
            DelayedRedeliveryStartupTopologyCheck.Evaluate(context, _options.DelayedRedeliveryDeclarations);

        foreach (DelayedRedeliveryStartupWarning warning in plan.Warnings)
        {
            LogStartupWarning(warning);
        }

        return plan;
    }

    // Runs the broker part and, when it fails, closes what this start opened. The failure is rethrown as it is:
    // the mapping of exceptions happens inside the probe.
    private async Task VerifyStartTopologyAsync(
        DelayedRedeliveryStartupPlan plan,
        IConnection? consumeOpened,
        IConnection? publishOpened,
        CancellationToken cancellationToken)
    {
        try
        {
            // A parallel dispose empties the field: that is an ObjectDisposedException, not a null dereference.
            IConnection connection = consumeOpened
                ?? Volatile.Read(ref _connection)
                ?? throw new ObjectDisposedException(GetType().FullName);

            await VerifyStartTopologyOnBrokerAsync(plan, connection, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await CloseConnectionsOpenedByStartAsync(consumeOpened, publishOpened).ConfigureAwait(false);
            throw;
        }
    }

    private async Task VerifyStartTopologyOnBrokerAsync(
        DelayedRedeliveryStartupPlan plan, IConnection connection, CancellationToken cancellationToken)
    {
        if (plan.RequiresNativeDeliveryTimeBroker)
        {
            Version? version = RabbitMqBrokerVersion.Read(connection.ServerProperties);
            if (version is null || version < DelayedRedeliveryStartupTopologyCheck.NativeDeliveryTimeMinimumBrokerVersion)
            {
                // Only the parsed version is reported, never the raw value the broker sent.
                throw new BareWireConfigurationException(
                    "RabbitMQ.ServerProperties.version",
                    version?.ToString(),
                    "a RabbitMQ broker 4.4 or later (NativeDeliveryTime)");
            }
        }

        List<string>? missing = null;
        foreach (string queue in plan.QueuesToCheckPassively)
        {
            if (!await ProbeQueueAsync(connection, queue, cancellationToken).ConfigureAwait(false))
            {
                (missing ??= []).Add(queue);
            }
        }

        if (missing is not null)
        {
            throw new BareWireConfigurationException(
                "DeclareDelayedRedelivery.LevelQueues",
                string.Join(", ", missing),
                "delayed-redelivery level queues that exist on the broker (passive declare)");
        }
    }

    // One probe, bounded by DelayedRedeliveryConfirmTimeout whether or not the probe honours its token. The limit
    // covers creating the channel and the passive declare only; closing the channel is tracked separately.
    private async Task<bool> ProbeQueueAsync(IConnection connection, string queue, CancellationToken cancellationToken)
    {
        using var probeLimit = new CancellationTokenSource(_options.DelayedRedeliveryConfirmTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, probeLimit.Token, _disposeToken);

        Task<bool>? probe = null;
        try
        {
            probe = (QueueExistsAsync ?? DefaultQueueExistsAsync)(connection, queue, linked.Token);
            return await probe.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // An abandoned probe may still be cleaning up its channel; dispose waits for it like for a late connection.
            if (probe is { IsCompleted: false })
            {
                TrackPendingClose(ObserveAbandonedProbeAsync(probe));
            }

            if (MapProbeFailure(ex, cancellationToken) is { } mapped)
            {
                throw mapped;
            }

            throw;
        }
    }

    // Order matters. Null means the failure is rethrown unchanged:
    //   1. the caller's own cancellation passes through as OperationCanceledException (a client that wrapped it is
    //      unwrapped into one);
    //   2. a dispose becomes ObjectDisposedException;
    //   3. transport failures, an elapsed probe limit and a stray OperationCanceledException (none of the three
    //      tokens fired) become BareWireTransportException with a constant message, the original kept as inner;
    //   4. anything else is a programming error and propagates.
    private Exception? MapProbeFailure(Exception failure, CancellationToken callerToken)
    {
        if (callerToken.IsCancellationRequested)
        {
            return failure is OperationCanceledException
                ? null
                : new OperationCanceledException(TopologyProbeCancelledMessage, failure, callerToken);
        }

        if (failure is ObjectDisposedException)
        {
            return null;
        }

        if (_disposeToken.IsCancellationRequested)
        {
            return new ObjectDisposedException(GetType().FullName);
        }

        if (failure is OperationInterruptedException
            or AlreadyClosedException
            or RabbitMQClientException
            or IOException
            or TimeoutException
            or OperationCanceledException)
        {
            // Constant message: the client's message can carry the broker URI, so it stays in InnerException.
            return new BareWireTransportException(TopologyProbeFailedMessage, TransportName, endpointAddress: null, failure);
        }

        return null;
    }

    // The channel is closed outside the probe: the answer is known as soon as the declare returns, so a close that
    // hangs or fails neither delays nor replaces it. The close runs on its own ShutdownStepTimeout budget and is
    // tracked, so DisposeAsync still waits for it.
    private async Task<bool> DefaultQueueExistsAsync(
        IConnection connection, string queue, CancellationToken cancellationToken)
    {
        IChannel channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await channel.QueueDeclarePassiveAsync(queue, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == Constants.NotFound)
        {
            return false;
        }
        finally
        {
            TrackPendingClose(CloseAndDisposeTopologyChannelAsync(channel));
        }
    }

    // Never throws.
    private async Task ObserveAbandonedProbeAsync(Task<bool> probe)
    {
        try
        {
            await probe.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Type only: the message of a client failure can carry the broker URI.
            LogAbandonedProbeFailed(ex.GetType().Name);
        }
    }

    // Closes what this start opened, both in parallel so the failure costs one close step rather than two. A
    // connection another caller opened (before or while this call ran) stays.
    private Task CloseConnectionsOpenedByStartAsync(IConnection? consumeOpened, IConnection? publishOpened) =>
        Task.WhenAll(
            CloseConsumeConnectionOpenedByStartAsync(consumeOpened),
            ClosePublishConnectionOpenedByStartAsync(publishOpened));

    // Compare-and-swap on the reference this call opened; never throws.
    private async Task ClosePublishConnectionOpenedByStartAsync(IConnection? opened)
    {
        if (opened is null || !ReferenceEquals(Interlocked.CompareExchange(ref _publishConnection, null, opened), opened))
        {
            return;
        }

        await Task.WhenAll(CloseAndDisposeConnectionAsync(opened), ForgetPublishConnectionOpenedAsync())
            .ConfigureAwait(false);
    }

    // The connection this call opened is gone, so the next open is a first open again (unbounded), as if the
    // connection had never been opened. Under the publish lock, and only while no other connection took its place.
    // Never throws; when the lock cannot be taken within one shutdown step the mark stays and a reopen is merely
    // bounded by DelayedRedeliveryConfirmTimeout.
    private async Task ForgetPublishConnectionOpenedAsync()
    {
        try
        {
            using var budget = new CancellationTokenSource(ShutdownStepTimeout, _timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, _disposeToken);
            await _publishConnectionLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _publishConnection) is null)
                {
                    Volatile.Write(ref _publishConnectionOpenedOnce, 0);
                }
            }
            finally
            {
                _publishConnectionLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Budget elapsed or the adapter is being disposed: leave the mark as it is.
        }
    }

    private void LogStartupWarning(DelayedRedeliveryStartupWarning warning)
    {
        switch (warning.Kind)
        {
            case DelayedRedeliveryStartupWarningKind.ClassicSourceQueue:
                LogClassicSourceQueue(warning.EndpointQueue);
                break;
            case DelayedRedeliveryStartupWarningKind.QuorumSourceQueueWithoutDeadLetterExchange:
                LogQuorumSourceQueueWithoutDeadLetterExchange(warning.EndpointQueue);
                break;
            case DelayedRedeliveryStartupWarningKind.LevelQueuesWithoutLengthLimit:
                LogLevelQueuesWithoutLengthLimit(warning.EndpointQueue);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delayed redelivery endpoint queue '{Queue}' is a classic "
        + "queue: a redelivered copy that waits in a level queue does not survive the loss of the queue's node. "
        + "Declare the endpoint queue as a quorum queue.")]
    private partial void LogClassicSourceQueue(string queue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delayed redelivery endpoint queue '{Queue}' is a quorum "
        + "queue without x-dead-letter-exchange: a message over the delivery limit is dropped. Declare a "
        + "dead-letter exchange for it.")]
    private partial void LogQuorumSourceQueueWithoutDeadLetterExchange(string queue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The delayed redelivery level queues of endpoint '{Queue}' "
        + "have neither a length nor a byte limit: a long outage lets them grow without bound. Set MaxLength or "
        + "MaxLengthBytes.")]
    private partial void LogLevelQueuesWithoutLengthLimit(string queue);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A delayed redelivery level queue check abandoned at startup ended with {ExceptionType}.")]
    private partial void LogAbandonedProbeFailed(string exceptionType);
}
