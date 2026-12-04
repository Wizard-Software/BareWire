using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;

namespace BareWire.UnitTests.Abstractions;

public sealed class DelayedRedeliveryAbstractionsTests
{
    private static readonly CompositeFormat UrlFormat = CompositeFormat.Parse(ExperimentalDiagnostics.UrlFormat);

    [Fact]
    public void DelayedRedeliveryHeaders_Count_IsReservedWireName()
        => DelayedRedeliveryHeaders.Count.Should().Be("BW-DelayedRedeliveryCount");

    [Fact]
    public void DelayedRedeliveryHeaders_Deferrals_IsReservedWireName()
        => DelayedRedeliveryHeaders.Deferrals.Should().Be("BW-DelayedRedeliveryDeferrals");

    [Fact]
    public void WellKnownItemKeys_DelayedRedeliveryActive_HasFrameworkValue()
        => WellKnownItemKeys.DelayedRedeliveryActive.Should().Be("redelivery:delayed-active");

    [Fact]
    public void WellKnownItemKeys_Redelivered_HasFrameworkValue()
        => WellKnownItemKeys.Redelivered.Should().Be("transport:redelivered");

    [Fact]
    public void TransportCapabilities_DelayedRedelivery_Is1024AndDistinctBit()
    {
        ((int)TransportCapabilities.DelayedRedelivery).Should().Be(1024);
        (TransportCapabilities.FlowControl & TransportCapabilities.DelayedRedelivery)
            .Should().Be(TransportCapabilities.None);
    }

    [Fact]
    public void ExperimentalDiagnostics_DelayedRedeliveryNativeDeliveryTime_IsBwexp0043()
        => ExperimentalDiagnostics.DelayedRedeliveryNativeDeliveryTime.Should().Be("BWEXP0043");

    [Fact]
    public void ExperimentalDiagnostics_UrlFormat_IsAbsoluteHttpsWithSinglePlaceholder()
    {
        string.Format(CultureInfo.InvariantCulture, UrlFormat, "BWEXP0043")
            .Should().Be("https://barewire.wizardsoftware.pl/articles/experimental-diagnostics.html#BWEXP0043");
    }

    [Fact]
    public void InboxClaimActiveException_Ctor_ExposesPropertiesAndMessage()
    {
        var sut = new InboxClaimActiveException("m-1", "orders");

        sut.MessageId.Should().Be("m-1");
        sut.EndpointName.Should().Be("orders");
        sut.Message.Should().Contain("m-1").And.Contain("orders");
        sut.Should().BeAssignableTo<BareWireException>();
    }

