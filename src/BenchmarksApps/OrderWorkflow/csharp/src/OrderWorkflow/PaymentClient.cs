using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace OrderWorkflow;

public enum PaymentOutcome { Approved, Declined, Failed }

public readonly record struct PaymentResult(PaymentOutcome Outcome, string? AuthorizationId);

public sealed record PaymentRequest(long OrderId, int CustomerId, long AmountCents);

/// <summary>Client for POST {PAYMENT_URL}/authorize: pooled HTTP/1.1, 2000 ms per call, no retries.</summary>
public sealed class PaymentClient : IDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMilliseconds(2000);
    private static readonly MediaTypeHeaderValue JsonContentType = new("application/json");

    private readonly Uri _authorizeUri;
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public PaymentClient(Uri authorizeUri, ILogger logger)
    {
        _authorizeUri = authorizeUri;
        _logger = logger;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            ConnectTimeout = CallTimeout,
        };
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan, // enforced per call below
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
    }

    public async Task<PaymentResult> AuthorizeAsync(long orderId, int customerId, long amountCents)
    {
        using var cts = new CancellationTokenSource(CallTimeout);
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new PaymentRequest(orderId, customerId, amountCents), AppJsonContext.Default.PaymentRequest);
            using var request = new HttpRequestMessage(HttpMethod.Post, _authorizeUri)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(body) { Headers = { ContentType = JsonContentType } },
            };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (response.StatusCode != HttpStatusCode.OK)
                return new PaymentResult(PaymentOutcome.Failed, null);
            var payload = await response.Content.ReadAsByteArrayAsync(cts.Token);
            return Interpret(payload, orderId);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return new PaymentResult(PaymentOutcome.Failed, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error calling payment service for order {OrderId}", orderId);
            return new PaymentResult(PaymentOutcome.Failed, null);
        }
    }

    /// <summary>Validates a 200 response body; anything malformed or mismatched is a failure.</summary>
    internal static PaymentResult Interpret(byte[] payload, long orderId)
    {
        var failed = new PaymentResult(PaymentOutcome.Failed, null);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return failed;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return failed;
            if (!root.TryGetProperty("orderId", out var id) || !JsonInput.IsInteger(id) || !id.TryGetInt64(out var echoed) || echoed != orderId)
                return failed;
            if (!root.TryGetProperty("approved", out var approved) || approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return failed;
            var hasAuth = root.TryGetProperty("authorizationId", out var auth);
            if (approved.ValueKind == JsonValueKind.True)
            {
                return hasAuth && auth.ValueKind == JsonValueKind.String && auth.GetString() is { Length: > 0 } authId
                    ? new PaymentResult(PaymentOutcome.Approved, authId)
                    : failed;
            }
            return !hasAuth || auth.ValueKind == JsonValueKind.Null
                ? new PaymentResult(PaymentOutcome.Declined, null)
                : failed;
        }
    }

    public void Dispose() => _http.Dispose();
}
