using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using ReadyNetworkWatch.Core;
using ReadyNetworkWatch.Remote;

namespace ReadyNetworkWatch.UI;

/// <summary>
/// The window process: tray icon, dashboard and desktop widget. It always runs with the user's normal rights, even
/// when the engine it talks to (over the local web server) is elevated for full capture. That keeps software KVMs,
/// input tools and on-screen keyboards working while a Ready Network Watch window has focus.
/// </summary>
internal sealed class AppHost : ApplicationContext
{
    public EngineClient Client { get; }
    /// <summary>The engine's settings as last read. Change them with <see cref="Patch"/>; the engine saves them.</summary>
    public AppSettings Settings { get; private set; }
    public bool Demo { get; }
    public bool DevTools { get; }
    public bool Exiting { get; private set; }
    public EngineClient.Status? Status { get; private set; }
    /// <summary>A companion PC: a small status window and the tray icon, no dashboard or widget.</summary>
    public bool Companion { get; } = AppRole.IsCompanion;
    public string ProductName => Companion ? "Ready Network Watch Companion" : "Ready Network Watch";

    private readonly Control _marshal = new();
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _trayMenu, _widgetMenu;
    private readonly int _enginePid;
    private readonly bool _engineInProcess;
    private readonly DateTime _started = DateTime.UtcNow;
    private readonly CancellationTokenSource _cts = new();
    private DashboardForm? _dash;
    private WidgetForm? _widget;
    private Task<CoreWebView2Environment>? _env;
    private Icon? _lastTrayIcon;
    private bool _trayHintShown;
    private string? _balloonRoute;
    private int _pendingPatches;
    private Task _patchChain = Task.CompletedTask;
    private bool _updateCardShown;

    public AppHost(EngineClient client, AppSettings settings, bool demo, bool minimized, bool devTools, int enginePid, bool engineInProcess)
    {
        _marshal.CreateControl();
        _ = _marshal.Handle;
        Client = client;
        Settings = settings;
        Demo = demo;
        DevTools = devTools;
        _enginePid = enginePid;
        _engineInProcess = engineInProcess;
        LogReport.LearnNames(settings);

        _tray = new NotifyIcon { Icon = TrayArt.Tray(0, 0, false, false), Text = ProductName, Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowDashboard(null); };
        _tray.BalloonTipClicked += (_, _) => ShowDashboard(_balloonRoute ?? (Companion ? null : "#/alerts"));
        _trayMenu = NewMenu(BuildTrayMenu);
        _widgetMenu = NewMenu(BuildWidgetMenu);
        _tray.ContextMenuStrip = _trayMenu;

        if (!minimized && !Settings.StartMinimized) ShowDashboard(null);
        if (Settings.Widget.Visible && !Companion) ApplyWidget();
        _ = PollLoop();
    }

