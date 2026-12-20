namespace LaundryPay.Api.Domain;

// ---------------------------------------------------------------------------
// Database entities. Conventions:
//  * Money is stored as integer PAISE (1 rupee = 100 paise) - never floats.
//  * Timestamps are UTC (PostgreSQL timestamptz).
//  * State/status values are plain strings (see the constants below) so they
//    read naturally in SQL and in the JSON the web pages consume.
// ---------------------------------------------------------------------------

public class Operator
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? GstNo { get; set; }
}

/// <summary>One physical machine. <c>Code</c> is what the QR sticker encodes.</summary>
public class Machine
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public int OperatorId { get; set; }
    public string Name { get; set; } = "";
    public string Location { get; set; } = "";
    public string Type { get; set; } = "washer"; // washer | dryer | ...
    public long PricePaise { get; set; }
    public int CycleSeconds { get; set; }          // demo-friendly; real washers are 1800+
    public string DeviceKey { get; set; } = "";    // secret the ESP32 / simulator sends with every report
    public string FaultMode { get; set; } = "none"; // testing aid: none | no_start | stop_early
    public DateTime? LastSeen { get; set; }        // last heartbeat from the device
    public string? LastState { get; set; }
    public double? LastPowerW { get; set; }
}

/// <summary>
/// One customer paying for one cycle on one machine.
/// created -> paid -> starting -> running -> done   (or failed / expired along the way)
/// </summary>
public class Session
{
    public string Id { get; set; } = "";
    public int MachineId { get; set; }
    public string State { get; set; } = SessionState.Created;
    public long AmountPaise { get; set; }
    public int CycleSeconds { get; set; }          // copied at creation so later price/cycle edits don't affect it
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? PaidAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public double? PowerW { get; set; }
    public string? FailReason { get; set; }        // see Fail.*
}

public class Payment
{
    public int Id { get; set; }
    public string SessionId { get; set; } = "";
    public string OrderId { get; set; } = "";      // gateway order id
    public string? GatewayPaymentId { get; set; }  // set when captured
    public long AmountPaise { get; set; }
    public string Status { get; set; } = PayStatus.Created;
    public DateTime CreatedAt { get; set; }
}

/// <summary>A command waiting for a device to pick up (stand-in for an MQTT topic).</summary>
public class DeviceCommand
{
    public int Id { get; set; }
    public int MachineId { get; set; }
    public string SessionId { get; set; } = "";
    public string Action { get; set; } = "start";
    public int Seconds { get; set; }
    public string Status { get; set; } = CmdStatus.Pending;
    public DateTime CreatedAt { get; set; }
}

public class Refund
{
    public string Id { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string Kind { get; set; } = "manual";   // auto (system detected a fault) | manual (customer asked)
    public string Reason { get; set; } = "";
    public string? Note { get; set; }
    public string Status { get; set; } = RefundState.Requested;
    public long AmountPaise { get; set; }
    public string? GatewayRefundId { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Append-only audit trail of everything that touches money or machine state.</summary>
public class LedgerEntry
{
    public long Id { get; set; }
    public string? SessionId { get; set; }
    public string Type { get; set; } = "";         // session_created | payment_captured | started | done | refund_issued ...
    public long AmountPaise { get; set; }          // + money in, - money out
    public string? Meta { get; set; }              // JSON (stored as jsonb)
    public DateTime CreatedAt { get; set; }
}

/// <summary>Every email we "send" (local replacement for Amazon SES).</summary>
public class NotificationLog
{
    public int Id { get; set; }
    public string? SessionId { get; set; }
    public string Kind { get; set; } = "";
    public string ToAddr { get; set; } = "";
    public string Subject { get; set; } = "";
    public string File { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

// ---- string constants (kept as strings so DB values, JSON and the web pages all agree) ----

public static class SessionState
{
    public const string Created = "created", Paid = "paid", Starting = "starting", Running = "running",
        Done = "done", Failed = "failed", Expired = "expired";
}

public static class PayStatus
{
    public const string Created = "created", Paid = "paid", Failed = "failed", Expired = "expired",
        PartiallyRefunded = "partially_refunded", Refunded = "refunded";
}

public static class RefundState
{
    public const string Requested = "requested", Approved = "approved", Processing = "processing",
        Refunded = "refunded", Rejected = "rejected", Failed = "failed";
}

public static class CmdStatus
{
    public const string Pending = "pending", Sent = "sent", Acked = "acked", Cancelled = "cancelled";
}

public static class Fail
{
    public const string PaymentFailed = "payment_failed", NoStartAck = "no_start_ack", DeviceError = "device_error",
        NoCompletionReport = "no_completion_report", Expired = "expired";
}
