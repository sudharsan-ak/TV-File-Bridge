using System.Linq;
using System.Windows;

namespace PcCompanion;

public partial class MainWindow
{
    /// <summary>Records the connected TV's MAC, which is how it is found again after its IP changes.</summary>
    private async Task SaveTvMacAsync(string host, int port)
    {
        var mac = await App.TvAdbClient.GetMacAsync(host);
        var stored = FindSavedTv(host, port);
        if (mac == null || stored == null || stored.MacAddress == mac) return;
        stored.MacAddress = mac;
        App.SettingsStore.Save();
    }

    private SavedTv? FindSavedTv(string host, int port) =>
        App.SettingsStore.Settings.SavedTvs.FirstOrDefault(t => t.Host == host && t.Port == port);

    /// <summary>Moves a saved TV to a new address, keeping its Sony power pairing.</summary>
    private void MoveTv(SavedTv stored, string host, int port)
    {
        var cookies = App.SettingsStore.Settings.SonyAuthCookies;
        if (stored.Host != host && cookies.Remove(stored.Host, out var cookie)) cookies[host] = cookie;
        stored.Host = host;
        stored.Port = port;
        App.SettingsStore.Save();
    }

    /// <summary>The TV's current address: the saved one if its MAC still answers there, else wherever it is found. Null if neither.</summary>
    private static async Task<string?> LocateTvAsync(SavedTv tv, int maxBlocks)
    {
        if (tv.MacAddress is not { } mac) return tv.Host;
        if (await TvFinder.HasMacAsync(tv.Host, mac)) return tv.Host;
        return await TvFinder.FindAsync(tv.Host, tv.Port, mac, maxBlocks);
    }

    private void OnTvSectionEditClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SavedTv tv) return;

        var dialog = new EditTvWindow(tv.Name, tv.Host, tv.Port);
        if (dialog.ShowDialog() != true) return;

        var stored = FindSavedTv(tv.Host, tv.Port);
        if (stored == null) return;

        if (stored.Host != dialog.TvHost || stored.Port != dialog.TvPort)
        {
            if (tv.IsConnected) OnTvSectionDisconnectClick(sender, e);
        }
        stored.Name = dialog.TvName;
        MoveTv(stored, dialog.TvHost, dialog.TvPort);
        RefreshSavedTvs();
    }
}
