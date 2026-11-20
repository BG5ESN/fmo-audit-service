using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Threading.Channels;

namespace EmqxMonitor;

public sealed class AuditMailService(AuditMailOptions? options, ILogger<AuditMailService> logger) : BackgroundService
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private const int WindowLimit = 20;
    private readonly Channel<Report> _queue = Channel.CreateBounded<Report>(new BoundedChannelOptions(32)
    {
        SingleReader = true,
    });
    private readonly HashSet<(string Root, string User)> _seen = [];
    private DateTime _windowStart;

    public bool TryQueue(FmoRawParser.Result packet, string? callsign, string? uid, string? rootFingerprint,
        string? userFingerprint, DateTime now, string? topic, string? caContactEmail = null)
    {
        if (options == null || topic != "FMO/RAW" || !packet.Ok || !packet.CrcOk ||
            string.IsNullOrWhiteSpace(callsign) ||
            !uint.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out var verifiedUid) ||
            !AuditMailOptions.IsFingerprint(userFingerprint) ||
            rootFingerprint == null || !options.Routes.TryGetValue(rootFingerprint, out var recipient))
            return false;

        if (recipient == null)
        {
            if (!AuditMailOptions.IsMailbox(caContactEmail)) return false;
            recipient = caContactEmail;
        }

        callsign = callsign.Trim();
        if (packet.Uid == verifiedUid && string.Equals(packet.Callsign, callsign, StringComparison.OrdinalIgnoreCase))
            return false;

        lock (_seen)
        {
            if (now - _windowStart >= Window)
            {
                _windowStart = now;
                _seen.Clear();
            }
            var key = (rootFingerprint, userFingerprint!);
            if (_seen.Count >= WindowLimit || _seen.Contains(key)) return false;
            if (!_queue.Writer.TryWrite(new Report(recipient, rootFingerprint, userFingerprint!, callsign, verifiedUid,
                    packet.Callsign, packet.Uid, now)))
                return false;
            _seen.Add(key);
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options == null) return;
        await foreach (var report in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var smtp = new SmtpClient(options.Host, options.Port) { EnableSsl = options.StartTls };
                if (!string.IsNullOrEmpty(options.User))
                    smtp.Credentials = new NetworkCredential(options.User, options.Password);
                using var message = new MailMessage(options.From, report.Recipient)
                {
                    Subject = "FMO audit: packet identity mismatch",
                    Body = $"""
                        Reporting server: {options.Server}
                        Observed (UTC): {report.When.ToUniversalTime():O}
                        Verified root fingerprint: {report.RootFingerprint}
                        Verified user certificate fingerprint: {report.UserFingerprint}
                        Authenticated identity: {Printable(report.Callsign)} (UID {report.Uid})
                        RAW packet claim: {Printable(report.PacketCallsign)} (UID {report.PacketUid})
                        """,
                };
                await smtp.SendMailAsync(message, timeout.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // SMTP error text can include credentials or recipient addresses.
                logger.LogWarning("Audit email delivery failed ({Failure}).", ex.GetType().Name);
            }
        }
    }

    private static string Printable(string value) => new(value.Where(c => !char.IsControl(c)).ToArray());

    private sealed record Report(string Recipient, string RootFingerprint, string UserFingerprint, string Callsign,
        uint Uid, string PacketCallsign, uint PacketUid, DateTime When);
}
