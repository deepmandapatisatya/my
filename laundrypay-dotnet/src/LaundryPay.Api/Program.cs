// ===========================================================================
// LaundryPay - Program.cs
//
// Startup + every HTTP endpoint. The endpoints are deliberately thin: they only
// read the request and call a service in /Services, where the real logic lives.
//
//   Customer pages   /m/{code} (QR scan)  /gateway/{order} (mock UPI)  /s/{id} (live status)  /r/{id} (refund)
//   Operator         /operator (HTTP Basic auth)  +  /api/operator/*
//   Machine API      POST /api/device/{code}/report      (replaces MQTT when running locally)
//   Gateway webhook  POST /webhooks/payment
//
// Run it:  dotnet run --project src/LaundryPay.Api     (see docs/SETUP.md)
// ===========================================================================
using System.Text;
using System.Text.Json;
using LaundryPay.Api;
using LaundryPay.Api.Data;
using LaundryPay.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// ---------- services (dependency injection) ----------------------------------

builder.Services.Configure<AppSettings>(builder.Configuration.GetSection("LaundryPay"));

// PostgreSQL via Entity Framework Core. UseSnakeCaseNamingConvention => table "machines", column "price_paise".
builder.Services.AddDbContext<AppDbContext>(o => o
    .UseNpgsql(builder.Configuration.GetConnectionString("Default"))
    .UseSnakeCaseNamingConvention());

// Every JSON response/request uses snake_case, which is what the web pages and the device expect.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

// Singletons: no per-request state.
builder.Services.AddSingleton<Realtime>();     // live updates to browsers (SSE)
builder.Services.AddSingleton<MockGateway>();  // fake UPI gateway

// Scoped: one instance (and one DbContext) per HTTP request / background tick.
builder.Services.AddScoped<SessionViewBuilder>();
builder.Services.AddScoped<Notifier>();
builder.Services.AddScoped<RefundService>();
builder.Services.AddScoped<SessionService>();
builder.Services.AddScoped<WebhookService>();
builder.Services.AddScoped<DeviceService>();
builder.Services.AddScoped<TimeoutService>();
builder.Services.AddScoped<OperatorService>();
builder.Services.AddHostedService<TimeoutWorker>(); // background checks (auto-refunds, expiry)

// Requests here are tiny JSON bodies; refuse anything big.
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 64 * 1024);

var app = builder.Build();
var settings = app.Services.GetRequiredService<IOptions<AppSettings>>().Value;

// ---------- database ---------------------------------------------------------------

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    try
    {
        // Prototype convenience: create the tables if missing. For a real deployment switch to
        // EF migrations (`dotnet ef migrations add Initial`, then db.Database.MigrateAsync()).
        if (settings.AutoCreateDatabase) await db.Database.EnsureCreatedAsync();
        await DbSeeder.SeedAsync(db, settings);
    }
    catch (Exception ex)
    {
        app.Logger.LogCritical(ex,
            "Cannot reach or prepare the PostgreSQL database. Is PostgreSQL running, and did you run db/setup.sql? See docs/SETUP.md. " +
            "Connection string name: ConnectionStrings:Default");
        throw;
    }
}

app.Logger.LogInformation("Sent emails (receipts, refunds) are saved as HTML files in: {Dir}", Path.GetFullPath(settings.OutboxDir));

// ---------- middleware ---------------------------------------------------------------

// 1) Turn AppException into a clean JSON error: { "error": "..." }
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (AppException ex) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = ex.Status;
        await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (Exception ex) when (!ctx.Response.HasStarted)
    {
        app.Logger.LogError(ex, "Unexpected error on {Path}", ctx.Request.Path);
        ctx.Response.StatusCode = 500;
        await ctx.Response.WriteAsJsonAsync(new { error = "Something went wrong on our side." });
    }
});

// 2) HTTP Basic auth for the operator page and API. Replace with real accounts (ASP.NET Identity) in production.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/operator") || ctx.Request.Path.StartsWithSegments("/api/operator"))
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        var ok = false;
        if (header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..]));
                ok = Fmt.SafeEquals(decoded, $"{settings.OperatorUser}:{settings.OperatorPass}");
            }
            catch (FormatException) { /* malformed header -> not authorised */ }
        }
        if (!ok)
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"LaundryPay operator\"";
            await ctx.Response.WriteAsJsonAsync(new { error = "Operator login required" });
            return;
        }
    }
    await next();
});

// Where do the HTML pages and CSS/JS live? Normally next to the project; when the app runs from its build
// output (tests, `dotnet publish`) they were copied beside the .dll, so check both places.
string Locate(string folder)
{
    foreach (var root in new[] { app.Environment.ContentRootPath, AppContext.BaseDirectory })
    {
        var candidate = Path.Combine(root, folder);
        if (Directory.Exists(candidate)) return candidate;
    }
    throw new DirectoryNotFoundException($"Cannot find the '{folder}' folder. Run the app from the project folder or via `dotnet run --project src/LaundryPay.Api`.");
}
var pagesDir = Locate("Pages");

// 3) CSS/JS for the pages, served under /static
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(Locate("wwwroot")),
    RequestPath = "/static",
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
});

// ---------- pages ---------------------------------------------------------------------

IResult Page(HttpContext ctx, string file)
{
    ctx.Response.Headers.CacheControl = "no-cache";
    return Results.File(Path.Combine(pagesDir, file), "text/html; charset=utf-8");
}

