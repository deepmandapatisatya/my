using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace LaundryPay.Api.Services;

/// <summary>What the gateway tells us after the customer finishes checkout (the webhook body).</summary>
public record WebhookEvent(string Event, string OrderId, string PaymentId, long AmountPaise);

/// <summary>
/// MOCK payment gateway - local stand-in for Razorpay / Cashfree / PhonePe.
///
/// It imitates the three things a real gateway does for us:
///   1. CreateOrder  -> gives us an order id and a hosted checkout page (here: /gateway/{order})
///   2. Webhook      -> after the customer pays, the gateway calls OUR server with a SIGNED body,
///                      and we must verify the signature before trusting it
///   3. Refund       -> we ask the gateway to send money back
///
/// To go live, replace the internals of this class with the real SDK / REST calls.
/// The rest of the app only uses the public methods below.
///
/// Registered as a SINGLETON (it keeps no per-request state).
/// </summary>
public class MockGateway(IOptions<AppSettings> options, IServiceScopeFactory scopes, ILogger<MockGateway> log)
{
    private static string Hex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public string CreateOrder() => "order_" + Hex(7);
    public string NewPaymentId() => "pay_" + Hex(7);

    /// <summary>HMAC-SHA256 of the raw webhook body, hex encoded (the idea behind Razorpay's X-Razorpay-Signature).</summary>
    public string Sign(string rawBody)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(options.Value.WebhookSecret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawBody))).ToLowerInvariant();
    }

    /// <summary>Constant-time signature check. NEVER trust a webhook without this.</summary>
    public bool Verify(string rawBody, string? signature) =>
        !string.IsNullOrEmpty(signature) && Fmt.SafeEquals(Sign(rawBody), signature);

    /// <summary>Pretend to refund through the gateway. A real one returns a refund id and settles in 3-7 days.</summary>
    public async Task<string> RefundAsync(string? gatewayPaymentId, long amountPaise)
    {
        await Task.Delay(150);
        if (string.IsNullOrEmpty(gatewayPaymentId))
            throw new InvalidOperationException("Cannot refund: the payment has no gateway id.");
        return "rfnd_" + Hex(7);
    }

    /// <summary>
    /// Simulates the gateway calling our webhook shortly after checkout.
    /// The body is signed exactly as a real gateway would, and goes through the same
    /// <see cref="WebhookService.HandleAsync"/> that the public POST /webhooks/payment endpoint uses,
    /// so the signature check really runs.
    /// </summary>
    public void DeliverWebhookLater(WebhookEvent ev, int delayMs = 400)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs);
                var raw = JsonSerializer.Serialize(ev, JsonOptions.Snake);
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<WebhookService>().HandleAsync(raw, Sign(raw));
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Mock gateway webhook delivery failed");
            }
        });
    }
}
