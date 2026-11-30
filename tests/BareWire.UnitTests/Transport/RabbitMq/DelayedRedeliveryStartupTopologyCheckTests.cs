using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Topology;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// The pure startup check: from the context the bus passes and the declarations of the configuration it decides what
/// must fail the start, what only warrants a warning, and which level queues the transport still has to look for on
/// the broker. It performs no I/O.
/// </summary>
public sealed class DelayedRedeliveryStartupTopologyCheckTests
{
    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    private const string FirstLevelQueue = "orders.delayed-redelivery.1m";
    private const string SecondLevelQueue = "orders.delayed-redelivery.5m";

    private sealed record Setup(TopologyDeclaration Topology, IReadOnlyList<DelayedRedeliveryDeclaration> Declarations);

    private static Setup Configure(Action<RabbitMqTopologyConfigurator> configure)
    {
        var topology = new RabbitMqTopologyConfigurator();
        configure(topology);
        return new Setup(topology.Build(), topology.DelayedRedeliveryDeclarations.ToArray());
    }

    private static TransportStartContext Context(
        TopologyDeclaration? topology,
        IReadOnlyList<TimeSpan>? schedule,
        params string[] endpoints) =>
        new(
            endpoints,
            topology,
            endpoints.Distinct().ToDictionary(
                static e => e, _ => schedule ?? [OneMinute], StringComparer.Ordinal)
                as IReadOnlyDictionary<string, IReadOnlyList<TimeSpan>>);

    private static Dictionary<string, object> Arguments(params (string Key, object Value)[] pairs) =>
        pairs.ToDictionary(static p => p.Key, static p => p.Value);

    private static Setup CascadeWithSourceQueue(
        IReadOnlyDictionary<string, object>? sourceArguments, long? maxLength = 1000) =>
        Configure(t =>
        {
            t.DeclareQueue("orders", durable: true, autoDelete: false, arguments: sourceArguments);
            DeclareCascade(t, maxLength);
        });

    private static void DeclareCascade(RabbitMqTopologyConfigurator topology, long? maxLength = 1000) =>
        topology.DeclareDelayedRedelivery("orders", c =>
        {
            c.Intervals(OneMinute);
            if (maxLength is { } limit)
            {
                c.MaxLength(limit);
            }
        });

    private static Setup Native(IReadOnlyDictionary<string, object>? sourceArguments, bool declareSource = true) =>
        Configure(t =>
        {
            if (declareSource)
            {
                t.DeclareQueue("orders", durable: true, autoDelete: false, arguments: sourceArguments);
            }

#pragma warning disable BWEXP0043
            t.DeclareDelayedRedelivery("orders", RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime, OneMinute);
#pragma warning restore BWEXP0043
        });

    private static DelayedRedeliveryStartupPlan Evaluate(Setup setup, params string[] endpoints) =>
        DelayedRedeliveryStartupTopologyCheck.Evaluate(
            Context(setup.Topology, [OneMinute], endpoints), setup.Declarations);

    // ── Errors ──────────────────────────────────────────────────────────────

    [Fact]
    public void Evaluate_WhenEndpointHasNoDeclaration_ThrowsConfigurationException()
    {
        Setup setup = Configure(_ => { });

        Action act = () => Evaluate(setup, "orders");

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("orders.DelayedRedelivery");
        ex.OptionValue.Should().Be("orders");
    }

    [Fact]
    public void Evaluate_WhenScheduleDiffersFromDeclaredIntervals_Throws()
    {
        Setup setup = Configure(t => t.DeclareDelayedRedelivery("orders", OneMinute, FiveMinutes));
        TransportStartContext context = Context(setup.Topology, [FiveMinutes, OneMinute], "orders");

        Action act = () => DelayedRedeliveryStartupTopologyCheck.Evaluate(context, setup.Declarations);

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("orders.DelayedRedelivery.Intervals.Declaration");
        ex.OptionValue.Should().Be("00:05:00,00:01:00");
        ex.ExpectedValue.Should().Contain("00:01:00,00:05:00");
    }

