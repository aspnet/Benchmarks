using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrderWorkflow;

public sealed record ErrorBody(string Error);

public sealed record InsufficientStockBody(string Error, List<int> ProductIds);

public sealed record ProductWithAvailability(
    int Id, string Sku, string Name, int CategoryId, int BrandId, long PriceCents, long WeightGrams, long Available);

public sealed record CartView(
    long CartId,
    int CustomerId,
    string Region,
    List<PricedLine> Lines,
    long MerchandiseCents,
    string? CouponCode,
    long CouponDiscountCents,
    long ShippingCents,
    long TaxCents,
    long TotalCents,
    long TotalWeightGrams)
{
    public static CartView From(Cart cart, Quote q) => new(
        cart.Id, cart.CustomerId, cart.Region, q.Lines, q.MerchandiseCents, q.CouponCode, q.CouponDiscountCents,
        q.ShippingCents, q.TaxCents, q.TotalCents, q.TotalWeightGrams);
}

public sealed record OrderView(
    long OrderId,
    int CustomerId,
    string Region,
    string Status,
    string? AuthorizationId,
    List<PricedLine> Lines,
    long MerchandiseCents,
    string? CouponCode,
    long CouponDiscountCents,
    long ShippingCents,
    long TaxCents,
    long TotalCents,
    long TotalWeightGrams)
{
    public static OrderView From(Order order, string status) => new(
        order.OrderId, order.CustomerId, order.Region, status, order.AuthorizationId, order.Quote.Lines,
        order.Quote.MerchandiseCents, order.Quote.CouponCode, order.Quote.CouponDiscountCents, order.Quote.ShippingCents,
        order.Quote.TaxCents, order.Quote.TotalCents, order.Quote.TotalWeightGrams);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(ErrorBody))]
[JsonSerializable(typeof(InsufficientStockBody))]
[JsonSerializable(typeof(ProductWithAvailability))]
[JsonSerializable(typeof(SearchResult))]
[JsonSerializable(typeof(CartView))]
[JsonSerializable(typeof(OrderView))]
[JsonSerializable(typeof(SalesReportView))]
[JsonSerializable(typeof(StatsView))]
[JsonSerializable(typeof(PaymentRequest))]
internal sealed partial class AppJsonContext : JsonSerializerContext;

/// <summary>Strict helpers for reading request bodies with System.Text.Json.</summary>
internal static class JsonInput
{
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false };

    /// <summary>Parses a body that must be a JSON object; null when invalid.</summary>
    public static JsonDocument? ParseObject(ReadOnlyMemory<byte> body)
    {
        try
        {
            var doc = JsonDocument.Parse(body, Options);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                return doc;
            doc.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>True for a JSON number written without fraction or exponent.</summary>
    public static bool IsInteger(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Number)
            return false;
        var raw = e.GetRawText();
        return raw.IndexOfAny(['.', 'e', 'E']) < 0;
    }

    public static bool TryGetInteger(JsonElement obj, string name, long min, long max, out long value)
    {
        value = 0;
        return obj.TryGetProperty(name, out var e) && IsInteger(e) && e.TryGetInt64(out value) && value >= min && value <= max;
    }
}
