using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Features;

namespace OrderWorkflow;

/// <summary>
/// All HTTP handling. Routing is done by hand so that the matching rules of section 5.0
/// (exact, case-sensitive segments, no trailing slash, 404/405 with empty bodies) hold exactly.
/// </summary>
public sealed class Api(AppState state, ILogger<Api> logger)
{
    public const int MaxBodyBytes = 16 * 1024;
    public const long MaxId = 9007199254740991; // 2^53 - 1

    private static readonly byte[] ReadyBody = "ready"u8.ToArray();

    private enum Route
    {
        None, Healthz, Products, Product, Carts, Cart, CartItem, Orders, Order, OrderCancel, SalesReport, Stats,
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        try
        {
            await DispatchAsync(ctx);
        }
        catch (Exception ex) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            logger.LogError(ex, "Unhandled error processing {Method} {Path}", ctx.Request.Method, ctx.Request.Path);
            if (!ctx.Response.HasStarted)
            {
                ctx.Response.Clear();
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentLength = 0;
            }
        }
    }

    private async Task DispatchAsync(HttpContext ctx)
    {
        var (route, id1, id2) = Match(ctx.Request.Path.Value ?? "");
        if (route == Route.None)
        {
            Empty(ctx, StatusCodes.Status404NotFound);
            return;
        }

        var method = ctx.Request.Method;
        var expected = route switch
        {
            Route.Carts or Route.Orders or Route.OrderCancel => HttpMethods.Post,
            Route.CartItem => HttpMethods.Put,
            _ => HttpMethods.Get,
        };
        if (!string.Equals(method, expected, StringComparison.Ordinal))
        {
            ctx.Response.Headers.Allow = expected;
            Empty(ctx, StatusCodes.Status405MethodNotAllowed);
            return;
        }

        var wantsBody = route is Route.Carts or Route.Orders or Route.CartItem;
        var (tooLarge, body) = await ReadBodyAsync(ctx, wantsBody);
        if (tooLarge)
        {
            await Error(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large");
            return;
        }

        switch (route)
        {
            case Route.Healthz:
                await Healthz(ctx);
                break;
            case Route.Products:
                await SearchProducts(ctx);
                break;
            case Route.Product:
                await GetProduct(ctx, id1);
                break;
            case Route.Carts:
                await CreateCart(ctx, body);
                break;
            case Route.Cart:
                await GetCart(ctx, id1);
                break;
            case Route.CartItem:
                await SetCartItem(ctx, id1, id2, body);
                break;
            case Route.Orders:
                await Checkout(ctx, body);
                break;
            case Route.Order:
                await GetOrder(ctx, id1);
                break;
            case Route.OrderCancel:
                await CancelOrder(ctx, id1);
                break;
            case Route.SalesReport:
                await Json(ctx, StatusCodes.Status200OK, state.Report.Snapshot(), AppJsonContext.Default.SalesReportView);
                break;
            case Route.Stats:
                await Json(ctx, StatusCodes.Status200OK, state.StatsView(), AppJsonContext.Default.StatsView);
                break;
        }
    }

    private static (Route Route, string? Id1, string? Id2) Match(string path)
    {
        if (path.Length < 2 || path[0] != '/')
            return (Route.None, null, null);
        var s = path[1..].Split('/');
        foreach (var segment in s)
        {
            if (segment.Length == 0)
                return (Route.None, null, null); // trailing slash or empty segment
        }
        return s switch
        {
            ["healthz"] => (Route.Healthz, null, null),
            ["products"] => (Route.Products, null, null),
            ["products", var id] => (Route.Product, id, null),
            ["carts"] => (Route.Carts, null, null),
            ["carts", var id] => (Route.Cart, id, null),
            ["carts", var id, "items", var pid] => (Route.CartItem, id, pid),
            ["orders"] => (Route.Orders, null, null),
            ["orders", var id] => (Route.Order, id, null),
            ["orders", var id, "cancel"] => (Route.OrderCancel, id, null),
            ["reports", "sales"] => (Route.SalesReport, null, null),
            ["stats"] => (Route.Stats, null, null),
            _ => (Route.None, null, null),
        };
    }

    /// <summary>
    /// Reads at most 16 KiB (+1 byte to detect overflow). For endpoints without a body, a declared
    /// Content-Length is checked without reading; an undeclared (chunked) body is read and discarded.
    /// </summary>
    private static async Task<(bool TooLarge, ReadOnlyMemory<byte> Body)> ReadBodyAsync(HttpContext ctx, bool wantsBody)
    {
        var request = ctx.Request;
        var declared = request.ContentLength;
        if (declared > MaxBodyBytes)
            return (true, default);
        if (declared == 0)
            return (false, default);
        if (declared is null && ctx.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true)
            return (false, default);
        if (declared is not null && !wantsBody)
            return (false, default);

        var buffer = ArrayPool<byte>.Shared.Rent(MaxBodyBytes + 1);
        try
        {
            var total = 0;
            while (total <= MaxBodyBytes)
            {
                var read = await request.Body.ReadAsync(buffer.AsMemory(total, MaxBodyBytes + 1 - total), ctx.RequestAborted);
                if (read == 0)
                    break;
                total += read;
            }
            if (total > MaxBodyBytes)
                return (true, default);
            return (false, wantsBody ? buffer.AsSpan(0, total).ToArray() : default);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Path and body IDs: digits, no sign or leading zero, 1..2^53-1.</summary>
    internal static bool TryParseId(string? s, out long value) => TryParseDigits(s, allowZero: false, out value) && value <= MaxId;

    private static bool TryParseDigits(string? s, bool allowZero, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(s) || s.Length > 16)
            return false;
        if (s[0] == '0')
            return allowZero && s.Length == 1;
        foreach (var c in s)
        {
            if (!char.IsAsciiDigit(c))
                return false;
            value = value * 10 + (c - '0');
        }
        return true;
    }

    private Task Healthz(HttpContext ctx)
    {
        if (!state.IsReady)
        {
            Empty(ctx, StatusCodes.Status503ServiceUnavailable);
            return Task.CompletedTask;
        }
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "text/plain";
        ctx.Response.ContentLength = ReadyBody.Length;
        return ctx.Response.Body.WriteAsync(ReadyBody).AsTask();
    }

    private Task GetProduct(HttpContext ctx, string? rawId)
    {
        if (!TryParseId(rawId, out var id) || state.Catalog.Get(id) is not { } p)
            return Error(ctx, StatusCodes.Status404NotFound, "product_not_found");
        var view = new ProductWithAvailability(p.Id, p.Sku, p.Name, p.CategoryId, p.BrandId, p.PriceCents, p.WeightGrams,
            state.Inventory.Available(p.Id));
        return Json(ctx, StatusCodes.Status200OK, view, AppJsonContext.Default.ProductWithAvailability);
    }

    private Task SearchProducts(HttpContext ctx)
    {
        var query = ParseSearchQuery(ctx.Request.QueryString.Value);
        if (query is null)
            return Error(ctx, StatusCodes.Status400BadRequest, "invalid_query");
        return Json(ctx, StatusCodes.Status200OK, state.Catalog.Search(query), AppJsonContext.Default.SearchResult);
    }

    internal static SearchQuery? ParseSearchQuery(string? rawQuery)
    {
        int? category = null;
        string? word = null;
        long? minPrice = null, maxPrice = null, page = null;
        int? pageSize = null;
        SearchSort? sort = null;

        var raw = rawQuery is { Length: > 0 } && rawQuery[0] == '?' ? rawQuery[1..] : rawQuery ?? "";
        if (raw.Length > 0)
        {
            foreach (var part in raw.Split('&'))
            {
                var eq = part.IndexOf('=');
                if (eq < 0)
                    return null;
                string name, value;
                try
                {
                    name = Uri.UnescapeDataString(part[..eq].Replace('+', ' '));
                    value = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
                }
                catch (UriFormatException)
                {
                    return null;
                }
                if (value.Length == 0)
                    return null;
                switch (name)
                {
                    case "category" when category is null:
                        if (!TryParseDigits(value, false, out var c) || c > Pricing.CategoryCount) return null;
                        category = (int)c;
                        break;
                    case "q" when word is null:
                        if (value.Length > 20 || !value.All(char.IsAsciiLetter)) return null;
                        word = value;
                        break;
                    case "minPrice" when minPrice is null:
                        if (!TryParseDigits(value, true, out var min) || min > 1000000) return null;
                        minPrice = min;
                        break;
                    case "maxPrice" when maxPrice is null:
                        if (!TryParseDigits(value, true, out var max) || max > 1000000) return null;
                        maxPrice = max;
                        break;
                    case "sort" when sort is null:
                        sort = value switch
                        {
                            "id_asc" => SearchSort.IdAsc,
                            "price_asc" => SearchSort.PriceAsc,
                            "price_desc" => SearchSort.PriceDesc,
                            _ => null,
                        };
                        if (sort is null) return null;
                        break;
                    case "page" when page is null:
                        if (!TryParseId(value, out var pg)) return null;
                        page = pg;
                        break;
                    case "pageSize" when pageSize is null:
                        if (!TryParseDigits(value, false, out var ps) || ps > 50) return null;
                        pageSize = (int)ps;
                        break;
                    default:
                        return null; // unknown or repeated parameter
                }
            }
        }

        if (category is null && word is null)
            return null;
        if (minPrice > maxPrice)
            return null;
        return new SearchQuery(category, word, minPrice ?? 0, maxPrice ?? long.MaxValue, sort ?? SearchSort.IdAsc, page ?? 1, pageSize ?? 20);
    }

    private Task CreateCart(HttpContext ctx, ReadOnlyMemory<byte> body)
    {
        using var doc = JsonInput.ParseObject(body);
        if (doc is null
            || !JsonInput.TryGetInteger(doc.RootElement, "customerId", 1, 1000000, out var customerId)
            || !doc.RootElement.TryGetProperty("region", out var regionEl)
            || regionEl.ValueKind != JsonValueKind.String
            || regionEl.GetString() is not { } region
            || !Pricing.IsKnownRegion(region))
        {
            return InvalidRequest(ctx);
        }

        var cart = state.Carts.Create((int)customerId, region);
        return WriteCart(ctx, StatusCodes.Status201Created, cart, []);
    }

    private Task GetCart(HttpContext ctx, string? rawId)
    {
        if (!TryParseId(rawId, out var id) || state.Carts.Use(id) is not { } cart)
            return Error(ctx, StatusCodes.Status404NotFound, "cart_not_found");
        return WriteCart(ctx, StatusCodes.Status200OK, cart, cart.SnapshotLines());
    }

    private Task SetCartItem(HttpContext ctx, string? rawCartId, string? rawProductId, ReadOnlyMemory<byte> body)
    {
        if (!TryParseId(rawCartId, out var cartId))
            return Error(ctx, StatusCodes.Status404NotFound, "cart_not_found");
        if (!TryParseId(rawProductId, out var productId))
            return Error(ctx, StatusCodes.Status404NotFound, "product_not_found");

        long quantity;
        using (var doc = JsonInput.ParseObject(body))
        {
            if (doc is null || !JsonInput.TryGetInteger(doc.RootElement, "quantity", 0, 99, out quantity))
                return InvalidRequest(ctx);
        }

        if (state.Carts.Use(cartId) is not { } cart)
            return Error(ctx, StatusCodes.Status404NotFound, "cart_not_found");
        if (state.Catalog.Get(productId) is null)
            return Error(ctx, StatusCodes.Status404NotFound, "product_not_found");
        if (!cart.TrySetQuantity((int)productId, (int)quantity, out var lines))
            return Error(ctx, StatusCodes.Status422UnprocessableEntity, "cart_line_limit");
        return WriteCart(ctx, StatusCodes.Status200OK, cart, lines);
    }

    private Task WriteCart(HttpContext ctx, int status, Cart cart, List<CartLine> lines)
    {
        var quote = Pricing.Price(state.Catalog, lines, cart.Region, coupon: null);
        return Json(ctx, status, CartView.From(cart, quote), AppJsonContext.Default.CartView);
    }

    private async Task Checkout(HttpContext ctx, ReadOnlyMemory<byte> body)
    {
        long cartId;
        string? coupon = null;
        using (var doc = JsonInput.ParseObject(body))
        {
            if (doc is null || !JsonInput.TryGetInteger(doc.RootElement, "cartId", 1, MaxId, out cartId))
            {
                await InvalidRequest(ctx);
                return;
            }
            if (doc.RootElement.TryGetProperty("couponCode", out var couponEl))
            {
                if (couponEl.ValueKind == JsonValueKind.String)
                    coupon = couponEl.GetString();
                else if (couponEl.ValueKind != JsonValueKind.Null)
                {
                    await InvalidRequest(ctx);
                    return;
                }
            }
        }

        if (state.Carts.Use(cartId) is not { } cart)
        {
            await Error(ctx, StatusCodes.Status404NotFound, "cart_not_found");
            return;
        }
        var lines = cart.SnapshotLines();
        if (lines.Count == 0)
        {
            await Error(ctx, StatusCodes.Status422UnprocessableEntity, "empty_cart");
            return;
        }
        if (coupon is not null && !Pricing.IsKnownCoupon(coupon))
        {
            await Error(ctx, StatusCodes.Status422UnprocessableEntity, "unknown_coupon");
            return;
        }

        var quote = Pricing.Price(state.Catalog, lines, cart.Region, coupon);
        var stats = state.Stats;
        Interlocked.Increment(ref stats.CheckoutsStarted);
        Interlocked.Increment(ref stats.CheckoutsInFlight);

        var shortIds = state.Inventory.TryReserve(lines);
        if (shortIds is not null)
        {
            Interlocked.Increment(ref stats.CheckoutsInsufficientStock);
            Interlocked.Decrement(ref stats.CheckoutsInFlight);
            await Json(ctx, StatusCodes.Status409Conflict, new InsufficientStockBody("insufficient_stock", shortIds),
                AppJsonContext.Default.InsufficientStockBody);
            return;
        }

        Order order;
        int status;
        try
        {
            var orderId = state.NextOrderId();
            Interlocked.Increment(ref stats.PaymentCalls);
            var payment = await state.Payment.AuthorizeAsync(orderId, cart.CustomerId, quote.TotalCents);
            switch (payment.Outcome)
            {
                case PaymentOutcome.Approved:
                    state.Inventory.Commit(lines);
                    order = new Order(orderId, cart.CustomerId, cart.Region, OrderStatus.Confirmed, payment.AuthorizationId, quote);
                    state.Report.Apply(state.Catalog, quote.Lines, +1);
                    Interlocked.Increment(ref stats.OrdersConfirmed);
                    state.Carts.Remove(cart);
                    status = StatusCodes.Status201Created;
                    break;
                case PaymentOutcome.Declined:
                    state.Inventory.Release(lines);
                    order = new Order(orderId, cart.CustomerId, cart.Region, OrderStatus.PaymentDeclined, null, quote);
                    Interlocked.Increment(ref stats.OrdersDeclined);
                    status = StatusCodes.Status402PaymentRequired;
                    break;
                default:
                    state.Inventory.Release(lines);
                    order = new Order(orderId, cart.CustomerId, cart.Region, OrderStatus.PaymentFailed, null, quote);
                    Interlocked.Increment(ref stats.OrdersPaymentFailed);
                    status = StatusCodes.Status502BadGateway;
                    break;
            }
            state.Orders.Add(order);
        }
        finally
        {
            Interlocked.Decrement(ref stats.CheckoutsInFlight);
        }

        await Json(ctx, status, OrderView.From(order, order.Status), AppJsonContext.Default.OrderView);
    }

    private Task GetOrder(HttpContext ctx, string? rawId)
    {
        if (!TryParseId(rawId, out var id) || state.Orders.Get(id) is not { } order)
            return Error(ctx, StatusCodes.Status404NotFound, "order_not_found");
        string status;
        lock (order.Sync)
            status = order.Status;
        return Json(ctx, StatusCodes.Status200OK, OrderView.From(order, status), AppJsonContext.Default.OrderView);
    }

    private Task CancelOrder(HttpContext ctx, string? rawId)
    {
        if (!TryParseId(rawId, out var id) || state.Orders.Get(id) is not { } order)
            return Error(ctx, StatusCodes.Status404NotFound, "order_not_found");
        lock (order.Sync)
        {
            if (order.Status != OrderStatus.Confirmed)
                return Error(ctx, StatusCodes.Status409Conflict, "invalid_state");
            order.Status = OrderStatus.Cancelled;
        }
        state.Inventory.Restock(order.Lines);
        state.Report.Apply(state.Catalog, order.Quote.Lines, -1);
        Interlocked.Increment(ref state.Stats.OrdersCancelled);
        return Json(ctx, StatusCodes.Status200OK, OrderView.From(order, OrderStatus.Cancelled), AppJsonContext.Default.OrderView);
    }

    private static void Empty(HttpContext ctx, int status)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentLength = 0;
    }

    private static Task InvalidRequest(HttpContext ctx) => Error(ctx, StatusCodes.Status400BadRequest, "invalid_request");

    private static Task Error(HttpContext ctx, int status, string code) =>
        Json(ctx, status, new ErrorBody(code), AppJsonContext.Default.ErrorBody);

    private static Task Json<T>(HttpContext ctx, int status, T value, JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        var response = ctx.Response;
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength = bytes.Length;
        return response.Body.WriteAsync(bytes).AsTask();
    }
}
