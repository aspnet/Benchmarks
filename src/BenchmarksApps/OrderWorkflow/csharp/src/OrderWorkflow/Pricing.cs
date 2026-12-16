namespace OrderWorkflow;

public sealed record PricedLine(
    int ProductId,
    int Quantity,
    long UnitPriceCents,
    long GrossCents,
    long CategoryDiscountCents,
    long QuantityDiscountCents,
    long NetCents);

/// <summary>A cart line as stored: product and quantity.</summary>
public readonly record struct CartLine(int ProductId, int Quantity);

public sealed record Quote(
    List<PricedLine> Lines,
    long MerchandiseCents,
    string? CouponCode,
    long CouponDiscountCents,
    long ShippingCents,
    long TaxCents,
    long TotalCents,
    long TotalWeightGrams);

public static class Pricing
{
    public const int CategoryCount = 24;

    public static readonly string[] CategoryNames =
    [
        "", "Home", "Kitchen", "Outdoor", "Office", "Electronics", "Apparel", "Sports", "Garden", "Toys", "Books", "Beauty", "Automotive",
        "Pets", "Tools", "Music", "Travel", "Health", "Grocery", "Baby", "Crafts", "Lighting", "Storage", "Bath", "Bedding",
    ];

    private static readonly long[] CategoryDiscountPercent =
        [0, 0, 5, 10, 0, 15, 0, 5, 20, 0, 10, 0, 5, 0, 15, 0, 10, 5, 0, 20, 0, 10, 0, 5, 0];

    private static readonly Dictionary<string, long> RegionTaxBps = new(StringComparer.Ordinal)
    {
        ["R1"] = 0, ["R2"] = 500, ["R3"] = 625, ["R4"] = 725,
        ["R5"] = 800, ["R6"] = 875, ["R7"] = 950, ["R8"] = 1025,
    };

    public const string Save10 = "SAVE10";
    public const string Save20 = "SAVE20";
    public const string FreeShip = "FREESHIP";

    public static bool IsKnownRegion(string region) => RegionTaxBps.ContainsKey(region);

    public static bool IsKnownCoupon(string code) => code is Save10 or Save20 or FreeShip;

    /// <summary>Round half up: (2n + d) / (2d) for non-negative n.</summary>
    public static long Rhu(long n, long d) => (2 * n + d) / (2 * d);

    /// <param name="lines">Lines in ascending productId order.</param>
    public static Quote Price(Catalog catalog, IReadOnlyList<CartLine> lines, string region, string? coupon)
    {
        var priced = new List<PricedLine>(lines.Count);
        long merchandise = 0, weight = 0;
        foreach (var line in lines)
        {
            var product = catalog.Get(line.ProductId)!;
            long quantity = line.Quantity;
            var gross = product.PriceCents * quantity;
            var categoryDisc = Rhu(gross * CategoryDiscountPercent[product.CategoryId], 100);
            var quantityDisc = quantity >= 5 ? Rhu((gross - categoryDisc) * 5, 100) : 0;
            var net = gross - categoryDisc - quantityDisc;
            merchandise += net;
            weight += product.WeightGrams * quantity;
            priced.Add(new PricedLine(line.ProductId, line.Quantity, product.PriceCents, gross, categoryDisc, quantityDisc, net));
        }

        var couponDisc = coupon switch
        {
            Save10 => Math.Min(Rhu(merchandise * 10, 100), 5000),
            Save20 when merchandise >= 5000 => Math.Min(Rhu(merchandise * 20, 100), 10000),
            _ => 0,
        };
        var afterCoupon = merchandise - couponDisc;
        var shipping = lines.Count == 0 || coupon == FreeShip || afterCoupon >= 10000
            ? 0
            : 499 + (weight + 499) / 500 * 100;
        var taxable = afterCoupon + shipping;
        var tax = Rhu(taxable * RegionTaxBps[region], 10000);
        return new Quote(priced, merchandise, coupon, couponDisc, shipping, tax, taxable + tax, weight);
    }
}
