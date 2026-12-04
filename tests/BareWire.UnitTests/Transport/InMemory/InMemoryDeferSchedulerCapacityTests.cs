using System.Text;
using AwesomeAssertions;
using BareWire.Transport.InMemory.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BareWire.UnitTests.Transport.InMemory;

/// <summary>
/// Tests for the pending-redelivery limit of <see cref="InMemoryDeferScheduler"/>: permit accounting on
/// every retire path, the exception contract of <c>TrySchedule</c>, timer-callback failure handling and
/// the throttled capacity warning.
/// </summary>
public sealed class InMemoryDeferSchedulerCapacityTests
{
    private const string SecretBody = "secret-body-8f3a";
    private const string SecretHeaderValue = "secret-header-value-77b1";

    private static InMemoryQueue Queue(int capacity = 4) => new("orders", capacity);

    /// <summary>Reserves a slot on <paramref name="queue"/> and returns a delivery whose buffer is rented through <paramref name="pool"/>.</summary>
    private static InMemoryDelivery ReservedDelivery(InMemoryQueue queue, InMemoryBufferPool pool)
    {
        queue.TryReserve().Should().Be(QueueReservationResult.Reserved);
        byte[] buffer = pool.Rent(SecretBody.Length);
        int length = Encoding.UTF8.GetBytes(SecretBody, buffer);
        InMemoryHeaderSet headers = InMemoryHeaderSet.Stamp(
            new Dictionary<string, string> { [InMemoryHeaderNames.MessageId] = "m1", ["x-secret"] = SecretHeaderValue },
            string.Empty,
            "orders",
            string.Empty);
        return new InMemoryDelivery(buffer, length, headers);
    }

    private static void AssertNoLeak(CapturingLogger<InMemoryConsumeDiagnostics> logger)
    {
        foreach (LogEntry entry in logger.Entries)
        {
            entry.Message.Should().NotContain(SecretBody);
            entry.Message.Should().NotContain(SecretHeaderValue);
            foreach (KeyValuePair<string, object?> pair in entry.State)
            {
                (pair.Value?.ToString() ?? string.Empty).Should().NotContain(SecretBody);
                (pair.Value?.ToString() ?? string.Empty).Should().NotContain(SecretHeaderValue);
            }
        }
    }

    private sealed class Rig
    {
        internal Rig(TimeProvider? schedulerTime = null, int maxPending = 0, InMemoryBufferPool? pool = null)
        {
            Clock = new FakeTimeProvider();
            Observer = new CountingBufferPoolObserver();
            Pool = pool ?? new InMemoryBufferPool(Observer);
            Logger = new CapturingLogger<InMemoryConsumeDiagnostics>();
            Diagnostics = new InMemoryConsumeDiagnostics(Logger, metrics: null, timeProvider: Clock);
            Scheduler = new InMemoryDeferScheduler(schedulerTime ?? Clock, Pool, Diagnostics, maxPending);
        }

        internal FakeTimeProvider Clock { get; }

        internal CountingBufferPoolObserver Observer { get; }

        internal InMemoryBufferPool Pool { get; }

        internal CapturingLogger<InMemoryConsumeDiagnostics> Logger { get; }

        internal InMemoryConsumeDiagnostics Diagnostics { get; }

        internal InMemoryDeferScheduler Scheduler { get; }
    }

