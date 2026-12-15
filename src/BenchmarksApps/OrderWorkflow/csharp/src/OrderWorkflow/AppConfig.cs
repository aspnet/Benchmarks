namespace OrderWorkflow;

/// <summary>Validated service configuration (section 8).</summary>
public sealed record AppConfig(int Port, string PaymentUrl, int CatalogSize, int CartCapacity, int OrderCapacity)
{
    /// <summary>The full URL of the payment authorize endpoint.</summary>
    public string AuthorizeUrl => PaymentUrl + "/authorize";

    /// <summary>
    /// Reads and validates configuration from a variable lookup. Returns null and
    /// sets <paramref name="error"/> when any value is missing or invalid.
    /// </summary>
    public static AppConfig? TryLoad(Func<string, string?> getVariable, out string error)
    {
        error = "";
        if (!TryReadInt(getVariable, "PORT", 8080, 1, 65535, out var port, ref error)) return null;
        if (!TryReadInt(getVariable, "CATALOG_SIZE", 100000, 1, 999999, out var catalogSize, ref error)) return null;
        if (!TryReadInt(getVariable, "CART_CAPACITY", 50000, 1, 10000000, out var cartCapacity, ref error)) return null;
        if (!TryReadInt(getVariable, "ORDER_CAPACITY", 100000, 1, 10000000, out var orderCapacity, ref error)) return null;

        var paymentUrl = getVariable("PAYMENT_URL");
        if (string.IsNullOrEmpty(paymentUrl))
        {
            error = "PAYMENT_URL is required (absolute http:// URL)";
            return null;
        }
        var normalized = NormalizePaymentUrl(paymentUrl);
        if (normalized is null)
        {
            error = $"PAYMENT_URL '{paymentUrl}' is invalid: expected an absolute http:// URL without query string or fragment";
            return null;
        }
        return new AppConfig(port, normalized, catalogSize, cartCapacity, orderCapacity);
    }

    /// <summary>Validates a payment base URL and strips one trailing slash.</summary>
    public static string? NormalizePaymentUrl(string value)
    {
        if (value.Contains('?') || value.Contains('#') || value.Any(char.IsWhiteSpace)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp || string.IsNullOrEmpty(uri.Host)) return null;
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return null;
        return value.EndsWith('/') ? value[..^1] : value;
    }

    private static bool TryReadInt(Func<string, string?> getVariable, string name, int defaultValue, int min, int max, out int value, ref string error)
    {
        var raw = getVariable(name);
        if (raw is null)
        {
            value = defaultValue;
            return true;
        }
        if (raw.Length is > 0 and <= 9 && raw.All(char.IsAsciiDigit) && int.TryParse(raw, out value) && value >= min && value <= max)
        {
            return true;
        }
        value = 0;
        error = $"{name} '{raw}' is invalid: expected an integer in {min}..{max}";
        return false;
    }
}
