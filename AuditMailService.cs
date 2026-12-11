using System.Net.Sockets;
using System.Threading.Channels;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace EmqxMonitor;

public sealed class AuditMailService : BackgroundService
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private const int WindowLimit = 20;
    private readonly Channel<Report> _queue = Channel.CreateBounded<Report>(new BoundedChannelOptions(32)
    {
        SingleReader = true,
    });
    private readonly HashSet<(string Root, string User)> _seen = [];
    private readonly AuditNotificationSettings? _settings;
    private readonly AuditMailOptions? _fixedOptions;
    private readonly ILogger<AuditMailService> _logger;
    private readonly AuditDeliveryHistory _history;
    private readonly object _gate;
    private DateTimeOffset _windowStart;

    public AuditMailService(AuditMailOptions? options, ILogger<AuditMailService> logger)
    {
        _fixedOptions = options;
        _logger = logger;
        _history = new(null, "mail", logger);
        _gate = new object();
    }

    internal AuditMailService(AuditNotificationSettings settings, ILogger<AuditMailService> logger, Database? db = null)
    {
        _settings = settings;
        _logger = logger;
        _history = new(db, "mail", logger);
        _gate = settings.Gate;
    }

    public bool TryQueue(FmoRawParser.Result packet, string? callsign, string? uid, string? rootFingerprint,
        string? userFingerprint, DateTime now, string? topic, string? caContactEmail = null)
    {
        var report = AuditNotificationEvent.Create(Guid.NewGuid().ToString("D"), packet, callsign, uid,
            rootFingerprint, userFingerprint, now, topic);
        return report != null && TryQueue(report, caContactEmail);
    }

    internal bool TryQueue(AuditNotificationEvent report, string? caContactEmail)
    {
        lock (_gate)
        {
            var (options, changed) = Current(test: false);
            var recipient = options?.ResolveRecipient(report.RootFingerprint, caContactEmail);
            if (recipient == null) return false;

            if (report.When - _windowStart >= Window)
            {
                _windowStart = report.When;
                _seen.Clear();
            }
            var key = (report.RootFingerprint, report.UserFingerprint);
            if (_seen.Count >= WindowLimit || _seen.Contains(key)) return false;
            if (!_queue.Writer.TryWrite(new Report(report, recipient, changed))) return false;
            _seen.Add(key);
            return true;
        }
    }

    internal AuditDeliveryResult? GetResult(bool test) => _history.Get(test);
    internal void ClearTestResult() => _history.ClearTestResult();
    internal void ClearResults()
    {
        _history.Clear();
        _seen.Clear();
        _windowStart = default;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var queued in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, queued.Changed);
            try
            {
                Task<string> sending;
                lock (_gate)
                {
                    var (options, changed) = Current(test: false);
                    if (options == null || changed != queued.Changed || cancellation.IsCancellationRequested)
                        continue;
                    sending = SendAsync(options, queued.Event, queued.Recipient, test: false, cancellation.Token);
                }
                var status = await sending;
                lock (_gate)
                {
                    if (!queued.Changed.IsCancellationRequested && !cancellation.IsCancellationRequested)
                        _history.Record(new AuditDeliveryResult(DateTimeOffset.UtcNow, status, 1), test: false);
                }
            }
            catch (OperationCanceledException) when (queued.Changed.IsCancellationRequested || cancellation.IsCancellationRequested)
            {
                if (stoppingToken.IsCancellationRequested) break;
            }
        }
    }

    internal async Task<AuditDeliveryResult> TestAsync(string? recipient, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (!AuditMailOptions.IsMailbox(recipient)) return new(now, "invalid_recipient", 0);

        CancellationTokenSource cancellation;
        CancellationToken revision;
        Task<string> sending;
        lock (_gate)
        {
            var (options, changed) = Current(test: true);
            if (options == null) return new(now, "disabled", 0);
            if (!_history.TryStartTest(now)) return new(now, "rate_limited", 0);

            revision = changed;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, revision);
            sending = SendAsync(options, AuditNotificationEvent.Test(now), recipient, test: true, cancellation.Token);
        }

        using (cancellation)
        {
            try
            {
                var status = await sending;
                lock (_gate)
                {
                    if (!revision.IsCancellationRequested && !cancellation.IsCancellationRequested)
                        return _history.Record(new(DateTimeOffset.UtcNow, status, 1), test: true);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return new(DateTimeOffset.UtcNow, "configuration_changed", 0);
    }

    private (AuditMailOptions? Value, CancellationToken Changed) Current(bool test)
        => _settings == null ? (_fixedOptions, default) : test ? _settings.MailTest : _settings.Mail;

    private async Task<string> SendAsync(AuditMailOptions options, AuditNotificationEvent report, string recipient,
        bool test, CancellationToken cancellationToken)
    {
        var failure = "smtp_connection";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(options.Host, options.Port, options.Encryption, timeout.Token);
            if (!string.IsNullOrEmpty(options.User))
            {
                failure = "smtp_auth";
                await smtp.AuthenticateAsync(options.User, options.Password!, timeout.Token);
            }

            failure = "smtp_rejected";
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("", options.From));
            message.To.Add(new MailboxAddress("", recipient));
            message.Subject = test ? "FMO audit: notification test" : "FMO audit: packet identity mismatch";
            message.Body = new TextPart("plain")
            {
                Text = test ? $"FMO audit notification test from {options.Server}." : $"""
                    Reporting server: {options.Server}
                    Observed (UTC): {report.When.UtcDateTime:O}
                    Verified root fingerprint: {report.RootFingerprint}
                    Verified user certificate fingerprint: {report.UserFingerprint}
                    Authenticated identity: {report.Callsign} (UID {report.Uid})
                    RAW packet claim: {report.PacketCallsign} (UID {report.PacketUid})
                    """,
            };
            var result = await smtp.SendAsync(FormatOptions.Default, new SmtpSendRequest(message), timeout.Token);
            return result.AcceptedRecipients.Count > 0 ? "sent" : "smtp_recipient";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "timeout";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Provider diagnostics can contain addresses or credentials.
            var reason = ex switch
            {
                SslHandshakeException => "smtp_tls",
                NotSupportedException when failure == "smtp_connection" => "smtp_tls",
                SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } => "smtp_dns",
                SocketException => "smtp_connection",
                SmtpCommandException { ErrorCode: SmtpErrorCode.SenderNotAccepted } => "smtp_sender",
                SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted } => "smtp_recipient",
                _ => failure,
            };
            _logger.LogWarning("Audit email delivery failed ({Failure}, {Type}).", reason, ex.GetType().Name);
            return reason;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private sealed record Report(AuditNotificationEvent Event, string Recipient, CancellationToken Changed);
}
