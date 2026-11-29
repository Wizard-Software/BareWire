using System.Text;
using AwesomeAssertions;
using BareWire.Transport.RabbitMQ.Internal;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// The broker reports its version in the connection's server properties as bytes. The reader must turn that into a
/// <see cref="Version"/> or into <see langword="null"/>, and never throw or echo what the broker sent.
/// </summary>
public sealed class RabbitMqBrokerVersionTests
{
    private static Dictionary<string, object?> Properties(object? version) => new() { ["version"] = version };

    [Theory]
    [InlineData("4.4.0", "4.4.0")]
    [InlineData("4.4.0-rc.1", "4.4.0")]
    [InlineData("3.13.7", "3.13.7")]
    [InlineData("4.3", "4.3")]
    [InlineData("4.4.0+build.5", "4.4.0")]
    public void Read_WhenVersionBytes_ParsesLeadingSegment(string raw, string expected)
    {
        Version? version = RabbitMqBrokerVersion.Read(Properties(Encoding.UTF8.GetBytes(raw)));

        version.Should().Be(Version.Parse(expected));
    }

    [Fact]
    public void Read_WhenVersionString_Parses()
    {
        RabbitMqBrokerVersion.Read(Properties("4.4.1")).Should().Be(new Version(4, 4, 1));
    }

    [Fact]
    public void Read_WhenVersionIsFourPartsLong_ReturnsNull()
    {
        RabbitMqBrokerVersion.Read(Properties("4.4.0.1")).Should().BeNull();
    }

    [Fact]
    public void Read_WhenPropertiesNull_ReturnsNull()
    {
        RabbitMqBrokerVersion.Read(null).Should().BeNull();
    }

    [Fact]
    public void Read_WhenVersionKeyMissing_ReturnsNull()
    {
        RabbitMqBrokerVersion.Read(new Dictionary<string, object?> { ["product"] = "RabbitMQ" }).Should().BeNull();
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("4")]
    [InlineData("4.")]
    [InlineData(".4.4")]
    [InlineData("4..4")]
    [InlineData("-4.4.0")]
    [InlineData("99999999999.1")]
    public void Read_WhenVersionGarbage_ReturnsNull(string raw)
    {
        RabbitMqBrokerVersion.Read(Properties(Encoding.UTF8.GetBytes(raw))).Should().BeNull();
        RabbitMqBrokerVersion.Read(Properties(raw)).Should().BeNull();
    }

    [Fact]
    public void Read_WhenVersionValueNull_ReturnsNull()
    {
        RabbitMqBrokerVersion.Read(Properties(null)).Should().BeNull();
    }

    [Fact]
    public void Read_WhenVersionValueHasUnsupportedType_ReturnsNull()
    {
        RabbitMqBrokerVersion.Read(Properties(42)).Should().BeNull();
    }

    [Fact]
    public void Read_WhenBytesAreNotAscii_ReturnsNull()
    {
        RabbitMqBrokerVersion.Read(Properties(Encoding.UTF8.GetBytes("4.4.0é"))).Should().BeNull();
    }

    [Fact]
    public void Read_WhenValueLongerThan64_ReturnsNull()
    {
        string tooLong = "4.4.0" + new string('x', 60);

        RabbitMqBrokerVersion.Read(Properties(Encoding.UTF8.GetBytes(tooLong))).Should().BeNull();
        RabbitMqBrokerVersion.Read(Properties(tooLong)).Should().BeNull();
    }

    [Fact]
    public void Read_WhenValueExactly64Characters_StillParses()
    {
        string raw = "4.4.0-" + new string('x', 58);

        RabbitMqBrokerVersion.Read(Properties(raw)).Should().Be(new Version(4, 4, 0));
    }
}
