using BareWire.Transport.RabbitMQ.Configuration;
using RabbitMQ.Client;

namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>
/// The single place that builds a <see cref="ConnectionFactory"/> for every broker connection of this transport —
/// the adapter's consume and publish connections and the request client's own connection: URI, recovery,
/// credential overrides, TLS and the client-provided connection name. Every connection goes through it, so all of
/// them carry identical credentials and TLS parameters.
/// </summary>
internal static class RabbitMqConnectionFactoryBuilder
{
    /// <summary>
    /// Builds a connection factory from the transport options.
    /// </summary>
    /// <param name="options">The transport options.</param>
    /// <param name="clientProvidedName">The connection name shown by the broker (its management UI).</param>
    /// <param name="amqpsWithoutTlsConfig">
    /// <see langword="true"/> when the URI uses the <c>amqps</c> scheme but neither <c>ConfigureTls</c> nor
    /// <c>SslOptions</c> is configured, so the caller can log the warning (the builder has no logger).
    /// </param>
    /// <returns>A new factory; nothing is cached.</returns>
    internal static ConnectionFactory Build(
        RabbitMqTransportOptions options, string clientProvidedName, out bool amqpsWithoutTlsConfig)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(clientProvidedName);

        amqpsWithoutTlsConfig = false;

        var uri = new Uri(options.ConnectionString);

        var factory = new ConnectionFactory
        {
            Uri = uri,
            AutomaticRecoveryEnabled = options.AutomaticRecoveryEnabled,
            NetworkRecoveryInterval = options.NetworkRecoveryInterval,
            ClientProvidedName = clientProvidedName,
        };

        // Must follow the initializer: the Uri setter copies the URI user info into UserName/Password.
        RabbitMqConnectionCredentials.ApplyOverrides(factory, options);

        if (options.ConfigureTls is not null)
        {
            string serverName = uri.Host;
            var tlsConfigurator = new RabbitMqTlsConfigurator();
            options.ConfigureTls(tlsConfigurator);
            factory.Ssl = tlsConfigurator.Build(serverName);
        }
        else if (options.SslOptions is not null)
        {
            factory.Ssl = options.SslOptions;
        }
        else if (uri.Scheme.Equals("amqps", StringComparison.OrdinalIgnoreCase))
        {
            amqpsWithoutTlsConfig = true;
        }

        return factory;
    }
}
