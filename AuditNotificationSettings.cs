using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MailKit.Security;

namespace EmqxMonitor;

internal sealed record AuditMailRoute(string Fingerprint, string? Recipient, string? Remark);
internal sealed record AuditWebhookRoot(string Fingerprint, string? Remark);

internal sealed record SaveAuditMailSettings([property: JsonRequired] bool Enabled, string? Host, int? Port,
    bool? StartTls, string? User, string? Password, string? From, string? Server, AuditMailRoute[]? Routes,
    bool Takeover = false, bool? AutoNotifyCertificateContacts = null, string? Encryption = null);

internal sealed record SaveAuditWebhookSettings([property: JsonRequired] bool Enabled, string? Url, string? Secret,
    AuditWebhookRoot[]? Roots, bool AllowPrivate = false);

internal sealed record AuditMailSettingsStatus(string Source, bool HasLegacy, bool CanImport, bool Enabled,
    bool Valid, bool TestReady, string? Host, int Port, bool StartTls, string? User, bool HasPassword, string? From,
    string? Server, IReadOnlyList<AuditMailRoute> Routes, bool AutoNotifyCertificateContacts, string Encryption,
    AuditDeliveryResult? RecentDelivery = null,
    AuditDeliveryResult? RecentTest = null);

internal sealed record AuditWebhookSettingsStatus(bool Enabled, bool Valid, bool TestReady, string? Url,
    bool HasSecret, IReadOnlyList<AuditWebhookRoot> Roots, AuditDeliveryResult? RecentDelivery = null,
    AuditDeliveryResult? RecentTest = null);

internal sealed record AuditWebhookOptions(Uri Url, string Secret, IReadOnlySet<string> Roots,
    IReadOnlySet<IPAddress> ApprovedPrivateAddresses)
{
    public override string ToString() => nameof(AuditWebhookOptions);
}

internal sealed class AuditNotificationConflictException(string message) : Exception(message);
internal sealed class AuditPrivateDestinationConfirmationException : Exception;

