#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using AwesomeAssertions;
using BareWire.Transport.RabbitMQ.Internal;
using NSubstitute;
using RabbitMQ.Client;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the per-endpoint set of long-lived confirm channels used by delayed redelivery: lock-free reuse, the
/// bounded slow path, timeout counting, detaching, and the dispose protocol.
/// </summary>
public sealed class DelayedRedeliveryChannelSetTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    private static IChannel CreateChannel(bool open = true)
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(open);
        return channel;
    }

    private sealed class Rig
    {
        private readonly List<IChannel> _closed = [];
        private int _created;

        internal Rig(Func<CancellationToken, Task<IChannel>>? factory = null, int timeoutsBeforeReplace = 3)
        {
            Func<CancellationToken, Task<IChannel>> create = factory ?? (_ => Task.FromResult(CreateChannel()));
            Set = new DelayedRedeliveryChannelSet(
                ct =>
                {
                    Interlocked.Increment(ref _created);
                    return create(ct);
                },
                channel =>
                {
                    lock (_closed)
                    {
                        _closed.Add(channel);
                    }

                    return Task.CompletedTask;
                },
                timeoutsBeforeReplace);
        }

        internal DelayedRedeliveryChannelSet Set { get; }

        internal int Created => Volatile.Read(ref _created);

        internal IReadOnlyList<IChannel> Closed
        {
            get
            {
                lock (_closed)
                {
                    return [.. _closed];
                }
            }
        }
    }

    [Fact]
    public async Task GetOrCreateAsync_OpenChannel_CompletesSynchronouslyWithoutFactory()
    {
        var rig = new Rig();
        ChannelLease first = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        ValueTask<ChannelLease> second = rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        second.IsCompletedSuccessfully.Should().BeTrue();
        (await second).Should().BeSameAs(first);
        rig.Created.Should().Be(1);
    }

    [Fact]
    public async Task GetOrCreateAsync_DifferentEndpoints_GetIndependentChannels()
    {
        var rig = new Rig();

        ChannelLease orders = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);
        ChannelLease billing = await rig.Set.GetOrCreateAsync("billing", CancellationToken.None);

        billing.Should().NotBeSameAs(orders);
        billing.Channel.Should().NotBeSameAs(orders.Channel);
        rig.Created.Should().Be(2);
    }

    [Fact]
    public async Task GetOrCreateAsync_ClosedChannel_HandsItToCloseAndCreatesNew()
    {
        var channels = new Queue<IChannel>([CreateChannel(open: false), CreateChannel()]);
        var rig = new Rig(_ => Task.FromResult(channels.Dequeue()));
        ChannelLease stale = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        ChannelLease fresh = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        fresh.Should().NotBeSameAs(stale);
        rig.Created.Should().Be(2);
        rig.Closed.Should().ContainSingle().Which.Should().BeSameAs(stale.Channel);
    }

    [Fact]
    public async Task GetOrCreateAsync_LeaseKnowsItsOwningEntry()
    {
        var rig = new Rig();

        ChannelLease lease = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        lease.Owner.Should().NotBeNull();
        lease.Owner.Current.Should().BeSameAs(lease);
    }

    [Fact]
    public async Task RecordBrokerResponse_WhileSlowPathCreationHangs_DoesNotBlock()
    {
        var hang = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        int call = 0;
        var rig = new Rig(_ => Interlocked.Increment(ref call) == 1 ? Task.FromResult(CreateChannel()) : hang.Task);
        ChannelLease a = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);
        rig.Set.Invalidate(a);

        // The second creation holds the entry semaphore while it hangs in the factory.
        Task<ChannelLease> creation = rig.Set.GetOrCreateAsync("orders", CancellationToken.None).AsTask();
        creation.IsCompleted.Should().BeFalse();

        Task record = Task.Run(() =>
        {
            rig.Set.RecordBrokerResponse(a);
            rig.Set.RecordTimeout(a);
        });
        await record.WaitAsync(Guard);

        hang.SetResult(CreateChannel());
        await creation.WaitAsync(Guard);
    }

    [Fact]
    public async Task RecordTimeout_OnStaleLease_DoesNotDetachCurrentChannel()
    {
        var rig = new Rig();
        ChannelLease stale = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);
        rig.Set.Invalidate(stale);
        ChannelLease current = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);
        int closedBefore = rig.Closed.Count;

        for (int i = 0; i < 3; i++)
        {
            rig.Set.RecordTimeout(stale).Should().BeFalse();
        }

        rig.Closed.Should().HaveCount(closedBefore);
        (await rig.Set.GetOrCreateAsync("orders", CancellationToken.None)).Should().BeSameAs(current);
        rig.Created.Should().Be(2);
    }

    [Fact]
    public async Task RecordTimeout_ThirdConsecutive_DetachesAndHandsToClose()
    {
        var rig = new Rig();
        ChannelLease lease = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        rig.Set.RecordTimeout(lease).Should().BeFalse();
        rig.Set.RecordTimeout(lease).Should().BeFalse();
        rig.Closed.Should().BeEmpty();
        rig.Set.RecordTimeout(lease).Should().BeTrue();

        rig.Closed.Should().ContainSingle().Which.Should().BeSameAs(lease.Channel);
    }

    [Fact]
    public async Task RecordBrokerResponse_ResetsConsecutiveTimeoutCounter()
    {
        var rig = new Rig();
        ChannelLease lease = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        rig.Set.RecordTimeout(lease);
        rig.Set.RecordTimeout(lease);
        rig.Set.RecordBrokerResponse(lease);
        rig.Set.RecordTimeout(lease).Should().BeFalse();
        rig.Set.RecordTimeout(lease).Should().BeFalse();

        rig.Closed.Should().BeEmpty();
    }

    [Fact]
    public async Task Invalidate_CurrentLease_DetachesOnceAndIgnoresRepeat()
    {
        var rig = new Rig();
        ChannelLease lease = await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        rig.Set.Invalidate(lease);
        rig.Set.Invalidate(lease);

        rig.Closed.Should().ContainSingle().Which.Should().BeSameAs(lease.Channel);
    }

    [Fact]
    public async Task GetOrCreateAsync_FactoryHangs_EndsWithOperationCanceledWhenTokenFires()
    {
        var rig = new Rig(ct => Task.Delay(Timeout.Infinite, ct).ContinueWith<IChannel>(
            _ => throw new InvalidOperationException("unreachable"), TaskScheduler.Default));
        using var cts = new CancellationTokenSource();

        Task<ChannelLease> call = rig.Set.GetOrCreateAsync("orders", cts.Token).AsTask();
        await cts.CancelAsync();

        await call.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetOrCreateAsync_FactoryIgnoresToken_ThrowsOperationCanceledAndClosesLateChannel()
    {
        var late = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        IChannel lateChannel = CreateChannel();
        var closed = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var set = new DelayedRedeliveryChannelSet(
            _ => late.Task,
            channel =>
            {
                closed.TrySetResult(channel);
                return Task.CompletedTask;
            },
            3);
        using var cts = new CancellationTokenSource();

        Task<ChannelLease> call = set.GetOrCreateAsync("orders", cts.Token).AsTask();
        await cts.CancelAsync();
        await call.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();
        late.SetResult(lateChannel);

        (await closed.Task.WaitAsync(Guard)).Should().BeSameAs(lateChannel);
    }

    [Fact]
    public async Task GetOrCreateAsync_SemaphoreHeld_WaitIsBoundedByToken()
    {
        var hang = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig(_ => hang.Task);
        Task<ChannelLease> holder = rig.Set.GetOrCreateAsync("orders", CancellationToken.None).AsTask();
        using var cts = new CancellationTokenSource();

        Task<ChannelLease> waiter = rig.Set.GetOrCreateAsync("orders", cts.Token).AsTask();
        await cts.CancelAsync();

        await waiter.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();
        hang.SetResult(CreateChannel());
        await holder.WaitAsync(Guard);
    }

    [Fact]
    public async Task DisposeAsync_ClosesAllChannelsInParallel()
    {
        var firstCloseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCloseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int closeCalls = 0;
        var set = new DelayedRedeliveryChannelSet(
            _ => Task.FromResult(CreateChannel()),
            _ =>
            {
                if (Interlocked.Increment(ref closeCalls) == 1)
                {
                    firstCloseStarted.SetResult();
                    return never.Task; // the first close hangs for ever
                }

                secondCloseStarted.SetResult();
                return Task.CompletedTask;
            },
            3);
        await set.GetOrCreateAsync("orders", CancellationToken.None);
        await set.GetOrCreateAsync("billing", CancellationToken.None);

        await set.DisposeAsync().AsTask().WaitAsync(Guard);

        await firstCloseStarted.Task.WaitAsync(Guard);
        await secondCloseStarted.Task.WaitAsync(Guard);
    }

    [Fact]
    public async Task GetOrCreateAsync_AfterDispose_ThrowsObjectDisposed()
    {
        var rig = new Rig();
        await rig.Set.DisposeAsync();

        Func<Task> act = async () => await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        await act.Should().ThrowAsync<ObjectDisposedException>();
        rig.Created.Should().Be(0);
    }

    [Fact]
    public async Task GetOrCreateAsync_CreationRacesWithDispose_ClosesChannelAndThrows()
    {
        var hang = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig(_ => hang.Task);
        Task<ChannelLease> creation = rig.Set.GetOrCreateAsync("orders", CancellationToken.None).AsTask();
        await rig.Set.DisposeAsync();
        IChannel created = CreateChannel();

        hang.SetResult(created);

        await creation.Awaiting(t => t).Should().ThrowAsync<ObjectDisposedException>();
        rig.Closed.Should().ContainSingle().Which.Should().BeSameAs(created);
    }

    [Fact]
    public async Task DisposeAsync_CalledTwice_ClosesEachChannelOnce()
    {
        var rig = new Rig();
        await rig.Set.GetOrCreateAsync("orders", CancellationToken.None);

        await rig.Set.DisposeAsync();
        await rig.Set.DisposeAsync();

        rig.Closed.Should().HaveCount(1);
    }
}
