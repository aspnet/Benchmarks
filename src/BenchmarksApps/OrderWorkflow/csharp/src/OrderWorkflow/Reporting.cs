namespace OrderWorkflow;

/// <summary>Cumulative counters, updated with Interlocked operations.</summary>
public sealed class Stats
{
    public long CartsCreated;
    public long CartsEvicted;
    public long CheckoutsStarted;
    public long CheckoutsInsufficientStock;
    public long OrdersConfirmed;
    public long OrdersDeclined;
    public long OrdersPaymentFailed;
    public long OrdersCancelled;
    public long OrdersEvicted;
    public long CheckoutsInFlight;
    public long PaymentCalls;
}

public sealed record StatsView(
    long CartsCreated,
    long CartsEvicted,
    long LiveCarts,
    long CheckoutsStarted,
    long CheckoutsInsufficientStock,
    long OrdersConfirmed,
    long OrdersDeclined,
    long OrdersPaymentFailed,
    long OrdersCancelled,
    long OrdersEvicted,
    long RetainedOrders,
    long CheckoutsInFlight,
    long PaymentCalls,
    long UnitsReserved);

public sealed record ReportRow(int CategoryId, long ConfirmedOrders, long Units, long NetCents);

public sealed record ReportTotals(long ConfirmedOrders, long Units, long NetCents);

public sealed record SalesReportView(List<ReportRow> Categories, ReportTotals Totals);

/// <summary>Incrementally maintained sales report (coupons excluded from net).</summary>
public sealed class SalesReport
{
    private readonly long[] _orders = new long[Pricing.CategoryCount + 1];
    private readonly long[] _units = new long[Pricing.CategoryCount + 1];
    private readonly long[] _net = new long[Pricing.CategoryCount + 1];
    private long _totalOrders, _totalUnits, _totalNet;

    public void Apply(Catalog catalog, IReadOnlyList<PricedLine> lines, int sign)
    {
        Span<long> units = stackalloc long[Pricing.CategoryCount + 1];
        Span<long> net = stackalloc long[Pricing.CategoryCount + 1];
        Span<bool> present = stackalloc bool[Pricing.CategoryCount + 1];
        long totalUnits = 0, totalNet = 0;
        foreach (var line in lines)
        {
            var category = catalog.Get(line.ProductId)!.CategoryId;
            present[category] = true;
            units[category] += line.Quantity;
            net[category] += line.NetCents;
            totalUnits += line.Quantity;
            totalNet += line.NetCents;
        }
        for (var c = 1; c <= Pricing.CategoryCount; c++)
        {
            if (!present[c]) continue;
            Interlocked.Add(ref _orders[c], sign);
            Interlocked.Add(ref _units[c], sign * units[c]);
            Interlocked.Add(ref _net[c], sign * net[c]);
        }
        Interlocked.Add(ref _totalOrders, sign);
        Interlocked.Add(ref _totalUnits, sign * totalUnits);
        Interlocked.Add(ref _totalNet, sign * totalNet);
    }

    public SalesReportView Snapshot()
    {
        var rows = new List<ReportRow>(Pricing.CategoryCount);
        for (var c = 1; c <= Pricing.CategoryCount; c++)
            rows.Add(new ReportRow(c, Interlocked.Read(ref _orders[c]), Interlocked.Read(ref _units[c]), Interlocked.Read(ref _net[c])));
        return new SalesReportView(rows, new ReportTotals(
            Interlocked.Read(ref _totalOrders), Interlocked.Read(ref _totalUnits), Interlocked.Read(ref _totalNet)));
    }
}