app.MapGet("/", (HttpContext c) => Page(c, "index.html"));
app.MapGet("/m/{code}", (HttpContext c) => Page(c, "machine.html"));       // what the QR sticker opens
app.MapGet("/s/{id}", (HttpContext c) => Page(c, "status.html"));          // live cycle status
app.MapGet("/r/{id}", (HttpContext c) => Page(c, "refund.html"));          // refund request (linked from the receipt)
app.MapGet("/gateway/{order}", (HttpContext c) => Page(c, "gateway.html")); // mock UPI checkout
app.MapGet("/operator", (HttpContext c) => Page(c, "operator.html"));      // protected by the Basic-auth middleware above

// ---------- customer API ----------------------------------------------------------------

app.MapGet("/api/machines", (SessionService svc) => svc.ListMachinesAsync());
app.MapGet("/api/machines/{code}", (string code, SessionService svc) => svc.GetMachineAsync(code));

app.MapPost("/api/sessions", async (CreateSessionRequest body, SessionService svc) =>
    Results.Json(await svc.CreateSessionAsync(body.Code, body.Email, body.Phone), statusCode: 201));

app.MapGet("/api/sessions/{id}", async (string id, SessionViewBuilder views) =>
    await views.BuildAsync(id) is { } view ? Results.Ok(view) : throw new AppException(404, "Session not found"));

// Live updates (Server-Sent Events). The browser's EventSource reconnects by itself.
app.MapGet("/api/sessions/{id}/events", async (string id, HttpContext ctx, SessionViewBuilder views, Realtime realtime) =>
{
    var first = await views.BuildAsync(id) ?? throw new AppException(404, "Session not found");

    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers["X-Accel-Buffering"] = "no"; // stop reverse proxies (nginx) from buffering the stream
    await ctx.Response.WriteAsync("retry: 2000\n\n");
    await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(first, JsonOptions.Snake)}\n\n");
    await ctx.Response.Body.FlushAsync();

    using var subscription = realtime.Subscribe(id);
    var aborted = ctx.RequestAborted;
    try
    {
        while (!aborted.IsCancellationRequested)
        {
            // Wait for the next update; if nothing arrives for 15 s send a comment line
            // so proxies and phones don't close an idle connection.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            wait.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                if (!await subscription.Reader.WaitToReadAsync(wait.Token)) break;
                while (subscription.Reader.TryRead(out var message))
                    await ctx.Response.WriteAsync($"data: {message}\n\n");
            }
            catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
            {
                await ctx.Response.WriteAsync(": ping\n\n");
            }
            await ctx.Response.Body.FlushAsync();
        }
    }
    catch (OperationCanceledException)
    {
        // the customer closed the page - normal
    }
});

app.MapPost("/api/refunds", (RefundRequestBody body, RefundService svc) =>
    svc.RequestRefundAsync(body.SessionId, body.Reason, body.Note, body.Email));

// ---------- mock payment gateway ----------------------------------------------------------

app.MapGet("/api/gateway/{order}", (string order, SessionService svc) => svc.CheckoutInfoAsync(order));
app.MapPost("/api/gateway/{order}/confirm", (string order, ConfirmRequest body, SessionService svc) =>
    svc.ConfirmCheckoutAsync(order, body.Outcome));

// The signed webhook a REAL gateway would call. We read the RAW body because the signature covers it exactly.
app.MapPost("/webhooks/payment", async (HttpRequest req, WebhookService svc) =>
{
    using var reader = new StreamReader(req.Body, Encoding.UTF8);
    var raw = await reader.ReadToEndAsync();
    return Results.Json(await svc.HandleAsync(raw, req.Headers["x-signature"].FirstOrDefault()));
});

// ---------- machine API ----------------------------------------------------------------------

app.MapPost("/api/device/{code}/report", (string code, DeviceReport body, HttpRequest req, DeviceService svc) =>
    svc.ReportAsync(code, req.Headers["x-device-key"].FirstOrDefault(), body));

// ---------- operator API (Basic auth middleware above) -----------------------------------------

app.MapGet("/api/operator/overview", (OperatorService svc) => svc.OverviewAsync());
app.MapPost("/api/operator/machines/{code}", (string code, MachineUpdate body, OperatorService svc) =>
    svc.UpdateMachineAsync(code, body));
app.MapPost("/api/operator/refunds/{id}/decide", async (string id, DecideRequest body, RefundService svc) =>
{
    await svc.DecideAsync(id, body.Decision, body.AmountPaise);
    return Results.Json(new { ok = true });
});
app.MapGet("/api/operator/sales.csv", async (HttpContext ctx, OperatorService svc) =>
{
    ctx.Response.Headers.ContentDisposition = "attachment; filename=\"sales.csv\"";
    return Results.Text(await svc.SalesCsvAsync(), "text/csv");
});

app.Run();

// ---------- request bodies (JSON field names are snake_case: "session_id", "amount_paise") ----------

record CreateSessionRequest(string? Code, string? Email, string? Phone);
record ConfirmRequest(string? Outcome);
record RefundRequestBody(string? SessionId, string? Reason, string? Note, string? Email);
record DecideRequest(string? Decision, long? AmountPaise);

/// <summary>Makes the app reachable from the integration tests (WebApplicationFactory&lt;Program&gt;).</summary>
public partial class Program;
