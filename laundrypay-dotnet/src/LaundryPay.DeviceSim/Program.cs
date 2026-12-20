// ===========================================================================
// LaundryPay device simulator (console app)
//
// Starts one fake machine per code you pass in. The API must already be running.
//
//   dotnet run --project src/LaundryPay.DeviceSim -- WASH-01 DRY-01
//
// Environment variables (all optional):
//   SERVER_URL   default http://localhost:5080
//   DEVICE_KEY   default dev-device-key   (must match LaundryPay:DeviceKey in the API's appsettings.json)
// ===========================================================================
using LaundryPay.DeviceSim;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: dotnet run --project src/LaundryPay.DeviceSim -- WASH-01 [DRY-01 ...]");
    return 1;
}

var baseUrl = (Environment.GetEnvironmentVariable("SERVER_URL") ?? "http://localhost:5080").TrimEnd('/') + "/";
var key = Environment.GetEnvironmentVariable("DEVICE_KEY") ?? "dev-device-key";

using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };

var devices = args.Select(code => new SimulatedDevice(http, code, key)).ToList();
foreach (var d in devices) d.Start();
Console.WriteLine($"Simulating {string.Join(", ", args)} against {baseUrl}  (Ctrl+C to stop)");

// Keep running until Ctrl+C.
var stop = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
await stop.Task;

foreach (var d in devices) await d.DisposeAsync();
return 0;
