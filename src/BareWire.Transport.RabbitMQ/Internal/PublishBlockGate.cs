namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>
/// Tracks whether the broker currently blocks one publish connection (<c>connection.blocked</c> raised by a
/// resource alarm). A blocked connection is flow control, not a failure: publishers are expected to wait.
/// One gate belongs to exactly one connection, so a replaced connection starts unblocked.
/// </summary>
internal sealed class PublishBlockGate
{
    private readonly Lock _sync = new();
    private TaskCompletionSource? _blocked;
    private long _blockCount;

    /// <summary>Gets a value indicating whether the connection is blocked right now.</summary>
    public bool IsBlocked => Volatile.Read(ref _blocked) is not null;

    /// <summary>Gets how many times the connection went from unblocked to blocked.</summary>
    public long BlockCount => Volatile.Read(ref _blockCount);

    /// <summary>Marks the connection blocked.</summary>
    /// <returns><see langword="true"/> when this call changed the state (a repeated notification returns false).</returns>
    public bool TryBlock()
    {
        lock (_sync)
        {
            if (_blocked is not null)
            {
                return false;
            }

            _blockCount++;
            Volatile.Write(ref _blocked, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            return true;
        }
    }

    /// <summary>Marks the connection unblocked and releases every waiter.</summary>
    /// <returns><see langword="true"/> when this call changed the state.</returns>
    public bool TryUnblock()
    {
        TaskCompletionSource? released;
        lock (_sync)
        {
            released = _blocked;
            Volatile.Write(ref _blocked, null);
        }

        released?.TrySetResult();
        return released is not null;
    }

    /// <summary>
    /// Completes when the connection is not blocked. Returns a completed task without allocating when it is not
    /// blocked now. Only <paramref name="cancellationToken"/> bounds the wait.
    /// </summary>
    public Task WaitUntilUnblockedAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource? blocked = Volatile.Read(ref _blocked);
        return blocked is null ? Task.CompletedTask : blocked.Task.WaitAsync(cancellationToken);
    }
}
