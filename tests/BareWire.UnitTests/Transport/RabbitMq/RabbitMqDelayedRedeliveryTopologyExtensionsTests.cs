using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Topology;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Topology;
using NSubstitute;

namespace BareWire.UnitTests.Transport.RabbitMq;

public sealed class RabbitMqDelayedRedeliveryTopologyExtensionsTests
{
    private static readonly TimeSpan[] Schedule =
        [TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(4)];

    [Fact]
    public void DeclareDelayedRedelivery_WithIntervals_DeclaresOneLevelQueuePerIntervalInOrder()
    {
        var sut = new RabbitMqTopologyConfigurator();
        sut.DeclareDelayedRedelivery("orders", Schedule);
        sut.Build().Queues.Select(q => q.Name).Should().Equal(
            "orders.delayed-redelivery.10m", "orders.delayed-redelivery.30m",
            "orders.delayed-redelivery.1h", "orders.delayed-redelivery.4h");
    }

    [Theory]
    [InlineData(0, 600_000L)]
    [InlineData(1, 1_800_000L)]
    [InlineData(2, 3_600_000L)]
    [InlineData(3, 14_400_000L)]
    public void DeclareDelayedRedelivery_EachLevelQueue_HasTtlDeadLetterCascadeArguments(int level, long ttlMs)
    {
        var sut = new RabbitMqTopologyConfigurator();
        sut.DeclareDelayedRedelivery("orders", Schedule);
        QueueDeclaration queue = sut.Build().Queues[level];

        queue.Durable.Should().BeTrue();
        queue.AutoDelete.Should().BeFalse();
        queue.Exclusive.Should().BeFalse();
        queue.Arguments.Should().BeEquivalentTo(new Dictionary<string, object>
        {
            ["x-queue-type"] = "quorum",
            ["x-message-ttl"] = ttlMs,
            ["x-dead-letter-exchange"] = "",
            ["x-dead-letter-routing-key"] = "orders",
            ["x-dead-letter-strategy"] = "at-least-once",
            ["x-overflow"] = "reject-publish",
        });
        queue.Arguments!["x-message-ttl"].Should().BeOfType<long>();
    }

    [Fact]
    public void DeclareDelayedRedelivery_WithMaxLengthAndMaxLengthBytes_SetsLimitsOnEveryLevelQueue()
    {
        var sut = new RabbitMqTopologyConfigurator();
        sut.DeclareDelayedRedelivery("orders", d => d.Intervals(Schedule).MaxLength(1_000_000).MaxLengthBytes(512_000_000));
        sut.Build().Queues.Should().HaveCount(4).And.OnlyContain(q =>
            (long)q.Arguments!["x-max-length"] == 1_000_000L &&
            (long)q.Arguments!["x-max-length-bytes"] == 512_000_000L);
    }

    [Fact]
    public void DeclareDelayedRedelivery_WithoutLimits_OmitsMaxLengthArguments()
    {
        var sut = new RabbitMqTopologyConfigurator();
        sut.DeclareDelayedRedelivery("orders", Schedule);
        sut.Build().Queues.Should().OnlyContain(q =>
            !q.Arguments!.ContainsKey("x-max-length") && !q.Arguments!.ContainsKey("x-max-length-bytes"));
    }

    [Fact]
    public void DeclareDelayedRedelivery_LevelQueueNameOver255Utf8Bytes_ThrowsConfigurationException()
    {
        // 120 two-byte characters: 143 characters in the level-queue name, but 240 + 23 = 263 UTF-8 bytes
        var sut = new RabbitMqTopologyConfigurator();
        string queue = new('\u0105', 120);
        Action act = () => sut.DeclareDelayedRedelivery(queue, TimeSpan.FromMinutes(10));
        act.Should().Throw<BareWireConfigurationException>();
        sut.Build().Queues.Should().BeEmpty();
    }

    [Fact]
    public void DeclareDelayedRedelivery_EndpointQueueWithLoneSurrogate_ThrowsConfigurationException()
    {
        // A lone high surrogate is not valid UTF-8; a lax encoder would silently count it as a 3-byte
        // replacement character instead of rejecting the name.
        var sut = new RabbitMqTopologyConfigurator();
        Action act = () => sut.DeclareDelayedRedelivery("orders\uD800", TimeSpan.FromMinutes(10));
        act.Should().Throw<BareWireConfigurationException>();
        sut.Build().Queues.Should().BeEmpty();
        sut.DelayedRedeliveryDeclarations.Should().BeEmpty();
    }

