using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.DelayedRedelivery;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryPolicyTests
{
    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    private static BareWireSerializationException Serialization() => new("bad payload", "application/json");

    private static UnknownPayloadException UnknownPayload() => new("orders", "text/plain");

    private static Exception Wrap(Exception inner, int wrappers)
    {
        Exception current = inner;
        for (int i = 0; i < wrappers; i++)
        {
            current = new InvalidOperationException("wrapper", current);
        }

        return current;
    }

    private static DelayedRedeliveryPolicy TwoLevels(Action<DelayedRedeliveryConfigurator>? customize = null)
    {
        DelayedRedeliveryConfigurator configurator = new();
        configurator.Intervals(OneMinute, FiveMinutes);
        customize?.Invoke(configurator);
        return configurator.Build();
    }

    // ── Filters ────────────────────────────────────────────────────────────────

    [Fact]
    public void ShouldRedeliver_WhenNoFilters_ReturnsTrueForAnyException()
    {
        DelayedRedeliveryPolicy sut = TwoLevels();

        sut.ShouldRedeliver(new InvalidOperationException()).Should().BeTrue();
        sut.ShouldRedeliver(new TimeoutException()).Should().BeTrue();
    }

    [Fact]
    public void ShouldRedeliver_WhenIgnoredAndHandled_IgnoreWins()
    {
        DelayedRedeliveryConfigurator configurator = new();
        configurator
            .Intervals(OneMinute)
            .Handle<InvalidOperationException>()
            .Ignore<InvalidOperationException>();
        DelayedRedeliveryPolicy sut = configurator.Build();

        sut.ShouldRedeliver(new InvalidOperationException()).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenExceptionMatchesHandle_ReturnsTrue()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<TimeoutException>());

        sut.ShouldRedeliver(new TimeoutException()).Should().BeTrue();
    }

    [Fact]
    public void ShouldRedeliver_WhenExceptionIsDerivedFromHandledType_ReturnsTrue()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<ArgumentException>());

        sut.ShouldRedeliver(new ArgumentNullException("x")).Should().BeTrue();
    }

    [Fact]
    public void ShouldRedeliver_WhenExceptionIsNotHandled_ReturnsFalse()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<TimeoutException>());

        sut.ShouldRedeliver(new InvalidOperationException()).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenExceptionIsDerivedFromIgnoredType_ReturnsFalse()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Ignore<ArgumentException>());

        sut.ShouldRedeliver(new ArgumentNullException("x")).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenExceptionIsNull_ThrowsArgumentNullException()
    {
        DelayedRedeliveryPolicy sut = TwoLevels();

        Action act = () => sut.ShouldRedeliver(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void ShouldRedeliver_WhenIgnoredTypeIsOnlyAnInnerException_ReturnsTrue()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Ignore<ArgumentException>());

        sut.ShouldRedeliver(new InvalidOperationException("outer", new ArgumentException("inner")))
            .Should().BeTrue();
    }

    [Fact]
    public void ShouldRedeliver_WhenHandledTypeIsOnlyAnInnerException_ReturnsFalse()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<ArgumentException>());

        sut.ShouldRedeliver(new InvalidOperationException("outer", new ArgumentException("inner")))
            .Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenOperationCanceledAndNoFilters_ReturnsTrue()
    {
        DelayedRedeliveryPolicy sut = TwoLevels();

        sut.ShouldRedeliver(new OperationCanceledException()).Should().BeTrue();
    }

    [Fact]
    public void ShouldRedeliver_WhenOperationCanceledIsIgnored_ReturnsFalse()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Ignore<OperationCanceledException>());

        sut.ShouldRedeliver(new OperationCanceledException()).Should().BeFalse();
        sut.ShouldRedeliver(new TaskCanceledException()).Should().BeFalse();
    }

    // ── Built-in exclusions ────────────────────────────────────────────────────

    [Fact]
    public void ShouldRedeliver_WhenSerializationExceptionAndNoFilters_ReturnsFalse()
    {
        TwoLevels().ShouldRedeliver(Serialization()).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenUnknownPayloadExceptionAndNoFilters_ReturnsFalse()
    {
        TwoLevels().ShouldRedeliver(UnknownPayload()).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenSerializationExceptionIsExplicitlyHandled_ReturnsFalse()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<BareWireSerializationException>());

        sut.ShouldRedeliver(Serialization()).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenUnknownPayloadExceptionIsExplicitlyHandled_ReturnsFalse()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<UnknownPayloadException>());

        sut.ShouldRedeliver(UnknownPayload()).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenSerializationExceptionIsWrappedInInnerException_ReturnsFalse()
    {
        TwoLevels().ShouldRedeliver(new InvalidOperationException("wrapped", Serialization())).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenUnknownPayloadExceptionIsInsideAggregateException_ReturnsFalse()
    {
        AggregateException aggregate = new(new TimeoutException(), UnknownPayload());

        TwoLevels().ShouldRedeliver(aggregate).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenAggregateIsNestedInsideAnInnerExceptionChain_ReturnsFalse()
    {
        Exception thrown = new InvalidOperationException(
            "outer",
            new AggregateException(new TimeoutException(), new AggregateException(Serialization())));

        TwoLevels().ShouldRedeliver(thrown).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenWrappedSerializationExceptionAndHandleException_ReturnsFalse()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<Exception>());

        sut.ShouldRedeliver(new InvalidOperationException("wrapped", Serialization())).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenExcludedTypeIsExactlyAtUnwrapLimit_ReturnsFalse()
    {
        TwoLevels().ShouldRedeliver(Wrap(Serialization(), 8)).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenExcludedTypeIsDeeperThanUnwrapLimit_ReturnsTrue()
    {
        TwoLevels().ShouldRedeliver(Wrap(Serialization(), 9)).Should().BeTrue();
    }

    [Fact]
    public void ShouldRedeliver_WhenExcludedTypeIsBeyondNodeBudget_ReturnsTrue()
    {
        List<Exception> entries = [];
        for (int i = 0; i < 40; i++)
        {
            entries.Add(new TimeoutException());
        }

        entries.Add(UnknownPayload());

        TwoLevels().ShouldRedeliver(new AggregateException(entries)).Should().BeTrue();
    }

    [Fact]
    public void ShouldRedeliver_WhenExcludedTypeIsSecondElementBehindNestedAggregates_ReturnsFalse()
    {
        AggregateException aggregate = new(
            new AggregateException(new AggregateException(new TimeoutException())),
            UnknownPayload());

        TwoLevels().ShouldRedeliver(aggregate).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenExcludedTypeFollowsSixNestedAggregates_ReturnsFalse()
    {
        // The correct walk (InnerExceptions only) visits 1 + 6 + 6 + 1 + 1 = 15 nodes. A walk that also
        // follows AggregateException.InnerException would visit the first child of every aggregate twice
        // (2^6 = 64 visits down the chain) and exhaust the 32-node budget before reaching the excluded type.
        Exception chain = new TimeoutException();
        for (int i = 0; i < 6; i++)
        {
            chain = new AggregateException(chain, new TimeoutException());
        }

        AggregateException root = new(chain, UnknownPayload());

        TwoLevels().ShouldRedeliver(root).Should().BeFalse();
    }

    [Fact]
    public void ShouldRedeliver_WhenAggregateHasNoExcludedType_ReturnsTrue()
    {
        AggregateException aggregate = new(new TimeoutException(), new InvalidOperationException());

        TwoLevels().ShouldRedeliver(aggregate).Should().BeTrue();
    }

    // ── Level selection ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0, true, 1, 1)]
    [InlineData(1, true, 2, 5)]
    [InlineData(2, false, 0, 0)] // levels exhausted -> dead-letter
    [InlineData(99, false, 0, 0)] // above the level count -> clamped to the last level -> dead-letter
    [InlineData(-5, true, 1, 1)] // negative -> treated as 0
    [InlineData(int.MinValue, true, 1, 1)]
    [InlineData(int.MaxValue, false, 0, 0)]
    public void TryGetNextLevel_WithCount_SelectsNextLevelOrDeadLetter(
        int count, bool expected, int level, int delayMinutes)
    {
        DelayedRedeliveryPolicy sut = TwoLevels();

        bool result = sut.TryGetNextLevel(count, out int nextLevel, out TimeSpan delay);

        result.Should().Be(expected);
        nextLevel.Should().Be(level);
        delay.Should().Be(TimeSpan.FromMinutes(delayMinutes));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public void TryGetNextLevel_WhenPolicyHasZeroLevels_ReturnsFalseWithoutThrowing(int count)
    {
        DelayedRedeliveryPolicy sut = new DelayedRedeliveryConfigurator().Build();

        bool result = sut.TryGetNextLevel(count, out int nextLevel, out TimeSpan delay);

        result.Should().BeFalse();
        nextLevel.Should().Be(0);
        delay.Should().Be(default);
    }

    [Fact]
    public void LevelCount_WhenNoIntervalsConfigured_IsZero()
    {
        new DelayedRedeliveryConfigurator().Build().LevelCount.Should().Be(0);
    }

    [Fact]
    public void LevelCount_WithIntervals_EqualsIntervalCount()
    {
        TwoLevels().LevelCount.Should().Be(2);
    }

    // ── ReadCount ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("3", 2)]
    [InlineData("99999999999", 2)]
    [InlineData("abc", 0)]
    [InlineData("-1", 0)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    [InlineData("2\0", 0)]
    [InlineData("٢", 0)]
    public void ReadCount_WithHeaderValue_ClampsToLevelCountAndNeverThrows(string? raw, int expected)
    {
        DelayedRedeliveryPolicy sut = TwoLevels();

        sut.ReadCount(raw).Should().Be(expected);
        sut.ReadCount((raw ?? string.Empty).AsSpan()).Should().Be(expected);
    }

    // ── Immutability and views ─────────────────────────────────────────────────

    [Fact]
    public void Build_AfterConfiguratorMutation_PolicyIsUnchanged()
    {
        TimeSpan[] source = [OneMinute, FiveMinutes];
        DelayedRedeliveryConfigurator configurator = new();
        configurator.Intervals(source).Handle<TimeoutException>();
        DelayedRedeliveryPolicy sut = configurator.Build();

        source[0] = TimeSpan.FromHours(9);
        configurator.Intervals(TimeSpan.FromSeconds(1)).Handle<ArgumentException>().Ignore<TimeoutException>();

        sut.LevelCount.Should().Be(2);
        sut.Intervals.Should().Equal(OneMinute, FiveMinutes);
        sut.HandledExceptions.Should().Equal(typeof(TimeoutException));
        sut.IgnoredExceptions.Should().BeEmpty();
        sut.ShouldRedeliver(new TimeoutException()).Should().BeTrue();
    }

    [Fact]
    public void Constructor_AfterSourceListsMutation_PolicyIsUnchanged()
    {
        List<TimeSpan> intervals = [OneMinute];
        List<Type> handled = [typeof(TimeoutException)];
        List<Type> ignored = [typeof(ArgumentException)];
        DelayedRedeliveryPolicy sut = new(intervals, handled, ignored, fullRetryEachCycle: false);

        intervals.Add(FiveMinutes);
        handled.Clear();
        ignored.Add(typeof(TimeoutException));

        sut.LevelCount.Should().Be(1);
        sut.HandledExceptions.Should().Equal(typeof(TimeoutException));
        sut.IgnoredExceptions.Should().Equal(typeof(ArgumentException));
        sut.ShouldRedeliver(new TimeoutException()).Should().BeTrue();
    }

    [Fact]
    public void Constructor_WhenAnyListIsNull_ThrowsArgumentNullException()
    {
        Action nullIntervals = () => _ = new DelayedRedeliveryPolicy(null!, [], [], false);
        Action nullHandled = () => _ = new DelayedRedeliveryPolicy([], null!, [], false);
        Action nullIgnored = () => _ = new DelayedRedeliveryPolicy([], [], null!, false);

        nullIntervals.Should().Throw<ArgumentNullException>();
        nullHandled.Should().Throw<ArgumentNullException>();
        nullIgnored.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Views_WhenReadTwice_ReturnTheSameInstances()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<TimeoutException>().Ignore<ArgumentException>());

        sut.Intervals.Should().BeSameAs(sut.Intervals);
        sut.HandledExceptions.Should().BeSameAs(sut.HandledExceptions);
        sut.IgnoredExceptions.Should().BeSameAs(sut.IgnoredExceptions);
    }

    [Fact]
    public void Views_AreReadOnlyWrappersAndNotTheSourceArrays()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<TimeoutException>().Ignore<ArgumentException>());

        (sut.Intervals is TimeSpan[]).Should().BeFalse();
        (sut.HandledExceptions is Type[]).Should().BeFalse();
        (sut.IgnoredExceptions is Type[]).Should().BeFalse();

        ((IList<TimeSpan>)sut.Intervals).IsReadOnly.Should().BeTrue();
        ((IList<Type>)sut.HandledExceptions).IsReadOnly.Should().BeTrue();
        ((IList<Type>)sut.IgnoredExceptions).IsReadOnly.Should().BeTrue();
    }

    [Fact]
    public void Views_WhenWrittenThroughIList_ThrowNotSupportedException()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(c => c.Handle<TimeoutException>().Ignore<ArgumentException>());

        Action writeIntervals = () => ((IList<TimeSpan>)sut.Intervals)[0] = TimeSpan.Zero;
        Action writeHandled = () => ((IList<Type>)sut.HandledExceptions)[0] = typeof(Exception);
        Action writeIgnored = () => ((IList<Type>)sut.IgnoredExceptions)[0] = typeof(Exception);

        writeIntervals.Should().Throw<NotSupportedException>();
        writeHandled.Should().Throw<NotSupportedException>();
        writeIgnored.Should().Throw<NotSupportedException>();
        sut.Intervals[0].Should().Be(OneMinute);
    }

    [Fact]
    public void FullRetryEachCycle_ReflectsConfiguration()
    {
        TwoLevels().FullRetryEachCycle.Should().BeFalse();
        TwoLevels(c => c.FullRetryEachCycle()).FullRetryEachCycle.Should().BeTrue();
    }

    // ── Allocation ─────────────────────────────────────────────────────────────

    [Fact]
    public void HotPath_WithPlainAndWrappedExceptions_DoesNotAllocateOwnMemory()
    {
        DelayedRedeliveryPolicy sut = TwoLevels(
            c => c.Handle<InvalidOperationException>().Ignore<ArgumentException>());

        // Pre-built instances, reused in warm-up and in the measured loop (the runtime builds the
        // read-only collection view of an AggregateException once per object, in the warm-up).
        Exception[] exceptions =
        [
            new InvalidOperationException("plain"),
            new ArgumentException("ignored"),
            new TimeoutException("not handled"),
            new InvalidOperationException("wrapped", new ArgumentException("inner")),
            new InvalidOperationException("wrapped", Serialization()),
            new AggregateException(new TimeoutException(), UnknownPayload()),
            new AggregateException(new InvalidOperationException(), new TimeoutException()),
        ];

        long sink = 0;
        for (int i = 0; i < 100; i++)
        {
            sink += Step(sut, exceptions[i % exceptions.Length], i);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            sink += Step(sut, exceptions[i % exceptions.Length], i);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.Should().Be(0);
        sink.Should().BeGreaterThan(0);
    }

    private static long Step(DelayedRedeliveryPolicy sut, Exception exception, int i)
    {
        long result = sut.ShouldRedeliver(exception) ? 1 : 0;
        result += sut.ReadCount("1".AsSpan());
        result += sut.TryGetNextLevel(i % 3, out int nextLevel, out TimeSpan delay) ? nextLevel + (long)delay.TotalSeconds : 0;
        return result;
    }
}
