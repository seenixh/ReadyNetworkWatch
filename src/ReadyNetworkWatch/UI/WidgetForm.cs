using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.UI;

/// <summary>
/// Small frameless desktop widget: live speeds, a mini world map and the busiest open connections, each of which can
/// be turned off. Resize it by dragging an edge or corner; pin it to keep it on top, or let it sit behind windows.
/// </summary>
internal sealed class WidgetForm : Form
{
    private readonly AppHost _host;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private TipForm? _tip;
    private WidgetSettings W => _host.Settings.Widget;

    public WidgetForm(AppHost host)
    {
        _host = host;
        Text = "Ready Network Watch widget";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(0x16, 0x18, 0x1d);
        Icon = TrayArt.AppIcon(32);
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);
        ApplySettings();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80;          // WS_EX_TOOLWINDOW: no taskbar button, not in Alt+Tab
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    private float DpiScale => DeviceDpi / 96f;

    private void ApplyLimits()
    {
        float k = DpiScale;
        MinimumSize = new Size((int)(WidgetSettings.MinW * k), (int)(WidgetSettings.MinH * k));
        MaximumSize = new Size((int)(WidgetSettings.MaxW * k), (int)(WidgetSettings.MaxH * k));
    }

    public void ApplySettings()
    {
        ApplyLimits();
        float k = DpiScale;
        var size = new Size((int)Math.Round(W.W * k), (int)Math.Round(W.H * k));
        var loc = new Point(W.X, W.Y);
        var wa = Screen.PrimaryScreen!.WorkingArea;
        if (W.X < 0 || !Screen.AllScreens.Any(s => s.WorkingArea.Contains(new Rectangle(loc, new Size(40, 40)))))
            loc = new Point(wa.Right - size.Width - 16, wa.Bottom - size.Height - 16);
        // Only move or resize when the saved place differs (rounding aside), not when our own save comes back.
        var want = new Rectangle(loc, size);
        if (Math.Abs(want.X - Left) > 2 || Math.Abs(want.Y - Top) > 2 || Math.Abs(want.Width - Width) > 2 || Math.Abs(want.Height - Height) > 2)
            Bounds = want;
        TopMost = W.Mode == "top";
        if (W.Mode == "desktop" && IsHandleCreated) SendToBottom();
        PostSettings();
    }

