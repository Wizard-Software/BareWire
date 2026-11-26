using AwesomeAssertions;
using BareWire.DelayedRedelivery;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryCounterTests
{
    [Theory]
    [InlineData(null, 3, 0)]
    [InlineData("", 3, 0)]
    [InlineData("   ", 3, 0)]
    [InlineData("abc", 3, 0)]
    [InlineData("1.5", 3, 0)]
    [InlineData("-1", 3, 0)]
    [InlineData("-99999999999", 3, 0)] // a sign is outside the grammar
    [InlineData(" 2 ", 3, 0)] // padding is outside the grammar
    [InlineData("+2", 3, 0)] // a sign is outside the grammar
    [InlineData("2x", 3, 0)] // a late non-digit still yields 0
    [InlineData("99999999999x", 3, 0)] // saturation never hides a late non-digit
    [InlineData("٢", 3, 0)] // ARABIC-INDIC DIGIT TWO is not an ASCII digit
    [InlineData("2\0", 3, 0)] // embedded NUL
    [InlineData("0", 3, 0)]
    [InlineData("2", 3, 2)]
    [InlineData("002", 3, 2)] // leading zeros are digits
    [InlineData("3", 3, 3)]
    [InlineData("99", 3, 3)]
    [InlineData("2147483647", 3, 3)] // int.MaxValue
    [InlineData("2147483648", 3, 3)] // int.MaxValue + 1 saturates, no overflow
    [InlineData("99999999999", 3, 3)] // beyond int range, all digits -> last level
    [InlineData("4294967296", 3, 3)] // 2^32: a wrapping int accumulator would yield 0
    [InlineData("4294967298", 3, 3)] // 2^32 + 2: a wrapping int accumulator would yield 2
    [InlineData("18446744073709551616", 3, 3)] // 2^64: a wrapping long accumulator would yield 0
    [InlineData("18446744073709551618", 3, 3)] // 2^64 + 2
    [InlineData("2147483647", int.MaxValue, int.MaxValue)]
    [InlineData("2147483648", int.MaxValue, int.MaxValue)]
    [InlineData("5", 0, 0)] // zero levels
    public void Read_WithRawValue_ReturnsClampedCount(string? raw, int max, int expected)
        => DelayedRedeliveryCounter.Read(raw, max).Should().Be(expected);

    [Theory]
    [InlineData("2", 3, 2)]
    [InlineData("abc", 3, 0)]
    [InlineData("99999999999", 3, 3)]
    public void Read_WithSpan_ReturnsSameResultAsString(string raw, int max, int expected)
        => DelayedRedeliveryCounter.Read(raw.AsSpan(), max).Should().Be(expected);

    [Fact]
    public void Read_WhenMaxValueNegative_ThrowsArgumentOutOfRangeException()
    {
        Action act = () => DelayedRedeliveryCounter.Read("1", -1);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Read_WithVeryLongDigitString_SaturatesWithoutThrowing()
    {
        DelayedRedeliveryCounter.Read(new string('9', 10_000), 3).Should().Be(3);
    }

    [Fact]
    public void Read_WithVeryLongDigitStringEndingInNonDigit_ReturnsZero()
    {
        DelayedRedeliveryCounter.Read(new string('9', 10_000) + "x", 3).Should().Be(0);
    }

    [Fact]
    public void Read_InHotPath_DoesNotAllocate()
    {
        string[] inputs = ["2", "99999999999", "abc"];
        long sink = 0;

        for (int i = 0; i < 100; i++)
        {
            sink += DelayedRedeliveryCounter.Read(inputs[i % 3], 3);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            sink += DelayedRedeliveryCounter.Read(inputs[i % 3], 3);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.Should().Be(0);
        sink.Should().BeGreaterThan(0);
    }
}
