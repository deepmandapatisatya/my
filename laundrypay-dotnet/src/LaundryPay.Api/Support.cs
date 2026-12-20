using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LaundryPay.Api;

/// <summary>
/// An error we want to show the user as a clean JSON message { "error": "..." } with an HTTP status.
/// Thrown anywhere in the services; the middleware in Program.cs turns it into a response.
/// </summary>
public class AppException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public static class Ids
{
    /// <summary>12-character random id, safe in URLs and file names (also acts as the customer's "access token").</summary>
    public static string New() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(9)).Replace('+', '-').Replace('/', '_');
}

public static class JsonOptions
{
    /// <summary>
    /// snake_case JSON ("amount_paise") - the same shape the web pages and the device use.
    /// Program.cs applies the same policy to every API response.
    /// </summary>
    public static readonly JsonSerializerOptions Snake = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
}

public static class Fmt
{
    /// <summary>DateTime -> epoch milliseconds (what the browser's Date() understands).</summary>
    public static long? Ms(DateTime? d) =>
        d is null ? null : new DateTimeOffset(DateTime.SpecifyKind(d.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static string Rupees(long paise) => "₹" + (paise / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>HTML-escape text before putting it in an email (prevents HTML injection).</summary>
    public static string Esc(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>Constant-time string comparison (for secrets, signatures and keys).</summary>
    public static bool SafeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
