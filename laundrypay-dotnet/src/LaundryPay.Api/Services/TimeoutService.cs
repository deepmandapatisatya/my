using LaundryPay.Api.Data;
using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LaundryPay.Api.Services;

/// <summary>
/// The checks that must happen even when nobody is clicking anything:
///  1. unpaid checkouts older than ExpireCreatedS are closed;
///  2. paid but the machine never confirmed -> automatic FULL refund;
///  3. cycle should be over but the device never said "done" -> a human decides.
/// Run once a second by <see cref="TimeoutWorker"/>.
/// </summary>
public class TimeoutService(AppDbContext db, IOptions<AppSettings> options, SessionService sessions, Realtime realtime)
{
    public async Task RunAsync()
    {
        var cfg = options.Value;
        var now = DateTime.UtcNow;

        // 1. expire unpaid checkouts
        var staleBefore = now.AddSeconds(-cfg.ExpireCreatedS);
        var stale = await db.Sessions.AsNoTracking()
            .Where(s => s.State == SessionState.Created && s.CreatedAt < staleBefore).Select(s => s.Id).ToListAsync();
        foreach (var id in stale)
        {
            var moved = await db.Sessions.Where(s => s.Id == id && s.State == SessionState.Created)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.State, SessionState.Expired)
                    .SetProperty(s => s.FailReason, Fail.Expired)
                    .SetProperty(s => s.FinishedAt, (DateTime?)now));
            if (moved != 1) continue;
            await db.Payments.Where(p => p.SessionId == id && p.Status == PayStatus.Created)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, PayStatus.Expired));
            db.AddLedger(id, "session_expired");
            await db.SaveChangesAsync();
            await realtime.PublishAsync(id);
        }

        // 2. paid, but the machine never started
        var noStartBefore = now.AddSeconds(-cfg.StartTimeoutS);
        var noStart = await db.Sessions.AsNoTracking()
            .Where(s => (s.State == SessionState.Paid || s.State == SessionState.Starting) && s.PaidAt < noStartBefore)
            .Select(s => s.Id).ToListAsync();
        foreach (var id in noStart) await sessions.FailSessionAsync(id, Fail.NoStartAck, fraction: 1);

        // 3. running past its end time with no "done" report
        var silentBefore = now.AddSeconds(-cfg.CompletionGraceS);
        var silent = await db.Sessions.AsNoTracking()
            .Where(s => s.State == SessionState.Running && s.EndsAt < silentBefore).Select(s => s.Id).ToListAsync();
        foreach (var id in silent) await sessions.FailSessionAsync(id, Fail.NoCompletionReport, autoRefund: false);
    }
}

/// <summary>Background timer. Local stand-in for Hangfire / a cron job.</summary>
public class TimeoutWorker(IServiceScopeFactory scopes, IOptions<AppSettings> options, ILogger<TimeoutWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.Value.WorkerIntervalMs));
        try
        {
            // PeriodicTimer never runs two ticks at once, so a slow tick can't pile up.
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = scopes.CreateScope(); // each tick gets its own DbContext
                    await scope.ServiceProvider.GetRequiredService<TimeoutService>().RunAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Timeout check failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
    }
}
