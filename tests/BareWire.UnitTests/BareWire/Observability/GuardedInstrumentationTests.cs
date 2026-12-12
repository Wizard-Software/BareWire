using System.Diagnostics;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace BareWire.UnitTests.Core.Observability;

public sealed class GuardedInstrumentationTests
{
    // Read from the interface: a member added to it later, also one with a default body, must be forwarded and guarded.
    public static TheoryData<string> Members =>
        [.. typeof(IBareWireInstrumentation).GetMethods().Select(static m => m.Name)];

    [Theory]
    [MemberData(nameof(Members))]
    public void EveryMember_InnerSucceeds_ForwardsTheArgumentsAndTheResult(string member)
    {
        using Activity expected = new("test");
        IBareWireInstrumentation inner = DispatchProxy.Create<IBareWireInstrumentation, InnerProxy>();
        InnerProxy proxy = (InnerProxy)(object)inner;
        proxy.Result = expected;
        MethodInfo method = typeof(IBareWireInstrumentation).GetMethod(member)!;
        object?[] arguments = CreateArguments(method);

        object? result = method.Invoke(new GuardedInstrumentation(inner, NullLogger.Instance), arguments);

        proxy.Calls.Should().ContainSingle().Which.Should().Be(member);
        proxy.Arguments.Should().Equal(arguments);
        result.Should().BeSameAs(method.ReturnType == typeof(void) ? null : expected);
    }

    [Theory]
    [MemberData(nameof(Members))]
    public void EveryMember_InnerThrows_DoesNotThrow(string member)
    {
        IBareWireInstrumentation inner = DispatchProxy.Create<IBareWireInstrumentation, InnerProxy>();
        InnerProxy proxy = (InnerProxy)(object)inner;
        proxy.Failure = new InvalidOperationException("listener failed");
        MethodInfo method = typeof(IBareWireInstrumentation).GetMethod(member)!;

        object? result = method.Invoke(
            new GuardedInstrumentation(inner, NullLogger.Instance), CreateArguments(method));

        proxy.Calls.Should().ContainSingle().Which.Should().Be(member);
        result.Should().BeNull();
    }

    [Fact]
    public void RecordPublish_KeepsFailing_LogsOnceAMinuteWithTheNumberOfFailures()
    {
        IBareWireInstrumentation inner = DispatchProxy.Create<IBareWireInstrumentation, InnerProxy>();
        ((InnerProxy)(object)inner).Failure = new InvalidOperationException("listener failed");
        FakeTimeProvider time = new();
        CollectingProvider provider = new();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(provider));
        GuardedInstrumentation guarded = new(inner, factory.CreateLogger("test"), time);

        for (int i = 0; i < 3; i++)
            guarded.RecordPublish("orders", "Order", 1);
        time.Advance(TimeSpan.FromMinutes(1));
        guarded.RecordPublish("orders", "Order", 1);

        provider.Messages.Should().HaveCount(2);
        provider.Messages[0].Should().Contain(nameof(InvalidOperationException)).And.Contain("(1 failure(s)");
        provider.Messages[1].Should().Contain("(3 failure(s)");
    }

    [Fact]
    public void NonThrowingLogger_OneProviderThrows_TheOtherStillReceivesTheEntry()
    {
        CollectingProvider healthy = new();
        using ILoggerFactory factory = LoggerFactory.Create(
            builder => builder.AddProvider(new CollectingProvider { Fails = true }).AddProvider(healthy));
        NonThrowingLogger logger = new(factory.CreateLogger("test"));

        if (logger.IsEnabled(LogLevel.Warning))
            logger.Log(LogLevel.Warning, default, "entry", null, static (state, _) => state);

        healthy.Messages.Should().Equal("entry");
    }

    private static object?[] CreateArguments(MethodInfo method)
        => [.. method.GetParameters().Select(static (parameter, index) => CreateArgument(parameter, index))];

    private static object? CreateArgument(ParameterInfo parameter, int index) => parameter.ParameterType switch
    {
        { } type when type == typeof(string) => $"{parameter.Name}-{index}",
        { } type when type == typeof(int) => index + 1,
        { } type when type == typeof(double) => index + 0.5,
        { } type when type == typeof(Guid) => Guid.NewGuid(),
        { } type when type == typeof(Activity) => null,
        { } type when type.IsAssignableFrom(typeof(Dictionary<string, string>)) => new Dictionary<string, string>(),
        { } type => throw new NotSupportedException($"Add a sample value for {type}."),
    };

    private sealed class CollectingProvider : ILoggerProvider, ILogger
    {
        internal List<string> Messages { get; } = [];

        internal bool Fails { get; init; }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel)
            => Fails ? throw new InvalidOperationException("provider failed") : true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (Fails)
                throw new InvalidOperationException("provider failed");

            Messages.Add(formatter(state, exception));
        }

        public void Dispose() { }
    }

    public class InnerProxy : DispatchProxy
    {
        internal List<string> Calls { get; } = [];

        internal object?[]? Arguments { get; private set; }

        internal Exception? Failure { get; set; }

        internal Activity? Result { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            Arguments = args;
            if (Failure is not null)
                throw Failure;

            return targetMethod.ReturnType == typeof(void) ? null : Result;
        }
    }
}
