namespace OrderWorkflow;

public sealed class ConfigException(string message) : Exception(message);

/// <summary>Validated service configuration (section 8).</summary>
public sealed record AppConfig(
    int Port,
    Uri PaymentAuthorizeUri,
    int CatalogSize,
    int CartCapacity,
    int OrderCapacity)
{
    public static AppConfig FromEnvironment(Func<string, string?> getEnv)
    {
        var port = ParseInt(getEnv, "PORT", 8080, 1, 65535);
        var catalogSize = ParseInt(getEnv, "CATALOG_SIZE", 100000, 1, 999999);
        var cartCapacity = ParseInt(getEnv, "CART_CAPACITY", 50000, 1, 10000000);
        var orderCapacity = ParseInt(getEnv, "ORDER_CAPACITY", 100000, 1, 10000000);
        var paymentUri = ParsePaymentUrl(getEnv("PAYMENT_URL"));
        return new AppConfig(port, paymentUri, catalogSize, cartCapacity, orderCapacity);
    }

    public static Uri ParsePaymentUrl(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            throw new ConfigException("PAYMENT_URL is required (absolute http:// URL)");
        if (raw.Contains('?') || raw.Contains('#'))
            throw new ConfigException($"PAYMENT_URL must not contain a query string or fragment: '{raw}'");
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp || string.IsNullOrEmpty(uri.Host))
            throw new ConfigException($"PAYMENT_URL must be an absolute http:// URL: '{raw}'");
        var baseUrl = raw.EndsWith('/') ? raw[..^1] : raw;
        if (!Uri.TryCreate(baseUrl + "/authorize", UriKind.Absolute, out var authorize))
            throw new ConfigException($"PAYMENT_URL is not a valid URL: '{raw}'");
        return authorize;
    }

    private static int ParseInt(Func<string, string?> getEnv, string name, int defaultValue, int min, int max)
    {
        var raw = getEnv(name);
        if (raw is null)
            return defaultValue;
        if (raw.Length is 0 or > 9 || !raw.All(char.IsAsciiDigit))
            throw new ConfigException($"{name} must be an integer in {min}..{max}, got '{raw}'");
        var value = int.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
        if (value < min || value > max)
            throw new ConfigException($"{name} must be an integer in {min}..{max}, got '{raw}'");
        return value;
    }
}
