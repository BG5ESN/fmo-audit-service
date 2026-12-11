using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using MailKit.Security;

namespace EmqxMonitor;

public sealed class AuditMailOptions
{
    private const string Prefix = "FAS_AUDIT_MAIL_";

    internal AuditMailOptions() { }

    internal string Host { get; init; } = "";
    public int Port { get; init; }
    public bool StartTls => Encryption == SecureSocketOptions.StartTls;
    internal SecureSocketOptions Encryption { get; init; }
    internal string? User { get; init; }
    internal string? Password { get; init; }
    internal string From { get; init; } = "";
    internal string Server { get; init; } = "";
    internal IReadOnlyDictionary<string, string?> Routes { get; init; } = new Dictionary<string, string?>();

    internal bool PreferCertificateContact { get; init; }
    internal bool AutoNotifyCertificateContacts { get; init; }

    public static AuditMailOptions? Parse(Func<string, string?> get)
    {
        var routeJson = get(Prefix + "ROUTES");
        if (string.IsNullOrWhiteSpace(routeJson)) return null;

        var routes = ParseRoutes(routeJson);
        if (routes.Count == 0) return null;

        var host = get(Prefix + "SMTP_HOST")?.Trim();
        if (string.IsNullOrEmpty(host) || Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw Invalid("SMTP_HOST");

        var port = 587;
        var portText = get(Prefix + "SMTP_PORT");
        if (!string.IsNullOrEmpty(portText) &&
            (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
            throw Invalid("SMTP_PORT");

        var startTls = get(Prefix + "SMTP_STARTTLS") switch
        {
            null or "" or "1" => true,
            "0" => false,
            _ => throw Invalid("SMTP_STARTTLS"),
        };
        var user = get(Prefix + "SMTP_USER");
        var password = get(Prefix + "SMTP_PASSWORD");
        if (string.IsNullOrEmpty(user) != string.IsNullOrEmpty(password) ||
            (!startTls && !string.IsNullOrEmpty(user)))
            throw new FormatException("SMTP credentials require both user and password, and STARTTLS.");

        var from = get(Prefix + "FROM")?.Trim();
        if (!IsMailbox(from)) throw Invalid("FROM");
        var server = get(Prefix + "SERVER")?.Trim();
        if (string.IsNullOrEmpty(server) || server.Length > 80 || server.Any(char.IsControl))
            throw Invalid("SERVER");

        return new AuditMailOptions
        {
            Host = host, Port = port, User = user, Password = password, From = from!, Server = server, Routes = routes,
            Encryption = startTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None,
        };
    }

    internal string? ResolveRecipient(string rootFingerprint, string? certificateContact)
    {
        if (!Routes.TryGetValue(rootFingerprint, out var configuredAddress) && !AutoNotifyCertificateContacts)
            return null;

        if ((PreferCertificateContact || configuredAddress == null) && IsMailbox(certificateContact))
            return certificateContact;

        return configuredAddress;
    }

    private static Dictionary<string, string?> ParseRoutes(string json)
    {
        var routes = new Dictionary<string, string?>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid("ROUTES");
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
                    throw Invalid("ROUTES");
                var mailbox = property.Value.GetString();
                if (!IsFingerprint(property.Name) || (mailbox != null && !IsMailbox(mailbox)) ||
                    !routes.TryAdd(property.Name, mailbox))
                    throw Invalid("ROUTES");
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw Invalid("ROUTES");
        }
        return routes;
    }

    internal static bool IsMailbox([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl) &&
        MailAddress.TryCreate(value, out var address) && address.Address == value;

    // 32-byte SHA-256, unpadded base64url; the last sextet must have two zero bits.
    internal static bool IsFingerprint(string? value) =>
        value is { Length: 43 } && "AEIMQUYcgkosw048".Contains(value[^1]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static FormatException Invalid(string setting) => new($"Invalid or missing {Prefix}{setting}.");
}
