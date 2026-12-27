using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.UI;

internal sealed class DashboardForm : Form
{
    private readonly AppHost _host;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private bool _ready;
    private string? _pendingRoute;

    public DashboardForm(AppHost host)
    {
        _host = host;
        Text = host.ProductName + (host.Demo ? " — demo data" : "");
        Icon = TrayArt.AppIcon(64);
        BackColor = Color.FromArgb(0x0f, 0x10, 0x13);
        MinimumSize = host.Companion ? new Size(460, 520) : new Size(900, 600);
        StartPosition = FormStartPosition.Manual;
        var b = host.Settings.Dashboard;
        var wa = Screen.PrimaryScreen!.WorkingArea;
        if (host.Companion)
        {
            // The companion's window is a small status page, always opened at its usual size.
            var w = Math.Min(620, wa.Width - 40); var h = Math.Min(820, wa.Height - 40);
            Bounds = new Rectangle(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);
        }
        else if (b != null && b.W > 400 && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(b.X, b.Y, b.W, b.H))))
        {
            Bounds = new Rectangle(b.X, b.Y, b.W, b.H);
            if (b.Maximized) WindowState = FormWindowState.Maximized;
        }
        else
        {
            var w = Math.Min(1500, wa.Width - 80); var h = Math.Min(940, wa.Height - 80);
            Bounds = new Rectangle(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);
        }
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeWin.UseDarkTitleBar(Handle, true);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            await _web.EnsureCoreWebView2Async(await _host.GetWebViewEnvironment());
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = _host.DevTools;
            core.Settings.AreDefaultContextMenusEnabled = _host.DevTools;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.NewWindowRequested += (_, a) => { a.Handled = true; _host.OpenUrl(a.Uri); };
            core.WebMessageReceived += OnMessage;
            core.ProcessFailed += (_, a) => Log.Error($"Dashboard: a WebView2 process failed ({a.ProcessFailedKind}, {a.Reason}, exit code {a.ExitCode})");
            core.NavigationCompleted += (_, _) =>
            {
                _ready = true;
                if (_pendingRoute != null) { Navigate(_pendingRoute); _pendingRoute = null; }
            };
            core.Navigate(_host.Companion ? _host.Client.Url("companion.html", _pendingRoute ?? "")
                : _host.Client.Url("index.html", _pendingRoute ?? "#/map"));
            _pendingRoute = null;
        }
        catch (Exception ex)
        {
            Log.Error("Dashboard WebView2 init failed", ex);
            MessageBox.Show(this, "The dashboard needs the Microsoft Edge WebView2 Runtime.\n\n" + ex.Message +
                $"\n\nYou can also open it in your browser:\n{_host.Client.Url(_host.Companion ? "companion.html" : "index.html")}", _host.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public void Navigate(string route)
    {
        if (!_ready || _web.CoreWebView2 == null) { _pendingRoute = route; return; }
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { cmd = "route", route }));
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var cmd = doc.RootElement.GetProperty("cmd").GetString();
            if (cmd == "openUrl" && doc.RootElement.TryGetProperty("url", out var u)) _host.OpenUrl(u.GetString() ?? "");
            else if (cmd == "saveLogs") _host.SaveLogs();
        }
        catch { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        SaveBounds();
        if (e.CloseReason == CloseReason.UserClosing && _host.Settings.CloseToTray && !_host.Exiting)
        {
            e.Cancel = true;
            Hide();
            _host.ShowTrayHintOnce();
            return;
        }
        base.OnFormClosing(e);
    }

    private void SaveBounds()
    {
        if (_host.Companion) return;
        var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        var b = new WindowBounds { X = r.X, Y = r.Y, W = r.Width, H = r.Height, Maximized = WindowState == FormWindowState.Maximized };
        _host.Settings.Dashboard = b;
        _ = _host.Patch(new { dashboard = b });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _web.Dispose();
        base.Dispose(disposing);
    }
}
