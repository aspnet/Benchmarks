namespace OrderWorkflow;

public sealed record PricedLine(int ProductId, int Quantity, long UnitPriceCents, long GrossCents, long CategoryDiscountCents, long QuantityDiscountCents, long NetCents);

/// <summary>The priced fields shared by carts and orders (section 4).</summary>
public sealed record Quote(
    IReadOnlyList<PricedLine> Lines,
    long MerchandiseCents,
    string? CouponCode,
    long CouponDiscountCents,
    long ShippingCents,
    long TaxCents,
    long TotalCents,
    long TotalWeightGrams);

public static class Pricing
{
    public static readonly string[] Coupons = ["SAVE10", "SAVE20", "FREESHIP"];

    public static bool IsKnownCoupon(string code) => Array.IndexOf(Coupons, code) >= 0;

    /// <summary>Round half up for non-negative n.</summary>
    public static long Rhu(long n, long d) => (2 * n + d) / (2 * d);

    /// <param name="lines">(productId, quantity) pairs sorted by ascending productId.</param>
    public static Quote Price(Product[] products, IReadOnlyList<(int ProductId, int Quantity)> lines, string region, string? coupon)
    {
        var priced = new PricedLine[lines.Count];
        long merchandise = 0, weight = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var (productId, quantity) = lines[i];
            var p = products[productId];
            var gross = p.PriceCents * quantity;
            var categoryDisc = Rhu(gross * Catalog.CategoryDiscountPercent[p.CategoryId], 100);
            var quantityDisc = quantity >= 5 ? Rhu((gross - categoryDisc) * 5, 100) : 0;
            var net = gross - categoryDisc - quantityDisc;
            priced[i] = new PricedLine(productId, quantity, p.PriceCents, gross, categoryDisc, quantityDisc, net);
            merchandise += net;
            weight += p.WeightGrams * quantity;
        }

        long couponDisc = coupon switch
        {
            "SAVE10" => Math.Min(Rhu(merchandise * 10, 100), 5000),
            "SAVE20" when merchandise >= 5000 => Math.Min(Rhu(merchandise * 20, 100), 10000),
            _ => 0,
        };
        var afterCoupon = merchandise - couponDisc;
        var shipping = lines.Count == 0 || coupon == "FREESHIP" || afterCoupon >= 10000
            ? 0
            : 499 + (weight + 499) / 500 * 100;
        var taxable = afterCoupon + shipping;
        var tax = Rhu(taxable * Catalog.TaxBps(region), 10000);
        return new Quote(priced, merchandise, coupon, couponDisc, shipping, tax, taxable + tax, weight);
    }
}
