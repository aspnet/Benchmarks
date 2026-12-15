using System.Net;
using System.Text.Json;

namespace OrderWorkflow;

public enum PaymentOutcome { Approved, Declined, Failed }

public sealed record PaymentRequest(long OrderId, int CustomerId, long AmountCents);

public readonly record struct PaymentResult(PaymentOutcome Outcome, string? AuthorizationId);

/// <summary>Client for the external payment service (section 6): HTTP/1.1, pooled connections, 2 s timeout, no retry.</summary>
public sealed class PaymentClient : IDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(2000);

    private readonly HttpClient _http;
    private readonly Uri _authorizeUri;
    private readonly ILogger _logger;

    public PaymentClient(string authorizeUrl, ILogger logger)
    {
        _authorizeUri = new Uri(authorizeUrl, UriKind.Absolute);
        _logger = logger;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            ConnectTimeout = Timeout,
        };
        _http = new HttpClient(handler)
        {
            Timeout = Timeout,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
    }

    public async Task<PaymentResult> AuthorizeAsync(PaymentRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(request, AppJsonContext.Default.PaymentRequest);
            using var message = new HttpRequestMessage(HttpMethod.Post, _authorizeUri)
            {
                Content = new ByteArrayContent(body) { Headers = { { "Content-Type", "application/json" } } },
            };
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK) return Failed();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return Interpret(bytes, request.OrderId);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            _logger.LogDebug(ex, "Payment call for order {OrderId} failed", request.OrderId);
            return Failed();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error calling the payment service for order {OrderId}", request.OrderId);
            return Failed();
        }
    }

    /// <summary>Validates a 200 response body against the request.</summary>
    public static PaymentResult Interpret(byte[] body, long orderId)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Failed();
            if (!root.TryGetProperty("orderId", out var id) || !JsonInput.TryGetInteger(id, out var responseOrderId) || responseOrderId != orderId) return Failed();
            if (!root.TryGetProperty("approved", out var approved) || approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Failed();
            var hasAuth = root.TryGetProperty("authorizationId", out var auth);
            if (approved.GetBoolean())
            {
                if (!hasAuth || auth.ValueKind != JsonValueKind.String) return Failed();
                var authId = auth.GetString();
                return string.IsNullOrEmpty(authId) ? Failed() : new PaymentResult(PaymentOutcome.Approved, authId);
            }
            return hasAuth && auth.ValueKind != JsonValueKind.Null ? Failed() : new PaymentResult(PaymentOutcome.Declined, null);
        }
        catch (JsonException)
        {
            return Failed();
        }
    }

    private static PaymentResult Failed() => new(PaymentOutcome.Failed, null);

    public void Dispose() => _http.Dispose();
}
