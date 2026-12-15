using System.Runtime.InteropServices;

namespace VoiceBridge.Client;

internal sealed class GlobalHotkeyManager : NativeWindow, IDisposable
{
    private const int SpeakId = 1, OverlayId = 2;
    private const int HotkeyMessage = 0x0312;
    private const uint NoRepeat = 0x4000;
    public string? ActiveSpeakHotkey { get; private set; }
    public string? ActiveOverlayHotkey { get; private set; }
    public bool SpeakRegistered => ActiveSpeakHotkey is not null;
    public bool OverlayRegistered => ActiveOverlayHotkey is not null;
    public bool PttValid { get; private set; }
    private Hotkey ptt;
    public event Action? SpeakPressed;
    public event Action? OverlayPressed;

    private readonly record struct Hotkey(uint Modifiers, uint Key);

    public GlobalHotkeyManager() => CreateHandle(new CreateParams { Caption = "VoiceBridge hotkeys", Parent = new IntPtr(-3) });

    public void Configure(ClientConfig config)
    {
        UnregisterHotKey(Handle, SpeakId);
        UnregisterHotKey(Handle, OverlayId);
        (ActiveSpeakHotkey, ActiveOverlayHotkey) = RegisterBindings(config,
            (id, modifiers, key) => RegisterHotKey(Handle, id, modifiers, key));
        PttValid = TryParse(config.PttKey, out ptt);
    }

    internal static (string? Speak, string? Overlay) RegisterBindings(ClientConfig config, Func<int, uint, uint, bool> register)
    {
        var registered = new HashSet<Hotkey>();
        var speakAttempts = new HashSet<Hotkey>();
        var overlayAttempts = new HashSet<Hotkey>();
        string? TryRegister(int id, HashSet<Hotkey> attempted, params string[] candidates)
        {
            foreach (var text in candidates)
            {
                if (!TryParse(text, out var hotkey) || !attempted.Add(hotkey) || registered.Contains(hotkey))
                    continue;
                if (!register(id, hotkey.Modifiers | NoRepeat, hotkey.Key)) continue;
                registered.Add(hotkey);
                return text;
            }
            return null;
        }

        var speak = TryRegister(SpeakId, speakAttempts, config.HotkeySpeak);
        var overlay = TryRegister(OverlayId, overlayAttempts, config.HotkeyOverlay);
        speak ??= TryRegister(SpeakId, speakAttempts, ClientConfig.DefaultSpeakHotkey, "Alt+F10", "Ctrl+Shift+F10");
        overlay ??= TryRegister(OverlayId, overlayAttempts, ClientConfig.DefaultOverlayHotkey, "Alt+F11", "Ctrl+Shift+F11");
        return (speak, overlay);
    }

    public bool IsPttHeld() => PttValid && IsDown((int)ptt.Key)
        && ((ptt.Modifiers & 1) == 0 || IsDown(0x12))
        && ((ptt.Modifiers & 2) == 0 || IsDown(0x11))
        && ((ptt.Modifiers & 4) == 0 || IsDown(0x10))
        && ((ptt.Modifiers & 8) == 0 || IsDown(0x5B) || IsDown(0x5C));

    private static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private static bool TryParse(string text, out Hotkey result)
    {
        result = default;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        uint modifiers = 0;
        foreach (var modifier in parts[..^1])
        {
            var flag = modifier.ToLowerInvariant() switch
            {
                "ctrl" or "control" => 2u,
                "shift" => 4u,
                "alt" => 1u,
                "win" or "windows" => 8u,
                _ => 0u
            };
            if (flag == 0) return false;
            modifiers |= flag;
        }

        var textKey = parts[^1];
        var key = textKey.ToLowerInvariant() switch
        {
            "rightalt" => 0xA5u, "leftalt" => 0xA4u,
            "rightctrl" => 0xA3u, "leftctrl" => 0xA2u,
            "rightshift" => 0xA1u, "leftshift" => 0xA0u,
            _ => 0u
        };
        if (key == 0 && textKey.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            uint.TryParse(textKey[2..], System.Globalization.NumberStyles.HexNumber, null, out key);
        if (key == 0 && textKey.Length == 1 && textKey[0] is >= '0' and <= '9') key = textKey[0];
        if (key == 0 && uint.TryParse(textKey, out var virtualKey)) key = virtualKey;
        if (key == 0 && Enum.TryParse<Keys>(textKey, true, out var parsed)) key = (uint)parsed;
        if (key is 0 or > 254) return false;
        result = new Hotkey(modifiers, key);
        return true;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == HotkeyMessage)
        {
            if (message.WParam.ToInt32() == SpeakId) SpeakPressed?.Invoke();
            if (message.WParam.ToInt32() == OverlayId) OverlayPressed?.Invoke();
            return;
        }
        base.WndProc(ref message);
    }

    public void Dispose()
    {
        UnregisterHotKey(Handle, SpeakId);
        UnregisterHotKey(Handle, OverlayId);
        DestroyHandle();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
