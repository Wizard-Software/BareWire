using System.Reflection;

using AwesomeAssertions;

using NetArchTest.Rules;

using Xunit;

namespace BareWire.ContractTests;

/// <summary>
/// Verifies that the package dependency rules defined in CONSTITUTION.md §6 are upheld.
/// Each test loads the relevant assembly and asserts it does not reference forbidden packages.
/// </summary>
public sealed class ArchitectureRuleTests
{
    /// <summary>
    /// Sub-namespaces unique to the BareWire (ex-Core) assembly.
    /// We cannot use <c>"BareWire"</c> as a blanket dependency check because NetArchTest
    /// uses prefix matching, which would also match <c>BareWire.Abstractions.*</c>.
    /// </summary>
    private static readonly string[] CoreNamespaces =
    [
        "BareWire.Bus",
        "BareWire.Pipeline",
        "BareWire.FlowControl",
        "BareWire.Configuration",
        "BareWire.Buffers",
        "BareWire.DelayedRedelivery",
    ];

    /// <summary>All six Transport packages — shared by every rule that must enumerate them.</summary>
    private static readonly string[] AllTransports =
    [
        "BareWire.Transport.RabbitMQ",
        "BareWire.Transport.Kafka",
        "BareWire.Transport.AzureServiceBus",
        "BareWire.Transport.AWS.SQS",
        "BareWire.Transport.Google.PubSub",
        "BareWire.Transport.InMemory",
    ];

    // -------------------------------------------------------------------------
    // Rule 1: Abstractions must NOT depend on any other BareWire package
    // -------------------------------------------------------------------------

