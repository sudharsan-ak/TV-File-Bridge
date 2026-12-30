using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;

namespace PcCompanion;

/// <summary>The Devices page's "Details" buttons.</summary>
public partial class MainWindow
{
    private void OnPhoneDetailsClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PairedDevice device) return;

        var saved = new List<DetailRow>
        {
            new("IP address", device.IpAddress, Copyable: true),
            new("Primary", device.IsPrimary ? "Yes" : "No"),
            new("Recognized by", device.PhoneId != null ? "Permanent ID" : "IP address only"),
            new("Paired on", device.PairedAt.ToString("g")),
            new("Last heard from", device.LastSeenAt?.ToString("g") ?? "Never"),
        };

        new DeviceDetailsWindow(device.DeviceName, saved, async () =>
        {
            var reachable = await App.Watcher.PingAsync(device);
            return new[] { new DetailRow("Online now", reachable ? "Yes" : "No, its app isn't reachable") };
        }) { Owner = this }.ShowDialog();
    }

    private void OnTvDetailsClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SavedTv tv) return;

        var connected = App.TvAdbClient.ConnectedHost == tv.Host && App.TvAdbClient.ConnectedPort == tv.Port;
        var saved = new List<DetailRow>
        {
            new("IP address", tv.Host, Copyable: true),
            new("ADB port", tv.Port.ToString()),
            new("Connected", connected ? "Yes" : "No"),
            new("Power control", App.SettingsStore.Settings.SonyAuthCookies.ContainsKey(tv.Host) ? "Paired" : "Not paired"),
        };

        new DeviceDetailsWindow(
            tv.Name,
            saved,
            connected ? () => ReadTvDetailsAsync(tv.Host) : null,
            connected ? null : "Connect to this TV to see its model, Android version, storage and more.")
        { Owner = this }.ShowDialog();
    }

    /// <summary>Asks the connected TV for the rest. A value it won't give up is left out rather than shown blank.</summary>
    private async Task<IReadOnlyList<DetailRow>> ReadTvDetailsAsync(string host)
    {
        async Task<string> Shell(string command)
        {
            var result = await App.TvAdbClient.ShellAsync(command);
            return result.IsSuccess ? result.Value!.Trim() : throw new InvalidOperationException(result.ErrorMessage);
        }

        var rows = new List<DetailRow>();
        void Add(string label, string value, bool copyable = false)
        {
            if (value.Length > 0) rows.Add(new DetailRow(label, value, copyable));
        }

        Add("Manufacturer", await Shell("getprop ro.product.manufacturer"));
        Add("Model", await Shell("getprop ro.product.model"));
        Add("Android version", await Shell("getprop ro.build.version.release"));

        // "Override size" (what the UI renders at) follows "Physical size" when set, the panel's own is the first.
        var size = Regex.Match(await Shell("wm size"), @"(\d+)x(\d+)");
        if (size.Success) Add("Screen resolution", $"{size.Groups[1].Value} × {size.Groups[2].Value}");

        // Last line of df: filesystem, total KB, used KB, free KB, ...
        var disk = (await Shell("df -k /data")).Split('\n')[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (disk.Length > 3 && long.TryParse(disk[1], out var totalKb) && long.TryParse(disk[3], out var freeKb))
        {
            Add("Free storage", $"{freeKb / (1024.0 * 1024.0):0.0} GB of {totalKb / (1024.0 * 1024.0):0.0} GB");
        }

        var uptime = (await Shell("cat /proc/uptime")).Split(' ')[0];
        if (double.TryParse(uptime, CultureInfo.InvariantCulture, out var seconds))
        {
            var span = TimeSpan.FromSeconds(seconds);
            Add("Uptime", span.TotalDays >= 1 ? $"{span.Days}d {span.Hours}h" : $"{span.Hours}h {span.Minutes}m");
        }

        // /sys/class/net/*/address is denied to the shell user, "ip addr" isn't.
        // Pick the MAC of whichever interface holds the IP we connected to.
        var block = Regex.Split(await Shell("ip addr"), @"(?m)^(?=\d+:)").FirstOrDefault(b => b.Contains($"inet {host}/"));
        var mac = Regex.Match(block ?? "", @"link/ether ([0-9a-f:]{17})");
        if (mac.Success) Add("MAC address", mac.Groups[1].Value, copyable: true);

        return rows;
    }
}
