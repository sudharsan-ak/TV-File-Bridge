using System.Text.Json.Serialization;

namespace PcCompanion;

public enum ClipboardItemType
{
    Text,
    Image,
    File,
}

public enum ClipboardItemDirection
{
    Received, // phone -> PC
    Sent,     // PC -> phone
}

public class ClipboardHistoryItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public ClipboardItemType Type { get; set; }
    public ClipboardItemDirection Direction { get; set; } = ClipboardItemDirection.Received;
    public string? Text { get; set; }
    public string? ImageFilePath { get; set; }
    // Saved location of a received file (Type == File) - separate from
    // ImageFilePath since files land in the user-configured receive folder,
    // not the app's private history_images cache dir.
    public string? FileName { get; set; }
    public string? FilePath { get; set; }
    // For a Received item this is who it came from; for a Sent item this is
    // who it was sent to - SourceDeviceName's meaning flips with Direction
    // rather than having two separate fields, since History only ever shows
    // one "other party" name per entry either way.
    public string SourceDeviceName { get; set; } = "Unknown device";
    public DateTime ReceivedAt { get; set; } = DateTime.Now;
}

public class PairedDevice
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string DeviceName { get; set; } = "";
    public string IpAddress { get; set; } = "";
    // The phone's permanent ID, null until it has sent one. Once known, it
    // is what identifies the phone and IpAddress is just where it was last seen.
    public string? PhoneId { get; set; }
    public DateTime PairedAt { get; set; } = DateTime.Now;
    public DateTime? LastSeenAt { get; set; }
    // Only one paired phone can be primary at a time - it's the target for
    // this PC's own clipboard-watcher pushes (PC -> phone direction), mirroring
    // the phone app's own "primary PC" concept for its Copy-to-PC direction.
    public bool IsPrimary { get; set; }

    // WPF's themed ComboBox template falls back to ToString() for its
    // collapsed-state display when no ItemTemplate is set (same fix as
    // AdbDevice) - without this it would show "PcCompanion.PairedDevice"
    // instead of the phone's name.
    public override string ToString() => DeviceName;
}

/// <summary>One installed app returned by TvAdbClient.ListLaunchableAppsAsync, for the Remote tab's app launcher - not persisted, live-fetched each time.</summary>
public class InstalledApp
{
    public string PackageName { get; set; } = "";
    public string Label { get; set; } = "";
}

public class SavedTv
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 5555;

    /// <summary>Recorded on each connect, finds the TV again after its IP changes.</summary>
    public string? MacAddress { get; set; }

    // Live-only, never persisted - recomputed each time the Devices page
    // refreshes from whichever TV TvAdbClient currently holds a session for.
    [JsonIgnore]
    public bool IsConnected { get; set; }
}

public class AppSettings
{
    public int Port { get; set; } = 58821;
    public string DeviceName { get; set; } = Environment.MachineName;
    // This PC's permanent ID, sent with every message so phones can find it
    // again whatever its IP. Filled in by SettingsStore on first run.
    public string DeviceId { get; set; } = "";
    public int MaxHistoryItems { get; set; } = 20;
    public bool LaunchAtStartup { get; set; } = true;
    public List<PairedDevice> PairedDevices { get; set; } = new();
    // Both off by default, and split by type rather than one combined
    // toggle - watching the PC clipboard and pushing every copy to a phone
    // could surface something sensitive (a password, temp text) the user
    // never meant to send anywhere, and images vs. text are different
    // enough in practice (e.g. wanting screenshots to sync but not every
    // copied password/snippet) that one shared switch wasn't granular enough.
    public bool AutoSendImagesToPhone { get; set; }
    public bool AutoSendTextToPhone { get; set; }
    public bool AutoSendFilesToPhone { get; set; }

    // Separate from AutoSendFilesToPhone - copying a folder in Explorer is a
    // bigger, slower operation (recursive walk, many files, could be huge)
    // than copying a single file, so it gets its own opt-in rather than being
    // silently bundled into "Files" once that's turned on.
    public bool AutoSendFoldersToPhone { get; set; }

    // Lets the Remote tab flip the arrow keys between navigation and
    // media/seek on its own, by polling the TV's media_session state.
    //
    // Off by default, and deliberately so: the detection is only as honest
    // as what the TV reports, and a Sony Bravia tested against this reports
    // its own HDMI-input session as permanently playing, with a video
    // playing through that input looking identical in the dump to nothing
    // playing at all. On such a set the automatic switch is a coin flip and
    // would fight the user, so the reliable manual toggle (the V key, or the
    // on-screen strip) stays the default and this is opt-in for TVs whose
    // apps register proper media sessions.
    public bool AutoDetectArrowMode { get; set; }

    // Separate from AutoSendImagesToPhone (which only puts the image on the
    // phone's clipboard, paste-able but not saved anywhere) - this instead
    // pushes a copied image as a real file transfer, same mechanism
    // AutoSendFilesToPhone already uses, so it's saved to the phone and shows
    // up in Transfers/History there. If both are on, this one takes
    // precedence for a given copy (one push, not two) - mirrors the phone
    // app's own Copy vs Copy-to-PC split for the reverse direction.
    public bool SendImagesAsFileToPhone { get; set; }

    // Opposite direction: accepting files pushed FROM the phone (via its
    // Copy to PC share action) and where they get saved on this PC. Off by
    // default like the others - a file landing somewhere is a bigger deal
    // than text/images just going onto the clipboard, so it's opt-in.
    public bool ReceiveFilesFromPhone { get; set; }
    public string? ReceivedFilesFolder { get; set; }

    // TVs this PC has connected to directly over ADB, for the TV Files tab -
    // independent of any phone's own TV connection/pairing.
    public List<SavedTv> SavedTvs { get; set; } = new();

    // User-chosen display names for Screen View's Phone tab, keyed by the
    // phone's raw ADB model string (e.g. "SM S908U1") - independent of
    // PairedDevices' clipboard-bridge pairing, since there's no reliable
    // stable ID linking an ADB serial (USB ID or mDNS string) back to a
    // paired device's IP-based identity, especially after either is renamed.
    public Dictionary<string, string> ScreenViewPhoneNames { get; set; } = new();

    // Session cookie from Sony IP control's actRegister handshake, keyed by
    // TV host - same pairing/cookie as the phone app's own SonyAuthStore,
    // but a completely separate registration (each client, PC or phone,
    // pairs with the TV independently; "TV File Bridge" and this PC each
    // get their own entry under the TV's Settings > Remote device settings).
    public Dictionary<string, string> SonyAuthCookies { get; set; } = new();
}