    [Fact]
    public void Evaluate_WhenScheduleHasDifferentLength_Throws()
    {
        Setup setup = Configure(t => t.DeclareDelayedRedelivery("orders", OneMinute, FiveMinutes));
        TransportStartContext context = Context(setup.Topology, [OneMinute], "orders");

        Action act = () => DelayedRedeliveryStartupTopologyCheck.Evaluate(context, setup.Declarations);

        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be("orders.DelayedRedelivery.Intervals.Declaration");
    }

    [Fact]
    public void Evaluate_WhenScheduleUnknownForEndpoint_ThrowsWithNullValue()
    {
        Setup setup = Configure(t => t.DeclareDelayedRedelivery("orders", OneMinute));
        var context = new TransportStartContext(
            ["orders"], setup.Topology, new Dictionary<string, IReadOnlyList<TimeSpan>>());

        Action act = () => DelayedRedeliveryStartupTopologyCheck.Evaluate(context, setup.Declarations);

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("orders.DelayedRedelivery.Intervals.Declaration");
        ex.OptionValue.Should().BeNull();
    }

    [Fact]
    public void Evaluate_WhenSourceQueueDropHead_Throws()
    {
        Setup setup = CascadeWithSourceQueue(Arguments(("x-overflow", "drop-head")));

        Action act = () => Evaluate(setup, "orders");

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("orders.x-overflow");
        ex.OptionValue.Should().Be("drop-head");
    }

    [Theory]
    [InlineData("x-max-length", 1000L)]
    [InlineData("x-max-length-bytes", 1048576L)]
    public void Evaluate_WhenSourceQueueLengthLimitWithoutOverflow_Throws(string limitKey, long limit)
    {
        Setup setup = CascadeWithSourceQueue(Arguments((limitKey, limit)));

        Action act = () => Evaluate(setup, "orders");

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("orders.x-overflow");
        ex.OptionValue.Should().BeNull();
        ex.Message.Should().Contain("drop-head");
    }

    [Theory]
    [InlineData("reject-publish")]
    [InlineData("reject-publish-dlx")]
    public void Evaluate_WhenSourceQueueLengthLimitWithExplicitOverflow_DoesNotThrow(string overflow)
    {
        Setup setup = CascadeWithSourceQueue(Arguments(("x-max-length", 1000L), ("x-overflow", overflow)));

        Action act = () => Evaluate(setup, "orders");

        act.Should().NotThrow();
    }

    [Fact]
    public void Evaluate_WhenSourceQueueRejectPublish_DoesNotThrow()
    {
        Setup setup = CascadeWithSourceQueue(Arguments(("x-overflow", "reject-publish")));

        Action act = () => Evaluate(setup, "orders");

        act.Should().NotThrow();
    }

    [Fact]
    public void Evaluate_WhenNativeAndDeclaredSourceQueueClassic_Throws()
    {
        Setup setup = Native(sourceArguments: null);

        Action act = () => Evaluate(setup, "orders");

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("orders.x-queue-type");
        ex.OptionValue.Should().Be("classic");
    }

