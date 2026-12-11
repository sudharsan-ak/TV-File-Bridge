using System.Diagnostics;
using System.Windows.Input;

namespace PcCompanion;

/// <summary>
/// Which meaning the arrow keys currently carry. WASD is always the D-pad
/// regardless of this, so navigation never becomes unreachable when the mode
/// guesses wrong.
/// </summary>
public enum RemoteArrowMode
{
    /// <summary>Arrows drive the D-pad - the right default outside a video.</summary>
    Navigate,

    /// <summary>Up/Down are volume, Left/Right are rewind/fast-forward.</summary>
    Media,
}

/// <summary>
/// Translates PC key presses on the Remote tab into TV keyevents.
///
/// Three things make this more than a switch statement:
///
/// 1. ARROW MODE. The user asked for arrows to seek during playback and
///    navigate otherwise, but one physical key can only mean one thing at a
///    time, so the meaning is carried by <see cref="ArrowMode"/> rather than
///    decided per keypress. WASD stays bound to the D-pad in both modes, so
///    there is always a way to navigate even when the mode is wrong.
///
/// 2. REPEAT THROTTLING. Windows auto-repeat fires roughly 30 times a second
///    while a key is held, and every TV keyevent is an ADB shell round trip.
///    Letting those through one-for-one floods the connection - the same
///    class of problem the phone's CursorBridge hit when it reconnected per
///    MOVE command. Repeats are therefore rate-limited to
///    <see cref="RepeatIntervalMs"/>; the first press of a key is never
///    throttled, so single taps stay instant.
///
/// 3. SEND COALESCING. Even throttled, a held key can outpace a slow ADB
///    round trip. A send already in flight suppresses the next repeat rather
///    than queueing it, so releasing the key stops the TV promptly instead of
///    draining a backlog of queued presses.
///
/// Deliberately NOT a global hotkey: these only apply while the app's window
/// has focus and the Remote tab is open, since capturing arrow keys
/// system-wide would break every other program on the PC.
/// </summary>
public class RemoteKeyboardController
{
    /// <summary>
    /// ~8 presses a second while a key is held. Fast enough that holding Down
    /// scrolls a long list at a useful speed, slow enough that each ADB round
    /// trip has time to complete on a typical LAN.
    /// </summary>
    private const int RepeatIntervalMs = 125;

    private readonly Func<int, Task> _sendKeyEvent;
    private readonly Stopwatch _sinceLastRepeat = Stopwatch.StartNew();

    private bool _sendInFlight;

    public RemoteKeyboardController(Func<int, Task> sendKeyEvent)
    {
        _sendKeyEvent = sendKeyEvent;
    }

    private RemoteArrowMode _arrowMode = RemoteArrowMode.Navigate;
    public RemoteArrowMode ArrowMode
    {
        get => _arrowMode;
        set
        {
            if (_arrowMode == value) return;
            _arrowMode = value;
            ArrowModeChanged?.Invoke();
        }
    }

    /// <summary>Raised when the mode changes from any source (the V key, auto-detection, or the on-screen toggle) so the UI strip can follow it.</summary>
    public event Action? ArrowModeChanged;

    public void ToggleArrowMode() =>
        ArrowMode = ArrowMode == RemoteArrowMode.Navigate ? RemoteArrowMode.Media : RemoteArrowMode.Navigate;

    /// <summary>
    /// Clears the repeat timer on release so the next press of any key is
    /// never held back by a gap measured against the previous one.
    /// </summary>
    public void NotifyKeyUp(Key key)
    {
        _sinceLastRepeat.Restart();
    }

    /// <summary>
    /// Maps a key press to a TV keyevent and sends it. Returns true if the
    /// key was handled, which the caller marks as handled so WPF doesn't also
    /// use it to move focus between controls - arrow keys would otherwise
    /// walk the tab order while also driving the TV.
    /// </summary>
    public bool HandleKeyDown(Key key, bool isRepeat)
    {
        // The mode toggle is a local UI action, not a TV keyevent, and
        // shouldn't repeat while held.
        if (key == Key.V)
        {
            if (!isRepeat) ToggleArrowMode();
            return true;
        }

        var code = MapKey(key);
        if (code is null) return false;

        if (!ShouldSend(isRepeat)) return true;

        _ = SendAsync(code.Value);
        return true;
    }

    /// <summary>
    /// The repeat gate. A deliberate press always passes; auto-repeats pass
    /// only once per <see cref="RepeatIntervalMs"/>, and never while a
    /// previous send is still waiting on the TV.
    ///
    /// Note this trusts WPF's own <c>isRepeat</c> flag rather than inferring
    /// "is this a repeat?" from which key was last seen. An earlier version
    /// tracked the held key here and treated any change of key as a fresh
    /// press, which let a held arrow bypass the throttle completely: tapping
    /// any other key mid-hold reassigned the tracked key, so every subsequent
    /// repeat of the arrow looked new and went straight through.
    /// </summary>
    private bool ShouldSend(bool isRepeat)
    {
        if (!isRepeat)
        {
            // A real press is never dropped for timing, but is still skipped
            // if the TV hasn't answered the previous one - otherwise rapid
            // tapping queues up sends that all land after the user stops.
            if (_sendInFlight) return false;
            _sinceLastRepeat.Restart();
            return true;
        }

        if (_sendInFlight) return false;
        if (_sinceLastRepeat.ElapsedMilliseconds < RepeatIntervalMs) return false;

        _sinceLastRepeat.Restart();
        return true;
    }

    private async Task SendAsync(int code)
    {
        _sendInFlight = true;
        try
        {
            await _sendKeyEvent(code);
        }
        finally
        {
            _sendInFlight = false;
        }
    }

    /// <summary>
    /// The binding map. Null means "not ours" - the key falls through to
    /// normal WPF handling.
    /// </summary>
    private int? MapKey(Key key) => key switch
    {
        // WASD is the D-pad in BOTH modes: the always-available way to
        // navigate, so a wrong mode guess never traps the user.
        Key.W => AndroidKeyCode.DpadUp,
        Key.A => AndroidKeyCode.DpadLeft,
        Key.S => AndroidKeyCode.DpadDown,
        Key.D => AndroidKeyCode.DpadRight,

        // Arrows switch meaning with the mode.
        Key.Up => ArrowMode == RemoteArrowMode.Media ? AndroidKeyCode.VolumeUp : AndroidKeyCode.DpadUp,
        Key.Down => ArrowMode == RemoteArrowMode.Media ? AndroidKeyCode.VolumeDown : AndroidKeyCode.DpadDown,
        Key.Left => ArrowMode == RemoteArrowMode.Media ? AndroidKeyCode.MediaRewind : AndroidKeyCode.DpadLeft,
        Key.Right => ArrowMode == RemoteArrowMode.Media ? AndroidKeyCode.MediaFastForward : AndroidKeyCode.DpadRight,

        // DpadCenter doubles as play/pause inside most Android TV video
        // players, so one keyevent covers both jobs without this side
        // needing to know which is wanted.
        Key.Enter or Key.Space => AndroidKeyCode.DpadCenter,

        Key.Back => AndroidKeyCode.Back,
        Key.H => AndroidKeyCode.Home,
        Key.M => AndroidKeyCode.VolumeMute,

        _ => null,
    };
}
