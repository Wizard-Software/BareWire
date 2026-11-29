using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.IntegrationTests.Outbox.InMemoryTransport;
using Xunit;

namespace BareWire.IntegrationTests.Outbox;

/// <summary>
/// The assertions shared by the in-memory and the RabbitMQ start-up validation classes: a bus that registers the
/// transactional outbox must refuse to start when a delayed redelivery level is shorter than the inbox claim
/// lifetime plus its margin, or when the levels add up to the inbox retention or more.
/// </summary>
/// <remarks>
/// The outbox is configured with its default <c>InboxLockTimeout</c> of 30 s, so the minimum level interval is
/// 30 s + max(5 s, 10 %) = 35 s. The two levels of the span case differ (35 s and 36 s) because equal levels would
/// collide on one RabbitMQ level queue name.
/// </remarks>
internal static class DelayedRedeliveryStartupValidationAssertions
{
    private static readonly TimeSpan DefaultInboxLockTimeout = TimeSpan.FromSeconds(30);

    internal static async Task AssertLevelBelowMinimumIsRejectedAsync(
        DelayedRedeliveryTransportKind kind, string? rabbitMqConnectionString, CancellationToken ct)
    {
        DelayedRedeliveryScenario scenario = Scenario([TimeSpan.FromSeconds(34)], inboxRetention: null);

        Exception? error = await DelayedRedeliveryOutboxHost.TryStartAsync(kind, rabbitMqConnectionString, scenario, ct);

        BareWireConfigurationException config = error.Should().BeOfType<BareWireConfigurationException>(
            "a 34 s level is below the 35 s minimum the inbox constraint derives from its 30 s claim lifetime").Subject;
        config.OptionName.Should().Be($"{scenario.EndpointName}.DelayedRedelivery.Intervals[0]");
        config.Message.Should().Contain("Outbox", "the message must name the outbox inbox as the origin of the limit");
    }

    internal static async Task AssertTotalAtInboxRetentionIsRejectedAsync(
        DelayedRedeliveryTransportKind kind, string? rabbitMqConnectionString, CancellationToken ct)
    {
        DelayedRedeliveryScenario scenario = Scenario(
            [TimeSpan.FromSeconds(35), TimeSpan.FromSeconds(36)], inboxRetention: TimeSpan.FromSeconds(71));

        Exception? error = await DelayedRedeliveryOutboxHost.TryStartAsync(kind, rabbitMqConnectionString, scenario, ct);

        BareWireConfigurationException config = error.Should().BeOfType<BareWireConfigurationException>(
            "levels of 35 s + 36 s add up to the 71 s inbox retention, which is not strictly less").Subject;
        config.OptionName.Should().Be($"{scenario.EndpointName}.DelayedRedelivery.Intervals");
        config.OptionValue.Should().StartWith("total ");
    }

    internal static async Task AssertLevelAtMinimumIsAcceptedAsync(
        DelayedRedeliveryTransportKind kind, string? rabbitMqConnectionString, CancellationToken ct)
    {
        DelayedRedeliveryScenario scenario = Scenario([TimeSpan.FromSeconds(35)], inboxRetention: null);

        Exception? error = await DelayedRedeliveryOutboxHost.TryStartAsync(kind, rabbitMqConnectionString, scenario, ct);

        error.Should().BeNull("a 35 s level equals the minimum and its total is far below the default inbox retention");
    }

    private static DelayedRedeliveryScenario Scenario(IReadOnlyList<TimeSpan> intervals, TimeSpan? inboxRetention) =>
        new()
        {
            Intervals = intervals,
            InboxLockTimeout = DefaultInboxLockTimeout,
            InboxRetention = inboxRetention,
        };
}

/// <summary>
/// Start-up validation of the outbox inbox constraint on delayed redelivery levels, on the in-memory transport.
/// Joins the in-memory outbox isolation collection like every other in-memory outbox test class.
/// </summary>
[Collection(OutboxInMemoryIsolation.Name)]
public sealed class OutboxDelayedRedeliveryStartupValidationInMemoryTests
{
    [Fact]
    public async Task StartAsync_LevelBelowInboxLockTimeoutPlusMargin_ThrowsConfigurationExceptionNamingOutbox()
    {
        await DelayedRedeliveryStartupValidationAssertions.AssertLevelBelowMinimumIsRejectedAsync(
            DelayedRedeliveryTransportKind.InMemory, null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_TotalOfLevelsAtOrAboveInboxRetention_ThrowsConfigurationException()
    {
        await DelayedRedeliveryStartupValidationAssertions.AssertTotalAtInboxRetentionIsRejectedAsync(
            DelayedRedeliveryTransportKind.InMemory, null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_LevelEqualToInboxMinimumAndTotalBelowRetention_Starts()
    {
        await DelayedRedeliveryStartupValidationAssertions.AssertLevelAtMinimumIsAcceptedAsync(
            DelayedRedeliveryTransportKind.InMemory, null, TestContext.Current.CancellationToken);
    }
}

/// <summary>
/// Start-up validation of the outbox inbox constraint on delayed redelivery levels, on a real RabbitMQ broker
/// provisioned by <see cref="AspireFixture"/>. It does not join the in-memory collection: it needs the fixture, and
/// this class starts its own AppHost (and so its own broker container), independent of every other fixture class.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OutboxDelayedRedeliveryStartupValidationRabbitMqTests(AspireFixture fixture)
    : IClassFixture<AspireFixture>
{
    [Fact]
    public async Task StartAsync_LevelBelowInboxLockTimeoutPlusMargin_ThrowsConfigurationExceptionNamingOutbox()
    {
        await DelayedRedeliveryStartupValidationAssertions.AssertLevelBelowMinimumIsRejectedAsync(
            DelayedRedeliveryTransportKind.RabbitMq,
            fixture.GetRabbitMqConnectionString(),
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_TotalOfLevelsAtOrAboveInboxRetention_ThrowsConfigurationException()
    {
        await DelayedRedeliveryStartupValidationAssertions.AssertTotalAtInboxRetentionIsRejectedAsync(
            DelayedRedeliveryTransportKind.RabbitMq,
            fixture.GetRabbitMqConnectionString(),
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_LevelEqualToInboxMinimumAndTotalBelowRetention_Starts()
    {
        await DelayedRedeliveryStartupValidationAssertions.AssertLevelAtMinimumIsAcceptedAsync(
            DelayedRedeliveryTransportKind.RabbitMq,
            fixture.GetRabbitMqConnectionString(),
            TestContext.Current.CancellationToken);
    }
}
