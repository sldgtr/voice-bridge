using System.Drawing.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace VoiceBridge.Client;

internal static class ChatWindowCapturer
{
    private const uint PW_RENDERFULLCONTENT = 2;
    private const uint GW_OWNER = 4;
    internal const int MaxPngBytes = 10 * 1024 * 1024;

    internal sealed record ChatFrame(string App, byte[] Png, string Hash);
    private sealed record ChatWindow(IntPtr Handle, string App, int Width, int Height);

    public static IReadOnlyList<ChatFrame> Capture(string? app, CancellationToken token)
    {
        var processApps = new Dictionary<uint, string>();
        foreach (var name in new[] { "Weixin", "WeChat", "QQ" })
        {
            var canonical = name == "WeChat" ? "Weixin" : name;
            if (app is not null && canonical != app) continue;
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process) processApps[(uint)process.Id] = canonical;
            }
        }

        var windows = new List<ChatWindow>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || IsIconic(handle) || GetWindow(handle, GW_OWNER) != IntPtr.Zero) return true;
            GetWindowThreadProcessId(handle, out uint pid);
            if (!processApps.TryGetValue(pid, out var canonical) || !GetWindowRect(handle, out var rect)) return true;
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width >= 360 && height >= 300) windows.Add(new ChatWindow(handle, canonical, width, height));
            return true;
        }, IntPtr.Zero);

        var frames = new List<ChatFrame>();
        foreach (var group in windows.GroupBy(window => window.App))
        {
            foreach (var window in group.OrderByDescending(window => (long)window.Width * window.Height))
            {
                token.ThrowIfCancellationRequested();
                if (CaptureWindow(window) is not { } frame) continue;
                frames.Add(frame);
                break;
            }
        }
        return frames;
    }

    private static ChatFrame? CaptureWindow(ChatWindow window)
    {
        using var bitmap = new Bitmap(window.Width, window.Height, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(bitmap);
        var hdc = graphics.GetHdc();
        try
        {
            if (!PrintWindow(window.Handle, hdc, PW_RENDERFULLCONTENT)) return null;
        }
        finally
        {
            graphics.ReleaseHdc(hdc);
        }

        // Some apps return success without rendering an occluded or unavailable surface.
        var reference = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        var uniform = true;
        for (var x = 1; x <= 8 && uniform; ++x)
        {
            for (var y = 1; y <= 8 && uniform; ++y)
                uniform = bitmap.GetPixel(x * bitmap.Width / 9, y * bitmap.Height / 9) == reference;
        }
        if (uniform) return null;

        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        var bytes = png.ToArray();
        return new ChatFrame(window.App, bytes, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr handle, uint command);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr handle, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr handle, IntPtr hdc, uint flags);
}
