namespace OrderWorkflow;

public sealed class Cart(long id, int customerId, string region)
{
    public const int MaxLines = 20;

    private readonly SortedList<int, int> _lines = new();

    public long Id { get; } = id;
    public int CustomerId { get; } = customerId;
    public string Region { get; } = region;
    public Lock Sync { get; } = new();

    public List<CartLine> SnapshotLines()
    {
        lock (Sync)
            return [.. _lines.Select(kv => new CartLine(kv.Key, kv.Value))];
    }

    /// <summary>Sets a line quantity (0 removes it). Returns false when the line limit would be exceeded.</summary>
    public bool TrySetQuantity(int productId, int quantity, out List<CartLine> snapshot)
    {
        lock (Sync)
        {
            if (quantity == 0)
                _lines.Remove(productId);
            else if (_lines.ContainsKey(productId) || _lines.Count < MaxLines)
                _lines[productId] = quantity;
            else
            {
                snapshot = [];
                return false;
            }
            snapshot = [.. _lines.Select(kv => new CartLine(kv.Key, kv.Value))];
            return true;
        }
    }
}

/// <summary>Live carts bounded by capacity with least-recently-used eviction.</summary>
public sealed class CartStore(int capacity, Stats stats)
{
    private readonly Lock _sync = new();
    private readonly Dictionary<long, LinkedListNode<Cart>> _byId = new();
    private readonly LinkedList<Cart> _lru = new(); // first = most recently used
    private long _nextId;

    public int Count
    {
        get { lock (_sync) return _byId.Count; }
    }

    public Cart Create(int customerId, string region)
    {
        lock (_sync)
        {
            var cart = new Cart(++_nextId, customerId, region);
            _byId[cart.Id] = _lru.AddFirst(cart);
            Interlocked.Increment(ref stats.CartsCreated);
            while (_byId.Count > capacity)
            {
                var victim = _lru.Last!;
                _lru.RemoveLast();
                _byId.Remove(victim.Value.Id);
                Interlocked.Increment(ref stats.CartsEvicted);
            }
            return cart;
        }
    }

    /// <summary>Finds a cart and marks it as most recently used.</summary>
    public Cart? Use(long id)
    {
        lock (_sync)
        {
            if (!_byId.TryGetValue(id, out var node))
                return null;
            if (node != _lru.First)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
            return node.Value;
        }
    }

    public void Remove(Cart cart)
    {
        lock (_sync)
        {
            if (_byId.TryGetValue(cart.Id, out var node) && ReferenceEquals(node.Value, cart))
            {
                _byId.Remove(cart.Id);
                _lru.Remove(node);
            }
        }
    }
}
