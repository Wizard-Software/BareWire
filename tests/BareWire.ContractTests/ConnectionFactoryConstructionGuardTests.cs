using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Xunit;

namespace BareWire.ContractTests;

/// <summary>
/// Guards how broker connections are configured: every <c>ConnectionFactory</c> must come from the shared
/// builder, so TLS, credentials and recovery cannot diverge between connections. The scan reads the IL of the
/// library assemblies, so every source form of a construction (<c>new X()</c>, target-typed <c>new()</c>,
/// object initializers, lambdas, state machines) is seen.
/// </summary>
public sealed class ConnectionFactoryConstructionGuardTests
{
    private const string ClientAssemblyName = "RabbitMQ.Client";
    private const string ConnectionFactoryTypeName = "RabbitMQ.Client.ConnectionFactory";
    private const string TransportAssemblyName = "BareWire.Transport.RabbitMQ";
    private const string AllowedConstructingType =
        "BareWire.Transport.RabbitMQ.Internal.RabbitMqConnectionFactoryBuilder";
    private const string AmqpTcpEndpointTypeName = "RabbitMQ.Client.AmqpTcpEndpoint";
    private const string SslOptionTypeName = "RabbitMQ.Client.SslOption";
    private const string AllowedSslOptionConstructingType =
        "BareWire.Transport.RabbitMQ.Configuration.RabbitMqTlsConfigurator";
    private const string CredentialsProviderInterfaceName = "RabbitMQ.Client.ICredentialsProvider";
    private const string ValidationCallbackTypeName = "System.Net.Security.RemoteCertificateValidationCallback";
    private const string SelectionCallbackTypeName = "System.Net.Security.LocalCertificateSelectionCallback";

    private const BindingFlags AllDeclaredMembers =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
        | BindingFlags.DeclaredOnly;

    [Fact]
    public void ConnectionFactory_InLibraryAssemblies_IsConstructedOnlyBySharedBuilder()
    {
        // Built once per test call and passed to the decoder.
        Dictionary<ushort, OpCode> opCodes = BuildOpCodeTable();
        ushort newobj = unchecked((ushort)OpCodes.Newobj.Value);

        var connectionFactoryConstructors = new HashSet<string>(StringComparer.Ordinal);
        var amqpTcpEndpointConstructors = new HashSet<string>(StringComparer.Ordinal);
        var sslOptionConstructors = new HashSet<string>(StringComparer.Ordinal);
        var certificateCallbacks = new HashSet<string>(StringComparer.Ordinal);

        foreach (Assembly assembly in LoadScannedAssemblies())
        {
            string assemblyName = assembly.GetName().Name ?? string.Empty;
            Type[] types = FluentActions.Invoking(() => assembly.GetTypes())
                .Should().NotThrow(because: $"{assemblyName} must load all its types").Which;

            foreach (Type type in types)
            {
                string outermost = OutermostTypeName(type);
                Type[]? typeArgs = type.IsGenericType ? type.GetGenericArguments() : null;

                foreach (MethodBase method in EnumerateMethodsAndConstructors(type))
                {
                    byte[]? il = method.GetMethodBody()?.GetILAsByteArray();
                    if (il is null)
                    {
                        continue;
                    }

                    Type[]? methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;

                    foreach (int token in EnumerateNewobjTokens(il, opCodes, newobj))
                    {
                        string context = $"{assemblyName}/{type.FullName}/{method.Name}";
                        MethodBase? ctor = FluentActions
                            .Invoking(() => method.Module.ResolveMethod(token, typeArgs, methodArgs))
                            .Should().NotThrow(because: context).Which;
                        ctor.Should().NotBeNull(because: context);

                        for (Type? t = ctor!.DeclaringType; t is not null; t = t.BaseType)
                        {
                            if (string.Equals(t.FullName, ConnectionFactoryTypeName, StringComparison.Ordinal))
                            {
                                connectionFactoryConstructors.Add(outermost);
                            }
                            else if (string.Equals(t.FullName, AmqpTcpEndpointTypeName, StringComparison.Ordinal))
                            {
                                amqpTcpEndpointConstructors.Add(outermost);
                            }
                            else if (string.Equals(t.FullName, SslOptionTypeName, StringComparison.Ordinal))
                            {
                                sslOptionConstructors.Add(outermost);
                            }
                        }

                        string? constructed = ctor.DeclaringType?.FullName;
                        if (string.Equals(constructed, ValidationCallbackTypeName, StringComparison.Ordinal)
                            || string.Equals(constructed, SelectionCallbackTypeName, StringComparison.Ordinal))
                        {
                            certificateCallbacks.Add($"{outermost}::{method.Name}");
                        }
                    }
                }
            }
        }

        connectionFactoryConstructors.Should().BeEquivalentTo([AllowedConstructingType]);
        amqpTcpEndpointConstructors.Should().BeEmpty("a custom endpoint bypasses the shared builder");
        sslOptionConstructors.Should().BeEquivalentTo([AllowedSslOptionConstructingType]);
        certificateCallbacks.Should().BeEmpty(
            "TLS validation and certificate selection come only from the user's ConfigureTls or SslOptions, "
            + "never from a callback created by the library");
    }

