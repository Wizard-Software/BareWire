using System.Net.Security;
using AwesomeAssertions;
using BareWire.Abstractions.Routing;
using BareWire.Abstractions.Serialization;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Verifies that the connection factory built by <see cref="RabbitMqRequestClientFactory"/> carries the same
/// URI, credential, recovery and TLS settings as the adapter's connections. All expected values are literals
/// of the scenario, so a regression in the shared builder turns these tests red.
/// </summary>
public sealed class RabbitMqRequestClientFactoryConnectionParityTests
{
    // Obviously fake secrets; never WithMutualAuthentication() (it would load a certificate file from disk).
    private const string UriUser = "uri-user";
    private const string UriPassword = "not-a-real-uri-password";
    private const string OverrideUser = "override-user";
    private const string OverridePassword = "not-a-real-password";
    private const string CertPassphrase = "not-a-real-passphrase";
    private const string CertPath = "not-a-real-cert.pfx";
    private const string BaseUri = "amqp://uri-user:not-a-real-uri-password@broker.example:5671/vh";
    private const string AmqpsUri = "amqps://uri-user:not-a-real-uri-password@broker.example:5671/vh";
    private const string AmqpsLocalUri = "amqps://uri-user:not-a-real-uri-password@localhost:5671";

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static RabbitMqRequestClientFactory CreateFactory(
        RabbitMqTransportOptions options, ILoggerFactory? loggerFactory = null) =>
        new(
            options,
            Substitute.For<ISerializerResolver>(),
            Substitute.For<IDeserializerResolver>(),
            Substitute.For<IExchangeResolver>(),
            Substitute.For<IRoutingKeyResolver>(),
            new RabbitMqHeaderMapper(),
            loggerFactory ?? NullLoggerFactory.Instance);

    private static void ConfigureCertificate(BareWire.Abstractions.Configuration.ITlsConfigurator tls) =>
        tls.WithCertificate(CertPath, CertPassphrase);

