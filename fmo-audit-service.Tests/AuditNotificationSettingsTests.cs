using Xunit;

namespace EmqxMonitor.Tests;

public sealed class AuditNotificationSettingsTests : IDisposable
{
    private const string Root = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string OtherRoot = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBA";
    private const string Password = "smtp-password-kept-out-of-sqlite";
    private readonly string _directory = Directory.CreateTempSubdirectory("fas-notification-test-").FullName;
    private string DbPath => Path.Combine(_directory, "fas.db");

    [Fact]
    public void Legacy_configuration_is_active_until_explicit_import()
    {
        var settings = Open(Legacy());
        var original = settings.Mail;
        Assert.Equal("environment", settings.MailStatus.Source);
        Assert.Equal("audit@example.invalid", original.Value?.ResolveRecipient(Root, "ca@example.invalid"));
        Assert.True(settings.MailStatus.HasLegacy);

        settings.ImportMail();

        Assert.True(original.Changed.IsCancellationRequested);
        Assert.Equal("web", settings.MailStatus.Source);
        Assert.False(settings.MailStatus.AutoNotifyCertificateContacts);
        Assert.Null(settings.Mail.Value?.ResolveRecipient(OtherRoot, "ca@example.invalid"));
        Assert.Equal("ca@example.invalid", settings.Mail.Value?.ResolveRecipient(Root, "ca@example.invalid"));
        var restarted = Assert.IsType<AuditMailOptions>(Open(new()).Mail.Value);
        Assert.Equal("ca@example.invalid", restarted.ResolveRecipient(Root, "ca@example.invalid"));
        Assert.Equal("audit@example.invalid", restarted.ResolveRecipient(Root, null));
    }

    [Theory]
    [InlineData("ca@example.invalid", "backup@example.invalid", "ca@example.invalid")]
    [InlineData(null, "backup@example.invalid", "backup@example.invalid")]
    [InlineData("not-an-email", "backup@example.invalid", "backup@example.invalid")]
    [InlineData("ca@example.invalid", "  ", "ca@example.invalid")]
    [InlineData(null, "", null)]
    [InlineData(null, null, null)]
    public void Web_mail_uses_certificate_contact_then_optional_backup(
        string? certificateContact, string? backup, string? expected)
    {
        var settings = Open(new());
        settings.SaveMail(Settings(enabled: true) with { User = null, Routes = [new(Root, backup, null)] });

        var options = Assert.IsType<AuditMailOptions>(Open(new()).Mail.Value);
        Assert.Equal(expected, options.ResolveRecipient(Root, certificateContact));
        Assert.Null(options.ResolveRecipient(OtherRoot, null));
    }

    [Theory]
    [InlineData(465, "SslOnConnect")]
    [InlineData(994, "SslOnConnect")]
    [InlineData(587, "StartTls")]
    public void Web_smtp_infers_the_sender_and_requires_port_appropriate_encryption(int port, string security)
    {
        var settings = Open(new());
        settings.SaveMail(Settings(enabled: true) with
        {
            Port = port, From = null, Server = null, User = "sender@example.invalid", Password = Password,
            StartTls = false, Encryption = "none", Routes = [],
        });

        var restarted = Open(new());
        var mail = Assert.IsType<AuditMailOptions>(restarted.Mail.Value);
        Assert.Equal("sender@example.invalid", mail.From);
        Assert.Equal("FAS", mail.Server);
        Assert.Equal(security, mail.Encryption.ToString());
        Assert.Equal("auto", restarted.MailStatus.Encryption);
        Assert.Null(restarted.MailStatus.From);
    }

    [Fact]
    public void Saved_web_smtp_port_465_uses_implicit_tls_after_upgrade()
    {
        var db = new Database(DbPath);
        db.SetSetting("audit_notifications_mail", """
            {
                "version":1, "enabled":true, "host":"smtp.example.invalid", "port":465, "startTls":true,
                "from":"fas@example.invalid", "server":"original", "autoNotifyCertificateContacts":true, "routes":[]
            }
            """);

        var restored = Open(new());
        var mail = Assert.IsType<AuditMailOptions>(restored.Mail.Value);
        Assert.Equal("SslOnConnect", mail.Encryption.ToString());
        Assert.Equal("fas@example.invalid", mail.From);
    }

    [Fact]
    public void Unauthenticated_relay_needs_a_sender_and_preserves_explicit_plaintext()
    {
        var settings = Open(new());
        var relay = Settings(enabled: true) with { User = null, Password = null, Encryption = "none", Routes = [] };
        Assert.Throws<FormatException>(() => settings.SaveMail(relay with { From = null }));
        settings.SaveMail(relay);

        var restarted = Open(new());
        Assert.Equal("none", restarted.MailStatus.Encryption);
        Assert.Equal("None", restarted.Mail.Value?.Encryption.ToString());
    }

