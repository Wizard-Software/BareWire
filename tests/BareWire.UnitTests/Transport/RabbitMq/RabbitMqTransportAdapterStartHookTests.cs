#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using System.Collections.Concurrent;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.UnitTests.Transport.InMemory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the transport start hook of the RabbitMQ adapter: both broker connections open while the bus starts, a
/// failure fails the start only when delayed redelivery requires it, and the connections a failed attempt opened
/// are closed.
/// </summary>
public sealed class RabbitMqTransportAdapterStartHookTests
{
    private const string ConsumeName = "BareWire-consume";
    private const string PublishName = "BareWire-publish";

    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly TransportStartContext FailFast = new(["orders"]);
    private static readonly TransportStartContext Advisory = new([]);

    private delegate Task<IConnection> OpenBehaviour(string role, int ordinal, CancellationToken cancellationToken);

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, int> _ordinals = new();

        internal Harness(OpenBehaviour? open)
        {
            Options = new RabbitMqTransportOptions
            {
                ConnectionString = "amqp://guest:s3cret@localhost:5672/",
            };
            Time = new FakeTimeProvider();
            Logger = new CapturingLogger<RabbitMqTransportAdapter>();
            Adapter = new RabbitMqTransportAdapter(Options, Logger, timeProvider: Time);
            Adapter.CreateConnection = (factory, cancellationToken) =>
            {
                string role = factory.ClientProvidedName ?? "<unset>";
                int ordinal = _ordinals.AddOrUpdate(role, 1, static (_, current) => current + 1);
                Names.Enqueue(role);
                return open is null
                    ? Task.FromResult(NewConnection(role))
                    : open(role, ordinal, cancellationToken);
            };
        }

        internal RabbitMqTransportOptions Options { get; }

        internal FakeTimeProvider Time { get; }

        internal CapturingLogger<RabbitMqTransportAdapter> Logger { get; }

        internal RabbitMqTransportAdapter Adapter { get; }

        internal ITransportStartHook Hook => Adapter;

        internal ConcurrentQueue<string> Names { get; } = new();

        internal ConcurrentQueue<(string Role, IConnection Connection)> Created { get; } = new();

        internal int CountOf(string role) => Names.Count(n => n == role);

        internal IConnection[] CreatedFor(string role) =>
            [.. Created.Where(c => c.Role == role).Select(c => c.Connection)];

        internal IConnection NewConnection(string role)
        {
            IConnection connection = Substitute.For<IConnection>();
            connection.IsOpen.Returns(true);
            connection.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
            connection.CloseAsync(
                    Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            connection.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
            Created.Enqueue((role, connection));
            return connection;
        }

        public ValueTask DisposeAsync() => Adapter.DisposeAsync();
    }

    private static bool WasClosedOrDisposed(IConnection connection) =>
        connection.ReceivedCalls().Any(call =>
            call.GetMethodInfo().Name is "CloseAsync" or "DisposeAsync");

    private static bool WasDisposed(IConnection connection) =>
        connection.ReceivedCalls().Any(call => call.GetMethodInfo().Name == "DisposeAsync");

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        async Task PollAsync()
        {
            while (!condition())
            {
                await Task.Delay(1).ConfigureAwait(false);
            }
        }

