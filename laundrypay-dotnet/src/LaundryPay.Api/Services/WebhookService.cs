using System.Text.Json;
using LaundryPay.Api.Data;
using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LaundryPay.Api.Services;

/// <summary>
/// Handles the payment gateway's webhook (POST /webhooks/payment).
///  - Verifies the signature on the RAW body (never trust an unsigned webhook).
///  - Is idempotent: gateways retry, so the same event may arrive twice; the second one changes nothing.
/// </summary>
public class WebhookService(
    AppDbContext db, MockGateway gateway, RefundService refunds, Realtime realtime, Notifier notifier, ILogger<WebhookService> log)
{
    public async Task<object> HandleAsync(string rawBody, string? signature)
    {
        if (!gateway.Verify(rawBody, signature)) throw new AppException(401, "Bad signature");

        WebhookEvent? ev;
        try { ev = JsonSerializer.Deserialize<WebhookEvent>(rawBody, JsonOptions.Snake); }
        catch (JsonException) { throw new AppException(400, "Bad JSON"); }
        if (ev is null) throw new AppException(400, "Bad JSON");

        var pay = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == ev.OrderId)
            ?? throw new AppException(404, "Unknown order");
        if (ev.AmountPaise != pay.AmountPaise) throw new AppException(400, "Amount mismatch"); // never trust amounts blindly
        var sessionId = pay.SessionId;
        var now = DateTime.UtcNow;

        // ---------- payment failed ----------
        if (ev.Event == "payment.failed")
        {
            var claimed = await db.Payments.Where(p => p.Id == pay.Id && p.Status == PayStatus.Created)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, PayStatus.Failed));
            if (claimed == 1)
            {
                await db.Sessions.Where(x => x.Id == sessionId && x.State == SessionState.Created)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(x => x.State, SessionState.Failed)
                        .SetProperty(x => x.FailReason, Fail.PaymentFailed)
                        .SetProperty(x => x.FinishedAt, (DateTime?)now));
                db.AddLedger(sessionId, "payment_failed");
                await db.SaveChangesAsync();
                await realtime.PublishAsync(sessionId);
            }
            return new { ok = true };
        }

        if (ev.Event != "payment.captured") return new { ok = true, ignored = true };

        // ---------- payment captured ----------
        bool late; // true when the customer paid after we had already expired the checkout
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            // The WHERE status='created' is the idempotency guard: a duplicate webhook finds 0 rows.
            var claimed = await db.Payments.Where(p => p.Id == pay.Id && p.Status == PayStatus.Created)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(p => p.Status, PayStatus.Paid)
                    .SetProperty(p => p.GatewayPaymentId, ev.PaymentId));
            if (claimed != 1) return new { ok = true, duplicate = true };

            db.AddLedger(sessionId, "payment_captured", pay.AmountPaise, new { payment_id = ev.PaymentId });

            var moved = await db.Sessions.Where(x => x.Id == sessionId && x.State == SessionState.Created)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.State, SessionState.Paid)
                    .SetProperty(x => x.PaidAt, (DateTime?)now));
            late = moved != 1;

            if (late)
            {
                await db.Sessions.Where(x => x.Id == sessionId)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.PaidAt, (DateTime?)now));
            }
            else
            {
                // Queue the START command. The device picks it up on its next report (MQTT in production).
                var s0 = await db.Sessions.AsNoTracking().FirstAsync(x => x.Id == sessionId);
                db.Commands.Add(new DeviceCommand
                {
                    MachineId = s0.MachineId, SessionId = sessionId, Action = "start",
                    Seconds = s0.CycleSeconds, Status = CmdStatus.Pending, CreatedAt = now,
                });
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        if (late)
        {
            // Money arrived for a session we can no longer serve -> give it straight back.
            try
            {
                await refunds.IssueRefundAsync(sessionId, pay.AmountPaise, "auto", "Payment arrived after the checkout expired");
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Refund of late payment failed for session {SessionId}", sessionId);
            }
            return new { ok = true, refunded = true };
        }

        // Email the receipt (only if the customer gave an address).
        var session = await db.Sessions.AsNoTracking().FirstAsync(x => x.Id == sessionId);
        var machine = await db.Machines.AsNoTracking().FirstAsync(x => x.Id == session.MachineId);
        var (subject, html) = notifier.Receipt(session, machine, ev.PaymentId);
        await notifier.SendAsync(sessionId, "receipt", session.ContactEmail, subject, html);

        await realtime.PublishAsync(sessionId);
        return new { ok = true };
    }
}
