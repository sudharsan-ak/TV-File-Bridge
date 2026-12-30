using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PcCompanion;

/// <summary>
/// Searches this PC's network for a paired phone, one /24 block at a time.
/// Networks wider than /24 (apartment and campus Wi-Fi is often /16) spread
/// addresses across many blocks, so the likeliest are tried first. Same order
/// as the phone's SubnetScanOrder.
/// </summary>
public static class PhoneFinder
{
    /// <summary>Blocks swept before an ordinary send, a few seconds at most so an offline phone doesn't stall it for a minute.</summary>
    public const int QuickBlocks = 16;

    private const int BlocksAtOnce = 2;
    private const int ProbeTimeoutMs = 400;

    /// <summary>The first address listening on <paramref name="port"/> that <paramref name="isThePhone"/> accepts, or null.</summary>
    public static async Task<string?> FindAsync(string lastHost, int port, Func<string, Task<bool>> isThePhone, int maxBlocks, CancellationToken cancellationToken)
    {
        foreach (var group in Blocks(lastHost).Take(maxBlocks).Chunk(BlocksAtOnce))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var probes = group
                .SelectMany(block => Enumerable.Range(1, 254).Select(n => $"{block}.{n}"))
                .Select(async host => await IsPortOpenAsync(host, port, cancellationToken) ? host : null);

            foreach (var host in (await Task.WhenAll(probes)).OfType<string>())
            {
                if (await isThePhone(host)) return host;
            }
        }
        return null;
    }

    private static async Task<bool> IsPortOpenAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeoutMs);
        try
        {
            await client.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>"a.b.c" prefixes of every network this PC has a gateway on (virtual and VPN adapters usually have none), never wider than a /16.</summary>
    private static List<string> Blocks(string lastHost)
    {
        var ordered = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            var properties = nic.GetIPProperties();
            if (!properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any))) continue;

            foreach (var address in properties.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                var own = address.Address.GetAddressBytes();
                var span = 1 << (24 - Math.Clamp(address.PrefixLength, 16, 24));
                var first = own[2] - own[2] % span;
                ordered.AddRange(Enumerable.Range(first, span)
                    .OrderBy(third => Math.Abs(third - own[2]))
                    .Select(third => $"{own[0]}.{own[1]}.{third}"));
            }
        }

        var lastBlock = lastHost[..Math.Max(lastHost.LastIndexOf('.'), 0)];
        if (ordered.Contains(lastBlock)) ordered.Insert(0, lastBlock);
        return ordered.Distinct().ToList();
    }
}