    [Fact]
    public void New_web_mail_can_enable_without_root_rules()
    {
        var settings = Open(new());
        Assert.True(settings.MailStatus.AutoNotifyCertificateContacts);
        Assert.Null(settings.Mail.Value);

        settings.SaveMail(Settings(enabled: true) with { User = null, Routes = [] });

        var restarted = Open(new());
        Assert.True(restarted.MailStatus.AutoNotifyCertificateContacts);
        Assert.Empty(restarted.MailStatus.Routes);
        var options = Assert.IsType<AuditMailOptions>(restarted.Mail.Value);
        Assert.Empty(options.Routes);
        Assert.Equal("ca@example.invalid", options.ResolveRecipient(OtherRoot, "ca@example.invalid"));
        Assert.Null(options.ResolveRecipient(OtherRoot, null));
        Assert.Null(options.ResolveRecipient(OtherRoot, "not-an-address"));
    }

    [Fact]
    public void Existing_web_mail_keeps_its_root_scope_until_an_explicit_expansion()
    {
        var db = new Database(DbPath);
        db.SetSetting("audit_notifications_mail", $$"""
            {
                "version":1, "enabled":true, "host":"smtp.example.invalid", "port":587, "startTls":true,
                "from":"fas@example.invalid", "server":"existing-node",
                "routes":[{"fingerprint":"{{Root}}","recipient":"backup@example.invalid"}]
            }
            """);
        var settings = Open(new());
        Assert.False(settings.MailStatus.AutoNotifyCertificateContacts);
        Assert.Null(settings.Mail.Value?.ResolveRecipient(OtherRoot, "ca@example.invalid"));

        var unchangedScope = Settings(enabled: true) with { User = null };
        settings.SaveMail(unchangedScope);
        Assert.False(Open(new()).MailStatus.AutoNotifyCertificateContacts);
        Assert.Null(settings.Mail.Value?.ResolveRecipient(OtherRoot, "ca@example.invalid"));

        var generation = settings.Mail.Changed;
        settings.SaveMail(unchangedScope with { AutoNotifyCertificateContacts = true, Routes = [] });
        Assert.True(generation.IsCancellationRequested);
        Assert.Equal("ca@example.invalid", Open(new()).Mail.Value?.ResolveRecipient(OtherRoot, "ca@example.invalid"));

        settings.SaveMail(unchangedScope with { Routes = [] });
        Assert.True(Open(new()).MailStatus.AutoNotifyCertificateContacts);
    }

