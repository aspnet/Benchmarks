namespace OrderWorkflow;

public static class OrderStatus
{
    public const string Confirmed = "CONFIRMED";
    public const string PaymentDeclined = "PAYMENT_DECLINED";
    public const string PaymentFailed = "PAYMENT_FAILED";
    public const string Cancelled = "CANCELLED";
}

public sealed class Order(long orderId, int customerId, string region, string status, string? authorizationId, Quote quote)
{
    public long OrderId { get; } = orderId;
    public int CustomerId { get; } = customerId;
    public string Region { get; } = region;
    public string? AuthorizationId { get; } = authorizationId;
    public Quote Quote { get; } = quote;
    public Lock Sync { get; } = new();

    /// <summary>Guarded by <see cref="Sync"/>.</summary>
    public string Status { get; set; } = status;

    public IReadOnlyList<CartLine> Lines => Quote.Lines.Select(l => new CartLine(l.ProductId, l.Quantity)).ToList();
}

/// <summary>Retains the newest orders; beyond capacity the lowest orderId is evicted.</summary>
public sealed class OrderStore(int capacity, Stats stats)
{
    private readonly Lock _sync = new();
    private readonly Dictionary<long, Order> _byId = new();
    private readonly PriorityQueue<long, long> _ids = new();

    public int Count
    {
        get { lock (_sync) return _byId.Count; }
    }

    public void Add(Order order)
    {
        lock (_sync)
        {
            _byId[order.OrderId] = order;
            _ids.Enqueue(order.OrderId, order.OrderId);
            while (_byId.Count > capacity)
            {
                _byId.Remove(_ids.Dequeue());
                Interlocked.Increment(ref stats.OrdersEvicted);
            }
        }
    }

    public Order? Get(long id)
    {
        lock (_sync)
            return _byId.GetValueOrDefault(id);
    }
}
