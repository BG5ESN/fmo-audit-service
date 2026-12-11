using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EmqxMonitor;

internal static class AuditWebhookDelivery
{
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];

    internal static async Task<AuditDeliveryResult> RetryAsync(
        Func<CancellationToken, Task<string>> send,
        Func<TimeSpan, CancellationToken, Task> wait,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var attempt = 1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await send(cancellationToken);
            if (status is "sent" or "destination_blocked" || attempt > RetryDelays.Length)
                return new AuditDeliveryResult(time.GetUtcNow(), status, attempt);
            await wait(RetryDelays[attempt - 1], cancellationToken);
            attempt++;
        }
    }

    internal static HttpRequestMessage CreateRequest(
        Uri url, string secret, AuditNotificationEvent report, DateTimeOffset sentAt, bool test)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            event_type = test ? "test" : "identity_mismatch",
            event_id = report.EventId,
            observed_at = report.When.ToUniversalTime(),
            authenticated = new { callsign = report.Callsign, uid = report.Uid },
            claimed = new { callsign = report.PacketCallsign, uid = report.PacketUid },
            root_fingerprint = test ? null : report.RootFingerprint,
            user_fingerprint = test ? null : report.UserFingerprint,
        });
        var timestamp = sentAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        mac.AppendData(Encoding.ASCII.GetBytes(timestamp + "."));
        mac.AppendData(body);

        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("X-FAS-Timestamp", timestamp);
        request.Headers.Add("X-FAS-Signature", "v1=" + Convert.ToHexStringLower(mac.GetHashAndReset()));
        return request;
    }

    internal static async Task<string> SendAsync(AuditWebhookOptions options, AuditNotificationEvent report,
        TimeProvider time, bool test, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new HttpClient(AuditWebhookDestination.CreateHandler(options)) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = CreateRequest(options.Url, options.Secret, report, time.GetUtcNow(), test);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode ? "sent" : $"http_{(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "timeout";
        }
        catch (HttpRequestException ex) when (ex.InnerException is FormatException)
        {
            return "destination_blocked";
        }
        catch (HttpRequestException)
        {
            return "failed";
        }
    }
}
