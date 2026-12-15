using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrderWorkflow;

public sealed record ProductView(int Id, string Sku, string Name, int CategoryId, int BrandId, long PriceCents, long WeightGrams, long Available)
{
    public static ProductView From(Product p, long available) =>
        new(p.Id, p.Sku, p.Name, p.CategoryId, p.BrandId, p.PriceCents, p.WeightGrams, available);
}

public sealed record SearchResponse(long Total, long Page, int PageSize, IReadOnlyList<Product> Items);

public sealed record CartView(
    long CartId, int CustomerId, string Region,
    IReadOnlyList<PricedLine> Lines, long MerchandiseCents, string? CouponCode, long CouponDiscountCents,
    long ShippingCents, long TaxCents, long TotalCents, long TotalWeightGrams)
{
    public static CartView From(Cart cart, Quote q) =>
        new(cart.Id, cart.CustomerId, cart.Region, q.Lines, q.MerchandiseCents, q.CouponCode, q.CouponDiscountCents,
            q.ShippingCents, q.TaxCents, q.TotalCents, q.TotalWeightGrams);
}

public sealed record OrderView(
    long OrderId, int CustomerId, string Region, string Status, string? AuthorizationId,
    IReadOnlyList<PricedLine> Lines, long MerchandiseCents, string? CouponCode, long CouponDiscountCents,
    long ShippingCents, long TaxCents, long TotalCents, long TotalWeightGrams)
{
    public static OrderView From(Order o)
    {
        var q = o.Quote;
        return new(o.Id, o.CustomerId, o.Region, o.Status, o.AuthorizationId, q.Lines, q.MerchandiseCents, q.CouponCode,
            q.CouponDiscountCents, q.ShippingCents, q.TaxCents, q.TotalCents, q.TotalWeightGrams);
    }
}

public sealed record ErrorBody(string Error);

public sealed record InsufficientStockBody(string Error, IReadOnlyList<int> ProductIds);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(Product))]
[JsonSerializable(typeof(ProductView))]
[JsonSerializable(typeof(SearchResponse))]
[JsonSerializable(typeof(CartView))]
[JsonSerializable(typeof(OrderView))]
[JsonSerializable(typeof(ErrorBody))]
[JsonSerializable(typeof(InsufficientStockBody))]
[JsonSerializable(typeof(SalesReportView))]
[JsonSerializable(typeof(StatsView))]
[JsonSerializable(typeof(PaymentRequest))]
internal sealed partial class AppJsonContext : JsonSerializerContext;

/// <summary>Strict request-body value helpers (section 5.0 rule 4).</summary>
public static class JsonInput
{
    /// <summary>True when the element is a JSON number written as an integer (no fraction or exponent) that fits in 64 bits.</summary>
    public static bool TryGetInteger(JsonElement element, out long value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Number) return false;
        var raw = element.GetRawText();
        if (raw.AsSpan().IndexOfAny('.', 'e', 'E') >= 0) return false;
        return element.TryGetInt64(out value);
    }

    public static bool TryGetInteger(JsonElement obj, string name, long min, long max, out long value)
    {
        value = 0;
        return obj.TryGetProperty(name, out var e) && TryGetInteger(e, out value) && value >= min && value <= max;
    }
}
