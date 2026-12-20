using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LaundryPay.Tests;

/// <summary>
/// End-to-end tests: real app + real PostgreSQL + simulated machines, driven over HTTP exactly
/// as a customer, a machine and an operator would. Tests in one class run one after another,
/// and each test leaves the machines idle again for the next one.
/// </summary>
public class EndToEndTests(AppFixture fx) : IClassFixture<AppFixture>
{
    private static string S(JsonNode? n, string key) => n![key]!.GetValue<string>();
    private static long L(JsonNode? n, string key) => n![key]!.GetValue<long>();

    private async Task Prepare()
    {
        await fx.WaitIdle("WASH-01");
        await fx.WaitIdle("DRY-01");
        // Short cycles keep the suite fast; faults are reset so tests don't affect each other.
        await fx.SetMachine("WASH-01", new { cycle_seconds = 4, fault_mode = "none" });
        await fx.SetMachine("DRY-01", new { cycle_seconds = 10, fault_mode = "none" });
    }

    [Fact]
    public async Task HappyPath_PayThenRunningThenDone_ReceiptEmailed()
    {
        await Prepare();
        var id = await fx.Buy("WASH-01");

        await fx.WaitState(id, "running");
        var running = await fx.Session(id);
        Assert.True(running["power_w"]!.GetValue<double>() > 100, "power draw is reported while running");
        Assert.True(running["ends_at"]!.GetValue<long>() > running["server_time"]!.GetValue<long>() - 1000);

        await fx.WaitState(id, "done");
        Assert.Empty(((await fx.Session(id))["refunds"] as JsonArray)!);

        var files = Directory.GetFiles(fx.OutboxDir).Select(Path.GetFileName).ToList();
        Assert.Contains(files, f => f!.Contains("_receipt_") && f.Contains(id));
        Assert.Contains(files, f => f!.Contains("_done_") && f.Contains(id));

        using var scope = fx.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LaundryPay.Api.Data.AppDbContext>();
        var types = await db.Ledger.Where(l => l.SessionId == id).OrderBy(l => l.Id).Select(l => l.Type).ToListAsync();
        Assert.Equal(new[] { "session_created", "payment_captured", "start_sent", "started", "done" }, types);
    }

