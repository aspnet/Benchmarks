namespace OrderWorkflow;

/// <summary>
/// Live stock per product. Each product has its own lock; multi-line reservations take the
/// locks of their own products in ascending id order (deadlock-free) and only briefly.
/// </summary>
public sealed class Inventory
{
    private readonly Lock[] _locks;
    private readonly long[] _onHand;
    private readonly long[] _reserved;
    private long _unitsReserved;

    public Inventory(Catalog catalog)
    {
        _locks = new Lock[catalog.Size + 1];
        _onHand = new long[catalog.Size + 1];
        _reserved = new long[catalog.Size + 1];
        for (var id = 1; id <= catalog.Size; id++)
        {
            _locks[id] = new Lock();
            _onHand[id] = catalog.Get(id)!.InitialStock;
        }
    }

    public long UnitsReserved => Interlocked.Read(ref _unitsReserved);

    public long Available(int productId)
    {
        lock (_locks[productId])
            return _onHand[productId] - _reserved[productId];
    }

    /// <summary>
    /// Reserves every line or none. Returns null on success, otherwise the ascending ids of the
    /// products whose available stock is below the requested quantity.
    /// </summary>
    /// <param name="lines">Distinct products in ascending id order.</param>
    public List<int>? TryReserve(IReadOnlyList<CartLine> lines)
    {
        var acquired = 0;
        try
        {
            foreach (var line in lines)
            {
                _locks[line.ProductId].Enter();
                acquired++;
            }

            List<int>? shortIds = null;
            foreach (var line in lines)
            {
                if (_onHand[line.ProductId] - _reserved[line.ProductId] < line.Quantity)
                    (shortIds ??= []).Add(line.ProductId);
            }
            if (shortIds is not null)
                return shortIds;

            long units = 0;
            foreach (var line in lines)
            {
                _reserved[line.ProductId] += line.Quantity;
                units += line.Quantity;
            }
            Interlocked.Add(ref _unitsReserved, units);
            return null;
        }
        finally
        {
            for (var i = acquired - 1; i >= 0; i--)
                _locks[lines[i].ProductId].Exit();
        }
    }

    /// <summary>Consumes a successful reservation: stock leaves the warehouse.</summary>
    public void Commit(IReadOnlyList<CartLine> lines)
    {
        foreach (var line in lines)
        {
            lock (_locks[line.ProductId])
            {
                _reserved[line.ProductId] -= line.Quantity;
                _onHand[line.ProductId] -= line.Quantity;
            }
            Interlocked.Add(ref _unitsReserved, -line.Quantity);
        }
    }

    public void Release(IReadOnlyList<CartLine> lines)
    {
        foreach (var line in lines)
        {
            lock (_locks[line.ProductId])
                _reserved[line.ProductId] -= line.Quantity;
            Interlocked.Add(ref _unitsReserved, -line.Quantity);
        }
    }

    public void Restock(IReadOnlyList<CartLine> lines)
    {
        foreach (var line in lines)
        {
            lock (_locks[line.ProductId])
                _onHand[line.ProductId] += line.Quantity;
        }
    }
}
