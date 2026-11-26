#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask is a known false positive
using System.Net.Security;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Characterizes how <c>EnsureConnectedAsync</c> builds the <see cref="ConnectionFactory"/> it hands to the
/// connection seam: URI parts, recovery settings, TLS precedence and library defaults left untouched.
/// </summary>
public sealed class RabbitMqTransportAdapterConnectionFactoryCharacterizationTests
{
    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    private static RabbitMqTransportAdapter CreateAdapter(RabbitMqTransportOptions options)
    {
        var adapter = new RabbitMqTransportAdapter(options, NullLogger<RabbitMqTransportAdapter>.Instance);
        adapter.CreateConnection = (_, _) => Task.FromException<IConnection>(
            new InvalidOperationException("CreateConnection seam not configured by this test."));
        return adapter;
    }

    private static IConnection CreateOpenConnection()
    {
        IConnection connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        connection.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
        connection.CloseAsync(
                Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        connection.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        return connection;
    }

    // EnsureConnectedAsync is private; the call is made through reflection, like the neighbouring adapter tests.
    private static Task InvokeEnsureConnectedAsync(RabbitMqTransportAdapter adapter, CancellationToken cancellationToken) =>
        (Task)typeof(RabbitMqTransportAdapter)
            .GetMethod("EnsureConnectedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(adapter, [cancellationToken])!;

    // Captures the factory the adapter hands to the CreateConnection seam.
    private static async Task<ConnectionFactory> CaptureFactoryAsync(RabbitMqTransportOptions options)
    {
        await using RabbitMqTransportAdapter adapter = CreateAdapter(options);
        ConnectionFactory? captured = null;
        adapter.CreateConnection = (factory, _) =>
        {
            captured = factory;
            return Task.FromResult(CreateOpenConnection());
        };

        await InvokeEnsureConnectedAsync(adapter, CancellationToken.None).WaitAsync(Guard);

        captured.Should().NotBeNull();
        return captured!;
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithConnectionString_FactoryCarriesUriHostPortAndVirtualHost()
    {
        // Arrange
        var options = new RabbitMqTransportOptions { ConnectionString = "amqp://guest:guest@rabbit.example:5673/vh" };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        factory.HostName.Should().Be("rabbit.example");
        factory.Port.Should().Be(5673);
        factory.VirtualHost.Should().Be("vh");
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithDefaultOptions_FactoryEnablesAutomaticRecoveryWithFiveSecondInterval()
    {
        // Arrange — documents the default values; the library defaults are identical, so this is not a mutation detector.
        var options = new RabbitMqTransportOptions { ConnectionString = "amqp://guest:guest@rabbit.example:5672/" };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        factory.AutomaticRecoveryEnabled.Should().BeTrue();
        factory.NetworkRecoveryInterval.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithCustomRecoveryOptions_FactoryCarriesRecoverySettings()
    {
        // Arrange
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://guest:guest@rabbit.example:5672/",
            AutomaticRecoveryEnabled = false,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(17),
        };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        factory.AutomaticRecoveryEnabled.Should().BeFalse();
        factory.NetworkRecoveryInterval.Should().Be(TimeSpan.FromSeconds(17));
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithConfigureTlsOnAmqpUri_FactorySslEnabledWithUriHostAsServerName()
    {
        // Arrange — an amqp:// scheme does not enable TLS by itself, so only the adapter can switch it on.
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://user:pw@broker.example:5672/",
            ConfigureTls = _ => { },
        };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        factory.Ssl.Enabled.Should().BeTrue();
        factory.Ssl.ServerName.Should().Be("broker.example");
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithConfigureTlsCertificate_FactorySslCarriesCertificatePathAndPassphrase()
    {
        // Arrange
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://user:pw@broker.example:5672/",
            ConfigureTls = t => t
                .WithCertificate("/certs/client.pfx", "secret")
                .WithServerValidation(SslPolicyErrors.RemoteCertificateChainErrors),
        };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        factory.Ssl.CertPath.Should().Be("/certs/client.pfx");
        factory.Ssl.CertPassphrase.Should().Be("secret");
        factory.Ssl.AcceptablePolicyErrors.Should().Be(SslPolicyErrors.RemoteCertificateChainErrors);
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithConfigureTlsAndSslOptionsOnAmqps_ConfigureTlsTakesPrecedenceWithStrictPolicy()
    {
        // Arrange
        var legacy = new SslOption { Enabled = true, ServerName = "other-host" };
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqps://guest:guest@broker.example:5671/",
            SslOptions = legacy,
            ConfigureTls = _ => { },
        };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        ReferenceEquals(factory.Ssl, legacy).Should().BeFalse();
        factory.Ssl.Enabled.Should().BeTrue();
        factory.Ssl.ServerName.Should().Be("broker.example");
        factory.Ssl.AcceptablePolicyErrors.Should().Be(SslPolicyErrors.None);
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithSslOptionsOnly_FactoryUsesSameSslOptionInstance()
    {
        // Arrange
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://guest:guest@broker.example:5672/",
            SslOptions = new SslOption { Enabled = true, ServerName = "broker.example" },
        };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        ReferenceEquals(factory.Ssl, options.SslOptions).Should().BeTrue();
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithAmqpsSchemeWithoutTlsConfig_FactorySslEnabledByUriSchemeWithRelaxedNameCheck()
    {
        // Arrange
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqps://guest:guest@broker.example:5671/",
        };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        // Characterization: known relaxed default. The library's Uri setter enables TLS for amqps and tolerates a
        // host name mismatch; the adapter only logs a warning that wrongly suggests TLS is off.
        factory.Ssl.Enabled.Should().BeTrue();
        factory.Ssl.ServerName.Should().Be("broker.example");
        factory.Ssl.AcceptablePolicyErrors.Should().Be(SslPolicyErrors.RemoteCertificateNameMismatch);
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithCredentialOverridesAndTls_FactoryCarriesBoth()
    {
        // Arrange
        // Distinct from EnsureConnectedAsync_WhenCredentialOverridesSet_FactoryUsesOverridesInsteadOfUriCredentials:
        // overrides and TLS land in the same factory.
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://guest:guest@broker.example:5672/",
            UsernameOverride = "svc",
            PasswordOverride = "not-a-real-password",
            ConfigureTls = _ => { },
        };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        factory.UserName.Should().Be("svc");
        factory.Password.Should().Be("not-a-real-password");
        factory.Ssl.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task EnsureConnectedAsync_Always_FactorySetsConsumeClientProvidedName()
    {
        // Arrange
        var options = new RabbitMqTransportOptions { ConnectionString = "amqp://guest:guest@rabbit.example:5672/" };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        factory.ClientProvidedName.Should().Be("BareWire-consume");
    }

    [Fact]
    public async Task EnsureConnectedAsync_WithCustomConnectionTimeout_FactoryKeepsLibraryDefaultConnectionTimeout()
    {
        // Arrange
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://guest:guest@rabbit.example:5672/",
            ConnectionTimeout = TimeSpan.FromSeconds(7),
        };

        // Act
        ConnectionFactory factory = await CaptureFactoryAsync(options);

        // Assert
        // Characterization: ConnectionTimeout is not mapped to the factory today.
        factory.RequestedConnectionTimeout.Should().Be(new ConnectionFactory().RequestedConnectionTimeout);
    }
}