    [Fact]
    public async Task WaitForPendingCapacityAsync_WhenFull_CompletesOnlyAfterTimerRetiresEntry()
    {
        var rig = new Rig(maxPending: 1);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        scheduler.TrySchedule(queue, ReservedDelivery(queue, rig.Pool), TimeSpan.FromSeconds(5)).Should().BeTrue();

        Task second = scheduler.WaitForPendingCapacityAsync(CancellationToken.None);

        second.IsCompleted.Should().BeFalse();
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task WaitForPendingCapacityAsync_Cancelled_ThrowsAndAcquiresNothing()
    {
        var rig = new Rig(maxPending: 1);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        scheduler.TrySchedule(queue, ReservedDelivery(queue, rig.Pool), TimeSpan.FromSeconds(5)).Should().BeTrue();
        using var cts = new CancellationTokenSource();
        Task waiting = scheduler.WaitForPendingCapacityAsync(cts.Token);

        await cts.CancelAsync();

        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        scheduler.AvailablePendingCapacity.Should().Be(1); // the cancelled wait took nothing
        Task fresh = scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        fresh.IsCompletedSuccessfully.Should().BeTrue();
        scheduler.AvailablePendingCapacity.Should().Be(0);
    }

    [Fact]
    public async Task WaitForPendingCapacityAsync_AlreadyCancelledToken_ThrowsEvenWithRoomAvailable()
    {
        var rig = new Rig(maxPending: 2);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => scheduler.WaitForPendingCapacityAsync(cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        scheduler.AvailablePendingCapacity.Should().Be(2);
    }

    [Fact]
    public async Task Dispose_WithPendingEntries_ReleasesEveryPermitAndReturnsEveryBuffer()
    {
        var rig = new Rig(maxPending: 2);
        InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        scheduler.TrySchedule(queue, ReservedDelivery(queue, rig.Pool), TimeSpan.FromSeconds(30)).Should().BeTrue();
        scheduler.TrySchedule(queue, ReservedDelivery(queue, rig.Pool), TimeSpan.FromSeconds(30)).Should().BeTrue();
        scheduler.AvailablePendingCapacity.Should().Be(0);

        scheduler.Dispose();

        scheduler.AvailablePendingCapacity.Should().Be(2);
        scheduler.WaitForPendingCapacityAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        scheduler.WaitForPendingCapacityAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        rig.Observer.Returned.Should().Be(2);
        rig.Observer.Outstanding.Should().Be(0);
        rig.Observer.Violations.Should().BeEmpty();
        scheduler.PermitInvariantViolationCount.Should().Be(0);
    }

    [Fact]
    public void Constructor_Unbounded_WaitCompletesSynchronously()
    {
        var rig = new Rig(maxPending: 0);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;

        scheduler.WaitForPendingCapacityAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();

        scheduler.AvailablePendingCapacity.Should().Be(-1);
        scheduler.ReleasePendingCapacity(); // no-op when unbounded
        scheduler.PermitInvariantViolationCount.Should().Be(0);
    }

    [Fact]
    public void Constructor_NegativeMaxPending_Throws()
    {
        var rig = new Rig();

        FluentActions.Invoking(() => new InMemoryDeferScheduler(rig.Clock, rig.Pool, rig.Diagnostics, maxPending: -1))
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void TimeProvider_ReturnsTheClockTheTimersAreArmedWith()
    {
        var rig = new Rig();
        using InMemoryDeferScheduler scheduler = rig.Scheduler;

        scheduler.TimeProvider.Should().BeSameAs(rig.Clock);
    }

    [Theory]
    [InlineData("timer")]
    [InlineData("write-failure")]
    [InlineData("dispose-sweep")]
    [InlineData("closed-after-dispose")]
    [InlineData("release-without-schedule")]
    [InlineData("createtimer-fails")]
    [InlineData("change-fails")]
    [InlineData("change-throws-argument-out-of-range")]
    public async Task EveryRetirePath_LeavesExactlyMaxPermits(string path)
    {
        TimeProvider? schedulerTime = path switch
        {
            "createtimer-fails" => new ThrowingCreateTimerTimeProvider(),
            "change-fails" => new ArmFailureTimeProvider(() => new InvalidOperationException("Simulated timer arming failure.")),
            "change-throws-argument-out-of-range" =>
                new ArmFailureTimeProvider(() => new ArgumentOutOfRangeException(null, "Simulated range failure.")),
            _ => null,
        };
        var rig = new Rig(schedulerTime, maxPending: 2);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue(capacity: path == "write-failure" ? 1 : 4);

        // Precondition (the caller of TrySchedule holds a permit): acquire it first on every path.
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        scheduler.AvailablePendingCapacity.Should().Be(1);
        InMemoryDelivery delivery = ReservedDelivery(queue, rig.Pool);

        switch (path)
        {
            case "timer":
                scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1)).Should().BeTrue();
                rig.Clock.Advance(TimeSpan.FromSeconds(1));
                break;

            case "write-failure":
                // Saturate the one-slot channel with an unreserved write so the timer's write is rejected.
                queue.WriteReserved(new InMemoryDelivery(System.Buffers.ArrayPool<byte>.Shared.Rent(1), 0));
                scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1)).Should().BeTrue();
                rig.Clock.Advance(TimeSpan.FromSeconds(1));
                queue.Occupancy.Should().Be(0);
                break;

            case "dispose-sweep":
                scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(30)).Should().BeTrue();
                scheduler.Dispose();
                break;