    [Fact]
    public void Evaluate_WhenNativeAndSourceQueueUndeclared_DoesNotThrowAndRequiresBrokerVersion()
    {
        Setup setup = Native(sourceArguments: null, declareSource: false);

        DelayedRedeliveryStartupPlan plan = Evaluate(setup, "orders");

        plan.RequiresNativeDeliveryTimeBroker.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_WhenNativeAndSourceQueueQuorum_DoesNotThrow()
    {
        Setup setup = Native(Arguments(("x-queue-type", "quorum"), ("x-dead-letter-exchange", "dlx")));

        DelayedRedeliveryStartupPlan plan = Evaluate(setup, "orders");

        plan.RequiresNativeDeliveryTimeBroker.Should().BeTrue();
        plan.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_WhenNativeAndSourceQueueStream_Throws()
    {
        Setup setup = Native(Arguments(("x-queue-type", "stream")));

        Action act = () => Evaluate(setup, "orders");

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("orders.x-queue-type");
        ex.OptionValue.Should().Be("stream");
    }

    [Fact]
    public void Evaluate_WhenNativeAndQueueTypeNotString_ThrowsWithTypeName()
    {
        Setup setup = Native(Arguments(("x-queue-type", 42)));

        Action act = () => Evaluate(setup, "orders");

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("orders.x-queue-type");
        ex.OptionValue.Should().Be(typeof(int).FullName);
    }

    [Fact]
    public void Evaluate_WhenCascade_DoesNotRequireNativeBrokerVersion()
    {
        Setup setup = CascadeWithSourceQueue(Arguments(("x-queue-type", "quorum"), ("x-dead-letter-exchange", "dlx")));

        Evaluate(setup, "orders").RequiresNativeDeliveryTimeBroker.Should().BeFalse();
    }

    // ── Name guard on the topology the bus deploys ──────────────────────────

    [Fact]
    public void Evaluate_WhenContextTopologyDeclaresLevelQueueTwice_Throws()
    {
        Setup setup = Configure(t => DeclareCascade(t));
        TopologyDeclaration busTopology = setup.Topology with
        {
            Queues = [.. setup.Topology.Queues, .. setup.Topology.Queues],
        };

        Action act = () => DelayedRedeliveryStartupTopologyCheck.Evaluate(
            Context(busTopology, [OneMinute], "orders"), setup.Declarations);

        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be("ConfigureTopology.DeclareQueue");
    }

    [Fact]
    public void Evaluate_WhenContextTopologyDeclaresLevelQueueOnceWithForeignArguments_Throws()
    {
        Setup setup = Configure(t => DeclareCascade(t));
        var foreign = new QueueDeclaration(
            FirstLevelQueue, Durable: true, Exclusive: false, AutoDelete: false,
            Arguments: Arguments(("x-queue-type", "classic"), ("x-secret-looking-value", "s3cret-argument")));
        var busTopology = new TopologyDeclaration { Queues = [foreign] };

        Action act = () => DelayedRedeliveryStartupTopologyCheck.Evaluate(
            Context(busTopology, [OneMinute], "orders"), setup.Declarations);

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("ConfigureTopology.DeclareQueue");
        ex.OptionValue.Should().Be(FirstLevelQueue);
        ex.Message.Should().NotContain("s3cret-argument");
    }

    [Fact]
    public void Evaluate_WhenContextTopologyDeclaresLevelQueueWithDifferentFlag_Throws()
    {
        Setup setup = Configure(t => DeclareCascade(t));
        QueueDeclaration declared = setup.Topology.Queues.Single();
        var busTopology = new TopologyDeclaration { Queues = [declared with { Durable = false }] };

        Action act = () => DelayedRedeliveryStartupTopologyCheck.Evaluate(
            Context(busTopology, [OneMinute], "orders"), setup.Declarations);

        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be("ConfigureTopology.DeclareQueue");
    }

    [Fact]
    public void Evaluate_WhenContextTopologyLevelQueueUsesIntegerTtlOfSameValue_DoesNotThrow()
    {
        Setup setup = Configure(t => DeclareCascade(t));
        QueueDeclaration declared = setup.Topology.Queues.Single();
        Dictionary<string, object> arguments = new(declared.Arguments!) { ["x-message-ttl"] = 60_000 };
        var busTopology = new TopologyDeclaration { Queues = [declared with { Arguments = arguments }] };

        Action act = () => DelayedRedeliveryStartupTopologyCheck.Evaluate(
            Context(busTopology, [OneMinute], "orders"), setup.Declarations);

        act.Should().NotThrow();
    }

    [Fact]
    public void Evaluate_WhenContextTopologyBindsExchangeToLevelQueue_Throws()
    {
        Setup setup = Configure(t => DeclareCascade(t));
        var busTopology = new TopologyDeclaration
        {
            ExchangeQueueBindings = [new ExchangeQueueBinding("ex", FirstLevelQueue, "#")],
        };

        Action act = () => DelayedRedeliveryStartupTopologyCheck.Evaluate(
            Context(busTopology, [OneMinute], "orders"), setup.Declarations);

        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be("ConfigureTopology.BindExchangeToQueue");
    }

    // ── Warnings ────────────────────────────────────────────────────────────

    [Fact]
    public void Evaluate_WhenSourceQueueClassic_WarnsClassicSourceQueue()
    {
        Setup setup = CascadeWithSourceQueue(sourceArguments: null);

        DelayedRedeliveryStartupPlan plan = Evaluate(setup, "orders");

        plan.Warnings.Should().ContainSingle(w =>
            w.EndpointQueue == "orders" && w.Kind == DelayedRedeliveryStartupWarningKind.ClassicSourceQueue);
    }

    [Fact]
    public void Evaluate_WhenSourceQueueExplicitlyClassic_WarnsClassicSourceQueue()
    {
        Setup setup = CascadeWithSourceQueue(Arguments(("x-queue-type", "classic")));

        Evaluate(setup, "orders").Warnings.Should()
            .Contain(w => w.Kind == DelayedRedeliveryStartupWarningKind.ClassicSourceQueue);
    }

    [Fact]
    public void Evaluate_WhenCascadeAndSourceQueueStream_DoesNotWarnClassic()
    {
        Setup setup = CascadeWithSourceQueue(Arguments(("x-queue-type", "stream")));

        Evaluate(setup, "orders").Warnings.Should()
            .NotContain(w => w.Kind == DelayedRedeliveryStartupWarningKind.ClassicSourceQueue);
    }

    [Fact]
    public void Evaluate_WhenCascadeAndQueueTypeNotString_DoesNotWarnClassic()
    {
        Setup setup = CascadeWithSourceQueue(Arguments(("x-queue-type", 42)));

        Evaluate(setup, "orders").Warnings.Should()
            .NotContain(w => w.Kind == DelayedRedeliveryStartupWarningKind.ClassicSourceQueue);
    }

    [Fact]
    public void Evaluate_WhenSourceQueueUndeclared_DoesNotWarnAboutSourceQueue()
    {
        Setup setup = Configure(t => DeclareCascade(t));

        Evaluate(setup, "orders").Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_WhenQuorumWithoutDeadLetterExchange_Warns()
    {
        Setup setup = CascadeWithSourceQueue(
            Arguments(("x-queue-type", "quorum"), ("x-delivery-limit", 5L)));

        Evaluate(setup, "orders").Warnings.Should().ContainSingle(w =>
            w.Kind == DelayedRedeliveryStartupWarningKind.QuorumSourceQueueWithoutDeadLetterExchange);
    }

    [Fact]
    public void Evaluate_WhenQuorumWithDeadLetterExchange_DoesNotWarnW2()
    {
        Setup setup = CascadeWithSourceQueue(Arguments(("x-queue-type", "quorum"), ("x-dead-letter-exchange", "dlx")));

        Evaluate(setup, "orders").Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_WhenNoLengthLimit_WarnsLevelQueuesWithoutLengthLimit()
    {
        Setup setup = Configure(t => DeclareCascade(t, maxLength: null));

        Evaluate(setup, "orders").Warnings.Should().ContainSingle(w =>
            w.EndpointQueue == "orders" && w.Kind == DelayedRedeliveryStartupWarningKind.LevelQueuesWithoutLengthLimit);
    }

    [Fact]
    public void Evaluate_WhenMaxLengthDeclared_DoesNotWarnAboutLengthLimit()
    {
        Setup setup = Configure(t => DeclareCascade(t, maxLength: 100));

        Evaluate(setup, "orders").Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_WhenMaxLengthBytesDeclared_DoesNotWarnAboutLengthLimit()
    {
        Setup setup = Configure(t => t.DeclareDelayedRedelivery("orders", c => c.Intervals(OneMinute).MaxLengthBytes(1_000_000)));

        Evaluate(setup, "orders").Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_WhenNativeAndNoLengthLimit_DoesNotWarnAboutLengthLimit()
    {
        Setup setup = Native(Arguments(("x-queue-type", "quorum"), ("x-dead-letter-exchange", "dlx")));

        Evaluate(setup, "orders").Warnings.Should().BeEmpty();
    }

    // ── Passive check list ──────────────────────────────────────────────────

    [Fact]
    public void Evaluate_WhenLevelQueuesInBusTopology_SkipsPassiveCheck()
    {
        Setup setup = Configure(t => t.DeclareDelayedRedelivery("orders", c => c.Intervals(OneMinute, FiveMinutes).MaxLength(10)));
        TransportStartContext context = Context(setup.Topology, [OneMinute, FiveMinutes], "orders");

        DelayedRedeliveryStartupPlan plan = DelayedRedeliveryStartupTopologyCheck.Evaluate(context, setup.Declarations);

        plan.QueuesToCheckPassively.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_WhenLevelQueuesNotInBusTopology_ListsThemForPassiveCheck()
    {
        Setup setup = Configure(t => t.DeclareDelayedRedelivery("orders", c => c.Intervals(OneMinute, FiveMinutes).MaxLength(10)));
        TransportStartContext context = Context(topology: null, [OneMinute, FiveMinutes], "orders");

        DelayedRedeliveryStartupPlan plan = DelayedRedeliveryStartupTopologyCheck.Evaluate(context, setup.Declarations);

        plan.QueuesToCheckPassively.Should().Equal(FirstLevelQueue, SecondLevelQueue);
    }

    [Fact]
    public void Evaluate_WhenOnlyOneLevelQueueInBusTopology_ListsTheOtherOne()
    {
        Setup setup = Configure(t => t.DeclareDelayedRedelivery("orders", c => c.Intervals(OneMinute, FiveMinutes).MaxLength(10)));
        var busTopology = new TopologyDeclaration { Queues = [setup.Topology.Queues[0]] };
        TransportStartContext context = Context(busTopology, [OneMinute, FiveMinutes], "orders");

        DelayedRedeliveryStartupPlan plan = DelayedRedeliveryStartupTopologyCheck.Evaluate(context, setup.Declarations);

        plan.QueuesToCheckPassively.Should().Equal(SecondLevelQueue);
    }

    [Fact]
    public void Evaluate_WhenDeclarationBelongsToEndpointThatIsNotStarting_DoesNotListItsLevelQueues()
    {
        Setup setup = Configure(t =>
        {
            t.DeclareDelayedRedelivery("orders", c => c.Intervals(OneMinute).MaxLength(10));
            t.DeclareDelayedRedelivery("billing", c => c.Intervals(OneMinute).MaxLength(10));
        });
        TransportStartContext context = Context(topology: null, [OneMinute], "orders");

        DelayedRedeliveryStartupPlan plan = DelayedRedeliveryStartupTopologyCheck.Evaluate(context, setup.Declarations);

        plan.QueuesToCheckPassively.Should().Equal(FirstLevelQueue);
    }

    [Fact]
    public void Evaluate_WhenEndpointNameRepeats_ListsEachLevelQueueOnce()
    {
        Setup setup = Configure(t => t.DeclareDelayedRedelivery("orders", c => c.Intervals(OneMinute).MaxLength(10)));
        TransportStartContext context = Context(topology: null, [OneMinute], "orders", "orders");

        DelayedRedeliveryStartupPlan plan = DelayedRedeliveryStartupTopologyCheck.Evaluate(context, setup.Declarations);

        plan.QueuesToCheckPassively.Should().Equal(FirstLevelQueue);
    }

    [Fact]
    public void Evaluate_WhenNoEndpointStarts_ReturnsEmptyPlan()
    {
        Setup setup = Configure(_ => { });

        DelayedRedeliveryStartupPlan plan = DelayedRedeliveryStartupTopologyCheck.Evaluate(
            new TransportStartContext([], setup.Topology, new Dictionary<string, IReadOnlyList<TimeSpan>>()),
            setup.Declarations);

        plan.QueuesToCheckPassively.Should().BeEmpty();
        plan.Warnings.Should().BeEmpty();
        plan.RequiresNativeDeliveryTimeBroker.Should().BeFalse();
    }
}
