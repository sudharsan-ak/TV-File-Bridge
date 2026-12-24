using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PcCompanion;

/// <summary>One label/value line in DeviceDetailsWindow, Copyable adds a button that puts the value on the clipboard.</summary>
public record DetailRow(string Label, string Value, bool Copyable = false);

/// <summary>
/// Read-only popup for the Devices page's "Details" buttons, shared by phones
/// and TVs. Rows already saved on this PC show at once, anything that has to
/// be asked from the device is appended when the answer arrives.
/// </summary>
public partial class DeviceDetailsWindow : Window
{
    public DeviceDetailsWindow(
        string title,
        IEnumerable<DetailRow> saved,
        Func<Task<IReadOnlyList<DetailRow>>>? loadLive = null,
        string? note = null)
    {
        InitializeComponent();
        TitleText.Text = title;
        AddRows(saved);
        if (note != null) ShowStatus(note);
        if (loadLive != null) Loaded += async (_, _) => await LoadLiveAsync(loadLive);
    }

    private async Task LoadLiveAsync(Func<Task<IReadOnlyList<DetailRow>>> loadLive)
    {
        ShowStatus("Checking the device…");
        try
        {
            AddRows(await loadLive());
            StatusText.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            ShowStatus($"Couldn't read from the device: {ex.Message}");
        }
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    private void AddRows(IEnumerable<DetailRow> rows)
    {
        foreach (var row in rows)
        {
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock { Text = row.Label, FontSize = 12, Foreground = Brush("#8FB3AC"), VerticalAlignment = VerticalAlignment.Center };
            var value = new TextBlock { Text = row.Value, FontSize = 12, Foreground = Brush("#EEF7F4"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(value, 1);
            grid.Children.Add(label);
            grid.Children.Add(value);

            if (row.Copyable)
            {
                var copy = new System.Windows.Controls.Button
                {
                    Content = "Copy",
                    FontSize = 11,
                    Padding = new Thickness(10, 3, 10, 3),
                    Style = (Style)FindResource("DetailsButton"),
                };
                copy.Click += (_, _) => CopyValue(copy, row.Value);
                Grid.SetColumn(copy, 2);
                grid.Children.Add(copy);
            }

            RowsPanel.Children.Add(grid);
        }
    }

    private static void CopyValue(System.Windows.Controls.Button button, string value)
    {
        try
        {
            System.Windows.Clipboard.SetText(value);
            button.Content = "Copied";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Another app is holding the clipboard open, the button stays as "Copy".
        }
    }

    private static SolidColorBrush Brush(string hex) => new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
