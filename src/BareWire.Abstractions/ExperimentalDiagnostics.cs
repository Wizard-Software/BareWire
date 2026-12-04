namespace BareWire.Abstractions;

/// <summary>
/// Diagnostic identifiers and the documentation URL format used to mark experimental BareWire APIs with
/// <see cref="System.Diagnostics.CodeAnalysis.ExperimentalAttribute"/>.
/// </summary>
public static class ExperimentalDiagnostics
{
    /// <summary>
    /// Diagnostic identifier of the native RabbitMQ delivery-time strategy of delayed redelivery
    /// (format: prefix <c>BWEXP</c> followed by a four-digit decision number).
    /// </summary>
    public const string DelayedRedeliveryNativeDeliveryTime = "BWEXP0043";

    /// <summary>
    /// The <c>UrlFormat</c> value for <see cref="System.Diagnostics.CodeAnalysis.ExperimentalAttribute"/>;
    /// <c>{0}</c> is replaced by the diagnostic identifier.
    /// </summary>
    public const string UrlFormat = "https://barewire.wizardsoftware.pl/articles/experimental-diagnostics.html#{0}";
}
