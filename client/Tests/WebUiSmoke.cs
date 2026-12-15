using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using VoiceBridge.Client;

internal static class WebUiSmoke
{
    public static async Task RunAsync()
    {
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new Form { ShowInTaskbar = false, Opacity = 0, Width = 1000, Height = 700 };
                using var view = new WebView2 { Dock = DockStyle.Fill };
                form.Controls.Add(view);
                form.Shown += async (_, _) =>
                {
                    var folder = Path.Combine(Path.GetTempPath(), "voicebridge-webview-test-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
                        await CheckPage("index.html", "refresh_devices", view, environment);
                        // The second page uses its own native controller and window, just like the product.
                        using var overlayView = new WebView2 { Dock = DockStyle.Fill };
                        form.Controls.Add(overlayView);
                        overlayView.BringToFront();
                        await CheckPage("overlay.html", "overlay_action", overlayView, environment);
                        finished.TrySetResult(true);
                    }
                    catch (Exception error) { finished.TrySetException(error); }
                    finally { form.Close(); }
                };
                Application.Run(form);
            }
            catch (Exception error) { finished.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(25));
    }

    private static async Task CheckPage(string page, string command, WebView2 view, CoreWebView2Environment environment)
    {
        var initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await WebUi.InitializeAsync(view, environment, WebUi.FindUi(), page, message =>
        {
            switch (message.String("cmd"))
            {
                case "get_init_state": initialized.TrySetResult(true); break;
                case var actual when actual == command: received.TrySetResult(message.Clone()); break;
            }
            return Task.CompletedTask;
        }, error =>
        {
            initialized.TrySetException(error);
            received.TrySetException(error);
        });
        await initialized.Task.WaitAsync(TimeSpan.FromSeconds(7));
        var script = page == "index.html"
            ? "document.querySelector('#btn-refresh-apps').click()"
            : "document.querySelector('#ov-toggle-master').click()";
        await view.CoreWebView2.ExecuteScriptAsync(script);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await view.CoreWebView2.ExecuteScriptAsync(
            "window.chrome.webview.addEventListener('message', e => window.fixture = JSON.parse(e.data).event)");
        WebUi.Post(view, "{\"event\":\"fixture_round_trip\",\"data\":{}}");
        for (var i = 0; i < 30; i++)
        {
            var result = await view.CoreWebView2.ExecuteScriptAsync("window.fixture");
            if (result == "\"fixture_round_trip\"") return;
            await Task.Delay(40);
        }
        throw new InvalidOperationException("WebView2 did not receive the host's JSON-string event for " + page);
    }
}
