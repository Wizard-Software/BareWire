using Xunit;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// xUnit collection that makes the native delivery-time test classes share ONE <see cref="AspireFixture"/>
/// (one AppHost and its RabbitMQ 4.4 broker) and run sequentially. Not named "...Collection" (CA1711).
/// </summary>
[CollectionDefinition(Name)]
public sealed class RabbitMqNativeDeliveryTimeIsolation : ICollectionFixture<AspireFixture>
{
    /// <summary>The collection name every native delivery-time test class opts into via <c>[Collection(Name)]</c>.</summary>
    public const string Name = "RabbitMqNativeDeliveryTime";
}
