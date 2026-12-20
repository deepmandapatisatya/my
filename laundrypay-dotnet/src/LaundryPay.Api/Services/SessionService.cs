using System.Text.RegularExpressions;
using LaundryPay.Api.Data;
using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LaundryPay.Api.Services;

public record MachinePublic(string Code, string Name, string Location, string Type, long PricePaise, int CycleSeconds, string Availability);
public record CreatedSession(string SessionId, string OrderId, string PayUrl);
public record CheckoutInfo(string OrderId, string SessionId, long AmountPaise, string Status, string Machine, string Merchant);

/// <summary>
/// The customer's side of the app: look up a machine, start a checkout, and the
/// shared "this session failed" logic.
///
/// Session lifecycle
///   created   customer scanned the QR and started checkout (machine is "reserved")
///   paid      gateway webhook confirmed payment; a START command is queued
///   starting  device was handed the command but has not confirmed yet
///   running   device confirmed; countdown + power draw are streamed live
///   done      device reported the cycle finished
///   failed    payment failed / machine never started / stopped early / lost contact
///   expired   customer never paid
/// </summary>
public class SessionService(
    AppDbContext db, IOptions<AppSettings> options, MockGateway gateway,
    Realtime realtime, RefundService refunds, ILogger<SessionService> log)
{
    private static readonly Regex EmailRe = new(@"^[^\s@<>]+@[^\s@<>]+\.[^\s@<>]+$");
    private static readonly Regex PhoneRe = new(@"^[0-9+\-\s]{8,15}$");

    // ---------- machines ------------------------------------------------------

    public async Task<Machine> MachineOr404Async(string? code)
    {
        var upper = (code ?? "").Trim().ToUpperInvariant();
        return await db.Machines.AsNoTracking().FirstOrDefaultAsync(m => m.Code == upper)
            ?? throw new AppException(404, "Unknown machine. Please check the QR sticker.");
    }

    public async Task<MachinePublic> ToPublicAsync(Machine m) =>
        new(m.Code, m.Name, m.Location, m.Type, m.PricePaise, m.CycleSeconds, await db.AvailabilityAsync(m, options.Value));

    public async Task<MachinePublic> GetMachineAsync(string code) => await ToPublicAsync(await MachineOr404Async(code));

    public async Task<List<MachinePublic>> ListMachinesAsync()
    {
        var machines = await db.Machines.AsNoTracking().OrderBy(m => m.Code).ToListAsync();
        var result = new List<MachinePublic>();
        foreach (var m in machines) result.Add(await ToPublicAsync(m));
        return result;
    }

    // ---------- checkout -----------------------------------------------------------

    /// <summary>The customer scanned the QR and pressed "Pay": create the session and the gateway order.</summary>
    public async Task<CreatedSession> CreateSessionAsync(string? code, string? email, string? phone)
    {
        email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        if (email is not null && !EmailRe.IsMatch(email)) throw new AppException(400, "That email address does not look right.");
        if (phone is not null && !PhoneRe.IsMatch(phone)) throw new AppException(400, "That phone number does not look right.");

        var upper = (code ?? "").Trim().ToUpperInvariant();
        await using var tx = await db.Database.BeginTransactionAsync();

        // Lock the machine row so two customers scanning at the same moment cannot both get it.
        // (Node was single-threaded; in .NET requests run in parallel, so we lock explicitly.)
        var machine = (await db.Machines
            .FromSqlInterpolated($"SELECT * FROM machines WHERE code = {upper} FOR UPDATE")
            .ToListAsync()).FirstOrDefault()
            ?? throw new AppException(404, "Unknown machine. Please check the QR sticker.");

        var availability = await db.AvailabilityAsync(machine, options.Value);
        if (availability != "idle")
        {
            throw new AppException(409, availability switch
            {
                "offline" => "This machine is offline right now.",
                "busy" => "This machine is in use.",
                _ => "Someone else is paying for this machine. Try again in a minute.",
            });
        }

        var id = Ids.New();
        var orderId = gateway.CreateOrder();
        var now = DateTime.UtcNow;
        db.Sessions.Add(new Session
        {
            Id = id, MachineId = machine.Id, State = SessionState.Created, AmountPaise = machine.PricePaise,
            CycleSeconds = machine.CycleSeconds, ContactEmail = email, ContactPhone = phone, CreatedAt = now,
        });
        db.Payments.Add(new Payment
        {
            SessionId = id, OrderId = orderId, AmountPaise = machine.PricePaise, Status = PayStatus.Created, CreatedAt = now,
        });
        db.AddLedger(id, "session_created", 0, new { machine = machine.Code });
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        // In production this URL is the Razorpay/Cashfree hosted page, or a UPI intent link.
        return new CreatedSession(id, orderId, $"/gateway/{orderId}");
    }

    // ---------- the mock checkout page ---------------------------------------------------

    public async Task<CheckoutInfo> CheckoutInfoAsync(string orderId)
    {
        var pay = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == orderId)
            ?? throw new AppException(404, "Unknown order");
        var s = await db.Sessions.AsNoTracking().FirstAsync(x => x.Id == pay.SessionId);
        var m = await db.Machines.AsNoTracking().FirstAsync(x => x.Id == s.MachineId);
        return new CheckoutInfo(orderId, s.Id, pay.AmountPaise, pay.Status, m.Name, "Demo Laundromat");
    }

    /// <summary>The customer pressed "Approve" or "Fail" on the mock UPI page. The gateway then calls our webhook.</summary>
    public async Task<object> ConfirmCheckoutAsync(string orderId, string? outcome)
    {
        if (outcome is not ("success" or "failure")) throw new AppException(400, "outcome must be success or failure");
        var pay = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == orderId)
            ?? throw new AppException(404, "Unknown order");
        if (pay.Status != PayStatus.Created) throw new AppException(409, "This checkout was already completed.");

        gateway.DeliverWebhookLater(new WebhookEvent(
            outcome == "success" ? "payment.captured" : "payment.failed", orderId, gateway.NewPaymentId(), pay.AmountPaise));
        return new { ok = true, session_id = pay.SessionId };
    }

    // ---------- failures -----------------------------------------------------------------

    /// <summary>
    /// Mark a session failed (exactly once, even if two things notice at the same time) and,
    /// by default, refund automatically.
    /// <paramref name="fraction"/> = share of the price to refund (1 = everything, 0.6 = the unused 60%).
    /// With <paramref name="autoRefund"/> false a refund REQUEST is opened for the operator to review instead.
    /// </summary>
    public async Task FailSessionAsync(string sessionId, string reason, double fraction = 1, bool autoRefund = true, string? detail = null)
    {
        var s = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sessionId);
        if (s is null) return;
        var wasCreated = s.State == SessionState.Created;
        var now = DateTime.UtcNow;

        // The WHERE clause is the guard: only the first caller finds a not-yet-settled session.
        var changed = await db.Sessions
            .Where(x => x.Id == sessionId &&
                (x.State == SessionState.Created || x.State == SessionState.Paid ||
                 x.State == SessionState.Starting || x.State == SessionState.Running))
            .ExecuteUpdateAsync(u => u
                .SetProperty(x => x.State, SessionState.Failed)
                .SetProperty(x => x.FailReason, reason)
                .SetProperty(x => x.FinishedAt, (DateTime?)now)
                .SetProperty(x => x.PowerW, (double?)0));
        if (changed == 0) return; // already settled by someone else

        await db.Commands.Where(c => c.SessionId == sessionId && (c.Status == CmdStatus.Pending || c.Status == CmdStatus.Sent))
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, CmdStatus.Cancelled));
        db.AddLedger(sessionId, "session_failed", 0, new { reason, detail });
        await db.SaveChangesAsync();
        await realtime.PublishAsync(sessionId);

        if (wasCreated) return; // never paid, nothing to refund

        if (autoRefund)
        {
            var amount = (long)Math.Round(s.AmountPaise * Math.Clamp(fraction, 0, 1), MidpointRounding.AwayFromZero);
            if (amount <= 0) return;
            try
            {
                await refunds.IssueRefundAsync(sessionId, amount, "auto", ReasonText(reason));
            }
            catch (Exception ex)
            {
                // Don't lose the customer's money silently: leave a request for the operator.
                log.LogError(ex, "Automatic refund failed for session {SessionId}", sessionId);
                await refunds.OpenRequestAsync(sessionId, "auto", "Automatic refund failed - please review", null);
            }
        }
        else
        {
            await refunds.OpenRequestAsync(sessionId, "auto", "No completion report from the machine - please review", null);
            await realtime.PublishAsync(sessionId);
        }
    }

    private static string ReasonText(string reason) => reason switch
    {
        Fail.NoStartAck => "The machine did not start",
        Fail.DeviceError => "The machine stopped before the cycle finished",
        Fail.Expired => "Checkout expired",
        _ => reason,
    };
}
