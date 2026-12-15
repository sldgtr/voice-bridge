using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace VoiceBridge.Client;

internal static class WebUi
{
    public const string Hostname = "app.voicebridge.local";
    private const int CommandLimit = 128 * 1024;
    private const int CloneUploadCommandLimit = CommandLimit + ((AppController.CloneFileLimit + 2) / 3) * 4;

    public static string FindUi()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var ui = Path.Combine(directory.FullName, "ui");
            if (File.Exists(Path.Combine(ui, "index.html")) && File.Exists(Path.Combine(ui, "overlay.html"))) return ui;
        }
        throw new DirectoryNotFoundException("找不到 ui\\index.html 和 ui\\overlay.html，请保留便携目录的完整结构。");
    }

    public static async Task InitializeAsync(WebView2 view, CoreWebView2Environment environment, string ui, string page,
        Func<JsonElement, Task> handle, Action<Exception> reportError)
    {
        await view.EnsureCoreWebView2Async(environment);
        var core = view.CoreWebView2;
        var address = $"https://{Hostname}/{page}";
        core.SetVirtualHostNameToFolderMapping(Hostname, ui, CoreWebView2HostResourceAccessKind.Allow);
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.NewWindowRequested += (_, request) => request.Handled = true;
        core.NavigationStarting += (_, request) => request.Cancel = request.Uri != address;
        core.FrameNavigationStarting += (_, request) => request.Cancel = true;
        core.WebMessageReceived += async (_, message) =>
        {
            if (message.Source != address) return;
            try
            {
                string data;
                try { data = message.TryGetWebMessageAsString(); }
                catch (ArgumentException) { data = message.WebMessageAsJson; }
                if (data.Length > CloneUploadCommandLimit) throw new ArgumentException("界面指令超过上传大小上限。");
                using var json = JsonDocument.Parse(data);
                if (data.Length > CommandLimit && json.RootElement.String("cmd") is not ("clone_voice_file" or "clone_uploaded_voice"))
                    throw new ArgumentException("界面指令超过 128 KiB。");
                await handle(json.RootElement);
            }
            catch (Exception error) { reportError(error); }
        };
        core.Navigate(address);
    }

    public static void Post(WebView2 view, string json)
    {
        if (view.IsDisposed || view.CoreWebView2 is null) return;
        try { view.CoreWebView2.PostWebMessageAsString(json); }
        catch (InvalidOperationException) { }
        catch (System.Runtime.InteropServices.COMException) { }
    }
}

internal sealed class MainForm : Form
{
    private readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(15, 20, 31) };
    private readonly NotifyIcon tray;
    private readonly ToolStripMenuItem masterItem;
    private readonly ToolStripMenuItem overlayItem;
    private OverlayForm? overlay;
    private AppController? controller;
    private bool exitRequested;
    private bool trayTipShown;

    public MainForm()
    {
        Text = "VoiceBridge";
        Icon = SystemIcons.Application;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1260, 850);
        MinimumSize = new Size(820, 560);
        Controls.Add(view);

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开 VoiceBridge", null, (_, _) => RestoreWindow());
        masterItem = new ToolStripMenuItem("切换麦克风同传", null, (_, _) => controller?.ToggleSpeak());
        overlayItem = new ToolStripMenuItem("显示或隐藏字幕", null, (_, _) => controller?.ToggleOverlay());
        menu.Items.Add(masterItem);
        menu.Items.Add(overlayItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 VoiceBridge", null, (_, _) =>
        {
            exitRequested = true;
            Close();
        });
        tray = new NotifyIcon { Icon = Icon, Text = "VoiceBridge", ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => RestoreWindow();
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized) MinimizeToTray();
        };
        Shown += async (_, _) => await StartAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            var ui = WebUi.FindUi();
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VoiceBridge", "WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            if (IsDisposed) return;
            overlay = new OverlayForm();
            controller = new AppController(this, overlay);
            await WebUi.InitializeAsync(view, environment, ui, "index.html", message => controller.HandleAsync(message, false),
                controller.ReportUiError);
            await overlay.InitializeAsync(environment, ui, controller);
            if (!IsDisposed) controller.Start();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            StartupError("电脑尚未安装 Microsoft Edge WebView2 Runtime。安装 Evergreen Runtime 后重新打开客户端。");
        }
        catch (Exception error) { StartupError(error.Message); }
    }

    private void StartupError(string message)
    {
        if (IsDisposed) return;
        MessageBox.Show(this, message, "VoiceBridge 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        exitRequested = true;
        Close();
    }

    private void MinimizeToTray()
    {
        Hide();
        if (trayTipShown) return;
        trayTipShown = true;
        tray.ShowBalloonTip(2500, "VoiceBridge 仍在运行", "双击托盘图标恢复窗口，右键可以退出。", ToolTipIcon.Info);
    }

    private void RestoreWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    public void Post(string json) => WebUi.Post(view, json);

    public void SetTrayState(bool speak, bool overlayVisible)
    {
        masterItem.Checked = speak;
        overlayItem.Checked = overlayVisible;
        tray.Text = speak ? "VoiceBridge · 麦克风同传已启用" : "VoiceBridge · 麦克风同传已暂停";
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (!exitRequested && args.CloseReason == CloseReason.UserClosing)
        {
            args.Cancel = true;
            MinimizeToTray();
        }
        base.OnFormClosing(args);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            controller?.Dispose();
            overlay?.Dispose();
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Dispose();
        }
        base.Dispose(disposing);
    }
}