    public Task<CoreWebView2Environment> GetWebViewEnvironment()
    {
        _env ??= CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDir(Demo),
            new CoreWebView2EnvironmentOptions("--disable-features=msSmartScreenProtection"));
        return _env;
    }

    // ------------------------------------------------------------------ engine link

    private async Task PollLoop()
    {
        long since = -1;
        int failures = 0;
        while (!Exiting)
        {
            try
            {
                var r = await Client.Poll(since, since < 0 ? 0 : 1000, _cts.Token);
                if (failures > 0) Log.Info("Reconnected to the Ready Network Watch engine");
                failures = 0;
                since = r.Seq;
                Status = r.Status;
                UpdateTray();
                foreach (var cmd in r.Cmds) await Handle(cmd);
                // After an update (installed or not), the window opens on the Updates card, which says how it went.
                if (r.Status.UpdateCard && !_updateCardShown)
                {
                    _updateCardShown = true;
                    ShowDashboard(Companion ? null : "#/settings?focus=updates");
                    try { await Client.UpdateCardShown(); } catch { }
                }
            }
            catch when (Exiting) { break; }
            catch (Exception ex)
            {
                if (++failures == 1) Log.Warn("Lost contact with the Ready Network Watch engine: " + ex.Message);
                _tray.Text = "Ready Network Watch — not responding";
                if (!_engineInProcess && failures >= 5 && !EngineAlive()) { EngineGone(); return; }
                await Task.Delay(1000);
            }
        }
    }

    private bool EngineAlive()
    {
        try { using var p = Process.GetProcessById(_enginePid); return true; }
        catch (ArgumentException) { return false; }
        catch { return true; }
    }

    /// <summary>The engine process ended without being asked to (a crash, or ended in Task Manager).</summary>
    private void EngineGone()
    {
        Log.Warn("The Ready Network Watch engine has stopped");
        // Start over (through the sign-in task when there is one), unless it is failing right away.
        if (DateTime.UtcNow - _started > TimeSpan.FromMinutes(1))
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--after={Environment.ProcessId} --minimized") { UseShellExecute = false }); } catch { }
        ExitApp(notifyEngine: false);
    }

    private async Task Handle(JsonElement cmd)
    {
        string? S(string k) => cmd.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (S("cmd"))
        {
            case "show": ShowDashboard(S("route")); break;
            case "settings": await RefreshSettings(); break;
            case "alert": ShowAlert(S("title") ?? "", S("detail") ?? "", S("severity") ?? "warning", S("route")); break;
            case "openPath": OpenPath(S("path") ?? ""); break;
            case "openUrl": OpenUrl(S("url") ?? ""); break;
            case "restartAdmin": RestartElevated(); break;
            case "runSetup": RunSetup(S("path"), S("sha256"), S("args")); break;
            case "exit": ExitApp(notifyEngine: false); break;
        }
    }

    private async Task RefreshSettings()
    {
        if (_pendingPatches > 0) return;          // our own change is on its way back with the engine's answer
        try { SetSettings(await Client.GetSettings()); } catch (Exception ex) { Log.Warn("Could not read settings: " + ex.Message); }
    }

    private void SetSettings(AppSettings s)
    {
        Settings = s;
        ApplyWidget();
    }

    /// <summary>Saves a settings change through the engine (it owns settings.json). Callers update
    /// <see cref="Settings"/> first, so the change shows at once.</summary>
    public Task Patch(object patch)
    {
        _pendingPatches++;
        _patchChain = _patchChain.ContinueWith(async _ =>
        {
            AppSettings? result = null;
            try { result = await Client.PatchSettings(patch); }
            catch (Exception ex) { Log.Warn("Could not save settings: " + ex.Message); }
            Ui(() =>
            {
                if (--_pendingPatches == 0 && result != null) SetSettings(result);
            });
        }, TaskScheduler.Default).Unwrap();
        return _patchChain;
    }

    // ------------------------------------------------------------------ tray & menus

    private ContextMenuStrip NewMenu(Action<ContextMenuStrip> build)
    {
        var m = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), ShowImageMargin = false, ShowCheckMargin = true };
        m.Opening += (_, _) => build(m);
        build(m);
        return m;
    }

    private ToolStripMenuItem Item(string text, Action onClick, bool? check = null, bool bold = false, ContextMenuStrip? m = null)
    {
        var i = new ToolStripMenuItem(text, null, (_, _) => onClick());
        if (check != null) i.Checked = check.Value;
        if (bold && m != null) i.Font = new Font(m.Font, FontStyle.Bold);
        return i;
    }

    private void BuildTrayMenu(ContextMenuStrip m)
    {
        m.Items.Clear();
        if (Companion) { BuildCompanionMenu(m); return; }
        m.Items.Add(Item("Open dashboard", () => ShowDashboard(null), bold: true, m: m));
        foreach (var (label, route) in new[] { ("World map", "#/map"), ("Connections", "#/live"), ("Apps", "#/apps"), ("Reports", "#/reports"), ("Alerts", "#/alerts") })
            m.Items.Add(Item("    " + label, () => ShowDashboard(route)));
        m.Items.Add(new ToolStripSeparator());

        var widget = new ToolStripMenuItem("Desktop widget");
        widget.DropDown.Renderer = m.Renderer;
        widget.DropDownItems.Add(Item("Show widget", () => SetWidgetVisible(!Settings.Widget.Visible), Settings.Widget.Visible));
        widget.DropDownItems.Add(new ToolStripSeparator());
        foreach (var i in WidgetItems()) widget.DropDownItems.Add(i);
        m.Items.Add(widget);

        var paused = Status?.Paused == true;
        m.Items.Add(Item(paused ? "Resume capture" : "Pause capture", () => _ = Client.Action(paused ? "resume" : "pause")));
        if (Status is { Elevated: false, Demo: false })
            m.Items.Add(Item("Restart as administrator (full capture)", RestartElevated));
        m.Items.Add(Item("Updates and about", () => ShowDashboard("#/settings?focus=updates")));
        m.Items.Add(Item("Save logs…", SaveLogs));
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(Item("Exit Ready Network Watch", () => ExitApp()));
    }

    /// <summary>The companion's tray menu: its window, pairing, pause, exit.</summary>
    private void BuildCompanionMenu(ContextMenuStrip m)
    {
        m.Items.Add(Item("Open Ready Network Watch Companion", () => ShowDashboard(null), bold: true, m: m));
        m.Items.Add(Item("Pair with a PC…", () => { _ = Client.Companion("pair"); ShowDashboard(null); }));
        m.Items.Add(new ToolStripSeparator());
        var paused = Status?.Paused == true;
        m.Items.Add(Item(paused ? "Resume monitoring" : "Pause monitoring", () => _ = Client.Action(paused ? "resume" : "pause")));
        if (Status is { Elevated: false, Demo: false })
            m.Items.Add(Item("Restart as administrator (full capture)", RestartElevated));
        m.Items.Add(Item("Save logs…", SaveLogs));
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(Item("Exit Ready Network Watch Companion", () => ExitApp()));
    }

    private WidgetTarget? _menuTarget;
    private string? _menuPc;          // the PC the widget shows when its menu opened (null: unknown, this PC)
    private bool _menuRemote;

    /// <summary>A dashboard route on the PC the widget shows, so the dashboard opens on that PC.</summary>
    private string OnPc(string route) =>
        string.IsNullOrEmpty(_menuPc) ? route : $"{route}{(route.Contains('?') ? '&' : '?')}pc={Uri.EscapeDataString(_menuPc)}";

    private void BuildWidgetMenu(ContextMenuStrip m)
    {
        m.Items.Clear();
        if (_menuTarget is { } t)
        {
            // Right-clicked a server: hide it (or the app talking to it) everywhere from now on.
            // On a paired PC's view the exclusions go to that PC (the engine passes them on).
            var head = new ToolStripMenuItem(Trim((t.DeviceName is { Length: > 0 } dn ? dn + ": " : "") + (t.Host ?? t.Ip), 48)) { Enabled = false };
            m.Items.Add(head);
            m.Items.Add(Item($"Exclude this address ({t.Ip})", () => Exclude("ip", t.Ip, t.Host ?? t.Ip, t.Device)));
            if (!string.IsNullOrEmpty(t.HostRule) && t.HostRule != t.Ip)
                m.Items.Add(Item($"Exclude {Trim(t.HostRule, 40)} (any address)", () => Exclude("host", t.HostRule, t.HostRule, t.Device)));
            if (!string.IsNullOrEmpty(t.App))
                m.Items.Add(Item($"Exclude the app {Trim(t.AppName ?? t.App, 36)}", () => Exclude("app", t.App, t.AppName ?? t.App, t.Device)));
            if (!string.IsNullOrEmpty(t.Org))
                m.Items.Add(Item($"Exclude everything from {Trim(t.Org, 36)}", () => Exclude("org", t.Org, t.Org, t.Device)));
            if (!string.IsNullOrEmpty(t.Cc))
                m.Items.Add(Item($"Exclude everything in {Trim(t.Country ?? t.Cc, 36)}", () => Exclude("country", t.Cc, t.Country ?? t.Cc, t.Device)));
            m.Items.Add(Item("Open in dashboard", () => ShowDashboard(OnPc($"#/map?ip={Uri.EscapeDataString(t.Ip)}"))));
            m.Items.Add(new ToolStripSeparator());
        }
        m.Items.Add(Item("Open dashboard", () => ShowDashboard(_menuRemote ? OnPc("#/map") : null), bold: true, m: m));
        m.Items.Add(Item("Exclusion list…", () => ShowDashboard(OnPc("#/settings?focus=exclusions"))));
        m.Items.Add(new ToolStripSeparator());
        foreach (var i in WidgetItems()) m.Items.Add(i);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(Item("Hide widget", () => SetWidgetVisible(false)));
        m.Items.Add(Item("Exit Ready Network Watch", () => ExitApp()));
    }

    /// <summary>Adds a server address, host name or app to the exclusion list (the engine owns it).</summary>
    private void Exclude(string kind, string value, string label, string? device = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // A paired PC may only allow viewing, or be offline: say so rather than doing nothing.
                if (await Client.Action("exclude", new() { ["kind"] = kind, ["value"] = value, ["label"] = label }, device) is { } why)
                    Ui(() => { _balloonRoute = "#/map"; _tray.ShowBalloonTip(6000, "Not excluded", why, ToolTipIcon.Warning); });
            }
            catch (Exception ex) { Log.Warn("Could not add to the exclusion list: " + ex.Message); }
        });
    }

    /// <summary>The widget's options: what it shows, where it sits.</summary>
    private IEnumerable<ToolStripItem> WidgetItems()
    {
        var w = Settings.Widget;
        yield return Toggle("Show map", w.ShowMap ?? true, v => (x => x.ShowMap = v, new { showMap = v }));
        yield return Toggle("Show traffic speed", w.ShowSpeed ?? true, v => (x => x.ShowSpeed = v, new { showSpeed = v }));
        yield return Toggle("Show data used this month", w.ShowUsage ?? true, v => (x => x.ShowUsage = v, new { showUsage = v }));
        yield return Toggle("Show open connections", w.ShowConnections ?? true, v => (x => x.ShowConnections = v, new { showConnections = v }));
        yield return Toggle("Show most data sent (top 5)", w.ShowSent ?? false, v => (x => x.ShowSent = v, new { showSent = v }));
        yield return Toggle("Show most data received (top 5)", w.ShowReceived ?? false, v => (x => x.ShowReceived = v, new { showReceived = v }));
        yield return new ToolStripSeparator();
        foreach (var (label, mode) in new[] { ("Pinned on top", "top"), ("Normal window", "normal"), ("On desktop (behind windows)", "desktop") })
            yield return Item(label, () => SetWidget(x => x.Mode = mode, new { mode }), w.Mode == mode);
        yield return new ToolStripSeparator();
        yield return Item("Reset size and position", () => SetWidget(x => { x.X = x.Y = -1; x.W = WidgetSettings.DefaultW; x.H = WidgetSettings.DefaultH; },
            new { x = -1, y = -1, w = WidgetSettings.DefaultW, h = WidgetSettings.DefaultH }));
    }

    private ToolStripMenuItem Toggle(string text, bool on, Func<bool, (Action<WidgetSettings> change, object patch)> make) =>
        Item(text, () => { var (change, patch) = make(!on); SetWidget(change, patch); }, on);

    /// <summary>Changes widget settings: applied at once here, saved through the engine.</summary>
    public void SetWidget(Action<WidgetSettings> change, object patch)
    {
        change(Settings.Widget);
        ApplyWidget();
        _ = Patch(new { widget = patch });
    }

    public void SetWidgetVisible(bool show) => SetWidget(w => w.Visible = show, new { visible = show });

    public void ShowWidgetMenu(Point screenPoint, WidgetTarget? target = null, string? pc = null, bool remote = false) => Ui(() =>
    {
        _menuTarget = target;
        _menuPc = pc;
        _menuRemote = remote;
        _widgetMenu.Show(screenPoint);
    });

    private void UpdateTray()
    {
        var s = Status;
        if (s == null) return;
        var icon = TrayArt.Tray(s.Down, s.Up, s.Paused, s.Mode == "polling");
        _tray.Icon = icon;
        _lastTrayIcon?.Dispose();
        _lastTrayIcon = icon;
        var text = $"{ProductName}{(s.Demo ? " (demo)" : "")}\n↓ {Fmt.Rate(s.Down)}   ↑ {Fmt.Rate(s.Up)}";
        if (Companion)
        {
            // Always say who can see this PC's traffic, so sharing is never hidden.
            text += s.Pairing != null ? $"\nPairing code: {s.Pairing}"
                : string.IsNullOrEmpty(s.Shared) ? "\nNot shared with any PC yet" : $"\nShared with {Trim(s.Shared, 40)}";
            if (s.Paused) text += "\nPaused";
        }
        else foreach (var a in s.Top) text += $"\n{Trim(a.Name, 22)}: {Fmt.Rate(a.Rate)}";
        _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    private void ShowAlert(string title, string detail, string severity, string? route = null)
    {
        // A paired PC's alert opens the dashboard on that PC's alerts.
        _balloonRoute = Companion ? null : route ?? "#/alerts";
        _tray.ShowBalloonTip(6000, title, string.IsNullOrEmpty(detail) ? " " : detail,
            severity is "serious" or "critical" ? ToolTipIcon.Error : severity == "info" ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    /// <summary>
    /// Starts an update installer the engine downloaded and verified (Download and install). It is checked again here
    /// while held open, so it can't be swapped between the check and the start. Windows asks for administrator rights;
    /// once Setup has them it sets this process's close event (<see cref="UpdateService.CloseEventName"/>), and Ready
    /// Network Watch closes (the engine too). At the end Setup opens it again. If Setup ends without asking (the
    /// administrator prompt was declined, or it stopped first), Ready Network Watch keeps running and says why.
    /// </summary>
    private void RunSetup(string? path, string? sha256, string? args)
    {
        _ = Task.Run(async () =>
        {
            FileStream? hold = null;
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) throw new FileNotFoundException("The downloaded installer is missing.");
                hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(hold));
                if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The downloaded installer changed after it was checked, so it wasn't run.");
                using var close = new EventWaitHandle(false, EventResetMode.ManualReset, UpdateService.CloseEventName(Environment.ProcessId));
                Process? setup;
                try
                {
                    setup = Process.Start(new ProcessStartInfo(path, $"{args} /UPDATEPID={Environment.ProcessId}".Trim()) { UseShellExecute = true });
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    await Client.UpdateResult("declined");   // "No" at the administrator prompt
                    return;
                }
                if (setup == null) throw new InvalidOperationException("Setup could not be started.");
                using (setup)
                {
                    await Client.UpdateResult("started", null, setup.Id);
                    Log.Info($"Started Setup for the update (process {setup.Id})");
                    using var stopWaiting = new CancellationTokenSource();
                    var asked = WaitAsync(close, stopWaiting.Token);
                    var ended = setup.WaitForExitAsync();
                    if (await Task.WhenAny(asked, ended) == asked)
                    {
                        Log.Info("Setup asked Ready Network Watch to close for the update");
                        try { await Client.UpdateResult("closing"); } catch { }
                        ExitApp(notifyEngine: true, waitForEngine: true);
                        return;
                    }
                    stopWaiting.Cancel();
                    int code = -1;
                    try { code = setup.ExitCode; } catch (InvalidOperationException) { }
                    var detail = code is 7 or 8 ? GitHubUpdates.DescribeSetupExit(code, GitHubUpdates.SetupLogPath(path))
                        : $"Setup ended before it started installing, for example because Windows' administrator prompt was declined (code {code}).";
                    await Client.UpdateResult("failed", detail);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Could not start the update installer: " + ex.Message);
                try { await Client.UpdateResult("failed", ex.Message); } catch { }
            }
            finally { hold?.Dispose(); }
        });
    }

    // ------------------------------------------------------------------ logs

    private bool _savingLogs;

    /// <summary>
    /// Save logs…: asks where, writes the log and a summary there as one text file, and says where it went. That is
    /// all it does: nothing is sent anywhere. Works without the engine too, since its problems are in the log as well.
    /// </summary>
    public void SaveLogs() => _marshal.BeginInvoke(async () =>
    {
        if (_savingLogs || Exiting) return;
        _savingLogs = true;
        IWin32Window? owner = _dash is { IsDisposed: false, Visible: true } ? _dash : null;
        try
        {
            string file;
            using (var dlg = new SaveFileDialog
            {
                Title = "Save logs", FileName = LogReport.FileName, Filter = "Text file (*.txt)|*.txt", DefaultExt = "txt",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), AddToRecent = false,
            })
            {
                if (dlg.ShowDialog(owner) != DialogResult.OK) return;
                file = dlg.FileName;
            }
            await WriteLogs(file);
            MessageBox.Show(owner, $"The logs were saved to:\n\n{file}\n\nPersonal details in it are masked.", "Save logs", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            Log.Error("Saving the logs failed", ex);
            MessageBox.Show(owner, "The logs could not be saved:\n\n" + ex.Message, "Save logs", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _savingLogs = false; }
    });

    private async Task WriteLogs(string file)
    {
        var facts = new List<LogFact>();
        try { facts.AddRange(await Client.LogFacts()); }
        catch (Exception ex) { facts.Add(new("Engine", "not answering: " + ex.Message)); }
        facts.Add(new("Windows shown by", _engineInProcess ? "the engine's process" : "their own process"));
        facts.Add(new("Screens", string.Join(", ", Screen.AllScreens.Select(x => $"{x.Bounds.Width} × {x.Bounds.Height}{(x.Primary ? " (main)" : "")}")) + $", scaling {_marshal.DeviceDpi * 100 / 96}%"));
        string webView;
        try { webView = CoreWebView2Environment.GetAvailableBrowserVersionString() ?? "not found"; } catch (Exception ex) { webView = "not found: " + ex.Message; }
        facts.Add(new("WebView2", "version " + webView));
        await Task.Run(() =>
        {
            LogReport.LearnNames(Settings);
            File.WriteAllText(file, LogReport.Build(facts, Log.Files), new System.Text.UTF8Encoding(true));
        });
        Log.Info("Logs saved to a file");
    }

    private static Task WaitAsync(WaitHandle handle, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ThreadPool.RegisterWaitForSingleObject(handle, (_, timedOut) => { if (!timedOut) done.TrySetResult(); }, null, Timeout.Infinite, true);
        ct.Register(() => { wait.Unregister(null); done.TrySetCanceled(); });
        return done.Task;
    }

    public void ShowTrayHintOnce()
    {
        if (_trayHintShown) return;
        _trayHintShown = true;
        _balloonRoute = null;
        _tray.ShowBalloonTip(3000, $"{ProductName} is still monitoring", "It keeps running in the notification area. Right-click the icon to exit.", ToolTipIcon.Info);
    }

    // ------------------------------------------------------------------ windows (callable from any thread)

    private void Ui(Action a)
    {
        if (_marshal.IsDisposed) return;
        if (_marshal.InvokeRequired) _marshal.BeginInvoke(a); else a();
    }

    public void ShowDashboard(string? route) => Ui(() =>
    {
        if (Exiting) return;
        if (_dash == null || _dash.IsDisposed)
        {
            _dash = new DashboardForm(this);
            if (route != null) _dash.Navigate(route);
            _dash.Show();
        }
        else
        {
            if (!_dash.Visible) _dash.Show();
            if (_dash.WindowState == FormWindowState.Minimized) _dash.WindowState = FormWindowState.Normal;
            _dash.Activate();
            if (route != null) _dash.Navigate(route);
        }
    });

    private void ApplyWidget() => Ui(() =>
    {
        if (Exiting || Companion) return;
        if (Settings.Widget.Visible)
        {
            if (_widget == null || _widget.IsDisposed) _widget = new WidgetForm(this);
            _widget.ApplySettings();
            if (!_widget.Visible) _widget.Show();
        }
        else if (_widget?.Visible == true) _widget.HideWidget();
    });

    public void RestartElevated() => Ui(() =>
    {
        try
        {
            // The new copy waits for this one (and a separate engine) to exit before it starts.
            var after = _engineInProcess ? $"{Environment.ProcessId}" : $"{_enginePid},{Environment.ProcessId}";
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--after={after}") { UseShellExecute = true, Verb = "runas" });
            ExitApp();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The user declined the UAC prompt: keep running in limited mode.
        }
    });

    public void OpenPath(string path) => Ui(() =>
    {
        try
        {
            if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch (Exception ex) { Log.Error("Open path failed", ex); }
    });

    public void OpenUrl(string url)
    {
        // The one Windows Settings page the app links to (Wi-Fi names are hidden while location access is off).
        if (url == "ms-settings:privacy-location")
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception ex) { Log.Error("Open settings failed", ex); }
            return;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http")) return;
        if (u.IsLoopback) return;
        try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Open URL failed", ex); }
    }

    /// <summary>
    /// Closes the windows and, unless the engine asked for this, tells the engine to stop too. For an update
    /// (<paramref name="waitForEngine"/>), it also waits for an engine in another process to end, since Setup waits for
    /// this process before it replaces the program.
    /// </summary>
    public void ExitApp(bool notifyEngine = true, bool waitForEngine = false) => Ui(async () =>
    {
        if (Exiting) return;
        Exiting = true;
        try { _dash?.Close(); } catch { }
        try { _widget?.Close(); } catch { }
        _tray.Visible = false;
        try { await _patchChain.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }   // e.g. the dashboard's size and place
        if (notifyEngine) try { await Client.Action("exit").WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        if (waitForEngine && !_engineInProcess)
        {
            try
            {
                using var engine = Process.GetProcessById(_enginePid);
                if (!await Task.Run(() => engine.WaitForExit(20000))) Log.Warn("The engine did not stop within 20 seconds for the update");
            }
            catch (ArgumentException) { }                            // already gone
            catch (Exception ex) { Log.Warn("Could not wait for the engine to stop: " + ex.Message); }
        }
        _cts.Cancel();
        _tray.Dispose();
        ExitThread();
    });
}

/// <summary>
/// The server a widget right-click was on: its address and name, the name to offer as a host rule (only one an app
/// looked up, not a reverse-DNS name), and the app shown talking to it.
/// </summary>
internal sealed record WidgetTarget(string Ip, string? Host, string? HostRule, string? App, string? AppName,
    string? Org = null, string? Cc = null, string? Country = null, string? Device = null, string? DeviceName = null);
