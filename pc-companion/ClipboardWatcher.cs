using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Application = System.Windows.Application;
using Clipboard = System.Windows.Clipboard;

namespace PcCompanion;

/// <summary>
/// Watches the Windows clipboard for changes and, when enabled, pushes new
/// text/image content to whichever paired phone is marked primary - the
/// reverse direction of ClipboardServer (phone -> PC), using the same wire
/// protocol so the phone's existing receiver can consume it unchanged.
///
/// WPF has no direct "clipboard changed" event; this hooks the Win32
/// AddClipboardFormatListener API via a hidden window's message loop
/// (HwndSourceHook), which is the standard way to observe clipboard changes
/// on Windows without polling.
/// </summary>
public class ClipboardWatcher : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int PhoneReceiverPort = 58822;

    private readonly SettingsStore _settingsStore;
    private readonly PcTransferManager _transferManager;
    private readonly ClipboardHistoryStore _historyStore;
    private HwndSource? _hwndSource;
    private string? _lastSeenText;

    public ClipboardWatcher(SettingsStore settingsStore, PcTransferManager transferManager, ClipboardHistoryStore historyStore)
    {
        _settingsStore = settingsStore;
        _transferManager = transferManager;
        _historyStore = historyStore;
    }

    public void Start()
    {
        if (_hwndSource != null) return;

        var parameters = new HwndSourceParameters("ClipboardWatcherWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
        var added = NativeMethods.AddClipboardFormatListener(_hwndSource.Handle);
        Console.WriteLine($"[ClipboardWatcher] Start: hwnd={_hwndSource.Handle}, AddClipboardFormatListener returned {added}");
    }

    public void Dispose()
    {
        if (_hwndSource == null) return;
        NativeMethods.RemoveClipboardFormatListener(_hwndSource.Handle);
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
        _hwndSource = null;
    }

    // Set by ClipboardServer right before it writes something it just
    // received onto the Windows clipboard (SetClipboardImage/SetClipboardFile/
    // Clipboard.SetText) - without this, that write fires WM_CLIPBOARDUPDATE
    // like any other clipboard change, and this watcher would auto-send the
    // very thing it just received straight back to the phone: an infinite
    // echo (phone -> PC -> phone -> ...). A short time window rather than a
    // one-shot flag, since Windows can fire WM_CLIPBOARDUPDATE more than once
    // for a single SetClipboardImage/SetFileDropList call (observed in
    // practice - a retry loop or the OS's own internal clipboard-format
    // negotiation), so a flag cleared after the first message would still
    // miss the second one.
    private DateTime _suppressUntil = DateTime.MinValue;

    public void SuppressNextChange(TimeSpan window)
    {
        _suppressUntil = DateTime.UtcNow + window;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            if (DateTime.UtcNow < _suppressUntil)
            {
                Console.WriteLine("[ClipboardWatcher] WM_CLIPBOARDUPDATE received but suppressed (self-triggered)");
                return IntPtr.Zero;
            }
            Console.WriteLine("[ClipboardWatcher] WM_CLIPBOARDUPDATE received");
            OnClipboardChanged();
        }
        return IntPtr.Zero;
    }

    private void OnClipboardChanged()
    {
        var settings = _settingsStore.Settings;
        if (!settings.AutoSendImagesToPhone && !settings.AutoSendTextToPhone && !settings.AutoSendFilesToPhone && !settings.AutoSendFoldersToPhone)
        {
            Console.WriteLine("[ClipboardWatcher] all auto-send toggles are off, ignoring");
            return;
        }

        var primaryPhone = settings.PairedDevices.FirstOrDefault(d => d.IsPrimary);
        if (primaryPhone == null)
        {
            Console.WriteLine("[ClipboardWatcher] no primary phone set, ignoring");
            return;
        }

        try
        {
            var hasFileDrop = Clipboard.ContainsFileDropList();
            var hasImage = Clipboard.ContainsImage();
            var hasText = Clipboard.ContainsText();
            Console.WriteLine($"[ClipboardWatcher] ContainsFileDropList={hasFileDrop} ContainsImage={hasImage} ContainsText={hasText}");
            if (hasFileDrop)
            {
                // Explorer's file-drop-list mixes files and folders together
                // with no separate signal - a copied folder shows up here as
                // a directory path, same list a copied file's path comes
                // through. Split before the existing file-only filter below
                // (which silently dropped folders until this branch existed)
                // so a folder gets its own recursive-send path instead of
                // just vanishing.
                var dropPaths = Clipboard.GetFileDropList().Cast<string>().ToList();
                var folderPaths = dropPaths.Where(Directory.Exists).ToList();
                if (folderPaths.Count > 0)
                {
                    if (!settings.AutoSendFoldersToPhone)
                    {
                        Console.WriteLine("[ClipboardWatcher] folder auto-send is off, skipping");
                        return;
                    }
                    Console.WriteLine($"[ClipboardWatcher] pushing {folderPaths.Count} folder(s) to {primaryPhone.DeviceName}");
                    foreach (var folderPath in folderPaths)
                    {
                        _ = PushFolderAsync(primaryPhone, folderPath);
                    }
                    return;
                }

                var paths = dropPaths.Where(File.Exists).ToList();
                if (paths.Count == 0)
                {
                    Console.WriteLine("[ClipboardWatcher] file drop list had no readable files");
                    return;
                }

                // Explorer's Ctrl+C on a file always produces a file-drop-list,
                // never raw clipboard image data - even for a .png/.jpg. Without
                // this check, copying a single image FILE was gated only by the
                // Files toggle, never the two image toggles below, which didn't
                // match what "images" settings mean to a user copying a picture
                // the normal way (via Explorer, not an in-app "copy image").
                if (paths.Count == 1 && IsImageFile(paths[0]))
                {
                    if (settings.SendImagesAsFileToPhone)
                    {
                        Console.WriteLine($"[ClipboardWatcher] copied file is an image, sending as file to {primaryPhone.DeviceName}");
                        _ = PushFileAsync(primaryPhone, paths[0]);
                        return;
                    }
                    if (settings.AutoSendImagesToPhone)
                    {
                        Console.WriteLine($"[ClipboardWatcher] copied file is an image, pushing to clipboard on {primaryPhone.DeviceName}");
                        _ = PushImageFileAsync(primaryPhone, paths[0]);
                        return;
                    }
                    Console.WriteLine("[ClipboardWatcher] both image auto-send toggles are off, skipping copied image file");
                    return;
                }

                if (!settings.AutoSendFilesToPhone)
                {
                    Console.WriteLine("[ClipboardWatcher] file auto-send is off, skipping");
                    return;
                }
                var totalBytes = paths.Sum(p => new FileInfo(p).Length);
                Console.WriteLine($"[ClipboardWatcher] pushing {paths.Count} file(s), {totalBytes} bytes total, to {primaryPhone.DeviceName}");
                foreach (var path in paths)
                {
                    _ = PushFileAsync(primaryPhone, path);
                }
            }
            else if (hasImage)
            {
                if (!settings.SendImagesAsFileToPhone && !settings.AutoSendImagesToPhone)
                {
                    Console.WriteLine("[ClipboardWatcher] both image auto-send toggles are off, skipping");
                    return;
                }
                var image = Clipboard.GetImage();
                if (image == null)
                {
                    Console.WriteLine("[ClipboardWatcher] GetImage returned null");
                    return;
                }
                var bytes = EncodeAsPng(image);

                if (settings.SendImagesAsFileToPhone)
                {
                    var tempPath = Path.Combine(Path.GetTempPath(), $"Clipboard Image {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png");
                    File.WriteAllBytes(tempPath, bytes);
                    Console.WriteLine($"[ClipboardWatcher] encoded {bytes.Length} bytes, sending as file to {primaryPhone.DeviceName}");
                    _ = PushFileAsync(primaryPhone, tempPath, deleteAfterSend: true);
                    return;
                }

                Console.WriteLine($"[ClipboardWatcher] encoded {bytes.Length} bytes, pushing image to {primaryPhone.DeviceName}");
                _ = PushImageAsync(primaryPhone, bytes);
            }
            else if (hasText)
            {
                if (!settings.AutoSendTextToPhone)
                {
                    Console.WriteLine("[ClipboardWatcher] text auto-send is off, skipping");
                    return;
                }
                var text = Clipboard.GetText();
                // Clipboard change notifications can fire more than once for
                // the same content (e.g. some apps write multiple formats in
                // sequence) - skip re-sending identical text back to back.
                if (string.IsNullOrEmpty(text) || text == _lastSeenText)
                {
                    Console.WriteLine("[ClipboardWatcher] empty or duplicate text, skipping");
                    return;
                }
                _lastSeenText = text;
                Console.WriteLine($"[ClipboardWatcher] pushing text to {primaryPhone.DeviceName}");
                _ = PushTextAsync(primaryPhone, text);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ClipboardWatcher] exception reading clipboard: {ex}");
            // Clipboard access can throw if another process has it open at
            // the exact moment we read it - a transient, well-known Windows
            // quirk (same one ClipboardServer's SetImage retry works around).
            // Skipping this change is safe; the next one will be caught.
        }
    }

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp",
    };

    private static bool IsImageFile(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    /// <summary>Same wire shape as PushImageAsync, reading the payload from a file on disk instead of the clipboard's raw bitmap.</summary>
    private async Task PushImageFileAsync(PairedDevice device, string filePath)
    {
        try
        {
            var imageBytes = await File.ReadAllBytesAsync(filePath);
            await PushImageAsync(device, imageBytes);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ClipboardWatcher] image file push failed: {ex.Message}");
        }
    }

    private static string SaveImageToCache(byte[] imageBytes)
    {
        var cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PcCompanion", "history_images");
        Directory.CreateDirectory(cacheDir);
        var filePath = Path.Combine(cacheDir, $"{Guid.NewGuid()}.png");
        File.WriteAllBytes(filePath, imageBytes);
        return filePath;
    }

    private static byte[] EncodeAsPng(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Sends a no-op "ping" push and waits for the phone's ack - used by the
    /// Reconnect action to test reachability without touching the phone's
    /// clipboard. ClipboardReceiverServer's type switch has no "ping" case,
    /// but its fallback still writes the "ok" response after the switch.
    /// </summary>
    public async Task<bool> PingAsync(PairedDevice device, bool searchWholeNetwork = false, int timeoutMs = 5000)
    {
        try
        {
            using var client = await ConnectToPhoneAsync(device, searchWholeNetwork: searchWholeNetwork);

            var stream = client.GetStream();
            stream.ReadTimeout = timeoutMs;
            var header = JsonSerializer.Serialize(new { type = "ping", deviceName = _settingsStore.Settings.DeviceName, deviceId = _settingsStore.Settings.DeviceId });
            await WriteFramedAsync(stream, header);

            var lengthBytes = new byte[4];
            if (!await ReadExactAsync(stream, lengthBytes)) return false;
            var responseLength = BitConverter.ToInt32(lengthBytes, 0);
            if (responseLength <= 0 || responseLength > 1_000_000) return false;
            var responseBytes = new byte[responseLength];
            return await ReadExactAsync(stream, responseBytes);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ClipboardWatcher] ping failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Connects to a paired phone wherever it is now. The saved IP is tried
    /// first; if nothing answers there, or a different phone does, the network
    /// is searched for this phone's ID and the saved IP updated. A phone with
    /// no ID on file can only be reached at its saved IP.
    /// </summary>
    private async Task<TcpClient> ConnectToPhoneAsync(PairedDevice device, CancellationToken cancellationToken = default, bool searchWholeNetwork = false)
    {
        Exception? unreachable = null;
        try
        {
            using var probe = await ConnectWithRetryAsync(device.IpAddress, PhoneReceiverPort, cancellationToken);
            var id = await AskPhoneIdAsync(probe, cancellationToken);
            if (device.PhoneId == null && id != null)
            {
                device.PhoneId = id;
                _settingsStore.Save();
            }
            // No ID in the reply means an older phone app, take it as before.
            if (id == null || id == device.PhoneId) return await ConnectWithRetryAsync(device.IpAddress, PhoneReceiverPort, cancellationToken);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            unreachable = ex;
        }

        var found = device.PhoneId == null ? null : await PhoneFinder.FindAsync(
            device.IpAddress,
            PhoneReceiverPort,
            async host => await PhoneIdAtAsync(host, cancellationToken) == device.PhoneId,
            searchWholeNetwork ? int.MaxValue : PhoneFinder.QuickBlocks,
            cancellationToken);
        if (found == null) throw unreachable ?? new IOException("A different device is at this phone's last address, and the phone wasn't found on the network.");

        device.IpAddress = found;
        _settingsStore.Save();
        return await ConnectWithRetryAsync(found, PhoneReceiverPort, cancellationToken);
    }

    private async Task<string?> PhoneIdAtAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(2000);
            await client.ConnectAsync(host, PhoneReceiverPort, timeout.Token);
            return await AskPhoneIdAsync(client, timeout.Token);
        }
        catch (Exception ex) when (ex is SocketException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>Sends "whoami" on an open connection. Null if the phone app is too old to answer with an ID.</summary>
    private async Task<string?> AskPhoneIdAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var stream = client.GetStream();
        await WriteFramedAsync(stream, JsonSerializer.Serialize(new { type = "whoami", deviceName = _settingsStore.Settings.DeviceName, deviceId = _settingsStore.Settings.DeviceId }));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(5000);
        try
        {
            var length = new byte[4];
            await stream.ReadExactlyAsync(length, timeout.Token);
            var size = BitConverter.ToInt32(length, 0);
            if (size is <= 0 or > 1_000_000) return null;
            var body = new byte[size];
            await stream.ReadExactlyAsync(body, timeout.Token);

            var reply = Encoding.UTF8.GetString(body);
            if (!reply.StartsWith('{')) return null;
            using var document = JsonDocument.Parse(reply);
            return document.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// ClipboardReceiverServer (the phone's listener for this direction) is
    /// only best-effort when the "TV Connection" Quick Settings tile is off -
    /// Android can suspend the app process (and the listener with it) in the
    /// background, and the phone has no way to tell this PC "wake me up"
    /// before a push arrives. A single failed connect attempt used to mean
    /// the whole push silently failed until the user manually reopened the
    /// app (which revives the process and restarts the listener). Retrying
    /// a few times with a short backoff covers the common case - the phone
    /// waking from Doze within a few seconds of the connection attempt -
    /// without needing any phone-side change or a new persistent notification.
    /// </summary>
    private static async Task<TcpClient> ConnectWithRetryAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        var delaysMs = new[] { 0, 1500, 3000 };
        Exception? lastException = null;
        foreach (var delayMs in delaysMs)
        {
            if (delayMs > 0) await Task.Delay(delayMs, cancellationToken);
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(host, port, cancellationToken);
                return client;
            }
            catch (Exception ex)
            {
                lastException = ex;
                client.Dispose();
            }
        }
        throw lastException!;
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset));
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private async Task PushTextAsync(PairedDevice device, string text)
    {
        try
        {
            using var client = await ConnectToPhoneAsync(device);
            var stream = client.GetStream();

            var header = JsonSerializer.Serialize(new { type = "text", deviceName = _settingsStore.Settings.DeviceName, deviceId = _settingsStore.Settings.DeviceId, text });
            await WriteFramedAsync(stream, header);
            Console.WriteLine("[ClipboardWatcher] text push succeeded");
            _historyStore.Add(new ClipboardHistoryItem
            {
                Type = ClipboardItemType.Text,
                Direction = ClipboardItemDirection.Sent,
                Text = text,
                SourceDeviceName = device.DeviceName,
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ClipboardWatcher] text push failed: {ex.Message}");
            // Best-effort: the phone may be unreachable (asleep, off Wi-Fi,
            // app process suspended) - there's no user-facing action to take
            // here beyond not crashing the watcher for the next clipboard change.
        }
    }

    private async Task PushImageAsync(PairedDevice device, byte[] imageBytes)
    {
        try
        {
            using var client = await ConnectToPhoneAsync(device);
            var stream = client.GetStream();

            var header = JsonSerializer.Serialize(new
            {
                type = "image",
                deviceName = _settingsStore.Settings.DeviceName, deviceId = _settingsStore.Settings.DeviceId,
                imageByteLength = imageBytes.Length,
            });
            await WriteFramedAsync(stream, header);
            await stream.WriteAsync(imageBytes);
            await stream.FlushAsync();
            Console.WriteLine("[ClipboardWatcher] image push succeeded");
            _historyStore.Add(new ClipboardHistoryItem
            {
                Type = ClipboardItemType.Image,
                Direction = ClipboardItemDirection.Sent,
                ImageFilePath = SaveImageToCache(imageBytes),
                SourceDeviceName = device.DeviceName,
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ClipboardWatcher] image push failed: {ex.Message}");
            // Same best-effort handling as PushTextAsync.
        }
    }

    private const int FileStreamChunkSize = 64 * 1024;

    /// <summary>
    /// Pushes an APK to a paired phone over this same clipboard-bridge
    /// protocol instead of ADB - used by Install APK's phone target so a
    /// sideload doesn't depend on wireless debugging staying connected
    /// (it drops on phone sleep and needs a fresh pairing code to
    /// reconnect, unlike this protocol's self-healing IP resolver on the
    /// phone side). ClipboardReceiverServer's "install-apk" handler saves
    /// the file exactly like a normal "file" push, then launches Android's
    /// package installer on it directly - the user still sees the normal
    /// install confirmation screen on their phone.
    /// </summary>
    public async Task<Result<Unit>> PushApkAsync(PairedDevice device, string filePath, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
    {
        var fileName = Path.GetFileName(filePath);
        var fileLength = new FileInfo(filePath).Length;

        try
        {
            using var client = await ConnectToPhoneAsync(device, cancellationToken);
            var stream = client.GetStream();

            var header = JsonSerializer.Serialize(new
            {
                type = "install-apk",
                deviceName = _settingsStore.Settings.DeviceName, deviceId = _settingsStore.Settings.DeviceId,
                fileName,
                fileByteLength = fileLength,
            });
            await WriteFramedAsync(stream, header);

            await using (var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read))
            {
                var buffer = new byte[FileStreamChunkSize];
                long sent = 0;
                int read;
                while ((read = await fileStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    sent += read;
                    onProgress?.Invoke(fileLength > 0 ? (double)sent / fileLength * 100 : 100);
                }
            }
            await stream.FlushAsync(cancellationToken);
            Console.WriteLine($"[ClipboardWatcher] APK push succeeded: {fileName}");
            return Result<Unit>.Success(Unit.Value);
        }
        catch (OperationCanceledException)
        {
            return Result<Unit>.Failure("Cancelled");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ClipboardWatcher] APK push failed: {ex.Message}");
            return Result<Unit>.Failure(ex.Message);
        }
    }

    /// <summary>
    /// Streams the file straight from disk in fixed-size chunks instead of
    /// loading it into a byte[] first - files pushed this way aren't capped
    /// in size (could be a multi-GB video copied in Explorer), so this keeps
    /// peak memory constant regardless of file size, same reasoning as the
    /// phone-to-PC direction's PcFileTransferManager.
    /// </summary>
    public async Task<Result<Unit>> PushFileAsync(PairedDevice device, string filePath, bool deleteAfterSend = false, Action<double>? onProgress = null)
    {
        var fileName = Path.GetFileName(filePath);
        var fileLength = new FileInfo(filePath).Length;
        var transfer = _transferManager.StartSend(fileName, filePath, device.DeviceName, fileLength, out var cancellationToken);

        try
        {
            using var client = await ConnectToPhoneAsync(device, cancellationToken);
            var stream = client.GetStream();

            var header = JsonSerializer.Serialize(new
            {
                type = "file",
                deviceName = _settingsStore.Settings.DeviceName, deviceId = _settingsStore.Settings.DeviceId,
                fileName,
                fileByteLength = fileLength,
            });
            await WriteFramedAsync(stream, header);

            await using (var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read))
            {
                var buffer = new byte[FileStreamChunkSize];
                long sent = 0;
                int read;
                while ((read = await fileStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    sent += read;
                    _transferManager.ReportProgress(transfer, sent);
                    onProgress?.Invoke(fileLength > 0 ? (double)sent / fileLength * 100 : 100);
                }
            }
            await stream.FlushAsync(cancellationToken);
            Console.WriteLine($"[ClipboardWatcher] file push succeeded: {fileName}");
            _transferManager.Complete(transfer, PcTransferStatus.Succeeded);
            _historyStore.Add(new ClipboardHistoryItem
            {
                Type = ClipboardItemType.File,
                Direction = ClipboardItemDirection.Sent,
                FileName = fileName,
                FilePath = filePath,
                SourceDeviceName = device.DeviceName,
            });
            return Result<Unit>.Success(Unit.Value);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"[ClipboardWatcher] file push cancelled: {fileName}");
            _transferManager.Complete(transfer, PcTransferStatus.Cancelled);
            return Result<Unit>.Failure("Cancelled");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ClipboardWatcher] file push failed: {ex.Message}");
            _transferManager.Complete(transfer, PcTransferStatus.Failed, ex.Message);
            // Best-effort otherwise, same as PushTextAsync/PushImageAsync -
            // the phone may simply be unreachable.
            return Result<Unit>.Failure(ex.Message);
        }
        finally
        {
            if (deleteAfterSend)
            {
                try { File.Delete(filePath); } catch { /* best-effort cleanup of a scratch temp file */ }
            }
        }
    }

    /// <summary>
    /// Sends a whole folder as one connection: a "folder-start" header (name
    /// + how many files follow), then each file as its own header (carrying
    /// its path relative to the copied folder's root, so nested subfolders
    /// survive) immediately followed by that file's raw bytes, then a
    /// "folder-end" header. One connection rather than one PushFileAsync call
    /// per file, so the phone can create the folder once up front and knows
    /// when the whole batch is done, instead of guessing from N separate
    /// unrelated "file" pushes.
    /// </summary>
    public async Task<Result<Unit>> PushFolderAsync(PairedDevice device, string folderPath, Action<double, int, int>? onProgress = null)
    {
        var folderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        List<string> filePaths;
        try
        {
            filePaths = Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories).ToList();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ClipboardWatcher] couldn't enumerate folder '{folderPath}': {ex.Message}");
            return Result<Unit>.Failure(ex.Message);
        }
        if (filePaths.Count == 0)
        {
            Console.WriteLine($"[ClipboardWatcher] folder '{folderPath}' has no files, skipping");
            return Result<Unit>.Failure("Folder has no files");
        }

        var totalBytes = filePaths.Sum(p => new FileInfo(p).Length);
        var transfer = _transferManager.StartSend(folderName, folderPath, device.DeviceName, totalBytes, out var cancellationToken);

        try
        {
            using var client = await ConnectToPhoneAsync(device, cancellationToken);
            var stream = client.GetStream();

            var startHeader = JsonSerializer.Serialize(new
            {
                type = "folder-start",
                deviceName = _settingsStore.Settings.DeviceName, deviceId = _settingsStore.Settings.DeviceId,
                fileName = folderName,
            });
            await WriteFramedAsync(stream, startHeader);

            long sent = 0;
            var buffer = new byte[FileStreamChunkSize];
            var filesDone = 0;
            foreach (var filePath in filePaths)
            {
                // Forward slashes regardless of this being Windows - the wire
                // format is shared with the phone side, which builds SAF
                // document paths segment by segment expecting '/'.
                var relativePath = Path.GetRelativePath(folderPath, filePath).Replace('\\', '/');
                var fileLength = new FileInfo(filePath).Length;

                var fileHeader = JsonSerializer.Serialize(new
                {
                    type = "folder-file",
                    deviceName = _settingsStore.Settings.DeviceName, deviceId = _settingsStore.Settings.DeviceId,
                    fileName = relativePath,
                    fileByteLength = fileLength,
                });
                await WriteFramedAsync(stream, fileHeader);

                await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read);
                int read;
                while ((read = await fileStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    sent += read;
                    _transferManager.ReportProgress(transfer, sent);
                    onProgress?.Invoke(totalBytes > 0 ? (double)sent / totalBytes * 100 : 100, filesDone, filePaths.Count);
                }
                filesDone++;
            }

            var endHeader = JsonSerializer.Serialize(new
            {
                type = "folder-end",
                deviceName = _settingsStore.Settings.DeviceName, deviceId = _settingsStore.Settings.DeviceId,
                fileName = folderName,
            });
            await WriteFramedAsync(stream, endHeader);
            await stream.FlushAsync(cancellationToken);

            Console.WriteLine($"[ClipboardWatcher] folder push succeeded: {folderName} ({filePaths.Count} file(s))");
            _transferManager.Complete(transfer, PcTransferStatus.Succeeded);
            _historyStore.Add(new ClipboardHistoryItem
            {
                Type = ClipboardItemType.File,
                Direction = ClipboardItemDirection.Sent,
                FileName = folderName,
                FilePath = folderPath,
                SourceDeviceName = device.DeviceName,
            });
            return Result<Unit>.Success(Unit.Value);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"[ClipboardWatcher] folder push cancelled: {folderName}");
            _transferManager.Complete(transfer, PcTransferStatus.Cancelled);
            return Result<Unit>.Failure("Cancelled");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ClipboardWatcher] folder push failed: {ex.Message}");
            _transferManager.Complete(transfer, PcTransferStatus.Failed, ex.Message);
            return Result<Unit>.Failure(ex.Message);
        }
    }

    private static async Task WriteFramedAsync(NetworkStream stream, string headerJson)
    {
        var headerBytes = Encoding.UTF8.GetBytes(headerJson);
        var lengthBytes = BitConverter.GetBytes(headerBytes.Length);
        await stream.WriteAsync(lengthBytes);
        await stream.WriteAsync(headerBytes);
        await stream.FlushAsync();
    }
}

internal static class NativeMethods
{
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
