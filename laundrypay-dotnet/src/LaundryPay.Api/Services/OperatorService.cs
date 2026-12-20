using System.Globalization;
using System.Text;
using LaundryPay.Api.Data;
using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LaundryPay.Api.Services;

/// <summary>Body of POST /api/operator/machines/{code}. Any field left out is unchanged.</summary>
public record MachineUpdate(long? PricePaise, int? CycleSeconds, string? FaultMode);

/// <summary>The machine owner's side: dashboard numbers, settings, CSV for the accountant.</summary>
public class OperatorService(AppDbContext db, IOptions<AppSettings> options, SessionService sessions)
{
    public async Task<MachinePublic> UpdateMachineAsync(string code, MachineUpdate req)
    {
        var upper = code.ToUpperInvariant();
        var m = await db.Machines.FirstOrDefaultAsync(x => x.Code == upper)
            ?? throw new AppException(404, "Unknown machine. Please check the QR sticker.");

        if (req.PricePaise is { } price)
        {
            if (price < 100 || price > 100_000) throw new AppException(400, "Price must be between ₹1 and ₹1000");
            m.PricePaise = price;
        }
        if (req.CycleSeconds is { } cycle)
        {
            if (cycle < 3 || cycle > 7200) throw new AppException(400, "Cycle must be 3 to 7200 seconds");
            m.CycleSeconds = cycle;
        }
        if (req.FaultMode is { } fault)
        {
            if (fault is not ("none" or "no_start" or "stop_early")) throw new AppException(400, "Unknown fault mode");
            m.FaultMode = fault;
        }
        await db.SaveChangesAsync();
        return await sessions.ToPublicAsync(m);
    }

    public async Task<object> OverviewAsync()
    {
        var cfg = options.Value;
        var startOfDayUtc = DateTime.Today.ToUniversalTime(); // "today" = the server's local calendar day

        // ---- machines ----
        var machineRows = new List<object>();
        foreach (var m in await db.Machines.AsNoTracking().OrderBy(x => x.Code).ToListAsync())
        {
            machineRows.Add(new
            {
                m.Code, m.Name, m.Location, m.Type, m.PricePaise, m.CycleSeconds,
                Availability = await db.AvailabilityAsync(m, cfg),
                m.FaultMode, LastSeen = Fmt.Ms(m.LastSeen), m.LastPowerW,
            });
        }

        // ---- today's sales ----
        var todayAmounts = await db.Ledger.AsNoTracking()
            .Where(l => l.Type == "payment_captured" && l.CreatedAt >= startOfDayUtc).Select(l => l.AmountPaise).ToListAsync();

        // ---- recent sessions ----
        var sessionRows = (await (
            from s in db.Sessions.AsNoTracking()
            join m in db.Machines on s.MachineId equals m.Id
            orderby s.CreatedAt descending
            select new { s.Id, s.State, s.AmountPaise, s.FailReason, s.CreatedAt, Machine = m.Name }).Take(25).ToListAsync())
            .Select(x => new { x.Id, x.State, x.AmountPaise, x.FailReason, CreatedAt = Fmt.Ms(x.CreatedAt), x.Machine }).ToList();

        // ---- refund requests waiting for a human ----
        var queue = (await (
            from r in db.Refunds.AsNoTracking()
            join s in db.Sessions on r.SessionId equals s.Id
            join m in db.Machines on s.MachineId equals m.Id
            where r.Status == RefundState.Requested
            orderby r.CreatedAt
            select new
            {
                r.Id, r.SessionId, r.Kind, r.Reason, r.Note, r.AmountPaise, r.CreatedAt,
                SessionState = s.State, s.FailReason, Machine = m.Name,
            }).ToListAsync())
            .Select(x => new
            {
                x.Id, x.SessionId, x.Kind, x.Reason, x.Note, x.AmountPaise, CreatedAt = Fmt.Ms(x.CreatedAt),
                x.SessionState, x.FailReason, x.Machine,
            }).ToList();

        // ---- already-handled refunds ----
        var recent = (await (
            from r in db.Refunds.AsNoTracking()
            join s in db.Sessions on r.SessionId equals s.Id
            join m in db.Machines on s.MachineId equals m.Id
            where r.Status != RefundState.Requested
            orderby r.CreatedAt descending
            select new { r.Id, r.Kind, r.Reason, r.Status, r.AmountPaise, r.DecidedBy, r.CreatedAt, Machine = m.Name }).Take(15).ToListAsync())
            .Select(x => new { x.Id, x.Kind, x.Reason, x.Status, x.AmountPaise, x.DecidedBy, CreatedAt = Fmt.Ms(x.CreatedAt), x.Machine }).ToList();

        // ---- ledger (audit trail) ----
        var ledger = (await db.Ledger.AsNoTracking().OrderByDescending(l => l.Id).Take(40).ToListAsync())
            .Select(l => new { l.Id, l.SessionId, l.Type, l.AmountPaise, CreatedAt = Fmt.Ms(l.CreatedAt) }).ToList();

        // ---- payout estimate ----
        var gross = await db.Ledger.Where(l => l.Type == "payment_captured").SumAsync(l => l.AmountPaise);
        var refunded = -await db.Ledger.Where(l => l.Type == "refund_issued").SumAsync(l => l.AmountPaise);
        var net = gross - refunded;
        var gatewayFee = (long)Math.Round(net * (decimal)cfg.GatewayFeePct / 100, MidpointRounding.AwayFromZero);
        var platformFee = (long)Math.Round(net * (decimal)cfg.PlatformFeePct / 100, MidpointRounding.AwayFromZero);

        return new
        {
            Machines = machineRows,
            Today = new { N = todayAmounts.Count, Gross = todayAmounts.Sum() },
            Sessions = sessionRows,
            RefundQueue = queue,
            RecentRefunds = recent,
            Ledger = ledger,
            Payout = new
            {
                Gross = gross, Refunds = refunded, NetSales = net,
                GatewayFee = gatewayFee, PlatformFee = platformFee, PayableToOperator = net - gatewayFee - platformFee,
            },
        };
    }

    /// <summary>CSV for the operator's accountant. Contact details are intentionally NOT included (data minimisation).</summary>
    public async Task<string> SalesCsvAsync()
    {
        var rows = await (
            from s in db.Sessions.AsNoTracking()
            join m in db.Machines on s.MachineId equals m.Id
            where s.PaidAt != null
            orderby s.CreatedAt
            select new { s.Id, m.Code, m.Name, s.State, s.AmountPaise, s.PaidAt, s.FailReason }).ToListAsync();

        var refunded = await db.Refunds.AsNoTracking().Where(r => r.Status == RefundState.Refunded)
            .GroupBy(r => r.SessionId).Select(g => new { SessionId = g.Key, Total = g.Sum(r => r.AmountPaise) })
            .ToDictionaryAsync(x => x.SessionId, x => x.Total);

        static string Money(long paise) => (paise / 100m).ToString("0.00", CultureInfo.InvariantCulture);
        var sb = new StringBuilder("session_id,machine_code,machine_name,state,amount_inr,refunded_inr,paid_at,fail_reason\n");
        foreach (var r in rows)
        {
            refunded.TryGetValue(r.Id, out var back);
            sb.Append($"{r.Id},{r.Code},{r.Name},{r.State},{Money(r.AmountPaise)},{Money(back)},{DateTime.SpecifyKind(r.PaidAt!.Value, DateTimeKind.Utc):O},{r.FailReason}\n");
        }
        return sb.ToString();
    }
}
