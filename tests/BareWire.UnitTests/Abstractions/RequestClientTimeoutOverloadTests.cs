using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using Xunit;

namespace BareWire.UnitTests.Abstractions;

/// <summary>
/// Covers the default implementation of the timeout overload of <see cref="IRequestClient{TRequest}"/>: an
/// implementation written before the overload existed must keep compiling and still honour the timeout.
/// </summary>
public sealed class RequestClientTimeoutOverloadTests
{
    public sealed record Ping;

    public sealed record Pong(string Text);

    public static TheoryData<TimeSpan> InvalidTimeouts =>
        [TimeSpan.Zero, TimeSpan.FromMilliseconds(-5), Timeout.InfiniteTimeSpan, TimeSpan.MaxValue];

    [Fact]
    public async Task GetResponseAsync_WithTimeoutAndReply_ReturnsResponse()
    {
        IRequestClient<Ping> client = new LegacyClient(_ => Task.FromResult(new Pong("ok")));

        Response<Pong> response = await client.GetResponseAsync<Pong>(
            new Ping(), TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        response.Message.Text.Should().Be("ok");
    }

    [Fact]
    public async Task GetResponseAsync_WithTimeoutAndNoReply_ThrowsRequestTimeoutException()
    {
        IRequestClient<Ping> client = new LegacyClient(NeverReply);
        TimeSpan timeout = TimeSpan.FromMilliseconds(50);

        Func<Task> act = () => client.GetResponseAsync<Pong>(
            new Ping(), timeout, TestContext.Current.CancellationToken);

        RequestTimeoutException thrown = (await act.Should().ThrowAsync<RequestTimeoutException>()).Which;
        thrown.Timeout.Should().Be(timeout);
        thrown.RequestType.Should().Be<Ping>();
    }

    [Fact]
    public async Task GetResponseAsync_WithTimeoutAndCallerCancels_ThrowsOperationCanceledException()
    {
        IRequestClient<Ping> client = new LegacyClient(NeverReply);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        Func<Task> act = () => client.GetResponseAsync<Pong>(new Ping(), TimeSpan.FromSeconds(30), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [MemberData(nameof(InvalidTimeouts))]
    public async Task GetResponseAsync_WithInvalidTimeout_ThrowsArgumentOutOfRangeException(TimeSpan timeout)
    {
        var legacy = new LegacyClient(NeverReply);
        IRequestClient<Ping> client = legacy;

        Func<Task> act = () => client.GetResponseAsync<Pong>(
            new Ping(), timeout, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName(nameof(timeout));
        legacy.Tokens.Should().BeEmpty();
    }

    [Fact]
    public async Task GetResponseAsync_WithDefaultLiteral_BindsToTheCancellationTokenOverload()
    {
        // Compiling is the main assertion: without the lower overload priority this call is ambiguous.
        var legacy = new LegacyClient(_ => Task.FromResult(new Pong("ok")));
        IRequestClient<Ping> client = legacy;

#pragma warning disable xUnit1051 // The default literal is what this test is about.
        await client.GetResponseAsync<Pong>(new Ping(), default);
#pragma warning restore xUnit1051

        legacy.Tokens.Should().ContainSingle().Which.Should().Be(CancellationToken.None);
    }

    private static async Task<Pong> NeverReply(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new Pong("unreachable");
    }

    // Implements only the members the interface had before the timeout overload was added.
    private sealed class LegacyClient(Func<CancellationToken, Task<Pong>> reply) : IRequestClient<Ping>
    {
        public List<CancellationToken> Tokens { get; } = [];

        public async Task<Response<TResponse>> GetResponseAsync<TResponse>(
            Ping request, CancellationToken cancellationToken = default)
            where TResponse : class
        {
            Tokens.Add(cancellationToken);
            Pong pong = await reply(cancellationToken);
            return new Response<TResponse>(Guid.NewGuid(), new Dictionary<string, string>(), (TResponse)(object)pong);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
