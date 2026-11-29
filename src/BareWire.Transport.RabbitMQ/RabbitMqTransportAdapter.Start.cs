using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ.Topology;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace BareWire.Transport.RabbitMQ;

// Opens both broker connections while the bus starts. With delayed redelivery on a receive endpoint a failure
// fails the start; otherwise the attempt is advisory and a connection that is not open yet opens on first use.
internal sealed partial class RabbitMqTransportAdapter : ITransportStartHook
{
    private const string StartConnectionsOpenFailedMessage =
        "Opening the RabbitMQ connections while the bus started failed; the bus did not start.";

    private const string StartConnectionsOpenCancelledMessage =
        "Opening the RabbitMQ connections while the bus started was cancelled.";

    async Task ITransportStartHook.OnBusStartingAsync(
        TransportStartContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        // First step, before any connection exists: a configuration error needs no clean-up.
        DelayedRedeliveryStartupPlan? plan = EvaluateStartTopology(context);

        // Without fail-fast the attempt is advisory: bound it so a black-holed broker does not hold the start.
        using CancellationTokenSource? advisoryLimit = context.FailFastRequired
            ? null
            : new CancellationTokenSource(_options.DelayedRedeliveryConfirmTimeout, _timeProvider);
        using CancellationTokenSource? linked = advisoryLimit is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, advisoryLimit.Token);
        CancellationToken openToken = linked?.Token ?? cancellationToken;

        // Only the connection this call opened is ours to close on failure; one that another caller opened
        // (before or during this call, for example IBusControl.DeployTopologyAsync) stays.
        IConnection? consumeOpened = null;
        IConnection? publishOpened = null;
        try
        {
            consumeOpened = await EnsureConnectedCoreAsync(openToken).ConfigureAwait(false);

            // Last step: a publish connection is stored only after a successful open, so a failure never leaves
            // one from this call behind. Ownership is decided by the call that opens it, not by a snapshot.
            (IConnection publish, bool openedByThisCall) = await EnsurePublishConnectedForStartAsync(
                boundOpen: false, openToken).ConfigureAwait(false);
            publishOpened = openedByThisCall ? publish : null;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            // Explicit handling: fail-fast closes what this call opened and rethrows; otherwise warn and stay lazy.
            bool callerCancelled = cancellationToken.IsCancellationRequested;
            if (context.FailFastRequired)
            {
                await CloseConsumeConnectionOpenedByStartAsync(consumeOpened).ConfigureAwait(false);
            }

            if (callerCancelled)
            {
                // The client can wrap the caller's cancellation (for example in BrokerUnreachableException); the
                // caller always sees OperationCanceledException for a cancellation it requested.
                if (ex is OperationCanceledException)
                {
                    throw;
                }

                throw new OperationCanceledException(StartConnectionsOpenCancelledMessage, ex, cancellationToken);
            }

            if (context.FailFastRequired)
            {
                // Constant message: the client's message can carry the broker URI, so it stays in InnerException.
                throw new BareWireTransportException(
                    StartConnectionsOpenFailedMessage, TransportName, endpointAddress: null, ex);
            }

            LogStartConnectionsOpenFailed(ex.GetType().Name, ex.GetBaseException().GetType().Name);
        }

        // Outside the try block above: a configuration error from the broker check must not be turned into a
        // transport error by its handler. A failure here closes what this call opened.
        if (plan is not null)
        {
            await VerifyStartTopologyAsync(plan, consumeOpened, publishOpened, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // Detaches and closes only the connection this call's own open returned (compare-and-swap on that reference);
    // a connection another caller opened, or one that already replaced ours, stays as it is.
    private async Task CloseConsumeConnectionOpenedByStartAsync(IConnection? opened)
    {
        if (opened is not null && ReferenceEquals(Interlocked.CompareExchange(ref _connection, null, opened), opened))
        {
            await CloseAndDisposeConnectionAsync(opened).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening the RabbitMQ connections while the bus started "
        + "failed ({ExceptionType}, innermost {InnermostExceptionType}); the bus starts anyway and a connection "
        + "that is not open yet opens on first use.")]
    private partial void LogStartConnectionsOpenFailed(string exceptionType, string innermostExceptionType);
}
