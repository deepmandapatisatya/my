using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaundryPay.Api;
using LaundryPay.Api.Data;
using LaundryPay.DeviceSim;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LaundryPay.Tests;

/// <summary>
/// Starts the REAL app (in-process) against a throwaway PostgreSQL database, plus two simulated machines.
/// Shared by all tests in <see cref="EndToEndTests"/>.
///
/// Needs a running local PostgreSQL where the role from db/setup.sql ("laundry") has CREATEDB.
/// The test database "laundrypay_test" is dropped and recreated on every run, so your real data is never touched.
/// Override the connection with the TEST_DB_CONNECTION environment variable.
/// </summary>
public class AppFixture : IAsyncLifetime
{
    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("TEST_DB_CONNECTION")
        ?? "Host=localhost;Port=5433;Database=laundrypay_test;Username=laundry;Password=laundry";

    public string OutboxDir { get; } = Path.Combine(Path.GetTempPath(), "laundrypay-test-" + Guid.NewGuid().ToString("N"));
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;

    private readonly List<SimulatedDevice> _devices = [];

    public async Task InitializeAsync()
    {
        // Settings must be in place BEFORE the app starts. Environment variables are the most reliable way.
        // Short timeouts make the failure tests (no-start, offline) finish in seconds instead of minutes.
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", ConnectionString);
        Environment.SetEnvironmentVariable("LaundryPay__OutboxDir", OutboxDir);
        Environment.SetEnvironmentVariable("LaundryPay__StartTimeoutS", "3");
        Environment.SetEnvironmentVariable("LaundryPay__OfflineAfterS", "5");
        Environment.SetEnvironmentVariable("LaundryPay__WorkerIntervalMs", "300");
        Environment.SetEnvironmentVariable("LaundryPay__PublicBaseUrl", "http://localhost");

        // Always start from an empty database.
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).UseSnakeCaseNamingConvention().Options;
        await using (var db = new AppDbContext(options)) await db.Database.EnsureDeletedAsync();

        Factory = new WebApplicationFactory<Program>();
        Client = Factory.CreateClient(); // this starts the app (creates the tables and seeds the demo machines)

        foreach (var code in new[] { "WASH-01", "DRY-01" }) // WASH-02 gets no device on purpose: it stays offline
        {
            var device = new SimulatedDevice(Factory.CreateClient(), code, "dev-device-key", pollMs: 200, log: _ => { });
            device.Start();
            _devices.Add(device);
        }
    }

    public async Task DisposeAsync()
    {
        foreach (var d in _devices) await d.DisposeAsync();
        Client.Dispose();
        await Factory.DisposeAsync();
        try { Directory.Delete(OutboxDir, true); } catch { /* best effort */ }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Call the API like a browser would. Returns the HTTP status and the JSON body.</summary>
    public async Task<(HttpStatusCode Status, JsonNode? Json)> Call(
        HttpMethod method, string url, object? body = null, bool asOperator = false, string? deviceKey = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions.Snake), Encoding.UTF8, "application/json");
        if (asOperator)
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:admin")));
        if (deviceKey is not null) req.Headers.Add("x-device-key", deviceKey);

        using var res = await Client.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        JsonNode? json = null;
        try { json = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); } catch (JsonException) { /* not JSON (e.g. CSV) */ }
        return (res.StatusCode, json);
    }

    public Task<(HttpStatusCode Status, JsonNode? Json)> Get(string url, bool asOperator = false) => Call(HttpMethod.Get, url, null, asOperator);
    public Task<(HttpStatusCode Status, JsonNode? Json)> Post(string url, object? body = null, bool asOperator = false, string? deviceKey = null) =>
        Call(HttpMethod.Post, url, body ?? new { }, asOperator, deviceKey);

    public static async Task WaitFor(Func<Task<bool>> condition, string what, int timeoutMs = 15000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (await condition()) return;
            await Task.Delay(150);
        }
        throw new TimeoutException($"Timed out waiting for: {what}");
    }

    public async Task<JsonNode> Session(string id) => (await Get($"/api/sessions/{id}")).Json!;
    public Task SetMachine(string code, object patch) => Post($"/api/operator/machines/{code}", patch, asOperator: true);

    public Task WaitIdle(string code) => WaitFor(async () =>
        (await Get($"/api/machines/{code}")).Json?["availability"]?.GetValue<string>() == "idle", $"{code} to be idle");

    public Task WaitState(string sessionId, string state, int timeoutMs = 15000) => WaitFor(async () =>
        (await Session(sessionId))["state"]?.GetValue<string>() == state, $"session {sessionId} to be {state}", timeoutMs);

    /// <summary>Scan -> checkout -> pay (or fail) exactly like a customer. Returns the session id.</summary>
    public async Task<string> Buy(string code, string outcome = "success", string email = "cust@example.com")
    {
        var created = await Post("/api/sessions", new { code, email });
        if (created.Status != HttpStatusCode.Created) throw new Exception($"could not start checkout: {created.Json}");
        var orderId = created.Json!["order_id"]!.GetValue<string>();
        var confirm = await Post($"/api/gateway/{orderId}/confirm", new { outcome });
        if (confirm.Status != HttpStatusCode.OK) throw new Exception($"could not confirm checkout: {confirm.Json}");
        return created.Json["session_id"]!.GetValue<string>();
    }
}
