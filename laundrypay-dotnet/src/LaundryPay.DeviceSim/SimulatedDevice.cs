using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace LaundryPay.DeviceSim;

/// <summary>
/// Pretends to be the ESP32 + relay + current sensor on one machine.
///
///   Real device (firmware)                  This simulator
///   ------------------------------------    ------------------------------------------------
///   publishes MQTT "state" every second  -> POST /api/device/{code}/report every second
///   receives an MQTT "start" command     -> reads `commands` in the POST response
///   pulses the relay to start the machine-> starts a countdown
///   reads power from a CT sensor         -> fakes watts (~480 W running, ~2 W idle)
///
/// Faults you can switch on from the operator dashboard (per machine):
///   no_start    - ignores the START command   (tests the automatic full refund)
///   stop_early  - stops ~40% into the cycle   (tests the partial refund for the unused time)
/// </summary>
public sealed class SimulatedDevice : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private sealed record Command(int Id, string SessionId, string Action, int Seconds);
    private sealed record Reply(List<Command>? Commands, string? Fault, long ServerTime);

    /// <summary>The cycle currently running on the machine.</summary>
    private sealed class Cycle
    {
        public required string SessionId { get; init; }
        public required int TotalSeconds { get; init; }
        public required DateTime StartedAt { get; init; }
        public required DateTime EndsAt { get; init; }
        public string? Fault { get; init; }
    }

    private readonly HttpClient _http;
    private readonly string _code;
    private readonly string _key;
    private readonly int _pollMs;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private Cycle? _cycle; // null = idle

    /// <param name="http">Must have BaseAddress set to the server, e.g. http://localhost:5080/</param>
    public SimulatedDevice(HttpClient http, string code, string key, int pollMs = 1000, Action<string>? log = null)
    {
        _http = http;
        _code = code.ToUpperInvariant();
        _key = key;
        _pollMs = pollMs;
        _log = log ?? Console.WriteLine;
    }

    public void Start() => _loop = Task.Run(LoopAsync);

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { /* expected */ }
        }
        _cts.Dispose();
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await TickAsync();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log($"[{_code}] cannot reach server: {ex.Message}");
            }

            try { await Task.Delay(_pollMs, _cts.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync()
    {
        var reply = await ReportAsync();

        // 1. Handle START commands. Idempotent: the server repeats the command until we confirm.
        foreach (var cmd in reply.Commands ?? [])
        {
            if (cmd.Action != "start" || _cycle is not null) continue;

            if (reply.Fault == "no_start")
            {
                _log($"[{_code}] simulated fault: ignoring START");
                continue;
            }

            var now = DateTime.UtcNow;
            _cycle = new Cycle
            {
                SessionId = cmd.SessionId, TotalSeconds = cmd.Seconds, StartedAt = now,
                EndsAt = now.AddSeconds(cmd.Seconds), Fault = reply.Fault,
            };
            _log($"[{_code}] START {cmd.Seconds}s for session {cmd.SessionId}");
            await ReportAsync(); // the first "running" report acknowledges the command
        }

        // 2. Progress the running cycle.
        if (_cycle is { } cycle)
        {
            var elapsed = (DateTime.UtcNow - cycle.StartedAt).TotalSeconds;
            if (cycle.Fault == "stop_early" && elapsed >= cycle.TotalSeconds * 0.4)
            {
                _log($"[{_code}] simulated fault: door opened after {elapsed:0}s");
                await ReportAsync("error", error: "door_open");
                _cycle = null;
            }
            else if (DateTime.UtcNow >= cycle.EndsAt)
            {
                _log($"[{_code}] DONE");
                await ReportAsync("done");
                _cycle = null;
            }
        }
    }

    /// <summary>Send one status report and return the server's reply (pending commands + fault mode).</summary>
    private async Task<Reply> ReportAsync(string? state = null, string? error = null)
    {
        var cycle = _cycle;
        object body = cycle is null
            ? new { state = state ?? "idle", power_w = 2, error }
            : new
            {
                state = state ?? "running",
                session_id = cycle.SessionId,
                power_w = state == "done" ? 0 : 480 + Random.Shared.Next(0, 40),
                remaining_s = Math.Max(0, Math.Round((cycle.EndsAt - DateTime.UtcNow).TotalSeconds)),
                error,
            };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/device/{_code}/report")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-device-key", _key);

        using var response = await _http.SendAsync(request, _cts.Token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"server said {(int)response.StatusCode}");
        return await response.Content.ReadFromJsonAsync<Reply>(Json, _cts.Token)
               ?? throw new HttpRequestException("empty reply");
    }
}