    [Fact]
    public void DeclareDelayedRedelivery_LevelQueueNameExactly255Bytes_IsDeclared()
    {
        var sut = new RabbitMqTopologyConfigurator();
        string queue = new('q', 255 - Encoding.UTF8.GetByteCount(".delayed-redelivery.10m"));
        sut.DeclareDelayedRedelivery(queue, TimeSpan.FromMinutes(10));
        Encoding.UTF8.GetByteCount(sut.Build().Queues.Single().Name).Should().Be(255);
    }

    public static TheoryData<TimeSpan[]> InvalidSchedules => new()
    {
        Array.Empty<TimeSpan>(),
        new[] { TimeSpan.Zero },
        new[] { TimeSpan.FromSeconds(-5) },
        new[] { TimeSpan.FromMilliseconds(1500) },
        new[] { TimeSpan.FromSeconds(4_294_968) },   // whole seconds, 4 294 968 000 ms > 2^32 - 1 ms
        Enumerable.Range(1, 21).Select(i => TimeSpan.FromMinutes(i)).ToArray(),   // 21 levels > 20
        new[] { TimeSpan.FromSeconds(90), TimeSpan.FromMinutes(1.5) },
    };

    [Theory]
    [MemberData(nameof(InvalidSchedules))]
    public void DeclareDelayedRedelivery_InvalidSchedule_ThrowsAndDeclaresNothing(TimeSpan[] intervals)
    {
        var sut = new RabbitMqTopologyConfigurator();
        Action act = () => sut.DeclareDelayedRedelivery("orders", intervals);
        act.Should().Throw<BareWireConfigurationException>();
        sut.Build().Queues.Should().BeEmpty();
        sut.DelayedRedeliveryDeclarations.Should().BeEmpty();
    }

