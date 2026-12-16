namespace OrderWorkflow;

/// <summary>All in-memory application state, created once at startup.</summary>
public sealed class AppState(AppConfig config, Catalog catalog, PaymentClient payment, Stats stats)
{
    private long _lastOrderId;
    private volatile bool _ready;

    public Catalog Catalog { get; } = catalog;
    public Inventory Inventory { get; } = new(catalog);
    public Stats Stats { get; } = stats;
    public SalesReport Report { get; } = new();
    public PaymentClient Payment { get; } = payment;
    public CartStore Carts { get; } = new CartStore(config.CartCapacity, stats);
    public OrderStore Orders { get; } = new OrderStore(config.OrderCapacity, stats);

    public bool IsReady => _ready;

    public void MarkReady() => _ready = true;

    public long NextOrderId() => Interlocked.Increment(ref _lastOrderId);

    public StatsView StatsView()
    {
        var s = Stats;
        return new StatsView(
            Interlocked.Read(ref s.CartsCreated),
            Interlocked.Read(ref s.CartsEvicted),
            Carts.Count,
            Interlocked.Read(ref s.CheckoutsStarted),
            Interlocked.Read(ref s.CheckoutsInsufficientStock),
            Interlocked.Read(ref s.OrdersConfirmed),
            Interlocked.Read(ref s.OrdersDeclined),
            Interlocked.Read(ref s.OrdersPaymentFailed),
            Interlocked.Read(ref s.OrdersCancelled),
            Interlocked.Read(ref s.OrdersEvicted),
            Orders.Count,
            Math.Max(0, Interlocked.Read(ref s.CheckoutsInFlight)),
            Interlocked.Read(ref s.PaymentCalls),
            Inventory.UnitsReserved);
    }
}
