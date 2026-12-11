using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace EmqxMonitor.Tests;

public class AuditWebhookDeliveryTests
{
    private const string Root = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string User = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBA";
    private static readonly DateTimeOffset When = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Webhook_stops_after_four_failures_with_the_agreed_intervals()
    {
        var delays = new List<TimeSpan>();
        var attempts = 0;
        var result = await AuditWebhookDelivery.RetryAsync(
            _ => { attempts++; return Task.FromResult("http_503"); },
            (delay, _) => { delays.Add(delay); return Task.CompletedTask; },
            TimeProvider.System, CancellationToken.None);

        Assert.Equal(new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60) }, delays);
        Assert.Equal(4, attempts);
        Assert.Equal(4, result.Attempts);
        Assert.Equal("http_503", result.Status);
    }

    [Fact]
    public async Task Webhook_stops_retrying_at_first_success()
    {
        var delays = new List<TimeSpan>();
        var attempts = 0;
        var result = await AuditWebhookDelivery.RetryAsync(
            _ => Task.FromResult(++attempts == 2 ? "sent" : "timeout"),
            (delay, _) => { delays.Add(delay); return Task.CompletedTask; },
            TimeProvider.System, CancellationToken.None);

        Assert.Equal(new[] { TimeSpan.FromSeconds(10) }, delays);
        Assert.Equal("sent", result.Status);
        Assert.Equal(2, result.Attempts);
    }

    [Fact]
    public async Task Revoking_configuration_prevents_the_next_attempt()
    {
        using var cancelled = new CancellationTokenSource();
        var attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AuditWebhookDelivery.RetryAsync(
            _ => { attempts++; return Task.FromResult("http_503"); },
            (_, _) => { cancelled.Cancel(); return Task.CompletedTask; },
            TimeProvider.System, cancelled.Token));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Webhook_signs_the_exact_body_and_retains_the_same_event_id()
    {
        const string secret = "local-test-shared-secret-never-in-body";
        var uri = new Uri("https://audit.example.invalid:8443/collect");
        var report = new AuditNotificationEvent("4bf806fe-a417-4300-a561-b95950bb7a10",
            When, "BG5AAA", 42, "BG5BBB", 43, Root, User);
        using var first = AuditWebhookDelivery.CreateRequest(uri, secret, report, When, test: false);
        using var retry = AuditWebhookDelivery.CreateRequest(uri, secret, report, When.AddSeconds(10), test: false);
        var body = await first.Content!.ReadAsStringAsync();
        Assert.Equal(body, await retry.Content!.ReadAsStringAsync());
        var firstTimestamp = Assert.Single(first.Headers.GetValues("X-FAS-Timestamp"));
        var retryTimestamp = Assert.Single(retry.Headers.GetValues("X-FAS-Timestamp"));
        Assert.Equal("1796774400", firstTimestamp);
        Assert.Equal("1796774410", retryTimestamp);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(firstTimestamp + "." + body));
        Assert.Equal("v1=" + Convert.ToHexStringLower(expected), Assert.Single(first.Headers.GetValues("X-FAS-Signature")));
        Assert.NotEqual(Assert.Single(first.Headers.GetValues("X-FAS-Signature")),
            Assert.Single(retry.Headers.GetValues("X-FAS-Signature")));

        using var json = JsonDocument.Parse(body);
        Assert.Equal(report.EventId, json.RootElement.GetProperty("event_id").GetString());
        Assert.Equal(Root, json.RootElement.GetProperty("root_fingerprint").GetString());
        Assert.Equal(User, json.RootElement.GetProperty("user_fingerprint").GetString());
        Assert.Equal(
            new[] { "authenticated", "claimed", "event_id", "event_type", "observed_at", "root_fingerprint", "user_fingerprint", "version" },
            json.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(secret, body);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("fd00:ec2::254")]
    [InlineData("::1")]
    public void Protected_addresses_remain_blocked_even_when_in_the_approved_set(string address)
    {
        var ip = IPAddress.Parse(address);
        Assert.Throws<FormatException>(() => AuditWebhookDestination.ValidateAddresses([ip], new HashSet<IPAddress> { ip }));
    }

    [Fact]
    public void Rebinding_to_an_unapproved_private_address_fails_closed()
    {
        var configured = IPAddress.Parse("192.168.42.20");
        var changed = IPAddress.Parse("192.168.42.21");
        var approved = new HashSet<IPAddress> { configured };

        Assert.Equal(configured, Assert.Single(AuditWebhookDestination.ValidateAddresses([configured], approved)));
        Assert.Throws<FormatException>(() => AuditWebhookDestination.ValidateAddresses([configured, changed], approved));
    }

    [Theory]
    [InlineData("http://example.invalid")]
    [InlineData("https://user:pass@example.invalid")]
    [InlineData("https://example.invalid/path#fragment")]
    public async Task Webhook_rejects_invalid_target_syntax_before_lookup(string url)
    {
        await Assert.ThrowsAsync<FormatException>(() =>
            AuditWebhookDestination.ApproveAsync(new Uri(url), CancellationToken.None));
    }

    [Theory]
    [InlineData("FMO/RAW", true, "BG5ZZZ", "79", Root, User, true)]
    [InlineData("FMO/RAW", false, "BG5ZZZ", "79", Root, User, false)]
    [InlineData("FMO/RAW/other", true, "BG5ZZZ", "79", Root, User, false)]
    [InlineData("FMO/RAW", true, "bg5aaa", "42", Root, User, false)]
    [InlineData("FMO/RAW", true, "BG5ZZZ", null, Root, User, false)]
    [InlineData("FMO/RAW", true, "BG5ZZZ", "79", "short", User, false)]
    [InlineData("FMO/RAW", true, "BG5ZZZ", "79", Root, null, false)]
    public void Both_channels_use_the_same_validated_event(
        string topic, bool crc, string callsign, string? uid, string root, string? user, bool accepted)
    {
        var packet = new FmoRawParser.Result { Ok = true, CrcOk = crc, Callsign = "BG5AAA", Uid = 42 };
        var report = AuditNotificationEvent.Create(Guid.NewGuid().ToString("D"), packet, callsign, uid, root, user, When, topic);
        Assert.Equal(accepted, report is not null);
    }
}
