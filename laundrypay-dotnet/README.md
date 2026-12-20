# LaundryPay (.NET + PostgreSQL)

Scan a QR sticker on a washer/dryer -> pay with UPI in the browser -> watch the cycle live -> get a receipt by email -> request a refund if something goes wrong. Operators get a dashboard.
**No mobile app.** Everything runs on your machine: ASP.NET Core 8, PostgreSQL, a **mock UPI gateway**, a **simulated machine**, and emails saved as HTML files.

**Start here:** [`docs/SETUP.md`](docs/SETUP.md) has every install and run step for Windows, macOS and Linux.

```bash
# after installing .NET 8 + PostgreSQL and running db/setup.sql (see docs/SETUP.md)
dotnet run --project src/LaundryPay.Api                          # terminal 1  -> http://localhost:5080
dotnet run --project src/LaundryPay.DeviceSim -- WASH-01 DRY-01  # terminal 2  (fake machines)
dotnet test                                                      # optional: 12 end-to-end tests
```

## Verification status (please read)

This project was written in an environment where NuGet was blocked, so **I could not run `dotnet build` or `dotnet test` on the full solution**. What *was* checked:

| Check | Result |
|---|---|
| `LaundryPay.DeviceSim` compiled with the real C# compiler | passed |
| API + test code type-checked with the real ASP.NET Core reference assemblies; Entity Framework / xunit / Npgsql replaced by hand-written stand-ins | passed, no errors or warnings |
| `db/setup.sql` run twice on a real PostgreSQL 16, then connected as the app user | passed |
| The `SELECT ... FOR UPDATE` query shapes used for locking, run on PostgreSQL 16 | passed |
| Same business logic as the Node prototype, whose 12 end-to-end tests passed | ported 1:1 |

What is **not** verified: real EF Core query translation, the Npgsql runtime, and the test suite itself. Run `dotnet test` first; if something fails, it will most likely be a small EF/SQL detail, and the failing test name tells you exactly which flow to look at.

## How it works

```
Phone (QR scan)
  GET  /m/WASH-01  ---------------> machine page
  POST /api/sessions ------------> SessionService.CreateSessionAsync     [state: created]  (locks the machine row)
  /gateway/{order}  (mock UPI) -> "Approve" -> MockGateway signs a webhook
  WebhookService.HandleAsync  (verifies signature, idempotent)          [state: paid]  -> queues START command + emails receipt

Machine (SimulatedDevice, every 1 s)
  POST /api/device/WASH-01/report -> DeviceService.ReportAsync
       reply carries the START command                                   [state: starting]
       "running" report = acknowledgement                                [state: running]
       "done" report                                                     [state: done]

Browser status page <--- SSE  /api/sessions/{id}/events  (pushed on every change)
TimeoutWorker (every 1 s): expire unpaid checkouts, auto-refund machines that never start, flag silent machines
```

### Project layout

```
LaundryPay.sln
db/setup.sql, db/reset.sql         create / reset the local PostgreSQL database
docs/SETUP.md                      full install + run + troubleshooting guide
src/LaundryPay.Api/
  Program.cs                       startup, middleware, ALL endpoints (thin)
  AppSettings.cs                   every tunable value (bound from appsettings.json)
  Domain/Entities.cs               tables: Machine, Session, Payment, DeviceCommand, Refund, LedgerEntry, ...
  Data/AppDbContext.cs, DbSeeder.cs, Queries.cs
  Services/
    SessionService.cs              scan -> checkout, failing a session
    WebhookService.cs              payment webhook (signature + idempotency)
    DeviceService.cs               what the machine reports; hands out START commands
    RefundService.cs               automatic refunds, customer requests, operator decisions
    TimeoutService.cs              background checks (+ TimeoutWorker)
    OperatorService.cs             dashboard numbers, machine settings, CSV
    MockGateway.cs                 fake UPI gateway (replace with Razorpay/Cashfree)
    Notifier.cs                    fake email (replace with SES/SMTP)
    Realtime.cs                    live updates to browsers (SSE)
    SessionViewBuilder.cs          the snapshot shown to customers
  Pages/*.html, wwwroot/*          the web pages (plain HTML + JS, no build step)
src/LaundryPay.DeviceSim/          fake ESP32 (console app)
tests/LaundryPay.Tests/            end-to-end tests (xunit, real PostgreSQL)
```