internal sealed class AuditNotificationSettings
{
    private const string MailKey = "audit_notifications_mail";
    private const string WebhookKey = "audit_notifications_webhook";
    private const string EnvironmentPrefix = "FAS_AUDIT_MAIL_";
    private const int Version = 1;
    private static readonly string[] EnvironmentKeys =
        ["ROUTES", "SMTP_HOST", "SMTP_PORT", "SMTP_STARTTLS", "SMTP_USER", "SMTP_PASSWORD", "FROM", "SERVER"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly StoredMail EmptyMail = new(Version, false, null, 587, true, null, null, null, null, []);
    private static readonly StoredWebhook EmptyWebhook = new(Version, false, null, null, [], []);

    private readonly Database _db;
    private readonly AuditNotificationSecretStore _secrets;
    private readonly bool _hasLegacy;
    private readonly bool _legacyValid = true;
    private readonly AuditMailOptions? _legacy;
    private StoredMail? _webMail;
    private bool _mailValid = true;
    private AuditMailOptions? _mailTest;
    private StoredWebhook _webhook = EmptyWebhook;
    private bool _webhookValid = true;
    private AuditWebhookOptions? _webhookTest;
    private CancellationTokenSource _mailChanged = new();
    private CancellationTokenSource _webhookChanged = new();

    internal AuditNotificationSettings(Database db, string dbPath, Func<string, string?> getEnvironment)
    {
        _db = db;
        _secrets = new AuditNotificationSecretStore(Path.GetFullPath(dbPath) + ".audit-notifications.key");
        var environment = EnvironmentKeys.ToDictionary(key => EnvironmentPrefix + key,
            key => getEnvironment(EnvironmentPrefix + key));
        _hasLegacy = environment.Values.Any(value => !string.IsNullOrEmpty(value));

        var storedMail = db.GetSetting(MailKey);
        if (storedMail == null)
        {
            try { _legacy = AuditMailOptions.Parse(key => environment.GetValueOrDefault(key)); }
            catch (FormatException) { _legacyValid = false; }
        }
        else
        {
            // Entry presence means the web owns mail even when this value cannot be loaded.
            _webMail = EmptyMail;
            try
            {
                _webMail = Deserialize<StoredMail>(storedMail);
                if (_webMail.Version != Version || _webMail.Routes == null) throw new FormatException();
                _mailTest = CreateMailOptions(_webMail, Decrypt(_webMail.PasswordCiphertext, MailKey));
                if (_webMail.Enabled && _mailTest == null) throw new FormatException();
            }
            catch (Exception ex) when (IsStoredSettingsError(ex)) { _mailValid = false; }
        }

        var storedWebhook = db.GetSetting(WebhookKey);
        if (storedWebhook != null)
        {
            try
            {
                _webhook = Deserialize<StoredWebhook>(storedWebhook);
                if (_webhook.Version != Version || _webhook.Roots == null || _webhook.PrivateAddresses == null)
                    throw new FormatException();
                _webhookTest = CreateWebhookOptions(_webhook, Decrypt(_webhook.SecretCiphertext, WebhookKey));
                if (_webhook.Enabled && _webhookTest == null) throw new FormatException();
            }
            catch (Exception ex) when (IsStoredSettingsError(ex)) { _webhookValid = false; }
        }
    }

    // Authorization to start a delivery and configuration replacement share this lock.
    internal object Gate { get; } = new();

    internal (AuditMailOptions? Value, CancellationToken Changed) Mail
    {
        get
        {
            lock (Gate)
            {
                if (_webMail == null) return (_legacy, _mailChanged.Token);
                return (_mailValid && _webMail.Enabled ? _mailTest : null, _mailChanged.Token);
            }
        }
    }

    internal (AuditMailOptions? Value, CancellationToken Changed) MailTest
    {
        get
        {
            lock (Gate)
                return (_webMail == null ? _legacy : _mailValid ? _mailTest : null, _mailChanged.Token);
        }
    }

    internal (AuditWebhookOptions? Value, CancellationToken Changed) Webhook
    {
        get
        {
            lock (Gate)
                return (_webhookValid && _webhook.Enabled ? _webhookTest : null, _webhookChanged.Token);
        }
    }

    internal (AuditWebhookOptions? Value, CancellationToken Changed) WebhookTest
    {
        get
        {
            lock (Gate)
                return (_webhookValid ? _webhookTest : null, _webhookChanged.Token);
        }
    }

    internal AuditMailSettingsStatus MailStatus
    {
        get
        {
            lock (Gate)
            {
                if (_webMail != null)
                    return new("web", _hasLegacy, false, _webMail.Enabled, _mailValid, MailTest.Value != null,
                        _webMail.Host, _webMail.Port, _webMail.StartTls, _webMail.User, _webMail.PasswordCiphertext != null,
                        _webMail.From, _webMail.Server, _webMail.Routes ?? [], _webMail.AutoNotifyCertificateContacts,
                        _webMail.Encryption ?? (_webMail.StartTls ? "auto" : "none"));

                return new("environment", _hasLegacy, _legacy != null, _legacy != null, _legacyValid, _legacy != null,
                    _legacy?.Host, _legacy?.Port ?? 587, _legacy?.StartTls ?? true, _legacy?.User,
                    !string.IsNullOrEmpty(_legacy?.Password), _legacy?.From, _legacy?.Server, MailRoutes(_legacy), !_hasLegacy,
                    _legacy == null ? "auto" : _legacy.StartTls ? "starttls" : "none");
            }
        }
    }

    internal AuditWebhookSettingsStatus WebhookStatus
    {
        get
        {
            lock (Gate)
                return new(_webhook.Enabled, _webhookValid, WebhookTest.Value != null, _webhook.Url, _webhook.SecretCiphertext != null,
                    _webhook.Roots ?? []);
        }
    }

    internal void ImportMail()
    {
        lock (Gate)
        {
            if (_webMail != null)
                throw new AuditNotificationConflictException("邮件已由网页管理。");
            var legacy = _legacy ?? throw new FormatException("现有环境变量没有可导入的有效邮件配置。");
            var settings = new StoredMail(Version, true, legacy.Host, legacy.Port, legacy.StartTls, EmptyToNull(legacy.User),
                Encrypt(legacy.Password, MailKey), legacy.From, legacy.Server, MailRoutes(legacy),
                Encryption: legacy.StartTls ? "starttls" : "none");
            StoreMail(settings, CreateMailOptions(settings, EmptyToNull(legacy.Password)), valid: true);
        }
    }

    internal void SaveMail(SaveAuditMailSettings request)
    {
        lock (Gate)
        {
            if (_webMail == null && _hasLegacy && !request.Takeover)
                throw new AuditNotificationConflictException("当前邮件配置来自环境变量，请先导入或确认接管。");
            var autoNotify = request.AutoNotifyCertificateContacts ?? _webMail?.AutoNotifyCertificateContacts ?? !_hasLegacy;
            var user = Clean(request.User);
            var encryption = MailEncryption(request.Encryption, request.StartTls ?? true, user);
            var settings = new StoredMail(Version, request.Enabled, Clean(request.Host), request.Port ?? 587,
                encryption != "none", user, null, Clean(request.From), Clean(request.Server),
                ValidateRules(request.Routes, route => route.Fingerprint, route => route.Remark)
                    .Select(route => route with { Recipient = Clean(route.Recipient) }).ToArray(), autoNotify, encryption);
            string? password = null;
            var valid = true;
            try
            {
                password = request.Password ?? Decrypt(_webMail?.PasswordCiphertext, MailKey);
            }
            catch (Exception ex) when (!request.Enabled && IsStoredSettingsError(ex))
            {
                // Turning off delivery is possible while a previously saved key is unavailable.
                valid = false;
            }
            if (request.Password is { Length: > 4096 } || request.Password?.Any(char.IsControl) == true)
                throw new FormatException("SMTP 密码格式无效。");
            var testOptions = CreateMailOptions(settings, EmptyToNull(password));
            if (request.Enabled && testOptions == null)
                throw new FormatException("启用邮件需要完整的 SMTP 设置。");

            var ciphertext = request.Password == null ? _webMail?.PasswordCiphertext : Encrypt(request.Password, MailKey);
            StoreMail(settings with { PasswordCiphertext = ciphertext }, testOptions, valid);
        }
    }

    internal void Reset()
    {
        lock (Gate)
        {
            var webOwned = _webMail != null;
            _db.ClearAll(webOwned ? (MailKey, JsonSerializer.Serialize(EmptyMail, JsonOptions)) : null);
            _webhook = EmptyWebhook;
            _webhookTest = null;
            _webhookValid = true;
            Invalidate(ref _webhookChanged);

            _mailTest = null;
            _mailValid = true;
            Invalidate(ref _mailChanged);
            if (webOwned) _webMail = EmptyMail;
        }
    }

    internal async Task SaveWebhookAsync(SaveAuditWebhookSettings request, CancellationToken cancellationToken)
    {
        var rawUrl = Clean(request.Url);
        var uri = rawUrl != null ? ParseWebhookUrl(rawUrl) : null;
        var roots = ValidateRules(request.Roots, root => root.Fingerprint, root => root.Remark);
        StoredWebhook previous;
        CancellationToken change;
        string? secret;
        var valid = true;
        lock (Gate)
        {
            previous = _webhook;
            change = _webhookChanged.Token;
            try
            {
                secret = request.Secret ?? Decrypt(previous.SecretCiphertext, WebhookKey);
            }
            catch (Exception ex) when (!request.Enabled && IsStoredSettingsError(ex))
            {
                secret = null;
                valid = false;
            }
        }

        secret = EmptyToNull(secret);
        ValidateWebhookSecret(secret);
        if (request.Enabled && (uri == null || secret == null || roots.Length == 0))
            throw new FormatException("启用 Webhook 需要 HTTPS 地址、签名密钥和至少一条信任根规则。");

        HashSet<IPAddress> previousAddresses;
        try { previousAddresses = ParseAddresses(previous.PrivateAddresses); }
        catch (FormatException) { previousAddresses = []; }
        IReadOnlySet<IPAddress> addresses = new HashSet<IPAddress>();
        var sameUrl = uri != null && string.Equals(uri.AbsoluteUri, previous.Url, StringComparison.Ordinal);
        if (uri != null)
        {
            // Disabling the unchanged destination must work even when DNS is unavailable.
            addresses = !request.Enabled && sameUrl && !request.AllowPrivate
                ? previousAddresses
                : await AuditWebhookDestination.ApproveAsync(uri, cancellationToken);
            if (addresses.Count > 0 && !request.AllowPrivate && !(sameUrl && addresses.SetEquals(previousAddresses)))
                throw new AuditPrivateDestinationConfirmationException();
        }

        lock (Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (change.IsCancellationRequested)
                throw new AuditNotificationConflictException("Webhook 配置已更改，请刷新后重试。");
            var ciphertext = request.Secret == null ? previous.SecretCiphertext : Encrypt(request.Secret, WebhookKey);
            var settings = new StoredWebhook(Version, request.Enabled, uri?.AbsoluteUri, ciphertext, roots,
                addresses.Select(address => address.ToString()).ToArray());
            var testOptions = CreateWebhookOptions(settings, secret);
            _db.SetSetting(WebhookKey, JsonSerializer.Serialize(settings, JsonOptions));
            _webhook = settings;
            _webhookValid = valid;
            _webhookTest = testOptions;
            Invalidate(ref _webhookChanged);
        }
    }

    private void StoreMail(StoredMail settings, AuditMailOptions? testOptions, bool valid)
    {
        _db.SetSetting(MailKey, JsonSerializer.Serialize(settings, JsonOptions));
        _webMail = settings;
        _mailValid = valid;
        _mailTest = testOptions;
        Invalidate(ref _mailChanged);
    }

    private static void Invalidate(ref CancellationTokenSource current)
    {
        var previous = current;
        current = new CancellationTokenSource();
        // Cancellation is visible immediately; callbacks run outside the configuration lock.
        _ = previous.CancelAsync();
    }

    private static AuditMailOptions? CreateMailOptions(StoredMail settings, string? password)
    {
        var routes = ValidateRules(settings.Routes, route => route.Fingerprint, route => route.Remark)
            .ToDictionary(route => route.Fingerprint, route => route.Recipient, StringComparer.Ordinal);
        if (routes.Values.Any(recipient => recipient != null && !AuditMailOptions.IsMailbox(recipient)))
            throw new FormatException("备用收件地址须为有效邮箱，也可以留空。");
        if (settings.Host != null && Uri.CheckHostName(settings.Host) == UriHostNameType.Unknown)
            throw new FormatException("SMTP 主机名无效。");
        if (settings.Port is < 1 or > 65535)
            throw new FormatException("SMTP 端口须在 1 到 65535 之间。");
        if (settings.From != null && !AuditMailOptions.IsMailbox(settings.From))
            throw new FormatException("发件地址须为有效的邮箱。");
        if (settings.Server != null && (settings.Server.Length > 80 || settings.Server.Any(char.IsControl)))
            throw new FormatException("服务器标识最多 80 个字符，且不能含控制字符。");
        if (settings.Enabled && !settings.AutoNotifyCertificateContacts && routes.Count == 0)
            throw new FormatException("按根通知需要至少一条收件规则，也可以确认扩大通知范围。");
        var user = EmptyToNull(settings.User);
        var from = settings.From ?? (AuditMailOptions.IsMailbox(user) ? user : null);
        if (settings.Enabled && from == null)
            throw new FormatException("请填写发件地址，或使用完整邮箱地址作为 SMTP 登录账号。");
        if (settings.Enabled && (user == null) != (password == null))
            throw new FormatException("SMTP 登录账号与密码或授权码需要一起填写。");
        if (settings.Host == null || from == null || (user == null) != (password == null))
            return null;

        var encryption = MailEncryption(settings.Encryption, settings.StartTls, user) switch
        {
            "none" => SecureSocketOptions.None,
            "tls" => SecureSocketOptions.SslOnConnect,
            "auto" when settings.Port is 465 or 994 => SecureSocketOptions.SslOnConnect,
            _ => SecureSocketOptions.StartTls,
        };
        return new AuditMailOptions
        {
            Host = settings.Host, Port = settings.Port, Encryption = encryption, User = user, Password = password,
            From = from, Server = settings.Server ?? "FAS", Routes = routes, PreferCertificateContact = true,
            AutoNotifyCertificateContacts = settings.AutoNotifyCertificateContacts,
        };
    }

    private static string MailEncryption(string? encryption, bool previousStartTls, string? user)
    {
        var mode = encryption ?? (previousStartTls ? "auto" : "none");
        if (mode is not ("auto" or "tls" or "starttls" or "none"))
            throw new FormatException("SMTP 加密方式无效。");
        return mode == "none" && user != null ? "auto" : mode;
    }

    private static AuditWebhookOptions? CreateWebhookOptions(StoredWebhook settings, string? secret)
    {
        var roots = ValidateRules(settings.Roots, root => root.Fingerprint, root => root.Remark)
            .Select(root => root.Fingerprint).ToHashSet(StringComparer.Ordinal);
        ValidateWebhookSecret(secret);
        if (settings.Enabled && roots.Count == 0)
            throw new FormatException("启用 Webhook 时至少需要一条信任根规则。");
        return settings.Url == null || secret == null ? null :
            new(ParseWebhookUrl(settings.Url), secret, roots, ParseAddresses(settings.PrivateAddresses));
    }

    private static Uri ParseWebhookUrl(string value)
    {
        if (value.Length > 2048 || value.Any(char.IsControl) || value.Contains('\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) ||
            value.Contains('#'))
            throw new FormatException("Webhook 地址须为无内嵌账号、密码或片段的 HTTPS URL。");
        return uri;
    }

    private static void ValidateWebhookSecret(string? secret)
    {
        if (secret != null && (Encoding.UTF8.GetByteCount(secret) is < 32 or > 1024 || secret.Any(char.IsControl)))
            throw new FormatException("Webhook 签名密钥须为 32 至 1024 个 UTF-8 字节，且不能含控制字符。");
    }

    private static T[] ValidateRules<T>(T[]? rules, Func<T, string?> fingerprint, Func<T, string?> remark)
        where T : class
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules ?? [])
        {
            if (rule == null || fingerprint(rule) is not { } root ||
                !AuditMailOptions.IsFingerprint(root) || !seen.Add(root))
                throw new FormatException("信任根指纹须为完整的 SHA-256 base64url 指纹，且不能重复。");
            if (remark(rule) is { } note && (note.Length > 120 || note.Any(char.IsControl)))
                throw new FormatException("备注最多 120 个字符，且不能含控制字符。");
        }
        return rules?.ToArray() ?? [];
    }