    [Fact]
    public void LibraryTypes_DoNotImplementCredentialsProviderOrSubclassConnectionTypes()
    {
        var credentialsProviders = new HashSet<string>(StringComparer.Ordinal);
        var connectionTypeSubclasses = new HashSet<string>(StringComparer.Ordinal);

        foreach (Assembly assembly in LoadScannedAssemblies())
        {
            string assemblyName = assembly.GetName().Name ?? string.Empty;
            Type[] types = FluentActions.Invoking(() => assembly.GetTypes())
                .Should().NotThrow(because: $"{assemblyName} must load all its types").Which;

            foreach (Type type in types)
            {
                if (type.GetInterfaces().Any(i =>
                        string.Equals(i.FullName, CredentialsProviderInterfaceName, StringComparison.Ordinal)))
                {
                    credentialsProviders.Add(type.FullName ?? type.Name);
                }

                for (Type? b = type.BaseType; b is not null; b = b.BaseType)
                {
                    if (string.Equals(b.FullName, SslOptionTypeName, StringComparison.Ordinal)
                        || string.Equals(b.FullName, AmqpTcpEndpointTypeName, StringComparison.Ordinal))
                    {
                        connectionTypeSubclasses.Add(type.FullName ?? type.Name);
                        break;
                    }
                }
            }
        }

        credentialsProviders.Should().BeEmpty(
            "credentials come only from the connection URI or the credential overrides applied by the shared builder");
        connectionTypeSubclasses.Should().BeEmpty("a subclass of a connection type bypasses the shared builder");
    }

    [Fact]
    public void LibraryProjects_ReferencingRabbitMq_AreAllCoveredByConstructionScan()
    {
        string? repoRoot = FindRepositoryRoot(Path.GetDirectoryName(SourceFilePath()))
            ?? FindRepositoryRoot(AppContext.BaseDirectory);
        repoRoot.Should().NotBeNull("BareWire.slnx must be reachable from the test source file or the output directory");

        string[] projects = Directory
            .GetFiles(Path.Combine(repoRoot!, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => File.ReadAllText(p).Contains("RabbitMQ", StringComparison.Ordinal))
            .ToArray();
        projects.Should().NotBeEmpty("the RabbitMQ transport project itself must be found");

        foreach (string project in projects)
        {
            string assemblyFile = Path.GetFileNameWithoutExtension(project) + ".dll";
            File.Exists(Path.Combine(AppContext.BaseDirectory, assemblyFile)).Should().BeTrue(
                $"{project} uses RabbitMQ but is not referenced by the contract tests project, so the "
                + "ConnectionFactory construction scan cannot see it; add a ProjectReference to it.");
        }
    }

    private static string SourceFilePath([CallerFilePath] string path = "") => path;

    private static string? FindRepositoryRoot(string? start)
    {
        for (string? dir = start; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "BareWire.slnx")))
            {
                return dir;
            }
        }

        return null;
    }

    /// <summary>Library assemblies from the output directory that reference the RabbitMQ client.</summary>
    private static List<Assembly> LoadScannedAssemblies()
    {
        var scanned = new List<Assembly>();

        foreach (string file in Directory.GetFiles(AppContext.BaseDirectory, "BareWire*.dll"))
        {
            if (Path.GetFileNameWithoutExtension(file).EndsWith("Tests", StringComparison.Ordinal))
            {
                continue;
            }

            Assembly assembly = Assembly.LoadFrom(file);
            if (assembly.GetReferencedAssemblies().Any(r =>
                    string.Equals(r.Name, ClientAssemblyName, StringComparison.Ordinal)))
            {
                scanned.Add(assembly);
            }
        }

        scanned.Select(a => a.GetName().Name).Should().Contain(
            TransportAssemblyName, "the scan must include the transport assembly, or it proves nothing");
        return scanned;
    }

    private static string OutermostTypeName(Type type)
    {
        Type outermost = type;
        while (outermost.DeclaringType is not null)
        {
            outermost = outermost.DeclaringType;
        }

        return outermost.FullName ?? outermost.Name;
    }

    private static IEnumerable<MethodBase> EnumerateMethodsAndConstructors(Type type)
    {
        foreach (MethodBase method in type.GetMethods(AllDeclaredMembers))
        {
            yield return method;
        }

        foreach (MethodBase ctor in type.GetConstructors(AllDeclaredMembers))
        {
            yield return ctor;
        }
    }

    private static Dictionary<ushort, OpCode> BuildOpCodeTable()
    {
        var table = new Dictionary<ushort, OpCode>();
        foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is OpCode opCode)
            {
                table[unchecked((ushort)opCode.Value)] = opCode;
            }
        }

        return table;
    }

    /// <summary>Decodes every instruction and yields the metadata token of each <c>newobj</c>.</summary>
    private static IEnumerable<int> EnumerateNewobjTokens(
        byte[] il, Dictionary<ushort, OpCode> opCodes, ushort newobj)
    {
        int i = 0;
        while (i < il.Length)
        {
            ushort code = il[i++];
            if (code == 0xFE)
            {
                code = (ushort)(0xFE00 | il[i++]);
            }

            OpCode opCode = opCodes[code];
            int operandStart = i;

            switch (opCode.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    i += 1;
                    break;
                case OperandType.InlineVar:
                    i += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    i += 8;
                    break;
                case OperandType.InlineSwitch:
                    int count = BitConverter.ToInt32(il, i);
                    i += 4 + (4 * count);
                    break;
                default:
                    i += 4;
                    break;
            }

            if (code == newobj)
            {
                yield return BitConverter.ToInt32(il, operandStart);
            }
        }
    }
}
