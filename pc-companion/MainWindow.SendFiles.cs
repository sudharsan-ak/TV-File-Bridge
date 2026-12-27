using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace PcCompanion;

/// <summary>
/// The Send Files page: whatever is dropped or picked goes straight into a
/// queue that sends one item at a time, to the TV over ADB or to a paired
/// phone over the clipboard-bridge protocol.
/// </summary>
public partial class MainWindow
{
    public ObservableCollection<SendQueueItem> SendQueue { get; } = new();

    public string[] TvSendFolders { get; } = { "Download", "Movies", "Music", "Pictures" };
    public string SelectedTvSendFolder { get; set; } = "Download";

    private bool _isSending;
    public bool IsSendTargetUnlocked => !_isSending;

    private bool _sendToPhone;
    public bool IsSendTargetPhone => _sendToPhone;

    private PairedDevice? _selectedSendPhone;
    public PairedDevice? SelectedSendPhone
    {
        get => _selectedSendPhone;
        set { _selectedSendPhone = value; OnPropertyChanged(nameof(SelectedSendPhone)); OnPropertyChanged(nameof(SendTargetProblem)); }
    }

    /// <summary>Why nothing can be sent right now, empty when the target is ready.</summary>
    public string SendTargetProblem => _sendToPhone
        ? SelectedSendPhone == null ? "No paired phone found. Open the app on your phone and pair it from PC Sync first." : ""
        : App.TvAdbClient.IsConnected ? "" : "Not connected to a TV. Connect one from the Devices page.";

    private string _sendTitle = "";
    public string SendTitle
    {
        get => _sendTitle;
        set { _sendTitle = value; OnPropertyChanged(nameof(SendTitle)); }
    }

    private void OnSendTargetTvClick(object sender, RoutedEventArgs e) => SetSendTarget(toPhone: false);
    private void OnSendTargetPhoneClick(object sender, RoutedEventArgs e) => SetSendTarget(toPhone: true);

    private void SetSendTarget(bool toPhone)
    {
        // A finished run's result belongs to the old target.
        if (toPhone != _sendToPhone) SendQueue.Clear();
        _sendToPhone = toPhone;
        if (toPhone) RefreshSelectedSendPhone();
        OnPropertyChanged(nameof(IsSendTargetPhone));
        OnPropertyChanged(nameof(SendTargetProblem));
    }

    private void RefreshSelectedSendPhone()
    {
        if (SelectedSendPhone != null && PairedDevices.Contains(SelectedSendPhone)) return;
        SelectedSendPhone = PairedDevices.FirstOrDefault(d => d.IsPrimary) ?? PairedDevices.FirstOrDefault();
    }

