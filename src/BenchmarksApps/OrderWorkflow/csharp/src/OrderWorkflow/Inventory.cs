namespace OrderWorkflow;

/// <summary>
/// Live per-product stock (section 5.2). Each product has its own lock; multi-product
/// reservations lock products in ascending ID order, so they are atomic and deadlock-free.
/// No lock is ever held across the payment call.
/// </summary>
public sealed class Inventory
{
    private sealed class Cell
    {
        public long OnHand;
        public long Reserved;
    }

    private readonly Cell[] _cells;
    private long _unitsReserved;

    public Inventory(Product[] products)
    {
        _cells = new Cell[products.Length];
        for (var i = 1; i < products.Length; i++) _cells[i] = new Cell { OnHand = products[i].InitialStock };
    }

    public long UnitsReserved => Interlocked.Read(ref _unitsReserved);

    public long Available(int productId)
    {
        var cell = _cells[productId];
        lock (cell) return cell.OnHand - cell.Reserved;
    }

    /// <summary>
    /// Reserves every line or nothing. Returns null on success, otherwise the ascending IDs of
    /// every product whose available stock is below the requested quantity.
    /// </summary>
    /// <param name="lines">Lines sorted by ascending, distinct productId.</param>
    public List<int>? TryReserve(IReadOnlyList<(int ProductId, int Quantity)> lines)
    {
        var locked = 0;
        try
        {
            List<int>? shortIds = null;
            for (; locked < lines.Count; locked++)
            {
                var (id, qty) = lines[locked];
                var cell = _cells[id];
                Monitor.Enter(cell);
                if (cell.OnHand - cell.Reserved < qty) (shortIds ??= []).Add(id);
            }
            if (shortIds is not null) return shortIds;

            long total = 0;
            foreach (var (id, qty) in lines)
            {
                _cells[id].Reserved += qty;
                total += qty;
            }
            Interlocked.Add(ref _unitsReserved, total);
            return null;
        }
        finally
        {
            for (var i = locked - 1; i >= 0; i--) Monitor.Exit(_cells[lines[i].ProductId]);
        }
    }

    /// <summary>Consumes a previous reservation: stock leaves onHand.</summary>
    public void Commit(IReadOnlyList<(int ProductId, int Quantity)> lines)
    {
        foreach (var (id, qty) in lines)
        {
            var cell = _cells[id];
            lock (cell)
            {
                cell.Reserved -= qty;
                cell.OnHand -= qty;
            }
            Interlocked.Add(ref _unitsReserved, -qty);
        }
    }

    /// <summary>Returns a previous reservation to available stock.</summary>
    public void Release(IReadOnlyList<(int ProductId, int Quantity)> lines)
    {
        foreach (var (id, qty) in lines)
        {
            var cell = _cells[id];
            lock (cell) cell.Reserved -= qty;
            Interlocked.Add(ref _unitsReserved, -qty);
        }
    }

    /// <summary>Restocks the quantities of a cancelled order.</summary>
    public void Restock(IReadOnlyList<(int ProductId, int Quantity)> lines)
    {
        foreach (var (id, qty) in lines)
        {
            var cell = _cells[id];
            lock (cell) cell.OnHand += qty;
        }
    }
}
