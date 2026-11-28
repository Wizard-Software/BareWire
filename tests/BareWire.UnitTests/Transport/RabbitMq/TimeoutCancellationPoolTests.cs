using AwesomeAssertions;
using BareWire.Transport.RabbitMQ.Internal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

public sealed class TimeoutCancellationPoolTests
{
    [Fact]
    public void Rent_AfterReturnOfUncancelledSource_ReusesSameInstance()
    {
        // TimeProvider.System: only such a source passes TryReset() (a FakeTimeProvider source never does).
        using var pool = new TimeoutCancellationPool(TimeProvider.System);
        CancellationTokenSource first = pool.Rent(TimeSpan.FromMinutes(5));
        pool.Return(first);

        pool.Rent(TimeSpan.FromMinutes(5)).Should().BeSameAs(first);
    }

    [Fact]
    public void Return_SourceFromNonSystemTimeProvider_IsDisposedNotPooled()
    {
        using var pool = new TimeoutCancellationPool(new FakeTimeProvider());
        CancellationTokenSource cts = pool.Rent(TimeSpan.FromSeconds(5));

        pool.Return(cts);

        pool.PooledCount.Should().Be(0);
    }

    [Fact]
    public async Task Return_ConcurrentReturns_NeverExceedMaxPooled()
    {
        using var pool = new TimeoutCancellationPool(TimeProvider.System);
        CancellationTokenSource[] rented = Enumerable.Range(0, TimeoutCancellationPool.MaxPooled * 2)
            .Select(_ => pool.Rent(TimeSpan.FromMinutes(5))).ToArray();

        await Task.WhenAll(rented.Select(cts => Task.Run(() => pool.Return(cts), TestContext.Current.CancellationToken)));

        pool.PooledCount.Should().Be(TimeoutCancellationPool.MaxPooled);
    }

    [Fact]
    public void Rent_WhenTimeoutElapses_CancelsToken()
    {
        var time = new FakeTimeProvider();
        using var pool = new TimeoutCancellationPool(time);
        CancellationTokenSource cts = pool.Rent(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromSeconds(5));

        cts.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void Return_CancelledSource_IsNotPooled()
    {
        var time = new FakeTimeProvider();
        using var pool = new TimeoutCancellationPool(time);
        CancellationTokenSource cts = pool.Rent(TimeSpan.FromSeconds(1));
        time.Advance(TimeSpan.FromSeconds(1));

        pool.Return(cts);

        pool.PooledCount.Should().Be(0);
        pool.Rent(TimeSpan.FromSeconds(1)).Should().NotBeSameAs(cts);
    }

    [Fact]
    public void Return_BeyondMaxPooled_DisposesSurplus()
    {
        using var pool = new TimeoutCancellationPool(TimeProvider.System);
        CancellationTokenSource[] rented = Enumerable.Range(0, TimeoutCancellationPool.MaxPooled + 1)
            .Select(_ => pool.Rent(TimeSpan.FromMinutes(5))).ToArray();

        foreach (CancellationTokenSource cts in rented)
        {
            pool.Return(cts);
        }

        pool.PooledCount.Should().Be(TimeoutCancellationPool.MaxPooled);
    }
}
