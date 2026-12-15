using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Features;

namespace OrderWorkflow;

/// <summary>
/// The HTTP surface (section 5). Routing is done by hand so that the exact matching,
/// 404/405 and check-order rules of section 5.0 hold without framework normalization.
/// </summary>
public sealed class Api
{
    public const int MaxBodyBytes = 16 * 1024;

    private static readonly byte[] ReadyBody = "ready"u8.ToArray();

    private readonly Product[] products;
    private readonly PaymentClient payment;
    private readonly ILogger logger;
    private volatile bool _ready;

    public Api(AppConfig config, Product[] products, PaymentClient payment, ILogger logger)
    {
        this.products = products;
        this.payment = payment;
        this.logger = logger;
        Search = new SearchIndex(products);
        Inventory = new Inventory(products);
        Carts = new CartStore(config.CartCapacity, Stats);
        Orders = new OrderStore(config.OrderCapacity, Stats);
    }

    public SearchIndex Search { get; }
    public Inventory Inventory { get; }
    public Stats Stats { get; } = new();
    public SalesReport Report { get; } = new();
    public CartStore Carts { get; }
    public OrderStore Orders { get; }

    public int CatalogSize => products.Length - 1;

    public void MarkReady() => _ready = true;

    private enum Route
    {
        None, Healthz, Search, GetProduct, CreateCart, GetCart, PutItem, CreateOrder, GetOrder, CancelOrder, SalesReport, Stats,
    }

    private readonly record struct Response(int Status, byte[]? Body = null, string? ContentType = null);

    public async Task HandleAsync(HttpContext context)
    {
        Response response;
        try
        {
            response = await DispatchAsync(context);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error handling {Method} {Path}", context.Request.Method, context.Request.Path);
            if (context.Response.HasStarted) throw;
            response = new Response(StatusCodes.Status500InternalServerError);
        }

        var http = context.Response;
        http.StatusCode = response.Status;
        if (response.Body is null)
        {
            http.ContentLength = 0;
            return;
        }
        http.ContentType = response.ContentType ?? "application/json";
        http.ContentLength = response.Body.Length;
        await http.Body.WriteAsync(response.Body);
    }

    private async Task<Response> DispatchAsync(HttpContext context)
    {
        var request = context.Request;
        var (route, allowed, segments) = Match(request.Path.Value ?? "");
        if (route == Route.None) return new Response(StatusCodes.Status404NotFound);
        if (!string.Equals(request.Method, allowed, StringComparison.Ordinal))
        {
            context.Response.Headers.Allow = allowed;
            return new Response(StatusCodes.Status405MethodNotAllowed);
        }

        var body = await ReadBodyAsync(context);
        if (body is null) return Error(StatusCodes.Status413PayloadTooLarge, "payload_too_large");

        return route switch
        {
            Route.Healthz => _ready
                ? new Response(StatusCodes.Status200OK, ReadyBody, "text/plain")
                : new Response(StatusCodes.Status503ServiceUnavailable),
            Route.Search => SearchProducts(request.QueryString.Value ?? ""),
            Route.GetProduct => GetProduct(segments[1]),
            Route.CreateCart => CreateCart(body),
            Route.GetCart => GetCart(segments[1]),
            Route.PutItem => PutItem(segments[1], segments[3], body),
            Route.CreateOrder => await CreateOrderAsync(body),
            Route.GetOrder => GetOrder(segments[1]),
            Route.CancelOrder => CancelOrder(segments[1]),
            Route.SalesReport => Json(StatusCodes.Status200OK, Report.Snapshot(), AppJsonContext.Default.SalesReportView),
            Route.Stats => GetStats(),
            _ => new Response(StatusCodes.Status404NotFound),
        };
    }

    private static (Route Route, string Allowed, string[] Segments) Match(string path)
    {
        if (path.Length < 2 || path[0] != '/') return (Route.None, "", []);
        var s = path[1..].Split('/');
        if (s.Any(x => x.Length == 0)) return (Route.None, "", s);
        return (s.Length, s[0]) switch
        {
            (1, "healthz") => (Route.Healthz, "GET", s),
            (1, "products") => (Route.Search, "GET", s),
            (1, "carts") => (Route.CreateCart, "POST", s),
            (1, "orders") => (Route.CreateOrder, "POST", s),
            (1, "stats") => (Route.Stats, "GET", s),
            (2, "products") => (Route.GetProduct, "GET", s),
            (2, "carts") => (Route.GetCart, "GET", s),
            (2, "orders") => (Route.GetOrder, "GET", s),
            (2, "reports") when s[1] == "sales" => (Route.SalesReport, "GET", s),
            (3, "orders") when s[2] == "cancel" => (Route.CancelOrder, "POST", s),
            (4, "carts") when s[2] == "items" => (Route.PutItem, "PUT", s),
            _ => (Route.None, "", s),
        };
    }

