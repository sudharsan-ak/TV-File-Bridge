using System.ComponentModel;
using System.IO;
using System.Windows.Media.Imaging;

namespace PcCompanion;

public enum SendStatus { Pending, Sending, Sent, Failed }

/// <summary>One file or folder in the Send Files page's queue.</summary>
public class SendQueueItem : INotifyPropertyChanged
{
    private static readonly string[] ImageExtensions = { ".jpg", ".jpeg", ".png", ".gif", ".bmp" };

    public string LocalPath { get; }
    public string Name { get; }
    public bool IsFolder { get; }
    public string SizeLabel { get; }
    public BitmapImage? Thumbnail { get; }
    public string Icon => Thumbnail != null ? "" : IsFolder ? "📁" : "📄";

    public SendQueueItem(string localPath)
    {
        LocalPath = localPath;
        IsFolder = Directory.Exists(localPath);
        Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(localPath));

        try
        {
            SizeLabel = FormatSize(IsFolder
                ? Directory.EnumerateFiles(localPath, "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length)
                : new FileInfo(localPath).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sending it will fail with the real reason, the size just stays blank.
            SizeLabel = "";
        }

        if (!IsFolder && ImageExtensions.Contains(Path.GetExtension(localPath), StringComparer.OrdinalIgnoreCase))
        {
            Thumbnail = LoadThumbnail(localPath);
        }
    }

    /// <summary>Decoded at thumbnail size, so queueing many large photos doesn't hold them all in memory.</summary>
    private static BitmapImage? LoadThumbnail(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 68;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024.0 * 1024.0):0.#} MB"
        : $"{bytes / 1024.0:0.#} KB";

    private SendStatus _status = SendStatus.Pending;
    public SendStatus Status
    {
        get => _status;
        set
        {
            _status = value;
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(IsSending));
            OnPropertyChanged(nameof(IsFailed));
        }
    }

    public bool IsPending => Status == SendStatus.Pending;
    public bool IsSending => Status == SendStatus.Sending;
    public bool IsFailed => Status == SendStatus.Failed;

    private double _progress;
    public double Progress
    {
        get => _progress;
        set { _progress = value; OnPropertyChanged(nameof(Progress)); }
    }

    private string _statusText = "Waiting…";
    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(nameof(StatusText)); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
