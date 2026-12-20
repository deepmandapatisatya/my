using LaundryPay.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LaundryPay.Api.Services;

// ---- what the customer's status page receives (JSON is snake_case, e.g. amount_paise) ----
public record MachineBrief(string Code, string Name, string Location, string Type);

public record RefundBrief(string Id, string Kind, string Reason, string Status, long AmountPaise, long? CreatedAt, long? DecidedAt);

public record SessionView(
    string Id, string State, long AmountPaise, string? FailReason, MachineBrief Machine,
    long? CreatedAt, long? PaidAt, long? StartedAt, long? EndsAt, long? FinishedAt,
    int CycleSeconds, double? PowerW, int? RemainingS,
    List<RefundBrief> Refunds, long RefundablePaise, int RefundWindowDays,
    long ServerTime);

/// <summary>
/// Builds the snapshot of a session shown on the status/refund pages and pushed over SSE.
/// It deliberately contains NO personal contact details.
/// </summary>
public class SessionViewBuilder(AppDbContext db, IOptions<AppSettings> options)
{
    public async Task<SessionView?> BuildAsync(string sessionId)
    {
        var s = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sessionId);
        if (s is null) return null;

        var m = await db.Machines.AsNoTracking().FirstAsync(x => x.Id == s.MachineId);
        var refunds = await db.Refunds.AsNoTracking()
            .Where(r => r.SessionId == sessionId).OrderBy(r => r.CreatedAt).ToListAsync();

        // Seconds left, only while running. The browser counts down using ends_at; this is a convenience.
        int? remaining = s.State == Domain.SessionState.Running && s.EndsAt is not null
            ? Math.Max(0, (int)Math.Round((s.EndsAt.Value - DateTime.UtcNow).TotalSeconds))
            : null;

        return new SessionView(
            s.Id, s.State, s.AmountPaise, s.FailReason, new MachineBrief(m.Code, m.Name, m.Location, m.Type),
            Fmt.Ms(s.CreatedAt), Fmt.Ms(s.PaidAt), Fmt.Ms(s.StartedAt), Fmt.Ms(s.EndsAt), Fmt.Ms(s.FinishedAt),
            s.CycleSeconds, s.PowerW, remaining,
            refunds.Select(r => new RefundBrief(r.Id, r.Kind, r.Reason, r.Status, r.AmountPaise, Fmt.Ms(r.CreatedAt), Fmt.Ms(r.DecidedAt))).ToList(),
            await db.RefundableAsync(sessionId), options.Value.RefundWindowDays,
            Fmt.NowMs()); // lets the browser correct for clock differences
    }
}
