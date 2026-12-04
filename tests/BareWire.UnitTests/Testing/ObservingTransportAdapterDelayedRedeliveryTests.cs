using System.Buffers;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Transport;
using BareWire.Testing;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Testing;

public sealed class ObservingTransportAdapterDelayedRedeliveryTests
{
    private static InboundMessage CreateInbound()
        => new("m-1", new Dictionary<string, string>(), ReadOnlySequence<byte>.Empty, deliveryTag: 1);

    [Fact]
    public async Task RedeliverAsync_InnerImplementsSeam_Forwards()
    {
        ITransportAdapter inner = (ITransportAdapter)Substitute.For(
            [typeof(ITransportAdapter), typeof(IDelayedRedeliveryTransport)], []);
        var seam = (IDelayedRedeliveryTransport)inner;
        seam.MaxDelay.Returns(TimeSpan.FromHours(1));
        ObservingTransportAdapter sut = new(inner);
        InboundMessage message = CreateInbound();

        sut.MaxDelay.Should().Be(TimeSpan.FromHours(1));
        await sut.RedeliverAsync(message, 2, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        await seam.Received(1).RedeliverAsync(
            message, 2, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void MaxDelay_InnerWithoutSeam_ThrowsInvalidOperationException()
    {
        ObservingTransportAdapter sut = new(Substitute.For<ITransportAdapter>());

        Func<TimeSpan> act = () => sut.MaxDelay;

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task RedeliverAsync_InnerWithoutSeam_ThrowsInvalidOperationException()
    {
        ObservingTransportAdapter sut = new(Substitute.For<ITransportAdapter>());

        Func<Task> act = async () => await sut.RedeliverAsync(
            CreateInbound(), 1, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void Decorator_ImplementsDelayedRedeliverySeam()
        => typeof(IDelayedRedeliveryTransport).IsAssignableFrom(typeof(ObservingTransportAdapter)).Should().BeTrue();
}
