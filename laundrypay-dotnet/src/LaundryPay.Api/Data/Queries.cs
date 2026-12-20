using System.Text.Json;
using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LaundryPay.Api.Data;

/// <summary>Small query helpers shared by several services.</summary>
public static class Queries
{
    /// <summary>Money already sent back (or being sent back) for a session.</summary>
    public static async Task<long> RefundedTotalAsync(this AppDbContext db, string sessionId) =>
        await db.Refunds
            .Where(r => r.SessionId == sessionId && (r.Status == RefundState.Processing || r.Status == RefundState.Refunded))
            .SumAsync(r => r.AmountPaise);

    /// <summary>How much of the customer's payment can still be refunded.</summary>
    public static async Task<long> RefundableAsync(this AppDbContext db, string sessionId)
    {
        var pay = await db.Payments.AsNoTracking()
            .Where(p => p.SessionId == sessionId)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync();
        if (pay is null || (pay.Status != PayStatus.Paid && pay.Status != PayStatus.PartiallyRefunded)) return 0;
        return pay.AmountPaise - await db.RefundedTotalAsync(sessionId);
    }

    /// <summary>
    /// Adds an audit-trail row (the caller saves). Amounts: positive = money in, negative = money out.
    /// </summary>
    public static void AddLedger(this AppDbContext db, string? sessionId, string type, long amountPaise = 0, object? meta = null) =>
        db.Ledger.Add(new LedgerEntry
        {
            SessionId = sessionId,
            Type = type,
            AmountPaise = amountPaise,
            Meta = meta is null ? null : JsonSerializer.Serialize(meta),
            CreatedAt = DateTime.UtcNow,
        });

    /// <summary>
    /// idle | busy | reserved | offline - derived live from the data, never stored.
    ///  offline  = the device has not sent a heartbeat recently
    ///  busy     = a paid session is starting/running on it
    ///  reserved = someone is in the middle of paying for it
    /// </summary>
    public static async Task<string> AvailabilityAsync(this AppDbContext db, Machine m, AppSettings cfg)
    {
        var now = DateTime.UtcNow;
        if (m.LastSeen is null || now - m.LastSeen.Value > TimeSpan.FromSeconds(cfg.OfflineAfterS)) return "offline";

        var busy = await db.Sessions.AsNoTracking().AnyAsync(s => s.MachineId == m.Id &&
            (s.State == SessionState.Paid || s.State == SessionState.Starting || s.State == SessionState.Running));
        if (busy) return "busy";

        var heldSince = now.AddSeconds(-cfg.ReservationS);
        var held = await db.Sessions.AsNoTracking().AnyAsync(s =>
            s.MachineId == m.Id && s.State == SessionState.Created && s.CreatedAt > heldSince);
        return held ? "reserved" : "idle";
    }
}