    private static HashSet<IPAddress> ParseAddresses(string[]? values) =>
        values?.Select(IPAddress.Parse).ToHashSet() ?? [];

    private static AuditMailRoute[] MailRoutes(AuditMailOptions? options) =>
        options?.Routes.Select(route => new AuditMailRoute(route.Key, route.Value, null)).ToArray() ?? [];

    private string? Encrypt(string? value, string purpose) =>
        string.IsNullOrEmpty(value) ? null : _secrets.Protect(value, purpose);

    private string? Decrypt(string? ciphertext, string purpose) =>
        ciphertext == null ? null : _secrets.Unprotect(ciphertext, purpose);

    private static string? Clean(string? value) => EmptyToNull(value?.Trim());

    private static string? EmptyToNull(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static T Deserialize<T>(string json) where T : class =>
        JsonSerializer.Deserialize<T>(json, JsonOptions) ?? throw new FormatException();

    private static bool IsStoredSettingsError(Exception error) =>
        error is FormatException or JsonException or CryptographicException or IOException or UnauthorizedAccessException;

    private sealed record StoredMail(int Version, bool Enabled, string? Host, int Port, bool StartTls, string? User,
        string? PasswordCiphertext, string? From, string? Server, AuditMailRoute[] Routes,
        bool AutoNotifyCertificateContacts = false, string? Encryption = null);

    private sealed record StoredWebhook(int Version, bool Enabled, string? Url, string? SecretCiphertext, AuditWebhookRoot[] Roots,
        string[] PrivateAddresses);
}
