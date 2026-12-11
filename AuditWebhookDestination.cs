using System.Net;
using System.Net.Sockets;

namespace EmqxMonitor;

/// <summary>Resolve and connect to the checked addresses without a second DNS lookup.</summary>
internal static class AuditWebhookDestination
{
    internal static async Task<IReadOnlySet<IPAddress>> ApproveAsync(Uri url, CancellationToken cancellationToken)
    {
        if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(url.Host) ||
            url.Port is < 1 or > 65535 || url.UserInfo.Length != 0 || url.Fragment.Length != 0)
            throw new FormatException("Webhook 需要有效的 HTTPS 地址，且 URL 中不能包含账号、密码或片段。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var addresses = await ResolveAsync(url.IdnHost, timeout.Token);
            return ValidateAddresses(addresses, approvedPrivateAddresses: null).Where(IsPrivate).ToHashSet();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FormatException("Webhook 目标地址解析超时。");
        }
        catch (SocketException)
        {
            throw new FormatException("Webhook 目标地址无法解析。");
        }
    }

    internal static IPAddress[] ValidateAddresses(
        IEnumerable<IPAddress> addresses, IReadOnlySet<IPAddress>? approvedPrivateAddresses)
    {
        var normalized = addresses.Select(Normalize).Distinct().ToArray();
        if (normalized.Length == 0 || normalized.Any(IsBlocked))
            throw new FormatException("Webhook 目标解析到受保护的地址。");
        if (approvedPrivateAddresses != null &&
            normalized.Any(address => IsPrivate(address) && !approvedPrivateAddresses.Contains(address)))
            throw new FormatException("Webhook 目标解析到未经确认的新内网地址，请重新保存并确认。");
        return normalized;
    }

    internal static SocketsHttpHandler CreateHandler(AuditWebhookOptions options) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectCallback = (context, cancellationToken) => ConnectAsync(options, context.DnsEndPoint, cancellationToken),
    };

    private static async ValueTask<Stream> ConnectAsync(
        AuditWebhookOptions options, DnsEndPoint endpoint, CancellationToken cancellationToken)
    {
        if (!string.Equals(endpoint.Host.Trim('[', ']'), options.Url.IdnHost.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) ||
            endpoint.Port != options.Url.Port)
            throw new FormatException("Webhook 连接目标与保存地址不一致。");
        var addresses = ValidateAddresses(
            await ResolveAsync(endpoint.Host, cancellationToken), options.ApprovedPrivateAddresses);
        SocketException? failure = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                failure = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw failure ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        => IPAddress.TryParse(host.Trim('[', ']'), out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);

    private static IPAddress Normalize(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsBlocked(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6None) ||
            address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal)
            return true;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] is 0 or >= 224 ||
                (bytes[0] == 169 && bytes[1] == 254) ||
                address.Equals(IPAddress.Parse("100.100.100.200")) ||
                address.Equals(IPAddress.Parse("168.63.129.16"));
        }

        // Transition addresses can obscure an embedded IPv4 destination.
        return address.ScopeId != 0 ||
            bytes.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0 ||
            (bytes[0] == 0x64 && bytes[1] == 0 && bytes[2] == 0xff && bytes[3] == 0x9b) ||
            (bytes[0] == 0x20 && (bytes[1] == 0x02 || (bytes[1] == 0x01 && bytes[2] == 0 && bytes[3] == 0))) ||
            address.Equals(IPAddress.Parse("fd00:ec2::254"));
    }

    private static bool IsPrivate(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? (bytes[0] & 0xfe) == 0xfc
            : bytes[0] == 10 ||
              (bytes[0] == 172 && bytes[1] is >= 16 and < 32) ||
              (bytes[0] == 192 && bytes[1] == 168) ||
              (bytes[0] == 100 && bytes[1] is >= 64 and < 128);
    }
}