    [Fact]
    public void Abstractions_ShouldNotDependOn_AnyBareWirePackage()
    {
        var assembly = typeof(BareWire.Abstractions.IBus).Assembly;

        string[] forbidden =
        [
            .. CoreNamespaces,
            "BareWire.Transport.AWS.SQS",
            "BareWire.Transport.Google.PubSub",
            "BareWire.Transport.RabbitMQ",
            "BareWire.Transport.Kafka",
            "BareWire.Transport.AzureServiceBus",
            "BareWire.Transport.InMemory",
            "BareWire.Observability",
            "BareWire.Saga",
            "BareWire.Outbox",
            "BareWire.Serialization.Json",
            "BareWire.Serialization.MsgPack",
            "BareWire.Testing",
            "BareWire.Interop.MassTransit",
        ];

        foreach (var dep in forbidden)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn(dep)
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);
        }

        // Binary check: the compiled assembly must not reference any other BareWire assembly,
        // including the Core assembly whose simple name is "BareWire" (no trailing dot).
        var abstractionsReferences = assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        abstractionsReferences.Should().NotContain(
            name => name == "BareWire" || (name != null && name.StartsWith("BareWire.", StringComparison.Ordinal)),
            "BareWire.Abstractions must stay dependency-free and never reference another BareWire assembly");
    }

    // -------------------------------------------------------------------------
    // Rule 2a: Core must NOT depend on Transport
    // -------------------------------------------------------------------------

    [Fact]
    public void Core_ShouldNotDependOn_Transport()
    {
        var assembly = typeof(BareWire.ServiceCollectionExtensions).Assembly;

        foreach (var transportName in AllTransports)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn(transportName)
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);

            assembly.GetReferencedAssemblies().Select(a => a.Name)
                .Should().NotContain(transportName,
                    "Core must never take a binary reference on a Transport package ({0})", transportName);
        }
    }

    // -------------------------------------------------------------------------
    // Rule 2b: Core must NOT depend on Observability
    // -------------------------------------------------------------------------

    [Fact]
    public void Core_ShouldNotDependOn_Observability()
    {
        var assembly = typeof(BareWire.ServiceCollectionExtensions).Assembly;

        var result = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 3: Serialization.Json must NOT depend on Core or Transport
    // -------------------------------------------------------------------------

    [Fact]
    public void Serialization_ShouldNotDependOn_CoreOrTransport()
    {
        var assembly = GetAssembly("BareWire.Serialization.Json");

        AssertNoDependencyOnCore(assembly);

        var resultTransport = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.RabbitMQ")
            .GetResult();

        resultTransport.IsSuccessful.Should().BeTrue(
            resultTransport.FailingTypeNames is { Count: > 0 } tNames ? tNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 3b: Serialization.MsgPack must NOT depend on Core or Transport
    // -------------------------------------------------------------------------

    [Fact]
    public void MsgPack_ShouldNotDependOn_CoreOrTransport()
    {
        var assembly = GetAssembly("BareWire.Serialization.MsgPack");

        AssertNoDependencyOnCore(assembly);

        string[] forbiddenTransports =
        [
            "BareWire.Transport.RabbitMQ",
            "BareWire.Transport.Kafka",
            "BareWire.Transport.AzureServiceBus",
        ];

        foreach (var dep in forbiddenTransports)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn(dep)
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);
        }
    }

    // -------------------------------------------------------------------------
    // Rule 4: Transport.RabbitMQ must NOT depend on Core or Observability
    // -------------------------------------------------------------------------

    [Fact]
    public void Transport_ShouldNotDependOn_CoreOrObservability()
    {
        var assembly = GetAssembly("BareWire.Transport.RabbitMQ");

        AssertNoDependencyOnCore(assembly);

        var resultObservability = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        resultObservability.IsSuccessful.Should().BeTrue(
            resultObservability.FailingTypeNames is { Count: > 0 } oNames ? oNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 4b: Transport.Kafka must NOT depend on Core, Observability, or other Transports
    // -------------------------------------------------------------------------

    [Fact]
    public void KafkaTransport_ShouldNotDependOn_CoreOrObservability()
    {
        var assembly = GetAssembly("BareWire.Transport.Kafka");

        AssertNoDependencyOnCore(assembly);

        var resultObservability = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        resultObservability.IsSuccessful.Should().BeTrue(
            resultObservability.FailingTypeNames is { Count: > 0 } oNames ? oNames[0] : null);

        var resultRabbitMq = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.RabbitMQ")
            .GetResult();

        resultRabbitMq.IsSuccessful.Should().BeTrue(
            resultRabbitMq.FailingTypeNames is { Count: > 0 } rNames ? rNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 4c: Transport.AzureServiceBus must NOT depend on Core, Observability, or other Transports
    // -------------------------------------------------------------------------

    [Fact]
    public void AzureServiceBusTransport_ShouldNotDependOn_CoreOrObservability()
    {
        var assembly = GetAssembly("BareWire.Transport.AzureServiceBus");

        AssertNoDependencyOnCore(assembly);

        var resultObservability = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        resultObservability.IsSuccessful.Should().BeTrue(
            resultObservability.FailingTypeNames is { Count: > 0 } oNames ? oNames[0] : null);

        var resultRabbitMq = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.RabbitMQ")
            .GetResult();

        resultRabbitMq.IsSuccessful.Should().BeTrue(
            resultRabbitMq.FailingTypeNames is { Count: > 0 } rNames ? rNames[0] : null);

        var resultKafka = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.Kafka")
            .GetResult();

        resultKafka.IsSuccessful.Should().BeTrue(
            resultKafka.FailingTypeNames is { Count: > 0 } kNames ? kNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 4d: Transport.AWS.SQS must NOT depend on Core, Observability, or other Transports
    // -------------------------------------------------------------------------

    [Fact]
    public void SqsTransport_ShouldNotDependOn_CoreOrObservability()
    {
        var assembly = GetAssembly("BareWire.Transport.AWS.SQS");

        AssertNoDependencyOnCore(assembly);

        string[] forbidden =
        [
            "BareWire.Observability",
            "BareWire.Transport.RabbitMQ",
            "BareWire.Transport.Kafka",
            "BareWire.Transport.AzureServiceBus",
        ];

        foreach (var dep in forbidden)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn(dep)
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);
        }
    }

    // -------------------------------------------------------------------------
    // Rule 4e: Transport.Google.PubSub must NOT depend on Core, Observability, or other Transports
    // -------------------------------------------------------------------------

    [Fact]
    public void PubSubTransport_ShouldNotDependOn_CoreOrObservability()
    {
        var assembly = GetAssembly("BareWire.Transport.Google.PubSub");

        AssertNoDependencyOnCore(assembly);

        string[] forbidden =
        [
            "BareWire.Observability",
            "BareWire.Transport.RabbitMQ",
            "BareWire.Transport.Kafka",
            "BareWire.Transport.AzureServiceBus",
            "BareWire.Transport.AWS.SQS",
        ];

        foreach (var dep in forbidden)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn(dep)
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);
        }
    }

    // -------------------------------------------------------------------------
    // Rule 4f: Transport.InMemory must depend only on Abstractions (external Microsoft.Extensions.* allowed)
    // -------------------------------------------------------------------------

    [Fact]
    public void InMemoryTransport_ShouldDependOnlyOn_Abstractions()
    {
        var assembly = GetAssembly("BareWire.Transport.InMemory");

        AssertNoDependencyOnCore(assembly);

        var result = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);

        assembly.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(n => n is not null && n.StartsWith("BareWire", StringComparison.Ordinal))
            .Should().BeEquivalentTo(["BareWire.Abstractions"],
                "the in-memory transport may reference only BareWire.Abstractions among BareWire packages; "
                + "external Microsoft.Extensions.* abstractions are allowed");
    }

    // -------------------------------------------------------------------------
    // Rule 5: Saga must NOT depend on Transport or Observability
    // -------------------------------------------------------------------------

    [Fact]
    public void Saga_ShouldNotDependOn_TransportOrObservability()
    {
        var assembly = GetAssembly("BareWire.Saga");

        var resultTransport = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.RabbitMQ")
            .GetResult();

        resultTransport.IsSuccessful.Should().BeTrue(
            resultTransport.FailingTypeNames is { Count: > 0 } tNames ? tNames[0] : null);

        var resultObservability = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        resultObservability.IsSuccessful.Should().BeTrue(
            resultObservability.FailingTypeNames is { Count: > 0 } oNames ? oNames[0] : null);

        // GAP-2: explicitly guard against BareWire.Saga accidentally gaining a direct reference
        // to any concrete transport project (enforces the INativeMessageScheduler probing pattern).
        var resultAsb = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.AzureServiceBus")
            .GetResult();

        resultAsb.IsSuccessful.Should().BeTrue(
            resultAsb.FailingTypeNames is { Count: > 0 } aNames ? aNames[0] : null);

        var resultKafka = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.Kafka")
            .GetResult();

        resultKafka.IsSuccessful.Should().BeTrue(
            resultKafka.FailingTypeNames is { Count: > 0 } kNames ? kNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 6: Saga.EntityFramework must NOT depend on Transport or Observability
    // -------------------------------------------------------------------------

    [Fact]
    public void SagaEf_ShouldNotDependOn_TransportOrObservability()
    {
        var assembly = typeof(BareWire.Saga.EntityFramework.SagaDbContext).Assembly;

        var resultTransport = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.RabbitMQ")
            .GetResult();

        resultTransport.IsSuccessful.Should().BeTrue(
            resultTransport.FailingTypeNames is { Count: > 0 } tNames ? tNames[0] : null);

        var resultObservability = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        resultObservability.IsSuccessful.Should().BeTrue(
            resultObservability.FailingTypeNames is { Count: > 0 } oNames ? oNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 7: Outbox must NOT depend on Transport or Observability
    // -------------------------------------------------------------------------

    [Fact]
    public void Outbox_ShouldNotDependOn_TransportOrObservability()
    {
        var assembly = GetAssembly("BareWire.Outbox");

        var resultTransport = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.RabbitMQ")
            .GetResult();

        resultTransport.IsSuccessful.Should().BeTrue(
            resultTransport.FailingTypeNames is { Count: > 0 } tNames ? tNames[0] : null);

        var resultObservability = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        resultObservability.IsSuccessful.Should().BeTrue(
            resultObservability.FailingTypeNames is { Count: > 0 } oNames ? oNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 7b: Saga.Redis must NOT depend on Transport or Observability
    // -------------------------------------------------------------------------

    [Fact]
    public void SagaRedis_ShouldNotDependOn_TransportOrObservability()
    {
        var assembly = GetAssembly("BareWire.Saga.Redis");

        var resultTransport = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.RabbitMQ")
            .GetResult();

        resultTransport.IsSuccessful.Should().BeTrue(
            resultTransport.FailingTypeNames is { Count: > 0 } tNames ? tNames[0] : null);

        var resultObservability = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        resultObservability.IsSuccessful.Should().BeTrue(
            resultObservability.FailingTypeNames is { Count: > 0 } oNames ? oNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 8: Outbox.EntityFramework must NOT depend on Transport or Observability
    // -------------------------------------------------------------------------

    [Fact]
    public void OutboxEf_ShouldNotDependOn_TransportOrObservability()
    {
        var assembly = typeof(BareWire.Outbox.EntityFramework.OutboxDbContext).Assembly;

        var resultTransport = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.RabbitMQ")
            .GetResult();

        resultTransport.IsSuccessful.Should().BeTrue(
            resultTransport.FailingTypeNames is { Count: > 0 } tNames ? tNames[0] : null);

        var resultObservability = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Observability")
            .GetResult();

        resultObservability.IsSuccessful.Should().BeTrue(
            resultObservability.FailingTypeNames is { Count: > 0 } oNames ? oNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 8b: Outbox.EntityFramework must stay provider-agnostic — no Npgsql
    // ASSEMBLY reference. PostgreSQL specifics (the FOR UPDATE SKIP LOCKED claim
    // and the PerKey NOT EXISTS predicate) live only in PostgresOutboxSqlDialect,
    // which selects the provider by the "Npgsql.EntityFrameworkCore.PostgreSQL"
    // string literal (ProviderName) — never by referencing an Npgsql type. This
    // guards against leaking a provider implementation into a general class (R7.7).
    //
    // The check is on the assembly-reference graph, NOT NetArchTest's
    // HaveDependencyOn("Npgsql"): the latter matches the ldstr provider-name string
    // constant (a false positive on the legitimate provider-agnostic pattern), while
    // GetReferencedAssemblies sees only real binary dependencies.
    // -------------------------------------------------------------------------

    [Fact]
    public void OutboxEf_ShouldNotReference_NpgsqlAssembly()
    {
        var assembly = typeof(BareWire.Outbox.EntityFramework.OutboxDbContext).Assembly;

        var npgsqlReferences = assembly.GetReferencedAssemblies()
            .Where(a => a.Name is not null
                && a.Name.StartsWith("Npgsql", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Name!)
            .ToArray();

        npgsqlReferences.Should().BeEmpty(
            "Outbox.EntityFramework must stay provider-agnostic — PostgreSQL specifics belong only in "
            + "PostgresOutboxSqlDialect (selected by the ProviderName string), not via an Npgsql binary "
            + "dependency; found: {0}",
            string.Join(", ", npgsqlReferences));
    }

    // -------------------------------------------------------------------------
    // Rule 8c: Transport.RabbitMQ must reproduce the MassTransit Namespace:TypeName
    // exchange-naming convention ITSELF (via its own RequestExchangeNameFormatter)
    // and must NOT take a binary reference on the BareWire.Interop.MassTransit
    // ASSEMBLY. The publish-style request/response routing reuses the MassTransit
    // urn:message: / colon convention purely as string constants — never by linking
    // the interop package, which would leak the envelope/convention implementation
    // into the transport (Feature 14, task 14.1 + 14.15).
    //
    // The check is on the assembly-reference graph, NOT NetArchTest's
    // HaveDependencyOn("MassTransit"): the latter matches the ldstr "urn:message:" /
    // colon-convention string constants (a false positive on the legitimate
    // self-reproduced convention), while GetReferencedAssemblies sees only real
    // binary dependencies.
    // -------------------------------------------------------------------------

    [Fact]
    public void TransportRabbitMq_ShouldNotReference_InteropMassTransitAssembly()
    {
        var assembly = typeof(BareWire.Transport.RabbitMQ.ServiceCollectionExtensions).Assembly;

        var interopReferences = assembly.GetReferencedAssemblies()
            .Where(a => a.Name is not null
                && a.Name.Equals("BareWire.Interop.MassTransit", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Name!)
            .ToArray();

        interopReferences.Should().BeEmpty(
            "Transport.RabbitMQ must reproduce the MassTransit Namespace:TypeName convention itself "
            + "(via its own RequestExchangeNameFormatter, task 14.1) without a binary reference to "
            + "BareWire.Interop.MassTransit; found: {0}",
            string.Join(", ", interopReferences));
    }

    // -------------------------------------------------------------------------
    // Rule 9: Observability must NOT depend on Core or Transport
    // -------------------------------------------------------------------------

    [Fact]
    public void Observability_ShouldNotDependOn_CoreOrTransport()
    {
        var assembly = typeof(BareWire.Observability.IObservabilityConfigurator).Assembly;

        AssertNoDependencyOnCore(assembly);

        var resultTransport = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.RabbitMQ")
            .GetResult();

        resultTransport.IsSuccessful.Should().BeTrue(
            resultTransport.FailingTypeNames is { Count: > 0 } tNames ? tNames[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 10: Testing must NOT depend on any broker Transport — not directly and
    // not transitively — while the in-memory transport remains reachable only
    // through the BareWire.InMemory bundle (never as a direct reference).
    // -------------------------------------------------------------------------

    /// <summary>Broker transports that BareWire.Testing must never reach, directly or transitively.</summary>
    public static TheoryData<string> BrokerTransports => new()
    {
        "BareWire.Transport.RabbitMQ",
        "BareWire.Transport.Kafka",
        "BareWire.Transport.AzureServiceBus",
        "BareWire.Transport.AWS.SQS",
        "BareWire.Transport.Google.PubSub",
    };

    [Theory]
    [MemberData(nameof(BrokerTransports))]
    public void Testing_ShouldNotDependOn_BrokerTransport(string transportName)
    {
        var testing = typeof(BareWire.Testing.BareWireTestHarness).Assembly;

        var result = Types.InAssembly(testing)
            .ShouldNot()
            .HaveDependencyOn(transportName)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);

        TransitiveBareWireReferences(testing).Should().NotContain(transportName,
            "BareWire.Testing must stay broker-free even transitively; only the in-memory transport is allowed");
    }

    [Fact]
    public void Testing_TransitiveClosure_ReachesInMemoryTransport()
    {
        var testing = typeof(BareWire.Testing.BareWireTestHarness).Assembly;

        TransitiveBareWireReferences(testing).Should().Contain("BareWire.Transport.InMemory",
            "the harness is built on the in-memory bundle; if this path disappears the broker-free rule above "
            + "may be passing vacuously and must be revisited");
    }

    [Fact]
    public void Testing_ShouldNotDependDirectlyOn_InMemoryTransport()
    {
        var testing = typeof(BareWire.Testing.BareWireTestHarness).Assembly;

        var result = Types.InAssembly(testing)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Transport.InMemory")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);

        testing.GetReferencedAssemblies().Select(a => a.Name)
            .Should().NotContain("BareWire.Transport.InMemory",
                "BareWire.Testing may reach the in-memory transport only transitively, through the "
                + "BareWire.InMemory bundle — never as a direct reference");
    }

    // -------------------------------------------------------------------------
    // Rule 11: Interop.MassTransit must NOT depend on Core, Transport, Observability, Saga, Outbox, or Testing
    // -------------------------------------------------------------------------

    [Fact]
    public void Rule11_InteropMassTransit_ShouldNotDependOn_CoreTransportOrObservability()
    {
        var assembly = Assembly.Load("BareWire.Interop.MassTransit");

        AssertNoDependencyOnCore(assembly);

        string[] forbidden =
        [
            "BareWire.Transport.RabbitMQ",
            "BareWire.Observability",
            "BareWire.Saga",
            "BareWire.Outbox",
            "BareWire.Testing",
        ];

        foreach (var dep in forbidden)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn(dep)
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);
        }
    }

    // -------------------------------------------------------------------------
    // Rule 12: CloudEvents must NOT depend on any BareWire package except Abstractions
    // -------------------------------------------------------------------------

    [Fact]
    public void CloudEvents_DependsOnlyOnAbstractions()
    {
        var assembly = typeof(BareWire.CloudEvents.ICloudEventAttributes).Assembly;

        AssertNoDependencyOnCore(assembly);

        string[] forbidden =
        [
            "BareWire.Transport.RabbitMQ",
            "BareWire.Observability",
            "BareWire.Saga",
            "BareWire.Outbox",
            "BareWire.Serialization.Json",
            "BareWire.Testing",
            "BareWire.Interop.MassTransit",
        ];

        foreach (var dep in forbidden)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn(dep)
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);
        }
    }

    // -------------------------------------------------------------------------
    // Rule 13: CloudEvents (production) must NOT reference the CloudNative.CloudEvents SDK
    //          (allowed ONLY as a test-only oracle in interop tests — see task 13.15)
    // -------------------------------------------------------------------------

    [Fact]
    public void CloudEvents_DoesNotReferenceCloudNativeSdk()
    {
        var assembly = typeof(BareWire.CloudEvents.ICloudEventAttributes).Assembly;

        var result = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("CloudNative.CloudEvents")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);
    }

    // -------------------------------------------------------------------------
    // Rule 14: Single-call transport bundle layer (Feature 15 — ADR-028).
    //
    // The six bundle packages (BareWire.{RabbitMQ|Kafka|AzureServiceBus|AWS.SQS|
    // Google.PubSub|InMemory}) form a NEW, separate layer that references BOTH the
    // Core (BareWire) and the matching Transport (BareWire.Transport.*). The
    // dependency direction is strictly one-way: a bundle may reference Core +
    // Transport, but neither Core nor any Transport may reference a bundle. This
    // proves the single-call ergonomics did NOT loosen the Core⊥Transport
    // invariant — the bundle is an extra layer on top, not a back-edge.
    // -------------------------------------------------------------------------

    /// <summary>Bundle assembly → the Transport assembly it must wrap.</summary>
    private static readonly (Assembly Bundle, string TransportName)[] Bundles =
    [
        (typeof(BareWire.RabbitMQ.ServiceCollectionExtensions).Assembly, "BareWire.Transport.RabbitMQ"),
        (typeof(BareWire.Kafka.ServiceCollectionExtensions).Assembly, "BareWire.Transport.Kafka"),
        (typeof(BareWire.AzureServiceBus.ServiceCollectionExtensions).Assembly, "BareWire.Transport.AzureServiceBus"),
        (typeof(BareWire.AWS.SQS.ServiceCollectionExtensions).Assembly, "BareWire.Transport.AWS.SQS"),
        (typeof(BareWire.Google.PubSub.ServiceCollectionExtensions).Assembly, "BareWire.Transport.Google.PubSub"),
        (typeof(BareWire.InMemory.ServiceCollectionExtensions).Assembly, "BareWire.Transport.InMemory"),
    ];

    private static readonly string[] BundleNames =
    [
        "BareWire.RabbitMQ",
        "BareWire.Kafka",
        "BareWire.AzureServiceBus",
        "BareWire.AWS.SQS",
        "BareWire.Google.PubSub",
        "BareWire.InMemory",
    ];

    // Rule 14a: each bundle references BOTH the Core and its matching Transport.
    [Fact]
    public void Bundle_ShouldDependOn_BothCoreAndTransport()
    {
        foreach (var (bundle, transportName) in Bundles)
        {
            var referenced = bundle.GetReferencedAssemblies()
                .Select(a => a.Name)
                .Where(n => n is not null)
                .ToArray();

            referenced.Should().Contain(
                "BareWire",
                "the bundle {0} must reference the Core (BareWire) — it calls AddBareWire", bundle.GetName().Name!);

            referenced.Should().Contain(
                transportName,
                "the bundle {0} must reference its transport ({1}) — it calls the transport's AddBareWire registration method",
                bundle.GetName().Name!, transportName);
        }
    }

    // Rule 14b: the Core (BareWire) must NOT reference any bundle (one-directionality).
    [Fact]
    public void Core_ShouldNotDependOn_AnyBundle()
    {
        var core = typeof(BareWire.ServiceCollectionExtensions).Assembly;

        foreach (var bundleName in BundleNames)
        {
            var result = Types.InAssembly(core)
                .ShouldNot()
                .HaveDependencyOn(bundleName)
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);

            core.GetReferencedAssemblies().Select(a => a.Name)
                .Should().NotContain(bundleName,
                    "Core must never take a binary reference on the bundle layer ({0})", bundleName);
        }
    }

    // Rule 14c: no Transport assembly may reference any bundle (one-directionality).
    [Fact]
    public void Transports_ShouldNotDependOn_AnyBundle()
    {
        foreach (var transportName in AllTransports)
        {
            var transport = GetAssembly(transportName);
            var referenced = transport.GetReferencedAssemblies().Select(a => a.Name).ToArray();

            foreach (var bundleName in BundleNames)
            {
                referenced.Should().NotContain(bundleName,
                    "transport {0} must never reference the bundle layer ({1}) — the bundle wraps the transport, not the other way round",
                    transportName, bundleName);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Rule 14d: neither Core, nor any transport, nor any bundle may depend on BareWire.Testing
    // -------------------------------------------------------------------------

    /// <summary>Core, every transport and every bundle — none may depend on BareWire.Testing.</summary>
    public static TheoryData<string> ProductionCompositionAssemblies
    {
        get
        {
            var data = new TheoryData<string> { "BareWire" };

            foreach (var transportName in AllTransports)
            {
                data.Add(transportName);
            }

            foreach (var bundleName in BundleNames)
            {
                data.Add(bundleName);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ProductionCompositionAssemblies))]
    public void ProductionAssembly_ShouldNotDependOn_Testing(string assemblyName)
    {
        var assembly = GetAssembly(assemblyName);

        var result = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Testing")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);

        assembly.GetReferencedAssemblies().Select(a => a.Name).Should().NotContain("BareWire.Testing",
            "{0} is production composition code and must never reference the test harness", assemblyName);
    }

    // -------------------------------------------------------------------------
    // Rule 15: delayed redelivery layer boundaries — transports stay saga-free and the Core
    // stays outbox-free (redelivery interval limits go through Abstractions only).
    // -------------------------------------------------------------------------

    /// <summary>Saga assemblies a transport must never reference.</summary>
    private static readonly string[] SagaAssemblies =
    [
        "BareWire.Saga",
        "BareWire.Saga.EntityFramework",
        "BareWire.Saga.Redis",
    ];

    /// <summary>Outbox assemblies the Core must never reference.</summary>
    private static readonly string[] OutboxAssemblies =
    [
        "BareWire.Outbox",
        "BareWire.Outbox.EntityFramework",
    ];

    // Rule 15a: no transport may depend on the Saga layer (TTL + DLX redelivery helpers stay saga-free).
    [Fact]
    public void Transports_ShouldNotDependOn_Saga()
    {
        foreach (var transportName in AllTransports)
        {
            var transport = GetAssembly(transportName);

            var result = Types.InAssembly(transport)
                .ShouldNot()
                .HaveDependencyOn("BareWire.Saga")
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);

            var referenced = transport.GetReferencedAssemblies().Select(a => a.Name).ToArray();

            foreach (var saga in SagaAssemblies)
            {
                referenced.Should().NotContain(
                    saga,
                    "transport {0} must never reference the Saga layer ({1})",
                    transportName,
                    saga);
            }
        }
    }

    // Rule 15b: the Core must not depend on the Outbox layer (redelivery interval limits go through Abstractions).
    [Fact]
    public void Core_ShouldNotDependOn_Outbox()
    {
        var core = typeof(BareWire.ServiceCollectionExtensions).Assembly;

        var result = Types.InAssembly(core)
            .ShouldNot()
            .HaveDependencyOn("BareWire.Outbox")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);

        var referenced = core.GetReferencedAssemblies().Select(a => a.Name).ToArray();

        foreach (var outbox in OutboxAssemblies)
        {
            referenced.Should().NotContain(outbox, "Core must never reference the Outbox layer ({0})", outbox);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void AssertNoDependencyOnCore(Assembly assembly)
    {
        foreach (var ns in CoreNamespaces)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn(ns)
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                result.FailingTypeNames is { Count: > 0 } names ? names[0] : null);
        }
    }

    private static Assembly GetAssembly(string name) => Assembly.Load(name);

    /// <summary>
    /// Breadth-first walk over referenced assemblies whose simple name starts with "BareWire",
    /// returning every BareWire.* assembly name reachable from <paramref name="root"/> (root excluded).
    /// External assemblies are not traversed.
    /// </summary>
    private static HashSet<string> TransitiveBareWireReferences(Assembly root)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<Assembly>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();

            foreach (var referencedName in current.GetReferencedAssemblies())
            {
                if (referencedName.Name is not { } name
                    || !name.StartsWith("BareWire", StringComparison.Ordinal)
                    || !visited.Add(name))
                {
                    continue;
                }

                queue.Enqueue(Assembly.Load(referencedName));
            }
        }

        return visited;
    }
}