    [Theory]
    [InlineData(null, "orders")]
    [InlineData("m-1", null)]
    public void InboxClaimActiveException_NullArgument_Throws(string? messageId, string? endpoint)
    {
        Func<InboxClaimActiveException> act = () => new InboxClaimActiveException(messageId!, endpoint!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void BareWireInstrumentation_DelayedRedeliveryDefaults_AreNoOps()
    {
        var legacy = new LegacyInstrumentation();
        IBareWireInstrumentation sut = legacy;

        Action act = () =>
        {
            sut.RecordDelayedRedelivery("e", "T", 1, "X");
            sut.RecordDelayedRedeliveryExhausted("e", "T", "X");
            sut.RecordDelayedRedeliveryFailed("e", "timeout");
            sut.RecordDelayedRedeliveryDeferred("e", "inbox_claim_active");
        };

        act.Should().NotThrow();
        legacy.Calls.Should().Be(0);
    }

    [Fact]
    public void ReceiveEndpointConfigurator_UseDelayedRedeliveryDefault_ThrowsConfigurationException()
    {
        IReceiveEndpointConfigurator sut = new StubEndpointConfigurator();

        Action act = () => sut.UseDelayedRedelivery(_ => { });

        act.Should().Throw<BareWireConfigurationException>()
            .Where(e => e.OptionName == "UseDelayedRedelivery" && e.Message.Contains(nameof(StubEndpointConfigurator)));
    }

    [Fact]
    public void ConsumerConfigurator_UseDelayedRedeliveryDefault_ThrowsConfigurationException()
    {
        IConsumerConfigurator<StubConsumer, StubMessage> sut = new StubConsumerConfigurator();

        Action act = () => sut.UseDelayedRedelivery(_ => { });

        act.Should().Throw<BareWireConfigurationException>()
            .Where(e => e.OptionName == "UseDelayedRedelivery" && e.Message.Contains(nameof(StubConsumerConfigurator)));
    }

    [Fact]
    public void ReceiveEndpointConfigurator_UseDelayedRedeliveryDefault_NullConfigure_ThrowsArgumentNull()
    {
        IReceiveEndpointConfigurator sut = new StubEndpointConfigurator();

        Action act = () => sut.UseDelayedRedelivery(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("configure");
    }

    [Fact]
    public void ConsumerConfigurator_UseDelayedRedeliveryDefault_NullConfigure_ThrowsArgumentNull()
    {
        IConsumerConfigurator<StubConsumer, StubMessage> sut = new StubConsumerConfigurator();

        Action act = () => sut.UseDelayedRedelivery(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("configure");
    }

    [Theory]
    [InlineData(typeof(IDelayedRedeliveryTransport))]
    [InlineData(typeof(IDelayedRedeliveryIntervalConstraint))]
    public void DelayedRedeliveryTransportTypes_AreEditorBrowsableAdvanced(Type type)
    {
        type.GetCustomAttribute<EditorBrowsableAttribute>()!.State.Should().Be(EditorBrowsableState.Advanced);
    }

    private sealed record StubMessage;

    private sealed class StubConsumer : IConsumer<StubMessage>
    {
        public Task ConsumeAsync(ConsumeContext<StubMessage> context) => throw new NotImplementedException();
    }

    // Implements only the members that existed before delayed redelivery was introduced.
    private sealed class LegacyInstrumentation : IBareWireInstrumentation
    {
        public int Calls { get; private set; }

        public Activity? StartPublishActivity(string messageType, string destination, Guid messageId)
        { Calls++; return null; }

        public Activity? StartConsumeActivity(
            string messageType, string endpoint, Guid messageId, IReadOnlyDictionary<string, string> headers)
        { Calls++; return null; }

        public Activity? StartSagaTransitionActivity(string sagaType, string stateFrom, string stateTo, Guid correlationId)
        { Calls++; return null; }

        public void RecordPublish(string endpoint, string messageType, int messageSize) => Calls++;

        public void RecordConsume(string endpoint, string messageType, double durationMs, int messageSize) => Calls++;

        public void RecordFailure(string endpoint, string messageType, string errorType) => Calls++;

        public void RecordRetryAttempt(string endpoint, string messageType, string errorType) => Calls++;

        public void RecordDeadLetter(string endpoint, string messageType) => Calls++;

        public void RecordInflight(string endpoint, string messageType, int delta, int bytesDelta) => Calls++;

        public void RecordPublishPending(string endpoint, int delta) => Calls++;

        public void RecordPublishRejected(string endpoint, string messageType) => Calls++;

        public void InjectTraceContext(Activity? activity, IDictionary<string, string> headers) => Calls++;

        public Activity? ExtractTraceContext(IReadOnlyDictionary<string, string> headers, string operationName)
        { Calls++; return null; }
    }

    private sealed class StubEndpointConfigurator : IReceiveEndpointConfigurator
    {
        public int PrefetchCount { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public int ConcurrentMessageLimit { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public bool ConfigureConsumeTopology { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public string? DefaultContentType { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public RawSerializerOptions RawSerializerOptions { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public int RetryCount { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public TimeSpan RetryInterval { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }

        public void Consumer<TConsumer>() where TConsumer : class => throw new NotImplementedException();
        public void Consumer<TConsumer, TMessage>() where TConsumer : class, IConsumer<TMessage> where TMessage : class => throw new NotImplementedException();
        public void Consumer<TConsumer, TMessage>(Action<IConsumerConfigurator<TConsumer, TMessage>> configure) where TConsumer : class, IConsumer<TMessage> where TMessage : class => throw new NotImplementedException();
        public void RawConsumer<T>() where T : class, IRawConsumer => throw new NotImplementedException();
        public void StateMachineSaga<TSaga>() where TSaga : class => throw new NotImplementedException();
        public void UseSerializer<TSerializer>() where TSerializer : class, IMessageSerializer => throw new NotImplementedException();
        public void UseDeserializer<TDeserializer>() where TDeserializer : class, IMessageDeserializer => throw new NotImplementedException();
        public void OrderedBy<TMessage>(Func<TMessage, object?> selector) where TMessage : class => throw new NotImplementedException();
        public void OrderedByHeader(string headerName) => throw new NotImplementedException();
        public void OrderedBy(Action<IConsumerOrderingConfigurator> configure) => throw new NotImplementedException();
    }

    private sealed class StubConsumerConfigurator : IConsumerConfigurator<StubConsumer, StubMessage>
    {
        public void RoutingKey(string routingKey) => throw new NotImplementedException();
        public void RoutingKeys(params string[] routingKeys) => throw new NotImplementedException();
        public void AcceptUntyped() => throw new NotImplementedException();
        public void UseMassTransitEnvelope() => throw new NotImplementedException();
        public void Retry(Action<IRetryConfigurator> configure) => throw new NotImplementedException();
    }
}
