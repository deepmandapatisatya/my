namespace LaundryPay.Api;

/// <summary>
/// Every tunable value, bound from the "LaundryPay" section of appsettings.json.
/// Override any of them with an environment variable using a double underscore,
/// e.g.  LaundryPay__StartTimeoutS=5   or   ConnectionStrings__Default="Host=...".
/// </summary>
public class AppSettings
{
    /// <summary>Used to build links inside emails (status page, refund page).</summary>
    public string PublicBaseUrl { get; set; } = "http://localhost:5080";

    // --- secrets: CHANGE THESE outside local development ---
    public string WebhookSecret { get; set; } = "dev-webhook-secret"; // signs payment webhooks (HMAC-SHA256)
    public string DeviceKey { get; set; } = "dev-device-key";         // seeded onto every demo machine
    public string OperatorUser { get; set; } = "admin";
    public string OperatorPass { get; set; } = "admin";

    /// <summary>Local replacement for Amazon SES: emails are written here as HTML files.</summary>
    public string OutboxDir { get; set; } = "outbox";

    /// <summary>Create the tables on startup if they do not exist (prototype convenience; use migrations in production).</summary>
    public bool AutoCreateDatabase { get; set; } = true;

    // --- business rules ---
    public int StartTimeoutS { get; set; } = 20;      // paid but machine never confirmed start -> automatic full refund
    public int ReservationS { get; set; } = 180;      // an unpaid checkout "holds" the machine this long
    public int ExpireCreatedS { get; set; } = 600;    // unpaid checkout is closed after this long
    public int OfflineAfterS { get; set; } = 15;      // no heartbeat for this long -> machine shown offline
    public int CompletionGraceS { get; set; } = 30;   // cycle should be over; no "done" report -> flag for operator review
    public int RefundWindowDays { get; set; } = 7;
    public int GstPercent { get; set; } = 18;         // price is GST-inclusive; only used to print receipts
    public int GatewayFeePct { get; set; } = 2;       // payout estimate
    public int PlatformFeePct { get; set; } = 3;      // payout estimate (your revenue share)
    public int WorkerIntervalMs { get; set; } = 1000; // how often the background timeout checks run
}
