using Microsoft.Extensions.Logging;

namespace BareWire.Outbox;

internal sealed partial class InboxFilter
{
    private readonly IInboxStore _store;
    private readonly OutboxOptions _options;
    private readonly ILogger<InboxFilter> _logger;
    private readonly InboxDiagnostics? _diagnostics;

    internal InboxFilter(
        IInboxStore store,
        OutboxOptions options,
        ILogger<InboxFilter> logger,
        InboxDiagnostics? diagnostics = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _diagnostics = diagnostics;
    }

    /// <summary>Gets the diagnostics duplicates are recorded on, or <see langword="null"/> when metrics are not wired.</summary>
    internal InboxDiagnostics? Diagnostics => _diagnostics;

    internal ValueTask<bool> TryLockAsync(
        Guid messageId,
        string consumerType,
        CancellationToken cancellationToken = default)
        => TryLockAsync(messageId, consumerType, metricConsumerTag: consumerType, cancellationToken);

    /// <summary>
    /// Tries to acquire the inbox lock for <paramref name="messageId"/> and <paramref name="consumerType"/>,
    /// recording a detected duplicate under <paramref name="metricConsumerTag"/> — a bounded identifier
    /// chosen by the caller, so a producer-controlled value used for deduplication never becomes a
    /// metric tag. Returns <see langword="true"/> only when the lock was acquired.
    /// </summary>
    internal async ValueTask<bool> TryLockAsync(
        Guid messageId,
        string consumerType,
        string metricConsumerTag,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumerType);
        ArgumentNullException.ThrowIfNull(metricConsumerTag);

        InboxLockResult result = await _store
            .TryLockAsync(messageId, consumerType, _options.InboxLockTimeout, cancellationToken)
            .ConfigureAwait(false);

        RecordIfNotAcquired(messageId, result, metricConsumerTag);

        return result == InboxLockResult.Acquired;
    }

    /// <summary>
    /// Like <see cref="TryLockAsync(Guid, string, string, CancellationToken)"/> but returns the store's
    /// classification. Only <see cref="InboxLockResult.Acquired"/> permits processing; any other value,
    /// including <c>default</c> (0) or an undefined value, means no lock was obtained and is recorded
    /// as a duplicate.
    /// </summary>
    internal async ValueTask<InboxLockResult> TryLockWithResultAsync(
        Guid messageId,
        string consumerType,
        string metricConsumerTag,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumerType);
        ArgumentNullException.ThrowIfNull(metricConsumerTag);

        InboxLockResult result = await _store
            .TryLockAsync(messageId, consumerType, _options.InboxLockTimeout, cancellationToken)
            .ConfigureAwait(false);

        RecordIfNotAcquired(messageId, result, metricConsumerTag);

        return result;
    }

    /// <summary>
    /// Acquires the inbox lock without recording a non-acquired result as a duplicate; the caller decides
    /// whether a non-acquired result is a duplicate and, if so, calls <see cref="RecordDuplicate"/>.
    /// </summary>
    internal ValueTask<InboxLockResult> TryLockUnrecordedAsync(
        Guid messageId,
        string consumerType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumerType);

        return _store.TryLockAsync(messageId, consumerType, _options.InboxLockTimeout, cancellationToken);
    }

    /// <summary>
    /// Records a non-acquired <paramref name="result"/> as a duplicate (metric under
    /// <paramref name="metricConsumerTag"/> and the duplicate log entry). No-op for
    /// <see cref="InboxLockResult.Acquired"/>.
    /// </summary>
    internal void RecordDuplicate(Guid messageId, InboxLockResult result, string metricConsumerTag)
    {
        ArgumentNullException.ThrowIfNull(metricConsumerTag);

        RecordIfNotAcquired(messageId, result, metricConsumerTag);
    }

    private void RecordIfNotAcquired(Guid messageId, InboxLockResult result, string metricConsumerTag)
    {
        if (result == InboxLockResult.Acquired)
        {
            return;
        }

        InboxFilterLogMessages.DuplicateMessageSkipped(_logger, messageId, result);
        _diagnostics?.DuplicateDetected(metricConsumerTag);
    }

    internal async ValueTask MarkProcessedAsync(
        Guid messageId,
        string consumerType,
        CancellationToken cancellationToken = default)
    {
        await _store.MarkProcessedAsync(messageId, consumerType, cancellationToken)
            .ConfigureAwait(false);
    }
}

internal static partial class InboxFilterLogMessages
{
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Duplicate message {MessageId} skipped — inbox lock result {LockResult}")]
    internal static partial void DuplicateMessageSkipped(
        ILogger logger,
        Guid messageId,
        InboxLockResult lockResult);
}