    private void OnPickSendFilesClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true };
        if (dialog.ShowDialog() == true) AddToSendQueue(dialog.FileNames);
    }

    private void OnPickSendFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Multiselect = true };
        if (dialog.ShowDialog() == true) AddToSendQueue(dialog.FolderNames);
    }

    private void OnSendDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        SendDropZone.Style = (Style)FindResource("ApkDropZoneHover");
    }

    private void OnSendDragLeave(object sender, System.Windows.DragEventArgs e) =>
        SendDropZone.Style = (Style)FindResource("ApkDropZoneIdle");

    private void OnSendDrop(object sender, System.Windows.DragEventArgs e)
    {
        SendDropZone.Style = (Style)FindResource("ApkDropZoneIdle");
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] paths) AddToSendQueue(paths);
    }

    private void AddToSendQueue(IEnumerable<string> paths)
    {
        if (SendTargetProblem.Length > 0)
        {
            AppDialog.ShowInfo(SendTargetProblem, "Send Files");
            return;
        }

        var items = paths.Where(p => File.Exists(p) || Directory.Exists(p)).Select(p => new SendQueueItem(p)).ToList();
        if (items.Count == 0) return;

        // A running queue picks new items up by itself, a finished one is replaced.
        if (!_isSending) SendQueue.Clear();
        foreach (var item in items) SendQueue.Add(item);
        if (!_isSending) RunSendQueue();
    }

    private void OnSendQueueRemoveClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SendQueueItem item) SendQueue.Remove(item);
    }

    private void OnSendResultCloseClick(object sender, RoutedEventArgs e) => SendQueue.Clear();

    private async void RunSendQueue()
    {
        // Target, phone and folder are fixed for the whole run.
        var phone = _sendToPhone ? SelectedSendPhone : null;
        var tvHost = App.TvAdbClient.ConnectedHost;
        var tvFolder = SelectedTvSendFolder;
        var destination = phone?.DeviceName ?? $"{tvFolder} on {ConnectedTvName}";

        SetSending(true);
        SendTitle = $"Sending to {destination}";

        // Not a foreach: the queue can gain or lose waiting items mid-run.
        while (SendQueue.FirstOrDefault(i => i.IsPending) is { } item)
        {
            item.Status = SendStatus.Sending;
            item.StatusText = "Sending…";

            Result<Unit> result;
            try
            {
                result = phone != null
                    ? await SendToPhoneAsync(phone, item)
                    : await SendToTvAsync(tvHost, $"{TvRootPath}/{tvFolder}", item);
            }
            catch (Exception ex)
            {
                // E.g. the file was moved or deleted while it sat in the queue.
                result = Result<Unit>.Failure(ex.Message);
            }

            item.Status = result.IsSuccess ? SendStatus.Sent : SendStatus.Failed;
            item.StatusText = result.IsSuccess ? "Sent" : $"Failed: {result.ErrorMessage}";
        }

        var sent = SendQueue.Count(i => i.Status == SendStatus.Sent);
        SendTitle = sent == SendQueue.Count ? $"Sent to {destination}" : $"{sent} of {SendQueue.Count} sent to {destination}";
        SetSending(false);
    }

    private void SetSending(bool sending)
    {
        _isSending = sending;
        OnPropertyChanged(nameof(IsSendTargetUnlocked));
    }

    private Task<Result<Unit>> SendToPhoneAsync(PairedDevice phone, SendQueueItem item)
    {
        if (!item.IsFolder)
        {
            return App.Watcher.PushFileAsync(phone, item.LocalPath, onProgress: percent => Dispatcher.BeginInvoke(() =>
            {
                if (!item.IsSending) return;
                item.Progress = percent;
                item.StatusText = $"Sending… {percent:0}%";
            }));
        }

        return App.Watcher.PushFolderAsync(phone, item.LocalPath, (percent, done, total) => Dispatcher.BeginInvoke(() =>
        {
            if (!item.IsSending) return;
            item.Progress = percent;
            item.StatusText = $"Sending… {done} of {total} files";
        }));
    }

    /// <summary>A folder is sent file by file, the TV creates the parent folders on the way.</summary>
    private async Task<Result<Unit>> SendToTvAsync(string? host, string remoteDir, SendQueueItem item)
    {
        var files = item.IsFolder
            ? Directory.GetFiles(item.LocalPath, "*", SearchOption.AllDirectories)
            : new[] { item.LocalPath };
        if (files.Length == 0) return Result<Unit>.Failure("Folder has no files");

        for (var i = 0; i < files.Length; i++)
        {
            // No host at all means it dropped, which PushAsync reports better.
            if (App.TvAdbClient.ConnectedHost is { } current && current != host) return Result<Unit>.Failure("The TV connection changed");

            var targetDir = remoteDir;
            if (item.IsFolder)
            {
                var subfolder = Path.GetDirectoryName(Path.GetRelativePath(item.LocalPath, files[i]))!.Replace('\\', '/');
                targetDir = $"{remoteDir}/{item.Name}" + (subfolder.Length > 0 ? $"/{subfolder}" : "");
            }

            var index = i;
            var result = await App.TvAdbClient.PushAsync(files[i], targetDir, percent => Dispatcher.BeginInvoke(() =>
            {
                if (!item.IsSending) return;
                item.Progress = (index * 100 + percent) / files.Length;
                item.StatusText = item.IsFolder ? $"Sending… {index} of {files.Length} files" : $"Sending… {percent:0}%";
            }));
            if (!result.IsSuccess) return result;
        }

        return Result<Unit>.Success(Unit.Value);
    }
}
