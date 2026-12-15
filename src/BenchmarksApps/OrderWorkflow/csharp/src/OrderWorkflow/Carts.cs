namespace OrderWorkflow;

/// <summary>A mutable cart. Line access is synchronized on the cart instance.</summary>
public sealed class Cart(long id, int customerId, string region)
{
    public const int MaxLines = 20;

    private readonly SortedList<int, int> _lines = new();

    public long Id { get; } = id;
    public int CustomerId { get; } = customerId;
    public string Region { get; } = region;

    /// <summary>Sets a line quantity (0 removes). Returns false when the line limit would be exceeded.</summary>
    public bool TrySetQuantity(int productId, int quantity)
    {
        lock (_lines)
        {
            if (quantity == 0)
            {
                _lines.Remove(productId);
                return true;
            }
            if (!_lines.ContainsKey(productId) && _lines.Count >= MaxLines) return false;
            _lines[productId] = quantity;
            return true;
        }
    }

    /// <summary>A consistent copy of the lines in ascending productId order.</summary>
    public (int ProductId, int Quantity)[] SnapshotLines()
    {
        lock (_lines)
        {
            var result = new (int, int)[_lines.Count];
            for (var i = 0; i < result.Length; i++) result[i] = (_lines.Keys[i], _lines.Values[i]);
            return result;
        }
    }
}

/// <summary>Live carts bounded by CART_CAPACITY with least-recently-used eviction (section 5.3).</summary>
public sealed class CartStore(int capacity, Stats stats)
{
    private readonly Dictionary<long, LinkedListNode<Cart>> _map = new();
    private readonly LinkedList<Cart> _lru = new(); // most recently used first
    private readonly Lock _sync = new();
    private long _nextId;

    public int Count
    {
        get { lock (_sync) return _map.Count; }
    }

    public Cart Create(int customerId, string region)
    {
        var cart = new Cart(Interlocked.Increment(ref _nextId), customerId, region);
        var evicted = false;
        lock (_sync)
        {
            _map[cart.Id] = _lru.AddFirst(cart);
            if (_map.Count > capacity)
            {
                var last = _lru.Last!;
                _lru.RemoveLast();
                _map.Remove(last.Value.Id);
                evicted = true;
            }
        }
        Interlocked.Increment(ref stats.CartsCreated);
        if (evicted) Interlocked.Increment(ref stats.CartsEvicted);
        return cart;
    }

    /// <summary>Finds a cart and marks it as most recently used.</summary>
    public Cart? Use(long id)
    {
        lock (_sync)
        {
            if (!_map.TryGetValue(id, out var node)) return null;
            if (node != _lru.First)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
            return node.Value;
        }
    }

    /// <summary>Deletes the cart if it is still live (after a confirmed checkout).</summary>
    public void Delete(Cart cart)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(cart.Id, out var node) && node.Value == cart)
            {
                _map.Remove(cart.Id);
                _lru.Remove(node);
            }
        }
    }
}
