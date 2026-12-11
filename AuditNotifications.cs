using System.Globalization;
using System.Text.Json;

namespace EmqxMonitor;

internal sealed record AuditNotificationEvent(string EventId, DateTimeOffset When, string Callsign, uint Uid,
    string PacketCallsign, uint PacketUid, string RootFingerprint, string UserFingerprint)
{
    internal static AuditNotificationEvent? Create(string eventId, FmoRawParser.Result packet, string? callsign,
        string? uid, string? rootFingerprint, string? userFingerprint, DateTimeOffset when, string? topic)
    {
        if (topic != "FMO/RAW" || !packet.Ok || !packet.CrcOk || string.IsNullOrWhiteSpace(callsign) ||
            !uint.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out var verifiedUid) ||
            !AuditMailOptions.IsFingerprint(rootFingerprint) || !AuditMailOptions.IsFingerprint(userFingerprint))
            return null;

        callsign = callsign.Trim();
        if (packet.Uid == verifiedUid && string.Equals(packet.Callsign, callsign, StringComparison.OrdinalIgnoreCase))
            return null;
        return new AuditNotificationEvent(eventId, when.ToUniversalTime(), Printable(callsign), verifiedUid,
            Printable(packet.Callsign), packet.Uid, rootFingerprint!, userFingerprint!);
    }

    internal static AuditNotificationEvent Test(DateTimeOffset now) =>
        new(Guid.NewGuid().ToString("D"), now.ToUniversalTime(), "TEST", 1, "TEST", 2, "", "");

    private static string Printable(string value) => new(value.Where(c => !char.IsControl(c)).ToArray());
}

internal sealed record AuditDeliveryResult(DateTimeOffset At, string Status, int Attempts);

internal sealed class AuditNotifications(AuditMailService mail, AuditWebhookService webhook)
{
    internal void TryQueue(string eventId, FmoRawParser.Result packet, string? callsign, string? uid,
        string? rootFingerprint, string? userFingerprint, DateTimeOffset when, string? topic, string? contactEmail)
    {
        var report = AuditNotificationEvent.Create(eventId, packet, callsign, uid, rootFingerprint, userFingerprint, when, topic);
        if (report == null) return;
        mail.TryQueue(report, contactEmail);
        webhook.TryQueue(report);
    }

    internal void ClearMailTestResult() => mail.ClearTestResult();

    internal AuditDeliveryResult? GetResult(string channel, bool test) =>
        channel == "mail" ? mail.GetResult(test) : webhook.GetResult(test);

    internal Task<AuditDeliveryResult> TestAsync(string channel, string? recipient, CancellationToken cancellationToken) =>
        channel == "mail" ? mail.TestAsync(recipient, cancellationToken) : webhook.TestAsync(cancellationToken);
}

internal sealed class AuditDeliveryHistory(Database? db, string channel, ILogger logger)
{
    private static readonly TimeSpan TestInterval = TimeSpan.FromMinutes(1);
    private readonly object _gate = new();
    private DateTimeOffset? _lastTestStarted;
    private AuditDeliveryResult? _actual;
    private AuditDeliveryResult? _test;
    private bool _actualLoaded;
    private bool _testLoaded;

    internal bool TryStartTest(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (now - _lastTestStarted < TestInterval) return false;
            _lastTestStarted = now;
            return true;
        }
    }

    internal AuditDeliveryResult? Get(bool test)
    {
        lock (_gate)
        {
            if (test)
            {
                if (!_testLoaded) _test = Load(true);
                _testLoaded = true;
                return _test;
            }

            if (!_actualLoaded) _actual = Load(false);
            _actualLoaded = true;
            return _actual;
        }
    }

    internal AuditDeliveryResult Record(AuditDeliveryResult result, bool test, bool persist = true)
    {
        lock (_gate)
        {
            if (test)
            {
                _test = result;
                _testLoaded = true;
            }
            else
            {
                _actual = result;
                _actualLoaded = true;
            }

            if (persist) Save(result, test);
        }
        return result;
    }

    internal void ClearTestResult()
    {
        lock (_gate)
        {
            _test = null;
            _testLoaded = true;
            Save(null, test: true);
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _actual = null;
            _test = null;
            _actualLoaded = true;
            _testLoaded = true;
        }
    }

    private void Save(AuditDeliveryResult? result, bool test)
    {
        try { db?.SetSetting(Key(test), JsonSerializer.Serialize(result)); }
        catch (Exception ex) { logger.LogWarning("Audit notification result could not be saved ({Failure}).", ex.GetType().Name); }
    }

    private AuditDeliveryResult? Load(bool test)
    {
        try
        {
            var stored = db?.GetSetting(Key(test));
            return stored == null ? null : JsonSerializer.Deserialize<AuditDeliveryResult>(stored);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Audit notification result could not be loaded ({Failure}).", ex.GetType().Name);
            return null;
        }
    }

    private string Key(bool test)
    {
        // Results from the original SMTP transport cannot verify the current SMTP configuration.
        if (test && channel == "mail") return "audit_notifications_result_mail_test_v2";
        return $"audit_notifications_result_{channel}_{(test ? "test" : "actual")}";
    }
}
