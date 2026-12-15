namespace OrderWorkflow;

public static class OrderStatus
{
    public const string Confirmed = "CONFIRMED";
    public const string PaymentDeclined = "PAYMENT_DECLINED";
    public const string PaymentFailed = "PAYMENT_FAILED";
    public const string Cancelled = "CANCELLED";
}

/// <summary>An order. Only <see cref="Status"/> changes after creation (CONFIRMED to CANCELLED).</summary>
public sealed class Order(long id, int customerId, string region, string status, string? authorizationId, Quote quote, (int ProductId, int Quantity)[] lines)
{
    public long Id { get; } = id;
    public int CustomerId { get; } = customerId;
    public string Region { get; } = region;
    public string? AuthorizationId { get; } = authorizationId;
    public Quote Quote { get; } = quote;
    public (int ProductId, int Quantity)[] Lines { get; } = lines;
    public string Status { get; private set; } = status;

    /// <summary>Atomically moves a CONFIRMED order to CANCELLED.</summary>
    public bool TryCancel()
    {
        lock (this)
        {
            if (Status != OrderStatus.Confirmed) return false;
            Status = OrderStatus.Cancelled;
            return true;
        }
    }
}

/// <summary>Retains the newest ORDER_CAPACITY orders, evicting the lowest orderId (section 5.3).</summary>
public sealed class OrderStore(int capacity, Stats stats)
{
    private readonly Dictionary<long, Order> _map = new();
    private readonly PriorityQueue<long, long> _ids = new();
    private readonly Lock _sync = new();
    private long _nextId;

    public long NextId() => Interlocked.Increment(ref _nextId);

    public int Count
    {
        get { lock (_sync) return _map.Count; }
    }

    public void Add(Order order)
    {
        var evicted = 0;
        lock (_sync)
        {
            _map[order.Id] = order;
            _ids.Enqueue(order.Id, order.Id);
            while (_map.Count > capacity)
            {
                _map.Remove(_ids.Dequeue());
                evicted++;
            }
        }
        if (evicted > 0) Interlocked.Add(ref stats.OrdersEvicted, evicted);
    }

    public Order? Get(long id)
    {
        lock (_sync) return _map.GetValueOrDefault(id);
    }
}
