namespace OrderWorkflow;

/// <summary>Cumulative counters (section 5.5). Updated with Interlocked operations.</summary>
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
    long CartsCreated, long CartsEvicted, long LiveCarts, long CheckoutsStarted, long CheckoutsInsufficientStock,
    long OrdersConfirmed, long OrdersDeclined, long OrdersPaymentFailed, long OrdersCancelled, long OrdersEvicted,
    long RetainedOrders, long CheckoutsInFlight, long PaymentCalls, long UnitsReserved);

public sealed record ReportRow(int CategoryId, long ConfirmedOrders, long Units, long NetCents);

public sealed record ReportTotals(long ConfirmedOrders, long Units, long NetCents);

public sealed record SalesReportView(IReadOnlyList<ReportRow> Categories, ReportTotals Totals);

/// <summary>Incrementally maintained sales report (section 5.4).</summary>
public sealed class SalesReport
{
    private readonly long[] _orders = new long[Catalog.CategoryCount + 1];
    private readonly long[] _units = new long[Catalog.CategoryCount + 1];
    private readonly long[] _net = new long[Catalog.CategoryCount + 1];
    private long _totalOrders, _totalUnits, _totalNet;
    private readonly Lock _sync = new();

    public void Apply(Product[] products, Quote quote, int sign)
    {
        Span<bool> seen = stackalloc bool[Catalog.CategoryCount + 1];
        lock (_sync)
        {
            foreach (var line in quote.Lines)
            {
                var c = products[line.ProductId].CategoryId;
                if (!seen[c])
                {
                    seen[c] = true;
                    _orders[c] += sign;
                }
                _units[c] += sign * line.Quantity;
                _net[c] += sign * line.NetCents;
                _totalUnits += sign * line.Quantity;
                _totalNet += sign * line.NetCents;
            }
            _totalOrders += sign;
        }
    }

    public SalesReportView Snapshot()
    {
        var rows = new ReportRow[Catalog.CategoryCount];
        lock (_sync)
        {
            for (var c = 1; c <= Catalog.CategoryCount; c++) rows[c - 1] = new ReportRow(c, _orders[c], _units[c], _net[c]);
            return new SalesReportView(rows, new ReportTotals(_totalOrders, _totalUnits, _totalNet));
        }
    }
}
