using System.Net.Security;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions.Routing;
using BareWire.Abstractions.Serialization;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// One shared parity check: the connection factory built for the request client must match the one the
/// transport adapter builds from the same options, except for the connection name.
/// </summary>
public sealed class RabbitMqAdapterRequestClientConnectionParityTests
{
    // Obviously fake secrets; never WithMutualAuthentication() (it would load a certificate file from disk).
    private const string BaseUri = "amqp://uri-user:not-a-real-uri-password@broker.example:5671/vh";
    private const string AmqpsUri = "amqps://uri-user:not-a-real-uri-password@broker.example:5671/vh";

    public static TheoryData<string> Scenarios => new()
    {
        "UriCredentials",
        "CredentialOverrides",
        "ConfigureTlsWithCertificate",
        "AmqpsOnly",
        "SslOptionsOnly",
        "RecoverySettings",
    };

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task BuildConnectionFactory_ForSameOptions_MatchesAdapterConnectionSettings(string scenario)
    {
        RabbitMqTransportOptions options = CreateOptions(scenario);
        await using var adapter = new RabbitMqTransportAdapter(options, NullLogger<RabbitMqTransportAdapter>.Instance);
        await using RabbitMqRequestClientFactory requestFactory = CreateRequestClientFactory(options);

        MethodInfo? adapterBuild = typeof(RabbitMqTransportAdapter).GetMethod(
            "BuildConnectionFactory", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string)]);
        adapterBuild.Should().NotBeNull("the adapter path must stay reachable for the parity check");

        var fromAdapter = (ConnectionFactory)adapterBuild!.Invoke(adapter, ["BareWire-consume"])!;
        ConnectionFactory fromRequestClient = requestFactory.BuildConnectionFactory();

        // Never read Ssl.Certs or the Uri getter: the first loads a certificate file, the second rebuilds the password.
        fromRequestClient.HostName.Should().Be(fromAdapter.HostName);
        fromRequestClient.Port.Should().Be(fromAdapter.Port);
        fromRequestClient.VirtualHost.Should().Be(fromAdapter.VirtualHost);
        fromRequestClient.UserName.Should().Be(fromAdapter.UserName);
        fromRequestClient.Password.Should().Be(fromAdapter.Password);
        fromRequestClient.AutomaticRecoveryEnabled.Should().Be(fromAdapter.AutomaticRecoveryEnabled);
        fromRequestClient.NetworkRecoveryInterval.Should().Be(fromAdapter.NetworkRecoveryInterval);
        fromRequestClient.Ssl.Enabled.Should().Be(fromAdapter.Ssl.Enabled);
        fromRequestClient.Ssl.ServerName.Should().Be(fromAdapter.Ssl.ServerName);
        fromRequestClient.Ssl.CertPath.Should().Be(fromAdapter.Ssl.CertPath);
        fromRequestClient.Ssl.CertPassphrase.Should().Be(fromAdapter.Ssl.CertPassphrase);
        fromRequestClient.Ssl.AcceptablePolicyErrors.Should().Be(fromAdapter.Ssl.AcceptablePolicyErrors);
        fromRequestClient.Ssl.Version.Should().Be(fromAdapter.Ssl.Version);
        fromRequestClient.Ssl.CheckCertificateRevocation.Should().Be(fromAdapter.Ssl.CheckCertificateRevocation);
        (fromRequestClient.Ssl.CertificateValidationCallback is null)
            .Should().Be(fromAdapter.Ssl.CertificateValidationCallback is null);
        fromRequestClient.AuthMechanisms.Select(m => m.GetType().FullName).Should().Equal(
            fromAdapter.AuthMechanisms.Select(m => m.GetType().FullName));

        // Absolute expectations, so a regression that weakens both paths together still turns the test red.
        foreach (ConnectionFactory factory in new[] { fromAdapter, fromRequestClient })
        {
            factory.CredentialsProvider.Should().BeNull();
            factory.Ssl.CertificateSelectionCallback.Should().BeNull();
            factory.Ssl.ClientCertificateContext.Should().BeNull();
        }

        if (scenario == "SslOptionsOnly")
        {
            ReferenceEquals(fromRequestClient.Ssl, fromAdapter.Ssl).Should().BeTrue();

            foreach (ConnectionFactory factory in new[] { fromAdapter, fromRequestClient })
            {
                factory.Ssl.Enabled.Should().BeTrue();
                factory.Ssl.ServerName.Should().Be("broker.example");
                factory.Ssl.AcceptablePolicyErrors.Should().Be(SslPolicyErrors.None);
                factory.Ssl.CertificateValidationCallback.Should().BeNull();
            }
        }

        fromAdapter.ClientProvidedName.Should().Be("BareWire-consume");
        fromRequestClient.ClientProvidedName.Should().Be("BareWire-request");
    }

    private static RabbitMqTransportOptions CreateOptions(string scenario) => scenario switch
    {
        "UriCredentials" => new RabbitMqTransportOptions { ConnectionString = BaseUri },
        "CredentialOverrides" => new RabbitMqTransportOptions
        {
            ConnectionString = BaseUri,
            UsernameOverride = "override-user",
            PasswordOverride = "not-a-real-password",
        },
        "ConfigureTlsWithCertificate" => new RabbitMqTransportOptions
        {
            ConnectionString = BaseUri,
            ConfigureTls = tls => tls.WithCertificate("not-a-real-cert.pfx", "not-a-real-passphrase"),
        },
        "AmqpsOnly" => new RabbitMqTransportOptions { ConnectionString = AmqpsUri },
        "SslOptionsOnly" => new RabbitMqTransportOptions
        {
            ConnectionString = BaseUri,
            SslOptions = new SslOption
            {
                Enabled = true,
                ServerName = "broker.example",
                AcceptablePolicyErrors = SslPolicyErrors.None,
            },
        },
        "RecoverySettings" => new RabbitMqTransportOptions
        {
            ConnectionString = BaseUri,
            AutomaticRecoveryEnabled = false,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(7),
        },
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown scenario."),
    };

    private static RabbitMqRequestClientFactory CreateRequestClientFactory(RabbitMqTransportOptions options) =>
        new(
            options,
            Substitute.For<ISerializerResolver>(),
            Substitute.For<IDeserializerResolver>(),
            Substitute.For<IExchangeResolver>(),
            Substitute.For<IRoutingKeyResolver>(),
            new RabbitMqHeaderMapper(),
            NullLoggerFactory.Instance);
}
