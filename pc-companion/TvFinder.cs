using System.Linq;
using System.Net;
using System.Runtime.InteropServices;

namespace PcCompanion;

/// <summary>
/// Finds a saved TV whose IP changed by its MAC address. The MAC is read with
/// ARP, so no connection is made to any other TV and none of them prompts.
/// </summary>
public static class TvFinder
{
    [DllImport("iphlpapi.dll")]
    private static extern int SendARP(uint destination, uint source, byte[] mac, ref int length);

    public static Task<bool> HasMacAsync(string host, string mac) => Task.Run(() =>
    {
        if (!IPAddress.TryParse(host, out var address) || address.GetAddressBytes() is not { Length: 4 } bytes) return false;

        var found = new byte[6];
        var length = found.Length;
        if (SendARP(BitConverter.ToUInt32(bytes, 0), 0, found, ref length) != 0 || length != 6) return false;

        return string.Join(":", found.Select(b => b.ToString("x2"))).Equals(mac, StringComparison.OrdinalIgnoreCase);
    });

    public static Task<string?> FindAsync(string lastHost, int port, string mac, int maxBlocks, CancellationToken cancellationToken = default) =>
        PhoneFinder.FindAsync(lastHost, port, host => HasMacAsync(host, mac), maxBlocks, cancellationToken);
}