        await PollAsync().WaitAsync(Guard);
    }

    private static async Task<IConnection> HangAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException("unreachable");
    }

    private static Task<IConnection> Fail(Exception failure) => Task.FromException<IConnection>(failure);

    [Fact]
    public async Task OnBusStartingAsync_WhenBrokerReachable_OpensConsumeAndPublishConnections()
    {
        await using Harness h = new(open: null);

        await h.Hook.OnBusStartingAsync(FailFast, CancellationToken.None).WaitAsync(Guard);

        h.Names.Should().Equal(ConsumeName, PublishName);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenConnectionsAlreadyOpen_DoesNotOpenThemAgain()
    {
        await using Harness h = new(open: null);

        await h.Hook.OnBusStartingAsync(FailFast, CancellationToken.None).WaitAsync(Guard);
        await h.Hook.OnBusStartingAsync(FailFast, CancellationToken.None).WaitAsync(Guard);

        h.Names.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(ConsumeName)]
    [InlineData(PublishName)]
    public async Task OnBusStartingAsync_WhenFailFastRequiredAndOpenFails_ThrowsTransportExceptionWithInner(
        string failingRole)
    {
        var failure = new InvalidOperationException("broker down");
        Harness h = null!;
        h = new Harness((role, _, _) =>
            role == failingRole ? Fail(failure) : Task.FromResult(h.NewConnection(role)));
        await using Harness owned = h;

        Func<Task> act = () => owned.Hook.OnBusStartingAsync(FailFast, CancellationToken.None).WaitAsync(Guard);

        BareWireTransportException thrown = (await act.Should().ThrowAsync<BareWireTransportException>()).Which;
        thrown.InnerException.Should().BeSameAs(failure);
        thrown.TransportName.Should().Be("RabbitMQ");
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenFailFastRequiredAndPublishOpenFails_ClosesConsumeConnectionOpenedByThisCall()
    {
        Harness h = null!;
        h = new Harness((role, ordinal, _) => role == PublishName && ordinal == 1
            ? Fail(new InvalidOperationException("broker down"))
            : Task.FromResult(h.NewConnection(role)));
        await using Harness owned = h;

        Func<Task> act = () => owned.Hook.OnBusStartingAsync(FailFast, CancellationToken.None).WaitAsync(Guard);
        await act.Should().ThrowAsync<BareWireTransportException>();

        IConnection consume = owned.CreatedFor(ConsumeName).Single();
        await consume.Received(1).DisposeAsync();

        await owned.Hook.OnBusStartingAsync(FailFast, CancellationToken.None).WaitAsync(Guard);
        owned.CountOf(ConsumeName).Should().Be(2);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenFailFastRequiredAndPublishOpenFails_KeepsConsumeConnectionOpenedBefore()
    {
        Harness h = null!;
        h = new Harness((role, _, _) => role == PublishName
            ? Fail(new InvalidOperationException("broker down"))
            : Task.FromResult(h.NewConnection(role)));
        await using Harness owned = h;

        // The advisory call opens the consume connection and only warns about the publish connection.
        await owned.Hook.OnBusStartingAsync(Advisory, CancellationToken.None).WaitAsync(Guard);
        IConnection openedBefore = owned.CreatedFor(ConsumeName).Single();

        Func<Task> act = () => owned.Hook.OnBusStartingAsync(FailFast, CancellationToken.None).WaitAsync(Guard);
        await act.Should().ThrowAsync<BareWireTransportException>();

        WasClosedOrDisposed(openedBefore).Should().BeFalse();
        owned.CountOf(ConsumeName).Should().Be(1);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenFailFastRequiredAndPublishOpenFails_KeepsConsumeConnectionOpenedConcurrentlyByAnotherCaller()
    {
        var consumeOpen = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        Harness h = null!;
        h = new Harness((role, ordinal, _) =>
        {
            if (role == PublishName)
            {
                return Fail(new InvalidOperationException("broker down"));
            }

            return ordinal == 1 ? consumeOpen.Task : Task.FromResult(h.NewConnection(role));
        });
        await using Harness owned = h;

        try
        {
            // The advisory call holds the consume lock on the pending open; the fail-fast call waits for it.
            Task advisory = owned.Hook.OnBusStartingAsync(Advisory, CancellationToken.None);
            await WaitUntilAsync(() => owned.CountOf(ConsumeName) == 1);
            Task failFast = owned.Hook.OnBusStartingAsync(FailFast, CancellationToken.None);

            IConnection consume = owned.NewConnection(ConsumeName);
            consumeOpen.SetResult(consume);

            await advisory.WaitAsync(Guard);
            Func<Task> act = () => failFast.WaitAsync(Guard);
            await act.Should().ThrowAsync<BareWireTransportException>();

            WasClosedOrDisposed(consume).Should().BeFalse();
            owned.CountOf(ConsumeName).Should().Be(1);
            owned.Logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(1);
        }
        finally
        {
            consumeOpen.TrySetCanceled();
        }
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenFailFastRequiredAndCancelled_ThrowsOperationCanceledUnwrapped()
    {
        await using Harness h = new((_, _, token) => Task.FromCanceled<IConnection>(token));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Func<Task> act = () => h.Hook.OnBusStartingAsync(FailFast, cts.Token).WaitAsync(Guard);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(ConsumeName)]
    [InlineData(PublishName)]
    public async Task OnBusStartingAsync_WhenFailFastNotRequiredAndOpenFails_LogsWarningAndCompletes(string failingRole)
    {
        Harness h = null!;
        h = new Harness((role, _, _) => role == failingRole
            ? Fail(new InvalidOperationException("broker down"))
            : Task.FromResult(h.NewConnection(role)));
        await using Harness owned = h;

        await owned.Hook.OnBusStartingAsync(Advisory, CancellationToken.None).WaitAsync(Guard);

        LogEntry warning = owned.Logger.Entries.Single(e => e.Level == LogLevel.Warning);
        warning.Message.Should().Contain("InvalidOperationException").And.NotContain("broker down");
        warning.Exception.Should().BeNull();
        owned.Logger.Entries.Should().OnlyContain(e => !e.Message.Contains("s3cret"));
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenFailFastNotRequiredAndOpenFails_LogsInnermostExceptionType()
    {
        var failure = new InvalidOperationException("outer secret", new TimeoutException("inner secret"));
        await using Harness h = new((_, _, _) => Fail(failure));

        await h.Hook.OnBusStartingAsync(Advisory, CancellationToken.None).WaitAsync(Guard);

        LogEntry warning = h.Logger.Entries.Single(e => e.Level == LogLevel.Warning);
        warning.Message.Should().Contain("InvalidOperationException").And.Contain("TimeoutException")
            .And.NotContain("secret");
        warning.Exception.Should().BeNull();
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenFailFastNotRequiredAndOpenHangs_GivesUpAfterConfirmTimeoutAndWarns()
    {
        // The seam honours the token it receives, but through a registration the abandoned open's own token source
        // may dispose first; the finally below ends the open so the adapter's dispose never waits for it.
        var open = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Harness h = new((_, _, token) =>
        {
            token.Register(() => open.TrySetCanceled(token));
            return open.Task;
        });

        try
        {
            Task call = h.Hook.OnBusStartingAsync(Advisory, CancellationToken.None);
            await WaitUntilAsync(() => h.CountOf(ConsumeName) == 1);
            h.Time.Advance(h.Options.DelayedRedeliveryConfirmTimeout);

            await call.WaitAsync(Guard);

            LogEntry warning = h.Logger.Entries.Single(e => e.Level == LogLevel.Warning);
            warning.Message.Should().MatchRegex("(Operation|Task)CanceledException");
            warning.Exception.Should().BeNull();
        }
        finally
        {
            open.TrySetCanceled();
        }
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenFailFastNotRequiredAndConsumeOpenIgnoresToken_GivesUpAndClosesLateConnection()
    {
        var lateOpen = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        Harness h = null!;
        h = new Harness((role, ordinal, _) =>
            role == ConsumeName && ordinal == 1 ? lateOpen.Task : Task.FromResult(h.NewConnection(role)));
        await using Harness owned = h;

        try
        {
            Task call = owned.Hook.OnBusStartingAsync(Advisory, CancellationToken.None);
            await WaitUntilAsync(() => owned.CountOf(ConsumeName) == 1);
            owned.Time.Advance(owned.Options.DelayedRedeliveryConfirmTimeout);

            await call.WaitAsync(Guard);
            owned.Logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(1);

            IConnection late = owned.NewConnection(ConsumeName);
            lateOpen.SetResult(late);
            await WaitUntilAsync(() => WasDisposed(late));

            // The late connection never reached the field, so the next call opens a new one.
            await owned.Hook.OnBusStartingAsync(Advisory, CancellationToken.None).WaitAsync(Guard);
            owned.CountOf(ConsumeName).Should().Be(2);
        }
        finally
        {
            // A failed assertion must not leave the adapter's dispose waiting on a close that never completes.
            lateOpen.TrySetCanceled();
        }
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenCancelledAndFailFastNotRequired_ThrowsOperationCanceled()
    {
        await using Harness h = new((_, _, token) => Task.FromCanceled<IConnection>(token));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Advisory, cts.Token).WaitAsync(Guard);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnBusStartingAsync_WhenCallerCancelsAndClientWrapsCancellation_ThrowsOperationCanceled(
        bool failFast)
    {
        using var cts = new CancellationTokenSource();
        var wrapped = new InvalidOperationException("wrapped", new OperationCanceledException());
        await using Harness h = new((_, _, _) =>
        {
            cts.Cancel();
            return Fail(wrapped);
        });

        Func<Task> act = () => h.Hook.OnBusStartingAsync(failFast ? FailFast : Advisory, cts.Token).WaitAsync(Guard);

        OperationCanceledException thrown = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        thrown.Should().NotBeOfType<BareWireTransportException>();
        thrown.InnerException.Should().BeSameAs(wrapped);
        thrown.CancellationToken.Should().Be(cts.Token);
        h.Logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenFailFastRequiredAndOpenFails_TransportExceptionCarriesNoSecretOrUri()
    {
        var failure = new InvalidOperationException("connect to amqp://guest:s3cret@localhost:5672/ failed");
        await using Harness h = new((_, _, _) => Fail(failure));

        Func<Task> act = () => h.Hook.OnBusStartingAsync(FailFast, CancellationToken.None).WaitAsync(Guard);

        BareWireTransportException thrown = (await act.Should().ThrowAsync<BareWireTransportException>()).Which;
        thrown.Message.Should().NotContain("s3cret").And.NotContain("amqp://").And.NotContain(failure.Message);
        thrown.EndpointAddress.Should().BeNull();
        h.Logger.Entries.Should().OnlyContain(e => !e.Message.Contains("s3cret"));
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenFailFastRequiredAndCallerCancelsDuringPublishOpen_ClosesConsumeConnection()
    {
        using var cts = new CancellationTokenSource();
        Harness h = null!;
        h = new Harness((role, ordinal, token) =>
        {
            if (role == PublishName && ordinal == 1)
            {
                cts.Cancel();
                return HangAsync(token);
            }

            return Task.FromResult(h.NewConnection(role));
        });
        await using Harness owned = h;

        Func<Task> act = () => owned.Hook.OnBusStartingAsync(FailFast, cts.Token).WaitAsync(Guard);
        await act.Should().ThrowAsync<OperationCanceledException>();

        IConnection consume = owned.CreatedFor(ConsumeName).Single();
        await consume.Received(1).DisposeAsync();

        await owned.Hook.OnBusStartingAsync(FailFast, CancellationToken.None).WaitAsync(Guard);
        owned.CountOf(ConsumeName).Should().Be(2);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenAdapterDisposed_ThrowsObjectDisposed()
    {
        await using Harness h = new(open: null);
        await h.Adapter.DisposeAsync();

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Advisory, CancellationToken.None).WaitAsync(Guard);

        await act.Should().ThrowAsync<ObjectDisposedException>();
    }
}
