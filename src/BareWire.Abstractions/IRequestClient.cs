using System.Runtime.CompilerServices;
using BareWire.Abstractions.Exceptions;

namespace BareWire.Abstractions;

/// <summary>
/// Provides request/response messaging for a specific request type <typeparamref name="TRequest"/>.
/// Sends a request message and waits for a correlated response, applying a configurable timeout.
/// Obtain instances via <see cref="IBus.CreateRequestClientAsync{T}(CancellationToken)"/>.
/// </summary>
/// <remarks>
/// A request client owns transport resources — a dedicated response channel and an exclusive,
/// auto-delete response queue created per instance. Dispose the client when you are done with it
/// (preferably via <c>await using</c>) to release those resources promptly; otherwise the response
/// queue lingers on the broker until the underlying connection closes (e.g. an application restart),
/// causing temporary queues to accumulate. The contract extends <see cref="IAsyncDisposable"/> so
/// callers get this signal at compile time.
/// </remarks>
/// <typeparam name="TRequest">
/// The request message type. Must be a reference type (typically a <c>record</c>).
/// </typeparam>
public interface IRequestClient<TRequest> : IAsyncDisposable where TRequest : class
{
    /// <summary>
    /// Sends <paramref name="request"/> and asynchronously waits for a correlated response
    /// of type <typeparamref name="TResponse"/>.
    /// </summary>
    /// <typeparam name="TResponse">
    /// The expected response message type. Must be a reference type (typically a <c>record</c>).
    /// </typeparam>
    /// <param name="request">The request message to send. Must not be null.</param>
    /// <param name="cancellationToken">
    /// A token to cancel the request. Cancelling it throws <see cref="OperationCanceledException"/>. To set a time
    /// limit for one request, use
    /// <see cref="GetResponseAsync{TResponse}(TRequest, TimeSpan, CancellationToken)"/> instead of a token
    /// that cancels itself.
    /// </param>
    /// <returns>
    /// A <see cref="Task{TResult}"/> that resolves to a <see cref="Response{TResponse}"/>
    /// containing the response message and its metadata.
    /// </returns>
    /// <exception cref="RequestTimeoutException">
    /// Thrown when no response is received within the default timeout of the client (30 seconds for the built-in
    /// transports). The time includes sending the request.
    /// </exception>
    Task<Response<TResponse>> GetResponseAsync<TResponse>(
        TRequest request,
        CancellationToken cancellationToken = default)
        where TResponse : class;

    /// <summary>
    /// Sends <paramref name="request"/> and asynchronously waits, for at most <paramref name="timeout"/>, for a
    /// correlated response of type <typeparamref name="TResponse"/>.
    /// </summary>
    /// <remarks>
    /// The built-in transports use <paramref name="timeout"/> instead of the default timeout of the client, so it
    /// can be shorter or longer. The default implementation, used by implementations of this interface that do not
    /// provide their own, cancels the call to
    /// <see cref="GetResponseAsync{TResponse}(TRequest, CancellationToken)"/> when the time is up, so there a
    /// shorter default timeout of the client still applies.
    /// </remarks>
    /// <typeparam name="TResponse">
    /// The expected response message type. Must be a reference type (typically a <c>record</c>).
    /// </typeparam>
    /// <param name="request">The request message to send. Must not be null.</param>
    /// <param name="timeout">
    /// The time limit for the whole call: sending the request and waiting for the response. Must be greater than
    /// zero and less than about 49.7 days; <see cref="Timeout.InfiniteTimeSpan"/> is not accepted.
    /// </param>
    /// <param name="cancellationToken">
    /// A token to cancel the request before the timeout. Cancelling it throws
    /// <see cref="OperationCanceledException"/>, not <see cref="RequestTimeoutException"/>.
    /// </param>
    /// <returns>
    /// A <see cref="Task{TResult}"/> that resolves to a <see cref="Response{TResponse}"/>
    /// containing the response message and its metadata.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="timeout"/> is zero, negative or too large.
    /// </exception>
    /// <exception cref="RequestTimeoutException">
    /// Thrown when no response is received within <paramref name="timeout"/>.
    /// </exception>
    // The lower priority keeps GetResponseAsync<T>(request, default) bound to the CancellationToken overload;
    // without it that call would be ambiguous.
    [OverloadResolutionPriority(-1)]
    async Task<Response<TResponse>> GetResponseAsync<TResponse>(
        TRequest request,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        where TResponse : class
    {
        RequestTimeoutGuard.ThrowIfInvalid(timeout);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        try
        {
            return await GetResponseAsync<TResponse>(request, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
            when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new RequestTimeoutException(typeof(TRequest), timeout, destinationAddress: null, innerException: ex);
        }
    }
}
