using System.Text.RegularExpressions;
using LaundryPay.Api.Data;
using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LaundryPay.Api.Services;

/// <summary>
/// Everything about getting money back: automatic refunds (machine fault), customer
/// requests, and operator decisions.
///
/// MONEY SAFETY: a refund first RESERVES its amount inside a database transaction
/// (row status 'processing', with the payment row locked FOR UPDATE), and only then
/// calls the gateway. Two simultaneous refunds can therefore never exceed what was paid.
/// </summary>
public class RefundService(
    AppDbContext db, IOptions<AppSettings> options, MockGateway gateway,
    Realtime realtime, Notifier notifier, SessionViewBuilder views)
{
    private static readonly Regex EmailRe = new(@"^[^\s@<>]+@[^\s@<>]+\.[^\s@<>]+$");

    /// <summary>Creates a refund REQUEST (status 'requested') for the whole refundable amount.</summary>
    public async Task<string> OpenRequestAsync(string sessionId, string kind, string reason, string? note)
    {
        var id = Ids.New();
        db.Refunds.Add(new Refund
        {
            Id = id, SessionId = sessionId, Kind = kind, Reason = reason, Note = note,
            Status = RefundState.Requested, AmountPaise = await db.RefundableAsync(sessionId), CreatedAt = DateTime.UtcNow,
        });
        db.AddLedger(sessionId, "refund_requested", 0, new { refund_id = id, kind, reason });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Actually sends money back. <paramref name="refundId"/> is set when an approved request is being paid out.</summary>
    public async Task<string> IssueRefundAsync(
        string sessionId, long amountPaise, string kind, string reason,
        string? note = null, string decidedBy = "system", string? refundId = null)
    {
        string id;
        Payment pay;

        // ---- step 1: lock the payment row and RESERVE the amount ----
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            // FOR UPDATE makes concurrent refunds for the same payment wait their turn.
            var rows = await db.Payments.FromSqlInterpolated(
                    $"SELECT * FROM payments WHERE session_id = {sessionId} ORDER BY created_at DESC LIMIT 1 FOR UPDATE")
                .AsNoTracking().ToListAsync();
            pay = rows.FirstOrDefault() ?? throw new AppException(409, "There is no captured payment to refund.");
            if (pay.Status != PayStatus.Paid && pay.Status != PayStatus.PartiallyRefunded)
                throw new AppException(409, "There is no captured payment to refund.");

            var left = pay.AmountPaise - await db.RefundedTotalAsync(sessionId);
            if (amountPaise <= 0 || amountPaise > left)
                throw new AppException(409, "That refund is more than what is still refundable.");

            var now = DateTime.UtcNow;
            if (refundId is not null)
            {
                // Pay out a request the operator (or an auto-rule) approved. The conditional update
                // guarantees it can only be paid out once.
                var moved = await db.Refunds.Where(r => r.Id == refundId && r.Status == RefundState.Approved)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(r => r.Status, RefundState.Processing)
                        .SetProperty(r => r.AmountPaise, amountPaise)
                        .SetProperty(r => r.DecidedBy, decidedBy)
                        .SetProperty(r => r.DecidedAt, (DateTime?)now));
                if (moved != 1) throw new AppException(409, "This refund is not in an approvable state.");
                id = refundId;
            }
            else
            {
                id = Ids.New();
                db.Refunds.Add(new Refund
                {
                    Id = id, SessionId = sessionId, Kind = kind, Reason = reason, Note = note,
                    Status = RefundState.Processing, AmountPaise = amountPaise,
                    DecidedBy = decidedBy, DecidedAt = now, CreatedAt = now,
                });
                await db.SaveChangesAsync();
            }
            await tx.CommitAsync();
        }

        // ---- step 2: call the gateway, then mark the refund done ----
        try
        {
            var gatewayRefundId = await gateway.RefundAsync(pay.GatewayPaymentId, amountPaise);

            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Refunds.Where(r => r.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, RefundState.Refunded)
                .SetProperty(r => r.GatewayRefundId, gatewayRefundId));
            var total = await db.RefundedTotalAsync(sessionId);
            var newPayStatus = total >= pay.AmountPaise ? PayStatus.Refunded : PayStatus.PartiallyRefunded;
            await db.Payments.Where(p => p.Id == pay.Id).ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, newPayStatus));
            // Refunds are NEGATIVE in the ledger, so a fully refunded session nets to zero.
            db.AddLedger(sessionId, "refund_issued", -amountPaise, new { refund_id = id, gateway_refund_id = gatewayRefundId, kind });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch
        {
            // Release the reservation so the money can be refunded again later.
            await db.Refunds.Where(r => r.Id == id).ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, RefundState.Failed));
            throw;
        }

        await realtime.PublishAsync(sessionId);
        var email = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.ContactEmail).FirstOrDefaultAsync();
        await notifier.SendAsync(sessionId, "refund", email, $"Refund of {Fmt.Rupees(amountPaise)} initiated",
            notifier.Simple("Refund initiated",
                $"We have started a refund of <b>{Fmt.Rupees(amountPaise)}</b> to your original UPI source. It usually reaches you in 3-7 working days."));
        return id;
    }

    /// <summary>A customer asks for their money back from the page linked in their receipt (no login).</summary>
    public async Task<SessionView> RequestRefundAsync(string? sessionId, string? reason, string? note, string? email)
    {
        var s = string.IsNullOrEmpty(sessionId) ? null : await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sessionId);
        if (s is null) throw new AppException(404, "We could not find that session.");

        var pay = await db.Payments.AsNoTracking().Where(p => p.SessionId == s.Id).OrderByDescending(p => p.CreatedAt).FirstOrDefaultAsync();
        if (pay is null || (pay.Status != PayStatus.Paid && pay.Status != PayStatus.PartiallyRefunded))
            throw new AppException(409, "No payment was received for this session.");

        var window = TimeSpan.FromDays(options.Value.RefundWindowDays);
        if (s.PaidAt is null || DateTime.UtcNow - s.PaidAt.Value > window)
            throw new AppException(409, $"Refund requests must be made within {options.Value.RefundWindowDays} days.");

        var hasOpen = await db.Refunds.AnyAsync(r => r.SessionId == s.Id &&
            (r.Status == RefundState.Requested || r.Status == RefundState.Approved || r.Status == RefundState.Processing));
        if (hasOpen) throw new AppException(409, "A refund request is already open for this session.");
        if (await db.RefundableAsync(s.Id) <= 0) throw new AppException(409, "This payment has already been fully refunded.");

        if (!string.IsNullOrWhiteSpace(email))
        {
            if (!EmailRe.IsMatch(email)) throw new AppException(400, "That email address does not look right.");
            if (s.ContactEmail is null)
            {
                var trimmed = email.Trim();
                await db.Sessions.Where(x => x.Id == s.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.ContactEmail, trimmed));
            }
        }

        var cleanReason = (reason ?? "other").Trim();
        if (cleanReason.Length > 60) cleanReason = cleanReason[..60];
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : (note.Length > 500 ? note[..500] : note);

        var refundId = await OpenRequestAsync(s.Id, "manual", cleanReason, cleanNote);

        if (s.State == SessionState.Failed)
        {
            // AUTO-APPROVE RULE: our own logs already confirm the machine failed, so no human needs to look at it.
            await db.Refunds.Where(r => r.Id == refundId && r.Status == RefundState.Requested)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, RefundState.Approved));
            await IssueRefundAsync(s.Id, await db.RefundableAsync(s.Id), "manual", cleanReason, cleanNote, "auto-rule", refundId);
        }
        else
        {
            var contact = await db.Sessions.AsNoTracking().Where(x => x.Id == s.Id).Select(x => x.ContactEmail).FirstOrDefaultAsync();
            await notifier.SendAsync(s.Id, "refund_received", contact, "We received your refund request",
                notifier.Simple("Refund request received", "The machine operator will review your request and update you by email.",
                    "View status", notifier.RefundUrl(s.Id)));
        }

        await realtime.PublishAsync(s.Id);
        return (await views.BuildAsync(s.Id))!;
    }

    /// <summary>Operator approves or rejects a customer's refund request.</summary>
    public async Task DecideAsync(string refundId, string? decision, long? amountPaise, string by = "operator")
    {
        var r = await db.Refunds.AsNoTracking().FirstOrDefaultAsync(x => x.Id == refundId)
            ?? throw new AppException(404, "Unknown refund request");
        var email = await db.Sessions.AsNoTracking().Where(x => x.Id == r.SessionId).Select(x => x.ContactEmail).FirstOrDefaultAsync();

        if (decision == "reject")
        {
            // The conditional update makes "decide" safe against double clicks: only one caller wins.
            var rejected = await db.Refunds.Where(x => x.Id == refundId && x.Status == RefundState.Requested)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.Status, RefundState.Rejected)
                    .SetProperty(x => x.DecidedBy, by)
                    .SetProperty(x => x.DecidedAt, (DateTime?)DateTime.UtcNow));
            if (rejected != 1) throw new AppException(409, "This request has already been decided.");
            db.AddLedger(r.SessionId, "refund_rejected", 0, new { refund_id = refundId });
            await db.SaveChangesAsync();
            await notifier.SendAsync(r.SessionId, "refund_rejected", email, "Update on your refund request",
                notifier.Simple("Refund request declined", "After review, we could not approve this refund. Reply to the operator if you think this is a mistake."));
            await realtime.PublishAsync(r.SessionId);
            return;
        }

        if (decision != "approve") throw new AppException(400, "decision must be approve or reject");

        var approved = await db.Refunds.Where(x => x.Id == refundId && x.Status == RefundState.Requested)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, RefundState.Approved));
        if (approved != 1) throw new AppException(409, "This request has already been decided.");

        try
        {
            await IssueRefundAsync(r.SessionId, amountPaise ?? r.AmountPaise, r.Kind, r.Reason, r.Note, by, refundId);
        }
        catch (AppException)
        {
            // Validation failed before any money moved (e.g. amount too high): put it back in the queue.
            await db.Refunds.Where(x => x.Id == refundId && x.Status == RefundState.Approved)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, RefundState.Requested));
            throw;
        }
    }
}
