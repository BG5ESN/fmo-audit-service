using System.Security.Cryptography;
using Xunit;

namespace EmqxMonitor.Tests;

public class AuditMailTests
{
    private const string Root = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Leaf = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBA";
    private const string Raw = "FMO/RAW";
    private static readonly DateTime Now = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Dictionary<string, string> Settings() => new()
    {
        ["FAS_AUDIT_MAIL_ROUTES"] = $$"""{"{{Root}}":"audit@example.invalid"}""",
        ["FAS_AUDIT_MAIL_SMTP_HOST"] = "mail.example.invalid",
        ["FAS_AUDIT_MAIL_FROM"] = "fas@example.invalid",
        ["FAS_AUDIT_MAIL_SERVER"] = "test-node",
    };

    private static AuditMailOptions? Parse(Dictionary<string, string> settings)
        => AuditMailOptions.Parse(key => settings.GetValueOrDefault(key));

    private static AuditMailService Mailer(Dictionary<string, string>? settings = null)
        => new(Parse(settings ?? Settings()), Microsoft.Extensions.Logging.Abstractions.NullLogger<AuditMailService>.Instance);

    private static FmoRawParser.Result Packet(string callsign = "BG5AAA", uint uid = 42, bool crcOk = true)
        => new() { Ok = true, CrcOk = crcOk, Callsign = callsign, Uid = uid };

    [Theory]
    [InlineData("FMO/RAW/custom")]
    [InlineData("custom")]
    public void Nonstandard_topics_do_not_queue_mail(string topic)
    {
        using var mailer = Mailer();
        Assert.False(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, Leaf, Now, topic));
    }

    [Fact]
    public void Mail_is_off_without_an_explicit_route()
    {
        Assert.Null(Parse(new()));
        using var mailer = Mailer(new());
        Assert.False(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, Leaf, Now, Raw));
    }

    [Fact]
    public void Smtp_defaults_to_starttls()
    {
        var options = Assert.IsType<AuditMailOptions>(Parse(Settings()));
        Assert.True(options.StartTls);
        Assert.Equal(587, options.Port);
    }

    [Fact]
    public void Null_route_enables_ca_contact_without_a_fixed_recipient()
    {
        var settings = Settings();
        settings["FAS_AUDIT_MAIL_ROUTES"] = $$"""{"{{Root}}":null}""";
        Assert.NotNull(Parse(settings));
        using var mailer = Mailer(settings);
        Assert.False(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, Leaf, Now, Raw));
        Assert.False(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, Leaf, Now, Raw, "not-an-address"));
        Assert.False(mailer.TryQueue(Packet(), "BG5BBB", "42", Leaf, Leaf, Now, Raw, "ca@example.invalid"));
        Assert.True(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, Leaf, Now, Raw, "ca@example.invalid"));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"not-an-address\"")]
    [InlineData("true")]
    public void Invalid_explicit_recipients_do_not_enable_contact_fallback(string value)
    {
        var settings = Settings();
        settings["FAS_AUDIT_MAIL_ROUTES"] = $$"""{"{{Root}}":{{value}}}""";
        Assert.Throws<FormatException>(() => Parse(settings));
    }

    [Fact]
    public void Plaintext_relay_rejects_credentials()
    {
        var settings = Settings();
        settings["FAS_AUDIT_MAIL_SMTP_STARTTLS"] = "0";
        settings["FAS_AUDIT_MAIL_SMTP_USER"] = "test";
        settings["FAS_AUDIT_MAIL_SMTP_PASSWORD"] = "not-for-logs";
        var error = Assert.Throws<FormatException>(() => Parse(settings));
        Assert.DoesNotContain("not-for-logs", error.Message);
    }

    [Fact]
    public void A_noncanonical_root_is_rejected_at_startup()
    {
        var settings = Settings();
        settings["FAS_AUDIT_MAIL_ROUTES"] = $$"""{"{{Root[..^1]}}B":"audit@example.invalid"}""";
        Assert.Throws<FormatException>(() => Parse(settings));
    }

    [Theory]
    [InlineData("""{"\uD800":"audit@example.invalid"}""")]
    [InlineData("""{"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA":"\uD800"}""")]
    public void Invalid_unicode_routes_yield_a_sanitized_configuration_error(string value)
    {
        var settings = Settings();
        settings["FAS_AUDIT_MAIL_ROUTES"] = value;
        var error = Assert.Throws<FormatException>(() => Parse(settings));
        Assert.Equal("Invalid or missing FAS_AUDIT_MAIL_ROUTES.", error.Message);
    }

    [Fact]
    public void Report_only_mismatches_with_complete_authentication_metadata_for_a_routed_root()
    {
        using var mailer = Mailer();
        Assert.False(mailer.TryQueue(Packet(), "bg5aaa", "42", Root, Leaf, Now, Raw));
        Assert.False(mailer.TryQueue(Packet(), null, "42", Root, Leaf, Now, Raw));
        Assert.False(mailer.TryQueue(Packet(), "BG5BBB", null, Root, Leaf, Now, Raw));
        Assert.False(mailer.TryQueue(Packet(), "BG5BBB", "42", Leaf, Leaf, Now, Raw));
        Assert.False(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, null, Now, Raw));
        Assert.False(mailer.TryQueue(Packet(crcOk: false), "BG5BBB", "42", Root, Leaf, Now, Raw));
        Assert.True(mailer.TryQueue(Packet(), "BG5AAA", "43", Root, Leaf, Now, Raw));
    }

    [Fact]
    public void Repeated_packets_from_the_same_cert_do_not_repeat_mail_in_the_window()
    {
        using var mailer = Mailer();
        Assert.True(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, Leaf, Now, Raw));
        Assert.False(mailer.TryQueue(Packet("BG5CCC"), "BG5BBB", "42", Root, Leaf, Now.AddMinutes(1), Raw));
        Assert.True(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, Leaf, Now.AddMinutes(10), Raw));
    }

    [Fact]
    public void Mail_rate_is_bounded_even_across_distinct_certs()
    {
        using var mailer = Mailer();
        for (var i = 0; i < 20; i++)
        {
            var leaf = System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(BitConverter.GetBytes(i)));
            Assert.True(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, leaf, Now, Raw));
        }
        Assert.False(mailer.TryQueue(Packet(), "BG5BBB", "42", Root, Leaf, Now, Raw));
    }
}
