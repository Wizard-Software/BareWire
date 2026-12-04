using System.Text.RegularExpressions;

namespace BareWire.Samples.DelayedRedelivery.Services;

/// <summary>Input validation for <c>POST /shipments</c>.</summary>
internal static partial class ShipmentRequestRules
{
    internal const int MaxOutageSeconds = 3600;

    // \z (not $): "$" would also accept a trailing newline.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 .,'-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DestinationPattern();

    /// <summary>Returns an empty dictionary when valid; otherwise field name to messages.</summary>
    public static Dictionary<string, string[]> Validate(string? destination, int outageSeconds)
    {
        Dictionary<string, string[]> errors = [];

        if (destination is null || !DestinationPattern().IsMatch(destination))
        {
            errors["destination"] =
            [
                "Destination must be 1-64 characters: letters, digits, spaces and . , ' - (starting with a letter or digit).",
            ];
        }

        if (outageSeconds is < 0 or > MaxOutageSeconds)
        {
            errors["outageSeconds"] = [$"outageSeconds must be between 0 and {MaxOutageSeconds}."];
        }

        return errors;
    }
}
