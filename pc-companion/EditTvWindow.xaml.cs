using System.Windows;

namespace PcCompanion;

/// <summary>Edits a saved TV's name, IP and port. Saves without connecting, so it works while the TV is off.</summary>
public partial class EditTvWindow : Window
{
    public string TvName { get; private set; } = "";
    public string TvHost { get; private set; } = "";
    public int TvPort { get; private set; }

    public EditTvWindow(string name, string host, int port)
    {
        InitializeComponent();
        NameBox.Text = name;
        HostBox.Text = host;
        PortBox.Text = port.ToString();
        NameBox.Focus();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        TvName = NameBox.Text.Trim();
        TvHost = HostBox.Text.Trim();
        if (TvName.Length == 0 || TvHost.Length == 0 || !int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            ErrorText.Text = "Enter a name, an IP address and a port between 1 and 65535.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        TvPort = port;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}