    private void PostSettings() => PostToPage(new
    {
        cmd = "settings", mode = W.Mode, pinned = W.Mode == "top",
        showMap = W.ShowMap ?? true, showSpeed = W.ShowSpeed ?? true, showConnections = W.ShowConnections ?? true,
        showSent = W.ShowSent ?? false, showReceived = W.ShowReceived ?? false, showUsage = W.ShowUsage ?? true,
    });

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeWin.RoundCorners(Handle);
        NativeWin.BorderColor(Handle, 0x00453d3a);   // COLORREF (BGR) of #3a3d45
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyLimits();
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            await _web.EnsureCoreWebView2Async(await _host.GetWebViewEnvironment());
            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = _host.DevTools;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.WebMessageReceived += OnMessage;
            core.ProcessFailed += (_, a) => Log.Error($"Widget: a WebView2 process failed ({a.ProcessFailedKind}, {a.Reason}, exit code {a.ExitCode})");
            core.Navigate(_host.Client.Url("widget.html"));
        }
        catch (Exception ex) { Log.Error("Widget WebView2 init failed", ex); }
    }

    private void PostToPage(object msg)
    {
        try { _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(msg)); } catch { }
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            switch (root.GetProperty("cmd").GetString())
            {
                case "drag": HideTip(); NativeWin.Drag(Handle); break;
                case "resize": HideTip(); NativeWin.Resize(Handle, root.GetProperty("edge").GetString() ?? ""); break;
                case "menu":
                {
                    HideTip();
                    // Right-clicking a server (a list row or a map dot) adds "exclude" choices for it.
                    WidgetTarget? target = null;
                    if (root.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.Object)
                    {
                        string? S(string k) => t.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                        if (S("ip") is { Length: > 0 } ip) target = new WidgetTarget(ip, S("host"), S("hostRule"), S("app"), S("appName"), S("org"), S("cc"), S("country"), S("device"), S("deviceName"));
                    }
                    // The PC the widget shows (a paired PC, or this one): the dashboard opens on it.
                    var pc = root.TryGetProperty("pc", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                    var remote = root.TryGetProperty("remote", out var rm) && rm.ValueKind == JsonValueKind.True;
                    _host.ShowWidgetMenu(Cursor.Position, target, pc, remote);
                    break;
                }
                case "open":
                    HideTip();
                    _host.ShowDashboard(root.TryGetProperty("route", out var r) ? r.GetString() : null);
                    break;
                case "pin":
                {
                    var mode = W.Mode == "top" ? "normal" : "top";
                    _host.SetWidget(x => x.Mode = mode, new { mode });
                    break;
                }
                case "tip":
                    if (root.TryGetProperty("show", out var show) && show.GetBoolean()) ShowTip(root);
                    else HideTip();
                    break;
                case "ready": PostSettings(); break;
            }
        }
        catch (Exception ex) { Log.Warn("Widget message failed: " + ex.Message); }
    }

    /// <summary>The hover card goes beside the widget, lined up with the hovered dot (x, y in page pixels).</summary>
    private void ShowTip(JsonElement msg)
    {
        if (!Visible) return;
        float k = DpiScale;
        double x = msg.TryGetProperty("x", out var vx) ? vx.GetDouble() : 0, y = msg.TryGetProperty("y", out var vy) ? vy.GetDouble() : 0;
        var anchor = PointToScreen(new Point((int)(x * k), (int)(y * k)));
        _tip ??= new TipForm();
        _tip.ShowFor(msg, Bounds, anchor, k);
    }

    private void HideTip() => _tip?.HideTip();

    public void HideWidget()
    {
        HideTip();
        Hide();
    }

    private void SendToBottom() =>
        NativeWin.SetWindowPos(Handle, NativeWin.HWND_BOTTOM, 0, 0, 0, 0, NativeWin.SWP_NOMOVE | NativeWin.SWP_NOSIZE | NativeWin.SWP_NOACTIVATE);

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case NativeWin.WM_WINDOWPOSCHANGING when W.Mode == "desktop":
            {
                var wp = Marshal.PtrToStructure<NativeWin.WINDOWPOS>(m.LParam);
                wp.hwndInsertAfter = NativeWin.HWND_BOTTOM;
                wp.flags &= ~NativeWin.SWP_NOZORDER;
                Marshal.StructureToPtr(wp, m.LParam, false);
                break;
            }
            case NativeWin.WM_MOVING:
            {
                // Snap to the edges of the work area when within 18px.
                var rc = Marshal.PtrToStructure<NativeWin.RECT>(m.LParam);
                var wa = Screen.FromPoint(new Point(rc.Left, rc.Top)).WorkingArea;
                int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top, snap = (int)(18 * DeviceDpi / 96f);
                if (Math.Abs(rc.Left - wa.Left) < snap) { rc.Left = wa.Left; rc.Right = rc.Left + w; }
                if (Math.Abs(wa.Right - rc.Right) < snap) { rc.Right = wa.Right; rc.Left = rc.Right - w; }
                if (Math.Abs(rc.Top - wa.Top) < snap) { rc.Top = wa.Top; rc.Bottom = rc.Top + h; }
                if (Math.Abs(wa.Bottom - rc.Bottom) < snap) { rc.Bottom = wa.Bottom; rc.Top = rc.Bottom - h; }
                Marshal.StructureToPtr(rc, m.LParam, false);
                break;
            }
            case NativeWin.WM_EXITSIZEMOVE:
            {
                float k = DpiScale;
                int lw = (int)Math.Round(Width / k), lh = (int)Math.Round(Height / k);
                W.X = Left; W.Y = Top; W.W = lw; W.H = lh;
                _ = _host.Patch(new { widget = new { x = Left, y = Top, w = lw, h = lh } });
                break;
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !_host.Exiting)
        {
            e.Cancel = true;
            _host.SetWidgetVisible(false);
            return;
        }
        HideTip();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _web.Dispose(); _tip?.Dispose(); }
        base.Dispose(disposing);
    }
}