    [Fact]
    public void Legacy_route_count_is_preserved_when_imported_and_restarted()
    {
        var legacy = Legacy();
        var routes = new Dictionary<string, string?>();
        for (var i = 0; i < 257; i++)
        {
            var hash = new byte[32];
            hash[0] = (byte)i;
            hash[1] = (byte)(i >> 8);
            routes.Add(Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_'), null);
        }
        legacy["FAS_AUDIT_MAIL_ROUTES"] = System.Text.Json.JsonSerializer.Serialize(routes);
        var settings = Open(legacy);

        settings.ImportMail();

        Assert.Equal(257, Open(new()).Mail.Value?.Routes.Count);
    }

    [Theory]
    [InlineData("465")]
    [InlineData("994")]
    public void Import_keeps_explicit_starttls_on_any_legacy_port(string port)
    {
        var legacy = Legacy();
        legacy["FAS_AUDIT_MAIL_SMTP_PORT"] = port;
        legacy["FAS_AUDIT_MAIL_SMTP_STARTTLS"] = "1";
        var settings = Open(legacy);

        settings.ImportMail();

        Assert.Equal("starttls", settings.MailStatus.Encryption);
        Assert.True(settings.Mail.Value?.StartTls);
        Assert.True(Open(new()).Mail.Value?.StartTls);
    }

    [Fact]
    public void Empty_legacy_credentials_are_treated_as_absent_after_import_and_restart()
    {
        var legacy = Legacy();
        legacy["FAS_AUDIT_MAIL_SMTP_USER"] = "";
        legacy["FAS_AUDIT_MAIL_SMTP_PASSWORD"] = "";
        var settings = Open(legacy);

        settings.ImportMail();

        var restarted = Open(new());
        Assert.True(restarted.MailStatus.Valid);
        Assert.False(restarted.MailStatus.HasPassword);
        var mail = Assert.IsType<AuditMailOptions>(restarted.Mail.Value);
        Assert.Null(mail.User);
        Assert.Null(mail.Password);
    }

    [Fact]
    public void Web_disabled_setting_cancels_previous_generation_and_survives_restart_with_environment_present()
    {
        var settings = Open(Legacy());
        settings.ImportMail();
        var before = settings.Mail;

        settings.SaveMail(Settings(enabled: false));

        Assert.True(before.Changed.IsCancellationRequested);
        Assert.Null(settings.Mail.Value);
        var restarted = Open(Legacy());
        Assert.False(restarted.MailStatus.Enabled);
        Assert.Equal("web", restarted.MailStatus.Source);
        Assert.Null(restarted.Mail.Value);
        Assert.NotNull(restarted.MailTest.Value);
    }

    [Fact]
    public void Invalid_settings_leave_active_configuration_and_generation_unchanged()
    {
        var settings = Open(Legacy());
        settings.ImportMail();
        var before = settings.Mail;
        var invalid = Settings(enabled: true) with { Routes = [new(Root, "not-an-address", null)] };

        Assert.Throws<FormatException>(() => settings.SaveMail(invalid));

        Assert.False(before.Changed.IsCancellationRequested);
        Assert.Equal("audit@example.invalid", Open(Legacy()).Mail.Value?.Routes[Root]);
    }

    [Fact]
    public void Imported_password_is_encrypted_and_missing_key_keeps_legacy_inactive()
    {
        var legacy = Legacy();
        var settings = Open(legacy);
        settings.ImportMail();
        var serialized = new Database(DbPath).GetSetting("audit_notifications_mail");
        Assert.NotNull(serialized);
        Assert.DoesNotContain(Password, serialized);
        Assert.Equal(Password, Open(new()).Mail.Value?.Password);

        var keyPath = DbPath + ".audit-notifications.key";
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        File.Delete(keyPath);

        var restored = Open(legacy);
        Assert.Equal("web", restored.MailStatus.Source);
        Assert.False(restored.MailStatus.Valid);
        Assert.Null(restored.Mail.Value);
        Assert.False(File.Exists(keyPath));

        restored.SaveMail(Settings(enabled: true) with { User = "sender", Password = "replacement" });
        Assert.Equal("replacement", Open(legacy).Mail.Value?.Password);
    }

    [Fact]
    public void Manual_takeover_does_not_inherit_environment_credentials()
    {
        var settings = Open(Legacy());
        var withoutCredentials = Settings(enabled: true) with { User = null };
        Assert.Throws<AuditNotificationConflictException>(() => settings.SaveMail(withoutCredentials));

        settings.SaveMail(withoutCredentials with { Takeover = true });

        Assert.Equal("web", settings.MailStatus.Source);
        var savedMail = Assert.IsType<AuditMailOptions>(Open(Legacy()).Mail.Value);
        Assert.Null(savedMail.User);
        Assert.Null(savedMail.Password);
    }

    [Fact]
    public async Task Webhook_save_and_disable_do_not_invalidate_mail()
    {
        var settings = Open(Legacy());
        var mail = settings.Mail;
        var before = settings.Webhook;
        var request = new SaveAuditWebhookSettings(true, "https://192.168.15.96/audit?format=json", new string('s', 40),
            [new(Root, "internal CA")]);

        await Assert.ThrowsAsync<AuditPrivateDestinationConfirmationException>(() => settings.SaveWebhookAsync(request, default));
        Assert.False(before.Changed.IsCancellationRequested);
        await settings.SaveWebhookAsync(request with { AllowPrivate = true }, default);
        Assert.True(before.Changed.IsCancellationRequested);
        Assert.Contains(System.Net.IPAddress.Parse("192.168.15.96"), settings.Webhook.Value!.ApprovedPrivateAddresses);
        Assert.Equal("?format=json", settings.Webhook.Value.Url.Query);
        Assert.Equal(Root, Assert.Single(Open(Legacy()).Webhook.Value!.Roots));

        await settings.SaveWebhookAsync(request with { Enabled = false, Secret = null }, default);

        Assert.False(mail.Changed.IsCancellationRequested);
        var restarted = Open(Legacy());
        Assert.Null(restarted.Webhook.Value);
        Assert.NotNull(restarted.WebhookTest.Value);
        Assert.NotNull(restarted.Mail.Value);
    }

    [Fact]
    public void Factory_reset_keeps_previous_web_mail_owned_and_disabled()
    {
        var db = new Database(DbPath);
        var environment = Legacy();
        var settings = new AuditNotificationSettings(db, DbPath, key => environment.GetValueOrDefault(key));
        settings.ImportMail();
        var active = settings.Mail;

        settings.Reset();

        Assert.True(active.Changed.IsCancellationRequested);
        Assert.Equal("web", Open(environment).MailStatus.Source);
        Assert.False(Open(environment).MailStatus.HasPassword);
        Assert.Null(Open(environment).Mail.Value);
    }

    private AuditNotificationSettings Open(Dictionary<string, string> legacy) =>
        new(new Database(DbPath), DbPath, name => legacy.GetValueOrDefault(name));

    private static Dictionary<string, string> Legacy() => new()
    {
        ["FAS_AUDIT_MAIL_ROUTES"] = $$"""{"{{Root}}":"audit@example.invalid"}""",
        ["FAS_AUDIT_MAIL_SMTP_HOST"] = "smtp.example.invalid",
        ["FAS_AUDIT_MAIL_SMTP_USER"] = "sender",
        ["FAS_AUDIT_MAIL_SMTP_PASSWORD"] = Password,
        ["FAS_AUDIT_MAIL_FROM"] = "fas@example.invalid",
        ["FAS_AUDIT_MAIL_SERVER"] = "observer",
    };

    private static SaveAuditMailSettings Settings(bool enabled) => new(enabled, "smtp.example.invalid", 587, true,
        "sender", null, "fas@example.invalid", "observer", [new(Root, "audit@example.invalid", "assigned CA")]);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, true);
    }
}
