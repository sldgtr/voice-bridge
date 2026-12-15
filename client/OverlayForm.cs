using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace VoiceBridge.Client;

internal sealed class OverlayForm : Form
{
    private const int ExStyle = -20;
    private const int ExTransparent = 0x20;
    private const int ExToolWindow = 0x80;
    private const int ExNoActivate = 0x08000000;
    private const int WmNcLButtonDown = 0x00A1;
    private static readonly Color KeyColor = Color.FromArgb(239, 5, 229);
    private readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent };
    private bool clickThrough;
    private bool positioned;

    public OverlayForm()
    {
        Text = "VoiceBridge 字幕";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = KeyColor;
        TransparencyKey = KeyColor;
        Size = new Size(780, 128);
        Controls.Add(view);
        _ = Handle;
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= ExToolWindow | ExNoActivate;
            if (clickThrough) parameters.ExStyle |= ExTransparent;
            return parameters;
        }
    }

    public Task InitializeAsync(CoreWebView2Environment environment, string ui, AppController controller) =>
        WebUi.InitializeAsync(view, environment, ui, "overlay.html", message => controller.HandleAsync(message, true),
            controller.ReportUiError);

    public void Apply(ClientConfig config)
    {
        // Layered window transparency uses the color key. WebView CSS handles opacity.
        Opacity = 1.0;
        clickThrough = config.OverlayClickThrough;
        if (IsHandleCreated)
        {
            var current = GetWindowLong(Handle, ExStyle);
            var next = clickThrough ? current | ExTransparent : current & ~ExTransparent;
            if (next != current) SetWindowLong(Handle, ExStyle, next);
        }
        if (config.OverlayVisible != Visible)
        {
            if (!config.OverlayVisible)
            {
                Hide();
                return;
            }
            if (!positioned)
            {
                var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
                Location = new Point(screen.Left + (screen.Width - Width) / 2, screen.Bottom - Height - 32);
                positioned = true;
            }
            Show();
        }
    }

    public void StartDrag()
    {
        if (!clickThrough && Visible && (Control.MouseButtons & MouseButtons.Left) != 0)
        {
            ReleaseCapture();
            SendMessage(Handle, WmNcLButtonDown, new IntPtr(2), IntPtr.Zero);
        }
    }

    public void Post(string json) => WebUi.Post(view, json);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wparam, IntPtr lparam);
}