    /// <summary>Reads the request body. Returns null when it exceeds <see cref="MaxBodyBytes"/>.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpContext context)
    {
        var length = context.Request.ContentLength;
        if (length > MaxBodyBytes) return null;
        if (length == 0 || context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false) return [];

        var buffer = ArrayPool<byte>.Shared.Rent(MaxBodyBytes + 1);
        try
        {
            var total = 0;
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer.AsMemory(total, MaxBodyBytes + 1 - total))) > 0)
            {
                total += read;
                if (total > MaxBodyBytes) return null;
            }
            return buffer.AsSpan(0, total).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static Response Json<T>(int status, T value, JsonTypeInfo<T> typeInfo) =>
        new(status, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));

    private static Response Error(int status, string code) =>
        Json(status, new ErrorBody(code), AppJsonContext.Default.ErrorBody);

    private static Response InvalidRequest() => Error(StatusCodes.Status400BadRequest, "invalid_request");

    /// <summary>Parses a body that must be a JSON object; returns null when it is not.</summary>
    private static JsonDocument? ParseObject(byte[] body)
    {
        try
        {
            var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private bool TryProductId(string segment, out int productId)
    {
        productId = 0;
        if (!Ids.TryParseId(segment, out var id) || id > CatalogSize) return false;
        productId = (int)id;
        return true;
    }

    private Response SearchProducts(string rawQuery)
    {
        var query = SearchIndex.Parse(rawQuery);
        if (query is null) return Error(StatusCodes.Status400BadRequest, "invalid_query");
        var result = Search.Execute(query);
        return Json(StatusCodes.Status200OK, new SearchResponse(result.Total, result.Page, result.PageSize, result.Items), AppJsonContext.Default.SearchResponse);
    }

    private Response GetProduct(string idSegment)
    {
        if (!TryProductId(idSegment, out var id)) return Error(StatusCodes.Status404NotFound, "product_not_found");
        return Json(StatusCodes.Status200OK, ProductView.From(products[id], Inventory.Available(id)), AppJsonContext.Default.ProductView);
    }

    private Response CartResponse(int status, Cart cart) =>
        Json(status, CartView.From(cart, Pricing.Price(products, cart.SnapshotLines(), cart.Region, null)), AppJsonContext.Default.CartView);

    private Response CreateCart(byte[] body)
    {
        using var doc = ParseObject(body);
        if (doc is null) return InvalidRequest();
        var root = doc.RootElement;
        if (!JsonInput.TryGetInteger(root, "customerId", 1, 1000000, out var customerId)) return InvalidRequest();
        if (!root.TryGetProperty("region", out var regionElement) || regionElement.ValueKind != JsonValueKind.String) return InvalidRequest();
        var region = regionElement.GetString()!;
        if (!Catalog.IsValidRegion(region)) return InvalidRequest();

        var cart = Carts.Create((int)customerId, region);
        return CartResponse(StatusCodes.Status201Created, cart);
    }

    private Response GetCart(string idSegment)
    {
        var cart = Ids.TryParseId(idSegment, out var id) ? Carts.Use(id) : null;
        return cart is null ? Error(StatusCodes.Status404NotFound, "cart_not_found") : CartResponse(StatusCodes.Status200OK, cart);
    }

    private Response PutItem(string cartSegment, string productSegment, byte[] body)
    {
        if (!Ids.TryParseId(cartSegment, out var cartId)) return Error(StatusCodes.Status404NotFound, "cart_not_found");
        if (!Ids.TryParseId(productSegment, out var productId)) return Error(StatusCodes.Status404NotFound, "product_not_found");

        long quantity;
        using (var doc = ParseObject(body))
        {
            if (doc is null || !JsonInput.TryGetInteger(doc.RootElement, "quantity", 0, 99, out quantity)) return InvalidRequest();
        }

        var cart = Carts.Use(cartId);
        if (cart is null) return Error(StatusCodes.Status404NotFound, "cart_not_found");
        if (productId > CatalogSize) return Error(StatusCodes.Status404NotFound, "product_not_found");
        if (!cart.TrySetQuantity((int)productId, (int)quantity)) return Error(StatusCodes.Status422UnprocessableEntity, "cart_line_limit");
        return CartResponse(StatusCodes.Status200OK, cart);
    }

    private async Task<Response> CreateOrderAsync(byte[] body)
    {
        long cartId;
        string? coupon = null;
        using (var doc = ParseObject(body))
        {
            if (doc is null || !JsonInput.TryGetInteger(doc.RootElement, "cartId", 1, Ids.MaxId, out cartId)) return InvalidRequest();
            if (doc.RootElement.TryGetProperty("couponCode", out var couponElement))
            {
                if (couponElement.ValueKind == JsonValueKind.String) coupon = couponElement.GetString();
                else if (couponElement.ValueKind != JsonValueKind.Null) return InvalidRequest();
            }
        }

        var cart = Carts.Use(cartId);
        if (cart is null) return Error(StatusCodes.Status404NotFound, "cart_not_found");
        var lines = cart.SnapshotLines();
        if (lines.Length == 0) return Error(StatusCodes.Status422UnprocessableEntity, "empty_cart");
        if (coupon is not null && !Pricing.IsKnownCoupon(coupon)) return Error(StatusCodes.Status422UnprocessableEntity, "unknown_coupon");

        var quote = Pricing.Price(products, lines, cart.Region, coupon);

        Interlocked.Increment(ref Stats.CheckoutsStarted);
        Interlocked.Increment(ref Stats.CheckoutsInFlight);
        try
        {
            var shortIds = Inventory.TryReserve(lines);
            if (shortIds is not null)
            {
                Interlocked.Increment(ref Stats.CheckoutsInsufficientStock);
                return Json(StatusCodes.Status409Conflict, new InsufficientStockBody("insufficient_stock", shortIds), AppJsonContext.Default.InsufficientStockBody);
            }

            var orderId = Orders.NextId();
            Interlocked.Increment(ref Stats.PaymentCalls);
            var result = await payment.AuthorizeAsync(new PaymentRequest(orderId, cart.CustomerId, quote.TotalCents), CancellationToken.None);

            Order order;
            int status;
            if (result.Outcome == PaymentOutcome.Approved)
            {
                Inventory.Commit(lines);
                Report.Apply(products, quote, +1);
                order = new Order(orderId, cart.CustomerId, cart.Region, OrderStatus.Confirmed, result.AuthorizationId, quote, lines);
                Orders.Add(order);
                Carts.Delete(cart);
                Interlocked.Increment(ref Stats.OrdersConfirmed);
                status = StatusCodes.Status201Created;
            }
            else
            {
                Inventory.Release(lines);
                var declined = result.Outcome == PaymentOutcome.Declined;
                order = new Order(orderId, cart.CustomerId, cart.Region, declined ? OrderStatus.PaymentDeclined : OrderStatus.PaymentFailed, null, quote, lines);
                Orders.Add(order);
                Interlocked.Increment(ref declined ? ref Stats.OrdersDeclined : ref Stats.OrdersPaymentFailed);
                status = declined ? StatusCodes.Status402PaymentRequired : StatusCodes.Status502BadGateway;
            }
            return Json(status, OrderView.From(order), AppJsonContext.Default.OrderView);
        }
        finally
        {
            Interlocked.Decrement(ref Stats.CheckoutsInFlight);
        }
    }

    private Response GetOrder(string idSegment)
    {
        var order = Ids.TryParseId(idSegment, out var id) ? Orders.Get(id) : null;
        return order is null
            ? Error(StatusCodes.Status404NotFound, "order_not_found")
            : Json(StatusCodes.Status200OK, OrderView.From(order), AppJsonContext.Default.OrderView);
    }

    private Response CancelOrder(string idSegment)
    {
        var order = Ids.TryParseId(idSegment, out var id) ? Orders.Get(id) : null;
        if (order is null) return Error(StatusCodes.Status404NotFound, "order_not_found");
        if (!order.TryCancel()) return Error(StatusCodes.Status409Conflict, "invalid_state");
        Inventory.Restock(order.Lines);
        Report.Apply(products, order.Quote, -1);
        Interlocked.Increment(ref Stats.OrdersCancelled);
        return Json(StatusCodes.Status200OK, OrderView.From(order), AppJsonContext.Default.OrderView);
    }

    private Response GetStats()
    {
        var s = Stats;
        var view = new StatsView(
            Interlocked.Read(ref s.CartsCreated), Interlocked.Read(ref s.CartsEvicted), Carts.Count,
            Interlocked.Read(ref s.CheckoutsStarted), Interlocked.Read(ref s.CheckoutsInsufficientStock),
            Interlocked.Read(ref s.OrdersConfirmed), Interlocked.Read(ref s.OrdersDeclined), Interlocked.Read(ref s.OrdersPaymentFailed),
            Interlocked.Read(ref s.OrdersCancelled), Interlocked.Read(ref s.OrdersEvicted), Orders.Count,
            Math.Max(0, Interlocked.Read(ref s.CheckoutsInFlight)), Interlocked.Read(ref s.PaymentCalls), Math.Max(0, Inventory.UnitsReserved));
        return Json(StatusCodes.Status200OK, view, AppJsonContext.Default.StatsView);
    }
}