    [Fact]
    public async Task ForgedWebhook_IsRejected_AndPaymentCannotBeFaked()
    {
        await Prepare();
        var created = await fx.Post("/api/sessions", new { code = "WASH-01" });
        var orderId = S(created.Json, "order_id");
        var sessionId = S(created.Json, "session_id");

        var forged = $$"""{"event":"payment.captured","order_id":"{{orderId}}","payment_id":"pay_fake","amount_paise":3000}""";
        using var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/payment")
        {
            Content = new StringContent(forged, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-signature", "deadbeef");
        using var res = await fx.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Equal("created", S(await fx.Session(sessionId), "state"));

        // finish this checkout as a failed payment so the machine is free again
        await fx.Post($"/api/gateway/{orderId}/confirm", new { outcome = "failure" });
        await fx.WaitState(sessionId, "failed");
    }

    [Fact]
    public async Task FailedPayment_MachineNeverStarts_NoRefundNeeded()
    {
        await Prepare();
        var id = await fx.Buy("WASH-01", outcome: "failure");
        await fx.WaitState(id, "failed");
        var s = await fx.Session(id);
        Assert.Equal("payment_failed", S(s, "fail_reason"));
        Assert.Empty((s["refunds"] as JsonArray)!);
    }

    [Fact]
    public async Task SecondCustomer_CannotGrabAMachineThatIsInUse()
    {
        await Prepare();
        var id = await fx.Buy("DRY-01");
        Assert.Equal(HttpStatusCode.Conflict, (await fx.Post("/api/sessions", new { code = "DRY-01" })).Status); // reserved / starting
        await fx.WaitState(id, "running");
        Assert.Equal(HttpStatusCode.Conflict, (await fx.Post("/api/sessions", new { code = "DRY-01" })).Status); // busy
        await fx.WaitState(id, "done", timeoutMs: 25000);
    }

    [Fact]
    public async Task OfflineMachine_CannotBeBought()
    {
        var r = await fx.Post("/api/sessions", new { code = "WASH-02" });
        Assert.Equal(HttpStatusCode.Conflict, r.Status);
        Assert.Contains("offline", S(r.Json, "error"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MachineNeverStarts_AutomaticFullRefund()
    {
        await Prepare();
        await fx.SetMachine("WASH-01", new { fault_mode = "no_start" });
        var id = await fx.Buy("WASH-01");

        await AppFixture.WaitFor(async () =>
        {
            var s = await fx.Session(id);
            return S(s, "state") == "failed" && (s["refunds"] as JsonArray)!.Count > 0 && S(s["refunds"]![0], "status") == "refunded";
        }, "automatic refund", 25000);

        var final = await fx.Session(id);
        Assert.Equal("no_start_ack", S(final, "fail_reason"));
        Assert.Equal(3000, L(final["refunds"]![0], "amount_paise"));
        Assert.Equal("auto", S(final["refunds"]![0], "kind"));
        Assert.Equal(0, L(final, "refundable_paise"));

        using var scope = fx.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LaundryPay.Api.Data.AppDbContext>();
        var net = await db.Ledger.Where(l => l.SessionId == id).SumAsync(l => l.AmountPaise);
        Assert.Equal(0, net); // the ledger nets to zero after a full refund
        Assert.Contains(Directory.GetFiles(fx.OutboxDir), f => f.Contains("_refund_") && f.Contains(id));

        await fx.SetMachine("WASH-01", new { fault_mode = "none" });
    }

    [Fact]
    public async Task MachineStopsEarly_AutomaticPartialRefundForUnusedTime()
    {
        await Prepare();
        await fx.SetMachine("WASH-01", new { fault_mode = "stop_early", cycle_seconds = 10 });
        var id = await fx.Buy("WASH-01");

        await AppFixture.WaitFor(async () =>
        {
            var s = await fx.Session(id);
            return S(s, "state") == "failed" && (s["refunds"] as JsonArray)!.Count > 0 && S(s["refunds"]![0], "status") == "refunded";
        }, "partial refund", 25000);

        var final = await fx.Session(id);
        Assert.Equal("device_error", S(final, "fail_reason"));
        var refunded = L(final["refunds"]![0], "amount_paise");
        Assert.InRange(refunded, 1200, 2400); // roughly 60% of 3000 paise
        Assert.Equal(3000 - refunded, L(final, "refundable_paise"));

        await fx.SetMachine("WASH-01", new { fault_mode = "none", cycle_seconds = 4 });
    }

    [Fact]
    public async Task ManualRefund_OperatorApproves_ThenCannotBeRefundedTwice()
    {
        await Prepare();
        var id = await fx.Buy("WASH-01");
        await fx.WaitState(id, "done");

        var request = await fx.Post("/api/refunds", new { session_id = id, reason = "Clothes were not clean/dry", note = "still dirty" });
        Assert.Equal(HttpStatusCode.OK, request.Status);
        Assert.Equal("requested", S(request.Json!["refunds"]![0], "status"));
        Assert.Equal(HttpStatusCode.Conflict, (await fx.Post("/api/refunds", new { session_id = id, reason = "again" })).Status); // one open request only

        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Get("/api/operator/overview")).Status); // operator API needs a login
        var overview = (await fx.Get("/api/operator/overview", asOperator: true)).Json!;
        var item = (overview["refund_queue"] as JsonArray)!.FirstOrDefault(r => S(r, "session_id") == id);
        Assert.NotNull(item);

        var refundId = S(item, "id");
        Assert.Equal(HttpStatusCode.OK, (await fx.Post($"/api/operator/refunds/{refundId}/decide", new { decision = "approve" }, asOperator: true)).Status);

        var s = await fx.Session(id);
        Assert.Equal("refunded", S(s["refunds"]![0], "status"));
        Assert.Equal(0, L(s, "refundable_paise"));

        Assert.Equal(HttpStatusCode.Conflict, (await fx.Post($"/api/operator/refunds/{refundId}/decide", new { decision = "approve" }, asOperator: true)).Status); // cannot decide twice
        Assert.Equal(HttpStatusCode.Conflict, (await fx.Post("/api/refunds", new { session_id = id, reason = "x" })).Status);                                  // already fully refunded
    }

    [Fact]
    public async Task ManualRefund_OperatorRejects_NoMoneyMoves()
    {
        await Prepare();
        var id = await fx.Buy("WASH-01");
        await fx.WaitState(id, "done");
        await fx.Post("/api/refunds", new { session_id = id, reason = "Other" });

        var overview = (await fx.Get("/api/operator/overview", asOperator: true)).Json!;
        var item = (overview["refund_queue"] as JsonArray)!.First(r => S(r, "session_id") == id);
        Assert.Equal(HttpStatusCode.OK, (await fx.Post($"/api/operator/refunds/{S(item, "id")}/decide", new { decision = "reject" }, asOperator: true)).Status);

        var s = await fx.Session(id);
        Assert.Equal("rejected", S(s["refunds"]![0], "status"));
        Assert.Equal(3000, L(s, "refundable_paise")); // money was not refunded
    }

    [Fact]
    public async Task OperatorDashboard_NumbersAddUp_AndCsvHasNoPersonalData()
    {
        var d = (await fx.Get("/api/operator/overview", asOperator: true)).Json!;
        var p = d["payout"]!;
        Assert.True(L(p, "gross") > 0);
        Assert.Equal(L(p, "gross") - L(p, "refunds"), L(p, "net_sales"));
        Assert.Equal(L(p, "net_sales") - L(p, "gateway_fee") - L(p, "platform_fee"), L(p, "payable_to_operator"));

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/operator/sales.csv");
        req.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:admin")));
        var csv = await (await fx.Client.SendAsync(req)).Content.ReadAsStringAsync();
        Assert.StartsWith("session_id,machine_code", csv);
        Assert.DoesNotContain("cust@example.com", csv);
    }

    [Fact]
    public async Task Security_BadDeviceKeyRejected_PagesServed_PathTraversalBlocked()
    {
        var bad = await fx.Post("/api/device/WASH-01/report", new { state = "idle" }, deviceKey: "nope");
        Assert.Equal(HttpStatusCode.Unauthorized, bad.Status);

        foreach (var path in new[] { "/", "/m/WASH-01", "/static/app.css", "/static/common.js" })
            Assert.Equal(HttpStatusCode.OK, (await fx.Client.GetAsync(path)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Client.GetAsync("/operator")).StatusCode);

        using var withAuth = new HttpRequestMessage(HttpMethod.Get, "/operator");
        withAuth.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:admin")));
        Assert.Equal(HttpStatusCode.OK, (await fx.Client.SendAsync(withAuth)).StatusCode);

        var traversal = await fx.Client.GetAsync("/static/..%2Fappsettings.json");
        Assert.NotEqual(HttpStatusCode.OK, traversal.StatusCode);
    }

    [Fact]
    public async Task LiveStatusStream_DeliversRunningAndDone()
    {
        await Prepare();
        var id = await fx.Buy("WASH-01");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/sessions/{id}/events");
        using var res = await fx.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);

        await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);
        var seen = new HashSet<string>();
        while (!seen.Contains("done"))
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null) break;
            if (!line.StartsWith("data:")) continue;
            var state = JsonNode.Parse(line[5..])?["state"]?.GetValue<string>();
            if (state is not null) seen.Add(state);
        }
        Assert.Contains("running", seen);
        Assert.Contains("done", seen);
    }
}
