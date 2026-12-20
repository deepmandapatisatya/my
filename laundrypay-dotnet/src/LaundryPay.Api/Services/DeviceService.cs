using LaundryPay.Api.Data;
using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LaundryPay.Api.Services;

/// <summary>What the machine (ESP32 / simulator) sends about once a second.</summary>
public record DeviceReport(string? State, string? SessionId, double? PowerW, double? RemainingS, string? Error);

public record DeviceCommandDto(int Id, string SessionId, string Action, int Seconds);

/// <summary>Our reply: any pending commands plus the current test fault mode.</summary>
public record DeviceReply(List<DeviceCommandDto> Commands, string Fault, long ServerTime);

/// <summary>
/// The machine's side of the app. In production this is an MQTT topic on AWS IoT Core;
/// locally the device simply POSTs to /api/device/{code}/report and we answer with commands.
/// </summary>
public class DeviceService(AppDbContext db, Realtime realtime, SessionService sessions, Notifier notifier)
{
    public async Task<DeviceReply> ReportAsync(string code, string? key, DeviceReport r)
    {
        var upper = code.ToUpperInvariant();
        var m = await db.Machines.AsNoTracking().FirstOrDefaultAsync(x => x.Code == upper)
            ?? throw new AppException(404, "Unknown machine");
        if (!Fmt.SafeEquals(key ?? "", m.DeviceKey)) throw new AppException(401, "Bad device key");

        // Heartbeat: this is how we know a machine is online.
        var now = DateTime.UtcNow;
        var state = r.State ?? "idle";
        var power = r.PowerW ?? 0;
        await db.Machines.Where(x => x.Id == m.Id).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.LastSeen, (DateTime?)now)
            .SetProperty(x => x.LastState, (string?)state)
            .SetProperty(x => x.LastPowerW, (double?)power));

        // If the device is reporting about a session, apply what it says.
        if (!string.IsNullOrEmpty(r.SessionId))
        {
            var s = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == r.SessionId && x.MachineId == m.Id);
            if (s is not null) await ApplyDeviceStateAsync(s, r, state, power);
        }

        // Hand out START commands for paid sessions the device has not confirmed yet.
        // (We keep re-sending until it confirms, so a lost message can't strand a paying customer.)
        var pending = await (
            from c in db.Commands
            join s in db.Sessions on c.SessionId equals s.Id
            where c.MachineId == m.Id
                  && (c.Status == CmdStatus.Pending || c.Status == CmdStatus.Sent)
                  && (s.State == SessionState.Paid || s.State == SessionState.Starting)
            orderby c.CreatedAt
            select new DeviceCommandDto(c.Id, c.SessionId, c.Action, c.Seconds)).AsNoTracking().ToListAsync();

        foreach (var c in pending)
        {
            await db.Commands.Where(x => x.Id == c.Id && x.Status == CmdStatus.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, CmdStatus.Sent));
            var moved = await db.Sessions.Where(x => x.Id == c.SessionId && x.State == SessionState.Paid)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.State, SessionState.Starting));
            if (moved == 1)
            {
                db.AddLedger(c.SessionId, "start_sent");
                await db.SaveChangesAsync();
                await realtime.PublishAsync(c.SessionId);
            }
        }

        var fault = await db.Machines.AsNoTracking().Where(x => x.Id == m.Id).Select(x => x.FaultMode).FirstAsync();
        return new DeviceReply(pending, fault, Fmt.NowMs());
    }

    private async Task ApplyDeviceStateAsync(Session s, DeviceReport r, string state, double power)
    {
        var now = DateTime.UtcNow;

        // First "running" report = the device acknowledges the START command.
        if (state == "running" && (s.State == SessionState.Paid || s.State == SessionState.Starting))
        {
            var endsAt = now.AddSeconds(s.CycleSeconds);
            var moved = await db.Sessions
                .Where(x => x.Id == s.Id && (x.State == SessionState.Paid || x.State == SessionState.Starting))
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.State, SessionState.Running)
                    .SetProperty(x => x.StartedAt, (DateTime?)now)
                    .SetProperty(x => x.EndsAt, (DateTime?)endsAt)
                    .SetProperty(x => x.PowerW, (double?)power));
            if (moved == 1)
            {
                await db.Commands.Where(c => c.SessionId == s.Id && (c.Status == CmdStatus.Pending || c.Status == CmdStatus.Sent))
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, CmdStatus.Acked));
                db.AddLedger(s.Id, "started");
                await db.SaveChangesAsync();
                await realtime.PublishAsync(s.Id);
            }
            return;
        }

        // Normal heartbeat while running: keep the live power reading fresh.
        if (state == "running" && s.State == SessionState.Running)
        {
            await db.Sessions.Where(x => x.Id == s.Id && x.State == SessionState.Running)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.PowerW, (double?)power));
            await realtime.PublishAsync(s.Id);
            return;
        }

        // Cycle finished.
        if (state == "done" && (s.State == SessionState.Running || s.State == SessionState.Starting))
        {
            var moved = await db.Sessions
                .Where(x => x.Id == s.Id && (x.State == SessionState.Running || x.State == SessionState.Starting))
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.State, SessionState.Done)
                    .SetProperty(x => x.FinishedAt, (DateTime?)now)
                    .SetProperty(x => x.PowerW, (double?)0));
            if (moved == 1)
            {
                db.AddLedger(s.Id, "done");
                await db.SaveChangesAsync();
                await realtime.PublishAsync(s.Id);
                var machine = await db.Machines.AsNoTracking().FirstAsync(x => x.Id == s.MachineId);
                await notifier.SendAsync(s.Id, "done", s.ContactEmail, $"{machine.Name} is done",
                    notifier.Simple("Your cycle is complete", $"Your cycle on {Fmt.Esc(machine.Name)} has finished. Please collect your items."));
            }
            return;
        }

        // Machine stopped early (door opened, power cut ...): refund the unused share of the cycle.
        if (state == "error" &&
            (s.State == SessionState.Paid || s.State == SessionState.Starting || s.State == SessionState.Running))
        {
            var left = Math.Clamp(r.RemainingS ?? 0, 0, s.CycleSeconds);
            await sessions.FailSessionAsync(s.Id, Fail.DeviceError, fraction: left / s.CycleSeconds, detail: r.Error);
        }
    }
}