### API at a glance

| Method & path | Who | Purpose |
|---|---|---|
| `GET /m/{code}`, `/s/{id}`, `/r/{id}`, `/gateway/{order}` | customer | pages |
| `GET /api/machines`, `/api/machines/{code}` | customer | machine info + live availability |
| `POST /api/sessions` | customer | start checkout `{code, email?, phone?}` |
| `GET /api/sessions/{id}` and `/events` | customer | status snapshot / live SSE stream |
| `POST /api/refunds` | customer | request a refund `{session_id, reason, note?, email?}` |
| `POST /webhooks/payment` | gateway | signed payment events |
| `POST /api/device/{code}/report` | machine | status report; header `x-device-key` |
| `GET /operator`, `GET /api/operator/overview` | operator (Basic auth) | dashboard |
| `POST /api/operator/machines/{code}` | operator | price, cycle length, fault mode |
| `POST /api/operator/refunds/{id}/decide` | operator | `{decision: approve|reject}` |
| `GET /api/operator/sales.csv` | operator | export (no personal data) |

### Money-safety rules (implemented and covered by tests)

- Webhooks are accepted **only with a valid HMAC signature**, and are **idempotent** (a conditional `UPDATE ... WHERE status='created'` lets exactly one delivery win).
- Two customers scanning at once cannot both get a machine: the machine row is locked with `SELECT ... FOR UPDATE`.
- A refund first **reserves** its amount in a transaction (payment row locked `FOR UPDATE`), then calls the gateway, so refunds can never exceed what was paid.
- Every state change is a guarded update (`WHERE state IN (...)`), so a session fails (and refunds) **exactly once**, even if the device and the timer notice at the same time.
- The `ledger` table is append-only: payments are positive, refunds negative; a fully refunded session nets to zero.
- Customers need no login: the unguessable session id in the receipt link is their access token. Contact details are optional, never shown on status pages, and excluded from the CSV.

## Going to production (checklist)

1. **Payments:** replace `MockGateway` with Razorpay or Cashfree (Orders API, UPI intent/QR, webhook signature header, Refunds API). Use a licensed payment aggregator; don't hold customer funds yourself.
2. **Machines:** ESP32 + relay + CT clamp sensor sending the same JSON as `SimulatedDevice` (HTTPS or MQTT/AWS IoT). Give each machine its **own** device key.
3. **Database migrations:** the app currently calls `EnsureCreated`, which never alters existing tables. Before real data:
   ```bash
   dotnet tool install --global dotnet-ef
   dotnet ef migrations add Initial --project src/LaundryPay.Api
   ```
   then replace `EnsureCreatedAsync()` in `Program.cs` with `MigrateAsync()`.
4. **Email/WhatsApp:** replace the body of `Notifier.SendAsync` with SES / SMTP, and add WhatsApp or SMS.
5. **Auth:** replace Basic auth with real operator accounts (ASP.NET Core Identity), one operator per tenant, plus roles.
6. **Hardening:** HTTPS, rate limiting on `POST /api/sessions` and `/api/refunds`, CAPTCHA on refund requests, structured logging/monitoring, database backups, secrets from a vault (not `appsettings.json`).
7. **Compliance:** DPDP Act (consent text, deletion on request, retention), GST invoices, payout reconciliation against gateway settlement reports.
8. **UX:** Hindi/Telugu translations, a UPI deep link on the pay button, "notify me when done" by WhatsApp.

## Known prototype limits

- One seeded operator; Basic-auth dashboard; no rate limiting.
- A customer double-clicking "request refund" can briefly create two requests; the money-safety rule above still prevents paying out more than was paid.
- Devices poll over HTTP once a second instead of using MQTT.
- Times in the dashboard use the server's local day for "today".
