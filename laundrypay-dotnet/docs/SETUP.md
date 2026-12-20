# Local setup guide (Windows, macOS, Linux)

This takes about 20 minutes the first time. You need three things on your machine:

| What | Version | Why |
|---|---|---|
| **.NET SDK** | 8.0 (any 8.0.x) | builds and runs the app |
| **PostgreSQL** | 16 (14+ also works) | the database |
| **A code editor** (optional) | VS Code + *C# Dev Kit*, Visual Studio 2022 17.8+, or JetBrains Rider | to read and edit the code |

You do **not** need AWS, Docker, Node, or any payment account. The UPI gateway, email, and the machine hardware are all simulated locally.

---

## Step 1 - Install the .NET 8 SDK

**Windows**
```powershell
winget install Microsoft.DotNet.SDK.8
```
(or download the installer from https://dotnet.microsoft.com/download/dotnet/8.0). Close and reopen the terminal afterwards.

**macOS**
Download the installer (Apple Silicon or Intel) from https://dotnet.microsoft.com/download/dotnet/8.0, or use Homebrew: `brew install dotnet@8` (follow the PATH hint Homebrew prints).

**Ubuntu / Debian**
```bash
sudo apt update
sudo apt install -y dotnet-sdk-8.0
```

**Check it worked**
```bash
dotnet --version     # should print 8.0.xxx
```
If it prints a different major version, run `dotnet --list-sdks` and make sure an 8.0 SDK is listed.

---

## Step 2 - Install PostgreSQL 16

**Windows**
1. Download the installer from https://www.postgresql.org/download/windows/ (or `winget install PostgreSQL.PostgreSQL.16`).
2. In the wizard keep all components ticked (PostgreSQL Server, pgAdmin, **Command Line Tools**).
3. When asked, set a password for the `postgres` superuser. **Write it down.** Keep port `5432`.
4. The server starts automatically as a Windows service.

**macOS (Homebrew)**
```bash
brew install postgresql@16
brew services start postgresql@16
echo 'export PATH="/opt/homebrew/opt/postgresql@16/bin:$PATH"' >> ~/.zshrc   # Intel Macs: /usr/local/opt/...
source ~/.zshrc
```
(Alternatively install Postgres.app from https://postgresapp.com.)

**Ubuntu / Debian**
```bash
sudo apt install -y postgresql
sudo service postgresql start
```

**Docker instead (any OS)** - only if you already use Docker:
```bash
docker run --name laundrypay-pg -e POSTGRES_PASSWORD=postgres -p 5432:5432 -d postgres:16
```

**Check it is running**
```bash
psql --version
```
(Windows: the tools live in `C:\Program Files\PostgreSQL\16\bin`; add that folder to PATH or use the full path as shown below.)

---

## Step 3 - Create the database and user (one time)

Run `db/setup.sql` **as the PostgreSQL superuser**. It creates a role `laundry` (password `laundry`) and an empty database `laundrypay`. It is safe to run twice.

Open a terminal in the project folder (the one containing `LaundryPay.sln`), then:

**Windows (PowerShell)** - you will be asked for the `postgres` password you chose in step 2:
```powershell
& "C:\Program Files\PostgreSQL\16\bin\psql.exe" -U postgres -f db\setup.sql
```

**macOS (Homebrew)** - your Mac username is the superuser, no password:
```bash
psql postgres -f db/setup.sql
```

**Ubuntu / Debian**
```bash
sudo -u postgres psql < db/setup.sql
```

**Docker**
```bash
docker exec -i laundrypay-pg psql -U postgres < db/setup.sql          # macOS / Linux / Git Bash
Get-Content db\setup.sql | docker exec -i laundrypay-pg psql -U postgres   # Windows PowerShell
```

**Verify** (should print `laundry | laundrypay`):
```bash
psql "postgresql://laundry:laundry@localhost:5432/laundrypay" -c "select current_user, current_database();"
```

> The tables are created by the app itself on first start, so there is nothing more to run here.
> The credentials above are for local development only. The app reads them from `ConnectionStrings:Default` in `src/LaundryPay.Api/appsettings.json`.

---

## Step 4 - Run the app

You need **two terminals**, both opened in the project folder.

**Terminal 1 - the website + API**
```bash
dotnet run --project src/LaundryPay.Api
```
The first run downloads NuGet packages (a minute or so). When you see `Now listening on: http://0.0.0.0:5080` it is ready.

**Terminal 2 - the simulated machines**
```bash
dotnet run --project src/LaundryPay.DeviceSim -- WASH-01 DRY-01
```
`WASH-02` is intentionally left without a device so you can see the "offline" state.

Now open **http://localhost:5080**.

| Page | URL |
|---|---|
| Home (list of demo machines) | http://localhost:5080 |
| What a QR sticker opens | http://localhost:5080/m/WASH-01 |
| Operator dashboard | http://localhost:5080/operator &nbsp;(login `admin` / `admin`) |
| Sent emails (receipts, refunds) | the `outbox/` folder (the exact path is printed in the first lines of Terminal 1) - open the HTML files in a browser |

Handy: `dotnet watch --project src/LaundryPay.Api` restarts the server automatically when you edit code.

---

## Step 5 - Try it end to end (2 minutes)

1. Open http://localhost:5080 and tap **Washer 1** (this is what scanning the sticker does).
2. Enter an email (optional), press **Pay with UPI**, then **Approve payment** on the mock UPI page.
3. Watch the status page: *Payment received -> Starting -> Washing -> Done*, with a live countdown and power draw.
4. Open the `outbox/` folder (path printed at startup): your receipt is there.
5. Open the operator dashboard (`admin` / `admin`).

**Test the refund paths** - on the operator dashboard set **Fault mode** for Washer 1 and press **Save**, then buy a wash:

- `no_start` - the machine ignores the start command. After about 20 seconds you get an **automatic full refund**.
- `stop_early` - the machine stops 40% in. You get an **automatic partial refund** for the unused time.
- `none` - normal. After a finished wash, press **Problem? Request a refund** on the status page; the request appears in the operator's queue where you can **Approve** or **Reject**.

---

## Step 6 - Run the automated tests (recommended)

With PostgreSQL running (step 2-3 done):
```bash
dotnet test
```
This runs 12 end-to-end tests (about a minute) against a **separate** database called `laundrypay_test`, which is dropped and recreated each run, so your demo data is never touched. If your PostgreSQL uses other credentials, set `TEST_DB_CONNECTION`, for example:
```bash
export TEST_DB_CONNECTION="Host=localhost;Port=5432;Database=laundrypay_test;Username=laundry;Password=laundry"
```

---

## Step 7 - Open it on your phone (optional, great for the QR demo)

1. Put the phone on the same Wi-Fi as your computer.
2. Find your computer's local IP: `ipconfig` (Windows), `ipconfig getifaddr en0` (macOS), `hostname -I` (Linux). Example: `192.168.1.20`.
3. Make email links use that address, then start the API:
   ```powershell
   $env:LaundryPay__PublicBaseUrl = "http://192.168.1.20:5080"    # Windows PowerShell
   ```
   ```bash
   export LaundryPay__PublicBaseUrl="http://192.168.1.20:5080"    # macOS / Linux
   ```
4. On Windows, allow the firewall prompt for **private networks**.
5. On the phone open `http://192.168.1.20:5080/m/WASH-01`. Paste that URL into any free QR-code generator to make a real, scannable sticker.

---

## Looking inside the database

```bash
psql "postgresql://laundry:laundry@localhost:5432/laundrypay"
```
```sql
\dt                                           -- list tables
select code, name, price_paise, last_seen from machines;
select id, state, amount_paise, fail_reason from sessions order by created_at desc limit 10;
select id, session_id, type, amount_paise from ledger order by id desc limit 20;   -- the audit trail
select id, session_id, kind, status, amount_paise from refunds order by created_at desc;
```
GUI options: **pgAdmin** (installed with the Windows installer), **DBeaver**, or the *PostgreSQL* extension for VS Code.

## Changing settings

Every setting lives in `src/LaundryPay.Api/appsettings.json`. You can override any of them with environment variables using a double underscore for each level:

| Setting | Environment variable | Default |
|---|---|---|
| Database connection | `ConnectionStrings__Default` | `Host=localhost;...Database=laundrypay;Username=laundry;Password=laundry` |
| Port | `Kestrel__Endpoints__Http__Url` | `http://0.0.0.0:5080` |
| Operator login | `LaundryPay__OperatorUser` / `LaundryPay__OperatorPass` | `admin` / `admin` |
| Auto-refund when machine doesn't start | `LaundryPay__StartTimeoutS` | `20` seconds |
| Refund window | `LaundryPay__RefundWindowDays` | `7` |
| Webhook signing secret | `LaundryPay__WebhookSecret` | `dev-webhook-secret` |
| Machine key (must match the simulator) | `LaundryPay__DeviceKey` and `DEVICE_KEY` | `dev-device-key` |

To point the simulator at a different address: `SERVER_URL=http://192.168.1.20:5080` before `dotnet run`.

## Resetting everything

Stop the app, then:
```bash
psql -U postgres -f db/reset.sql      # Windows: use the full psql.exe path as in step 3
```
This drops and recreates the databases. The demo machines are re-created on the next start.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| `dotnet: command not found` / wrong version | Reinstall the .NET 8 SDK, reopen the terminal, check `dotnet --list-sdks`. |
| `Failed to connect to 127.0.0.1:5432` / "Connection refused" | PostgreSQL is not running. Windows: *Services -> postgresql-x64-16 -> Start*. macOS: `brew services start postgresql@16`. Linux: `sudo service postgresql start`. |
| `password authentication failed for user "laundry"` | Step 3 was not run (or the connection string in `appsettings.json` differs). Re-run `db/setup.sql`. |
| `database "laundrypay" does not exist` | Same - run `db/setup.sql`. |
| Tests: `permission denied to create database` | `psql -U postgres -c "ALTER ROLE laundry CREATEDB;"` |
| `Address already in use` (port 5080) | Start with `dotnet run --project src/LaundryPay.Api --urls http://0.0.0.0:5090` and use `SERVER_URL=http://localhost:5090` for the simulator. |
| Machine shows **offline** | The simulator is not running, or its key differs from `LaundryPay:DeviceKey`. Start it as in step 4. |
| Errors after you edit an entity class | The app only creates missing tables; it never alters existing ones. Run `db/reset.sql`, or switch to EF migrations (see README). |
| NuGet restore fails | Check your internet connection / proxy; `dotnet nuget locals all --clear` then retry. |