    [Fact]
    public void DeclareDelayedRedelivery_ForeignTopologyConfigurator_ThrowsConfigurationException()
    {
        ITopologyConfigurator foreign = Substitute.For<ITopologyConfigurator>();
        Action act = () => foreign.DeclareDelayedRedelivery("orders", Schedule);
        act.Should().Throw<BareWireConfigurationException>();
        foreign.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void DeclareDelayedRedelivery_LevelQueueNameAlreadyDeclaredByDeclareQueue_ThrowsAndDeclaresNothingNew()
    {
        var sut = new RabbitMqTopologyConfigurator();
        sut.DeclareQueue("orders.delayed-redelivery.30m");
        Action act = () => sut.DeclareDelayedRedelivery("orders", Schedule);
        act.Should().Throw<BareWireConfigurationException>();
        sut.Build().Queues.Should().ContainSingle();
        sut.DelayedRedeliveryDeclarations.Should().BeEmpty();
    }

    [Fact]
    public void DeclareDelayedRedelivery_SameEndpointTwice_ThrowsAndKeepsFirstDeclaration()
    {
        var sut = new RabbitMqTopologyConfigurator();
        sut.DeclareDelayedRedelivery("orders", Schedule);
        Action act = () => sut.DeclareDelayedRedelivery("orders", TimeSpan.FromMinutes(5));
        act.Should().Throw<BareWireConfigurationException>();
        sut.Build().Queues.Should().HaveCount(4);
    }

    [Fact]
    public void DeclareDelayedRedelivery_Default_RecordsTtlDeadLetterCascadeDeclaration()
    {
        var sut = new RabbitMqTopologyConfigurator();
        sut.DeclareDelayedRedelivery("orders", Schedule);
        var declaration = sut.DelayedRedeliveryDeclarations.Should().ContainSingle().Subject;
        declaration.EndpointQueue.Should().Be("orders");
        declaration.Strategy.Should().Be(RabbitMqDelayedRedeliveryStrategy.TtlDeadLetterCascade);
        declaration.Intervals.Should().Equal(Schedule);
        declaration.LevelQueueNames.Should().Equal(sut.Build().Queues.Select(q => q.Name));
    }

#pragma warning disable BWEXP0043
    [Fact]
    public void DeclareDelayedRedelivery_NativeDeliveryTime_DeclaresNoLevelQueuesButRecordsDeclaration()
    {
        var sut = new RabbitMqTopologyConfigurator();
        sut.DeclareDelayedRedelivery("orders", RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime, Schedule);
        sut.Build().Queues.Should().BeEmpty();
        sut.DelayedRedeliveryDeclarations.Should().ContainSingle()
            .Which.Strategy.Should().Be(RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime);
    }

    [Fact]
    public void DeclareDelayedRedelivery_NativeDeliveryTimeWithMaxLength_ThrowsConfigurationException()
    {
        var sut = new RabbitMqTopologyConfigurator();
        Action act = () => sut.DeclareDelayedRedelivery("orders", d => d
            .Intervals(Schedule).Strategy(RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime).MaxLength(10));
        act.Should().Throw<BareWireConfigurationException>();
        sut.DelayedRedeliveryDeclarations.Should().BeEmpty();
    }
#pragma warning restore BWEXP0043

    [Fact]
    public void DeclareDelayedRedelivery_UndefinedStrategy_ThrowsArgumentOutOfRange()
    {
        var sut = new RabbitMqTopologyConfigurator();
        Action act = () => sut.DeclareDelayedRedelivery("orders", (RabbitMqDelayedRedeliveryStrategy)42, Schedule);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void DelayedRedeliveryTopologyConfigurator_NonPositiveLimits_ThrowArgumentOutOfRange(long value)
    {
        var sut = new RabbitMqTopologyConfigurator();
        Action maxLength = () => sut.DeclareDelayedRedelivery("orders", d => d.Intervals(Schedule).MaxLength(value));
        Action maxBytes = () => sut.DeclareDelayedRedelivery("orders", d => d.Intervals(Schedule).MaxLengthBytes(value));
        maxLength.Should().Throw<ArgumentOutOfRangeException>();
        maxBytes.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("orders.delayed-redelivery.10m")]
    [InlineData("a.delayed-redelivery.")]
    public void DeclareDelayedRedelivery_EndpointQueueContainsLevelInfix_ThrowsConfigurationException(string queue)
    {
        var sut = new RabbitMqTopologyConfigurator();
        Action act = () => sut.DeclareDelayedRedelivery(queue, Schedule);
        act.Should().Throw<BareWireConfigurationException>();
        sut.Build().Queues.Should().BeEmpty();
    }

    [Fact]
    public void DeclareDelayedRedelivery_WhitespaceEndpointQueue_ThrowsArgumentException()
    {
        var sut = new RabbitMqTopologyConfigurator();
        Action act = () => sut.DeclareDelayedRedelivery("   ", Schedule);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DeclareDelayedRedelivery_CallerMutatesIntervalArrayAfterCall_DeclarationUnchanged()
    {
        var sut = new RabbitMqTopologyConfigurator();
        TimeSpan[] intervals = [TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];
        sut.DeclareDelayedRedelivery("orders", intervals);
        intervals[0] = TimeSpan.FromHours(8);
        sut.DelayedRedeliveryDeclarations.Single().Intervals
            .Should().Equal(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void NativeDeliveryTime_ExperimentalAttribute_HasDiagnosticIdAndUrlFormat()
    {
        var attribute = typeof(RabbitMqDelayedRedeliveryStrategy)
            .GetField("NativeDeliveryTime")!
            .GetCustomAttribute<ExperimentalAttribute>();
        attribute.Should().NotBeNull();
        attribute!.DiagnosticId.Should().Be("BWEXP0043");
        attribute.UrlFormat.Should().Be(ExperimentalDiagnostics.UrlFormat);
    }

    [Fact]
    public void DeclareDelayedRedelivery_NullOrEmptyArguments_Throw()
    {
        var sut = new RabbitMqTopologyConfigurator();
        ((Action)(() => sut.DeclareDelayedRedelivery(null!, Schedule))).Should().Throw<ArgumentNullException>();
        ((Action)(() => sut.DeclareDelayedRedelivery("", Schedule))).Should().Throw<ArgumentException>();
        ((Action)(() => sut.DeclareDelayedRedelivery("orders", (TimeSpan[])null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => sut.DeclareDelayedRedelivery("orders", d => d.Intervals(null!)))).Should().Throw<ArgumentNullException>();
        ((Action)(() => sut.DeclareDelayedRedelivery("orders", (Action<IDelayedRedeliveryTopologyConfigurator>)null!)))
            .Should().Throw<ArgumentNullException>();
        ((Action)(() => ((ITopologyConfigurator)null!).DeclareDelayedRedelivery("orders", Schedule)))
            .Should().Throw<ArgumentNullException>();
    }
}