            case "closed-after-dispose":
                scheduler.Dispose();
                scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1)).Should().BeFalse();
                queue.ReleaseSlot();
                rig.Pool.Return(delivery.Buffer);
                scheduler.ReleasePendingCapacity();
                break;

            case "release-without-schedule":
                queue.ReleaseSlot();
                rig.Pool.Return(delivery.Buffer);
                scheduler.ReleasePendingCapacity();
                break;

            default:
                Exception? thrown = Record.Exception(() => scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1)));
                thrown.Should().NotBeNull();
                if (path == "change-throws-argument-out-of-range")
                {
                    thrown.Should().BeOfType<ArgumentOutOfRangeException>();
                }

                queue.Occupancy.Should().Be(0); // slot released by the scheduler
                rig.Observer.Returned.Should().Be(1);
                break;
        }

        scheduler.AvailablePendingCapacity.Should().Be(2); // never 1 (leak) and never 3 (double release)
        scheduler.PermitInvariantViolationCount.Should().Be(0);
        rig.Observer.Violations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)] // the Defer instance (unbounded)
    [InlineData(2)] // the redelivery instance
    public async Task TrySchedule_CreateTimerThrows_RollsBackAndWritesDiagnostic(int maxPending)
    {
        var rig = new Rig(new ThrowingCreateTimerTimeProvider(), maxPending);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        InMemoryDelivery delivery = ReservedDelivery(queue, rig.Pool);

        FluentActions.Invoking(() => scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1)))
            .Should().Throw<InvalidOperationException>().WithMessage("Simulated CreateTimer failure.");

        AssertArmingFailureRolledBack(rig, queue, scheduler, maxPending);
    }

    [Fact]
    public async Task TrySchedule_ChangeThrows_RollsBackAndWritesDiagnostic()
    {
        var rig = new Rig(
            new ArmFailureTimeProvider(() => new InvalidOperationException("Simulated timer arming failure.")), maxPending: 2);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        InMemoryDelivery delivery = ReservedDelivery(queue, rig.Pool);

        FluentActions.Invoking(() => scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1)))
            .Should().Throw<InvalidOperationException>().WithMessage("Simulated timer arming failure.");

        AssertArmingFailureRolledBack(rig, queue, scheduler, 2);
    }

    private static void AssertArmingFailureRolledBack(Rig rig, InMemoryQueue queue, InMemoryDeferScheduler scheduler, int maxPending)
    {
        queue.Occupancy.Should().Be(0);
        rig.Observer.Returned.Should().Be(1);
        rig.Observer.Outstanding.Should().Be(0);
        rig.Observer.Violations.Should().BeEmpty();
        scheduler.PendingCount.Should().Be(0);
        if (maxPending > 0)
        {
            scheduler.AvailablePendingCapacity.Should().Be(maxPending);
        }

        IReadOnlyList<LogEntry> entries = rig.Logger.Entries;
        entries.Should().ContainSingle();
        LogEntry entry = entries[0];
        entry.Level.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain("arming the timer failed").And.Contain("orders");
        entry.Message.Should().NotContain("channel rejected the write");
        AssertNoLeak(rig.Logger);
    }

    [Fact]
    public void ReleasePendingCapacity_WithoutHeldPermit_CountsViolationAndDoesNotThrow()
    {
        var rig = new Rig(maxPending: 1);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;

        FluentActions.Invoking(scheduler.ReleasePendingCapacity).Should().NotThrow();

        scheduler.PermitInvariantViolationCount.Should().Be(1);
        scheduler.AvailablePendingCapacity.Should().Be(1);
    }

    [Fact]
    public async Task TrySchedule_UnderAlreadySuppressedFlow_ArmsWithoutThrowing()
    {
        var rig = new Rig(maxPending: 2);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        InMemoryDelivery delivery = ReservedDelivery(queue, rig.Pool);

        bool scheduled;
        using (ExecutionContext.SuppressFlow())
        {
            scheduled = scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1));
        }

        scheduled.Should().BeTrue();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        scheduler.PendingCount.Should().Be(0);
        scheduler.AvailablePendingCapacity.Should().Be(2);
        rig.Logger.Entries.Should().BeEmpty();
        queue.Close(rig.Pool);
        queue.DropRemaining().Should().Be(1); // the delivery really reached the channel
    }

    [Fact]
    public async Task TimerCallback_FailsBeforeWrite_LogsCallbackFailedAndRollsBack()
    {
        var clock = new FakeTimeProvider();
        var rig = new Rig(new DisposeThrowingTimeProvider(clock), maxPending: 2);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        InMemoryDelivery delivery = ReservedDelivery(queue, rig.Pool);
        scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1)).Should().BeTrue();

        FluentActions.Invoking(() => clock.Advance(TimeSpan.FromSeconds(1))).Should().NotThrow();

        LogEntry entry = rig.Logger.Entries.Should().ContainSingle().Which;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain("the redelivery timer callback failed unexpectedly").And.Contain("orders");
        entry.Exception.Should().BeOfType<InvalidOperationException>();
        queue.Occupancy.Should().Be(0);
        rig.Observer.Returned.Should().Be(1);
        rig.Observer.Violations.Should().BeEmpty();
        scheduler.AvailablePendingCapacity.Should().Be(2);
        scheduler.PermitInvariantViolationCount.Should().Be(0);
        AssertNoLeak(rig.Logger);
    }

    [Fact]
    public async Task TimerCallback_WriteAcceptedThenThrows_LogsCallbackFailedWithoutRollback()
    {
        var observer = new CountingBufferPoolObserver();
        var toggling = new ToggleThrowingObserver(observer);
        var rig = new Rig(maxPending: 2, pool: new InMemoryBufferPool(toggling));
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        InMemoryDelivery delivery = ReservedDelivery(queue, rig.Pool);
        scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1)).Should().BeTrue();
        queue.Close(rig.Pool);
        toggling.ThrowOnReturn = true;

        // The closed queue accepts the write and DropLate returns the buffer; the throwing observer makes
        // that surface as an exception AFTER the channel already took the element.
        FluentActions.Invoking(() => rig.Clock.Advance(TimeSpan.FromSeconds(1))).Should().NotThrow();

        LogEntry entry = rig.Logger.Entries.Should().ContainSingle().Which;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain("the redelivery timer callback failed unexpectedly");
        entry.Message.Should().NotContain("channel rejected the write");
        observer.Returned.Should().Be(1); // returned exactly once by the queue's own drop, no second rollback return
        observer.Violations.Should().BeEmpty();
        scheduler.AvailablePendingCapacity.Should().Be(2);
        AssertNoLeak(rig.Logger);
    }

    [Fact]
    public async Task TimerCallback_WhenChannelRejectsWrite_LogsDeferredRedeliveryFailedNotCallbackFailed()
    {
        var rig = new Rig(maxPending: 2);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue(capacity: 1);
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        InMemoryDelivery delivery = ReservedDelivery(queue, rig.Pool);
        queue.WriteReserved(new InMemoryDelivery(System.Buffers.ArrayPool<byte>.Shared.Rent(1), 0));
        scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(1)).Should().BeTrue();

        rig.Clock.Advance(TimeSpan.FromSeconds(1));

        LogEntry entry = rig.Logger.Entries.Should().ContainSingle().Which;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain("the channel rejected the write");
        queue.Occupancy.Should().Be(0);
        rig.Observer.Returned.Should().Be(1);
        scheduler.AvailablePendingCapacity.Should().Be(2);
        AssertNoLeak(rig.Logger);
    }

    [Fact]
    public async Task WaitForPendingCapacityAsync_WhenFull_LogsThrottledCapacityWarning()
    {
        var rig = new Rig(maxPending: 1);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        rig.Logger.Entries.Should().BeEmpty(); // a synchronous acquisition never logs
        InMemoryDelivery delivery = ReservedDelivery(queue, rig.Pool);
        scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(5)).Should().BeTrue();

        Task first = scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        Task second = scheduler.WaitForPendingCapacityAsync(CancellationToken.None);

        first.IsCompleted.Should().BeFalse();
        second.IsCompleted.Should().BeFalse();
        LogEntry warning = rig.Logger.Entries.Should().ContainSingle().Which; // the second is inside the throttle window
        warning.Level.Should().Be(LogLevel.Warning);
        warning["Limit"].Should().Be(1);
        warning["SuppressedCount"].Should().Be(0);

        rig.Clock.Advance(TimeSpan.FromSeconds(61)); // fires the entry (frees a permit for `first`) and leaves the window
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Task third = scheduler.WaitForPendingCapacityAsync(CancellationToken.None);

        third.IsCompleted.Should().BeFalse();
        rig.Logger.Entries.Should().HaveCount(2);
        rig.Logger.Entries[1].Level.Should().Be(LogLevel.Warning);
        rig.Logger.Entries[1]["SuppressedCount"].Should().Be(1);
        AssertNoLeak(rig.Logger);
    }

    [Fact]
    public async Task TrySchedule_ArgumentGuard_TakesNothingAndWritesNoDiagnostic()
    {
        var rig = new Rig(maxPending: 2);
        using InMemoryDeferScheduler scheduler = rig.Scheduler;
        InMemoryQueue queue = Queue();
        await scheduler.WaitForPendingCapacityAsync(CancellationToken.None);
        InMemoryDelivery delivery = ReservedDelivery(queue, rig.Pool);

        FluentActions.Invoking(() => scheduler.TrySchedule(queue, delivery, TimeSpan.FromSeconds(-1)))
            .Should().Throw<ArgumentOutOfRangeException>();

        queue.Occupancy.Should().Be(1); // the caller still owns the slot
        rig.Observer.Returned.Should().Be(0);
        scheduler.PendingCount.Should().Be(0);
        scheduler.AvailablePendingCapacity.Should().Be(1); // the caller still holds the permit
        rig.Logger.Entries.Should().BeEmpty();

        scheduler.ReleasePendingCapacity();
        queue.ReleaseSlot();
        rig.Pool.Return(delivery.Buffer);
        scheduler.AvailablePendingCapacity.Should().Be(2);
    }

    private sealed class ThrowingCreateTimerTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException("Simulated CreateTimer failure.");
    }

    private sealed class ArmFailureTimeProvider(Func<Exception> exceptionFactory) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new ArmFailureTimer(exceptionFactory);

        private sealed class ArmFailureTimer(Func<Exception> exceptionFactory) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw exceptionFactory();

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Wraps a <see cref="FakeTimeProvider"/>; every timer it creates throws from <c>Dispose</c> (after disposing the real one).</summary>
    private sealed class DisposeThrowingTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new DisposeThrowingTimer(inner.CreateTimer(callback, state, dueTime, period));

        private sealed class DisposeThrowingTimer(ITimer real) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => real.Change(dueTime, period);

            public void Dispose()
            {
                real.Dispose();
                throw new InvalidOperationException("Simulated timer dispose failure.");
            }

            public ValueTask DisposeAsync() => real.DisposeAsync();
        }
    }

    /// <summary>Delegates to a <see cref="CountingBufferPoolObserver"/>; throws from <c>OnReturned</c> only while <see cref="ThrowOnReturn"/> is set.</summary>
    private sealed class ToggleThrowingObserver(CountingBufferPoolObserver inner) : IInMemoryBufferPoolObserver
    {
        internal volatile bool ThrowOnReturn;

        public void OnRented(byte[] buffer) => inner.OnRented(buffer);

        public void OnReturned(byte[] buffer)
        {
            inner.OnReturned(buffer);
            if (ThrowOnReturn)
            {
                throw new NotSupportedException("Simulated observer failure on return.");
            }
        }
    }
}
