namespace BareWire.Outbox.EntityFramework.Internal;

// Local copy of the core delayed-redelivery counter grammar: the core counter parser is internal to the core
// assembly and not visible to the outbox, so the grammar is repeated here and pinned against it by a cross test.
// One or more ASCII digits and nothing else; the value is positive when at least one digit is not '0'.
// Overflow cannot turn a positive value into zero because no number is accumulated.
internal static class DelayedRedeliveryCountReader
{
    internal static bool IsPositive(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        bool positive = false;
        foreach (char c in value)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }

            if (c != '0')
            {
                positive = true;
            }
        }

        return positive;
    }
}