    private static (ILoggerFactory Factory, CapturingLogger Logger) CreateCapturingLoggerFactory()
    {
        var logger = new CapturingLogger();
        ILoggerFactory loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);
        return (loggerFactory, logger);
    }

    // ── URI and credentials ───────────────────────────────────────────────────

    [Fact]
    public async Task BuildConnectionFactory_WithUriCredentials_UsesUriUserInfo()
    {
        var options = new RabbitMqTransportOptions { ConnectionString = BaseUri };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        built.HostName.Should().Be("broker.example");
        built.Port.Should().Be(5671);
        built.VirtualHost.Should().Be("vh");
        built.UserName.Should().Be(UriUser);
        built.Password.Should().Be(UriPassword);
        built.ClientProvidedName.Should().Be("BareWire-request");
    }

    [Fact]
    public async Task BuildConnectionFactory_WithCredentialOverrides_UsesOverridesNotUriUserInfo()
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = BaseUri,
            UsernameOverride = OverrideUser,
            PasswordOverride = OverridePassword,
        };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        built.UserName.Should().Be(OverrideUser);
        built.Password.Should().Be(OverridePassword);
        built.UserName.Should().NotBe(UriUser);
        built.Password.Should().NotBe(UriPassword);
    }

    // ── TLS ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task BuildConnectionFactory_WithConfigureTls_EnablesTlsForUriHost()
    {
        var options = new RabbitMqTransportOptions { ConnectionString = BaseUri, ConfigureTls = ConfigureCertificate };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        // Ssl.Certs is never read: with a non-empty CertPath the getter loads the certificate file lazily.
        built.Ssl.Enabled.Should().BeTrue();
        built.Ssl.ServerName.Should().Be("broker.example");
        built.Ssl.CertPath.Should().Be(CertPath);
        built.Ssl.CertPassphrase.Should().Be(CertPassphrase);
        built.Ssl.AcceptablePolicyErrors.Should().Be(SslPolicyErrors.None);
        built.Ssl.CertificateValidationCallback.Should().BeNull();
    }

    [Fact]
    public async Task BuildConnectionFactory_WithConfigureTlsWithoutCertificate_LeavesCertsUnset()
    {
        var options = new RabbitMqTransportOptions { ConnectionString = BaseUri, ConfigureTls = _ => { } };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        built.Ssl.Enabled.Should().BeTrue();
        built.Ssl.ServerName.Should().Be("broker.example");
        string.IsNullOrEmpty(built.Ssl.CertPath).Should().BeTrue();
        built.Ssl.Certs.Should().BeNull();
    }

    [Fact]
    public async Task BuildConnectionFactory_WithConfigureTlsAndSslOptions_PrefersConfigureTls()
    {
        var sslOptions = new SslOption { Enabled = true, ServerName = "other.example" };
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = BaseUri,
            ConfigureTls = ConfigureCertificate,
            SslOptions = sslOptions,
        };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        ReferenceEquals(built.Ssl, options.SslOptions).Should().BeFalse();
        built.Ssl.ServerName.Should().Be("broker.example");
        built.Ssl.CertPath.Should().Be(CertPath);
    }

    [Fact]
    public async Task BuildConnectionFactory_WithRecoverySettings_CopiesRecoverySettings()
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = BaseUri,
            AutomaticRecoveryEnabled = false,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(7),
        };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        built.AutomaticRecoveryEnabled.Should().BeFalse();
        built.NetworkRecoveryInterval.Should().Be(TimeSpan.FromSeconds(7));
    }

    [Fact]
    public async Task BuildConnectionFactory_WithAmqpsConfigureTlsAndOverrides_UsesStrictPolicyAndOverrides()
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = AmqpsUri,
            ConfigureTls = ConfigureCertificate,
            UsernameOverride = OverrideUser,
            PasswordOverride = OverridePassword,
        };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        built.Ssl.Enabled.Should().BeTrue();
        built.Ssl.ServerName.Should().Be("broker.example");
        built.Ssl.AcceptablePolicyErrors.Should().Be(SslPolicyErrors.None);
        built.Ssl.CertificateValidationCallback.Should().BeNull();
        built.UserName.Should().Be(OverrideUser);
        built.Password.Should().Be(OverridePassword);
    }

    // With amqps:// and no explicit TLS configuration the RabbitMQ client's own defaults apply. Since
    // RabbitMQ.Client 7.3.0 they verify the host name of the broker certificate; earlier versions did not.
    // The test pins that default so a change in the client library becomes visible.
    [Fact]
    public async Task BuildConnectionFactory_WithAmqpsOnly_VerifiesCertificateHostName()
    {
        var options = new RabbitMqTransportOptions { ConnectionString = AmqpsUri };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        built.Ssl.Enabled.Should().BeTrue();
        built.Ssl.ServerName.Should().Be(new Uri(AmqpsUri).Host);
        built.Ssl.AcceptablePolicyErrors.Should().Be(
            SslPolicyErrors.None,
            because: "a certificate issued for another host must not be accepted");
    }

    [Fact]
    public async Task BuildConnectionFactory_WithSslOptionsOnly_UsesSameSslOptionInstance()
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = BaseUri,
            SslOptions = new SslOption
            {
                Enabled = true,
                ServerName = "broker.example",
                AcceptablePolicyErrors = SslPolicyErrors.None,
            },
        };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        ReferenceEquals(built.Ssl, options.SslOptions).Should().BeTrue();
        built.Ssl.Enabled.Should().BeTrue();
        built.Ssl.ServerName.Should().Be("broker.example");
        built.Ssl.AcceptablePolicyErrors.Should().Be(SslPolicyErrors.None);
        built.Ssl.CertificateValidationCallback.Should().BeNull();
    }

    // ── Connection name ───────────────────────────────────────────────────────

    [Fact]
    public async Task BuildConnectionFactory_Always_SetsRequestClientProvidedName()
    {
        var options = new RabbitMqTransportOptions { ConnectionString = BaseUri };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        built.ClientProvidedName.Should().Be("BareWire-request");
    }

    // ── amqps warning ─────────────────────────────────────────────────────────

    [Fact]
    public async Task BuildConnectionFactory_WhenAmqpsWithoutTlsConfig_LogsWarning()
    {
        (ILoggerFactory loggerFactory, CapturingLogger logger) = CreateCapturingLoggerFactory();
        var options = new RabbitMqTransportOptions { ConnectionString = AmqpsLocalUri };
        await using var sut = CreateFactory(options, loggerFactory);

        _ = sut.BuildConnectionFactory();

        logger.Entries.Should().ContainSingle(
            e => e.Level == LogLevel.Warning && e.Message.Contains("amqps", StringComparison.Ordinal));
        logger.Entries.Should().NotContain(e => e.Message.Contains(UriPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildConnectionFactory_WhenCalledRepeatedlyWithAmqpsWithoutTlsConfig_LogsWarningOnce()
    {
        (ILoggerFactory loggerFactory, CapturingLogger logger) = CreateCapturingLoggerFactory();
        var options = new RabbitMqTransportOptions { ConnectionString = AmqpsLocalUri };
        await using var sut = CreateFactory(options, loggerFactory);

        _ = sut.BuildConnectionFactory();
        _ = sut.BuildConnectionFactory();
        _ = sut.BuildConnectionFactory();

        logger.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle();
        logger.Entries.Should().NotContain(e => e.Message.Contains(UriPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildConnectionFactory_WhenAmqpWithoutTlsConfig_LogsNoWarning()
    {
        (ILoggerFactory loggerFactory, CapturingLogger logger) = CreateCapturingLoggerFactory();
        var options = new RabbitMqTransportOptions { ConnectionString = BaseUri };
        await using var sut = CreateFactory(options, loggerFactory);

        _ = sut.BuildConnectionFactory();

        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    // ── Hooks that must stay unset ────────────────────────────────────────────

    [Fact]
    public async Task BuildConnectionFactory_WithConfigureTls_LeavesCredentialsProviderAndCertificateHooksUnset()
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://uri-user:not-a-real-uri-password@broker.example:5672/vh",
            ConfigureTls = ConfigureCertificate,
        };
        await using var sut = CreateFactory(options);

        ConnectionFactory built = sut.BuildConnectionFactory();

        built.CredentialsProvider.Should().BeNull();
        built.Ssl.CertificateSelectionCallback.Should().BeNull();
        built.Ssl.ClientCertificateContext.Should().BeNull();
        built.Ssl.CertificateValidationCallback.Should().BeNull();

        // The reference factory exists only in test code; the library never constructs one outside its builder.
        built.AuthMechanisms.Select(m => m.GetType().FullName).Should().Equal(
            new ConnectionFactory().AuthMechanisms.Select(m => m.GetType().FullName));
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class CapturingLogger : ILogger
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add(new LogEntry(logLevel, formatter(state, exception)));
    }
}
