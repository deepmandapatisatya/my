using LaundryPay.Api.Data;
using LaundryPay.Api.Domain;
using Microsoft.Extensions.Options;

namespace LaundryPay.Api.Services;

/// <summary>
/// "Sends" emails. Local stand-in for Amazon SES.
///
/// Instead of delivering mail, each email is written as an HTML file into the outbox folder
/// (open it in a browser to see exactly what a customer would get) and logged in the
/// notifications table, so every message is tracked.
///
/// To go live: replace the body of <see cref="SendAsync"/> with an SES / SMTP call.
/// </summary>
public class Notifier(AppDbContext db, IOptions<AppSettings> options, ILogger<Notifier> log)
{
    public async Task SendAsync(string sessionId, string kind, string? to, string subject, string html)
    {
        if (string.IsNullOrWhiteSpace(to)) return; // contact details are optional - no address, no email

        var dir = Path.GetFullPath(options.Value.OutboxDir);
        Directory.CreateDirectory(dir);
        var file = $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}_{kind}_{sessionId}.html";
        await File.WriteAllTextAsync(Path.Combine(dir, file), $"<!-- To: {to}\nSubject: {subject} -->\n{html}");

        db.Notifications.Add(new NotificationLog
        {
            SessionId = sessionId, Kind = kind, ToAddr = to, Subject = subject, File = file, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        log.LogInformation("[mail] to {To}: {Subject}", to, subject);
    }

    // ---- templates ---------------------------------------------------------

    private static string Layout(string title, string body) => $"""
        <!doctype html><meta charset="utf-8"><title>{Fmt.Esc(title)}</title>
        <body style="font-family:system-ui,sans-serif;max-width:480px;margin:24px auto;color:#1a1a1a">
        <h2 style="margin-bottom:4px">{Fmt.Esc(title)}</h2>{body}
        <p style="color:#777;font-size:12px;margin-top:32px">LaundryPay demo - local prototype. We only store the contact details you provided, to send receipts and help with refunds.</p></body>
        """;

    /// <summary>Receipt sent right after payment is confirmed.</summary>
    public (string Subject, string Html) Receipt(Session s, Machine m, string gatewayPaymentId)
    {
        var cfg = options.Value;
        // Price is GST-inclusive, so the GST part is amount * rate / (100 + rate).
        var gst = (long)Math.Round(s.AmountPaise * (decimal)cfg.GstPercent / (100 + cfg.GstPercent), MidpointRounding.AwayFromZero);
        var statusUrl = $"{cfg.PublicBaseUrl}/s/{s.Id}";
        var refundUrl = $"{cfg.PublicBaseUrl}/r/{s.Id}";
        var html = Layout("Payment receipt", $"""
            <table cellpadding="6" style="border-collapse:collapse;width:100%">
              <tr><td>Machine</td><td><b>{Fmt.Esc(m.Name)}</b> ({Fmt.Esc(m.Location)})</td></tr>
              <tr><td>Amount paid</td><td><b>{Fmt.Rupees(s.AmountPaise)}</b></td></tr>
              <tr><td>Includes GST @{cfg.GstPercent}%</td><td>{Fmt.Rupees(gst)}</td></tr>
              <tr><td>Transaction ID</td><td>{Fmt.Esc(gatewayPaymentId)}</td></tr>
              <tr><td>Date (UTC)</td><td>{s.PaidAt:yyyy-MM-dd HH:mm}</td></tr>
            </table>
            <p><a href="{statusUrl}">Track your machine live</a></p>
            <p>Something wrong? <a href="{refundUrl}">Request a refund</a> (no login needed).</p>
            """);
        return ($"Receipt {Fmt.Rupees(s.AmountPaise)} - {m.Name}", html);
    }

    public string Simple(string title, string messageHtml, string? linkLabel = null, string? linkUrl = null)
    {
        var link = linkUrl is null ? "" : $"""<p><a href="{linkUrl}">{Fmt.Esc(linkLabel)}</a></p>""";
        return Layout(title, $"<p>{messageHtml}</p>{link}");
    }

    public string RefundUrl(string sessionId) => $"{options.Value.PublicBaseUrl}/r/{sessionId}";
}
