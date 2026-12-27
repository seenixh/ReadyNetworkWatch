using System.Text.Json;
using ReadyNetworkWatch.Capture;
using ReadyNetworkWatch.Core;
using ReadyNetworkWatch.Enrichment;
using ReadyNetworkWatch.Remote;
using ReadyNetworkWatch.Web;

namespace ReadyNetworkWatch;

/// <summary>
/// The windowless half of Ready Network Watch: capture, history and the local web server.
/// It runs elevated for full capture; the tray icon, dashboard and widget run in a separate, normal process
/// (see <see cref="UiChannel"/> for why) or, in limited mode, in this same process.
/// </summary>
internal sealed class EngineHost : IDisposable
{
    public AppSettings Settings { get; }
    public TrafficEngine Engine { get; }
    public WebServer Web { get; }
    public UiChannel Ui { get; }
    public bool Minimized { get; }
    /// <summary>On a companion PC: shares this PC's traffic with the paired main app.</summary>
    public CompanionServer? Companion { get; }
    /// <summary>In the main app: the companion PCs it views.</summary>
    public DeviceManager? Devices { get; }
    /// <summary>New versions from GitHub Releases.</summary>
    public UpdateService Updates { get; }

    private readonly ManualResetEventSlim _exit = new();
    private EtwCaptureSource? _etw;
    private PollingCaptureSource? _poll;
    private DemoCaptureSource? _demo;
    private int _disposed;
    private DateTime _exitAt;

    /// <param name="afterUpdate">Setup opened Ready Network Watch again after an update it was started for.</param>
    public EngineHost(bool demo, bool minimized, bool afterUpdate = false)
    {
        Minimized = minimized;
        Settings = AppSettings.Load();
        LogReport.LearnNames(Settings);
        if (Settings.LogsMasked < 1 && Log.MaskOlderLines()) { Settings.LogsMasked = 1; Settings.Save(); }
        Engine = new TrafficEngine(Settings, new GeoIpService(), demo);
        Ui = new UiChannel(Settings);
        Web = new WebServer(Engine, Ui);
        Web.Updates = Updates = new UpdateService(Settings, Ui, demo, afterUpdate);
        Engine.AlertRaised += Ui.Alert;
        if (AppRole.IsCompanion) Web.Companion = Companion = new CompanionServer(Engine, Web, Ui);
        else
        {
            Web.Devices = Devices = new DeviceManager(Engine, Ui);
            Engine.OtherUsage = () => Devices.Any ? Devices.Usage() : null;
        }
        Ui.ExitRequested += () => { _exitAt = DateTime.UtcNow; _exit.Set(); };
    }

    public async Task StartAsync()
    {
        StartCapture();
        await Web.StartAsync();
        if (Companion != null)
        {
            // The local dashboard still works if the network side can't start (port in use): the companion window says why.
            try { await Companion.StartAsync(); }
            catch (Exception ex) { Log.Error("The companion's network server could not start", ex); }
        }
        File.WriteAllText(AppPaths.SessionFile(Engine.Demo), JsonSerializer.Serialize(new { port = Web.Port, pid = Environment.ProcessId, mode = Engine.Mode, elevated = Engine.Elevated }));
    }

    /// <summary>Arguments that point a window process at this engine.</summary>
    public string UiArgs(bool minimized, bool devTools) =>
        $"--ui --port={Web.Port} --token={Settings.Token} --engine-pid={Environment.ProcessId}"
        + (Engine.Demo ? " --demo" : "") + (minimized ? " --minimized" : "") + (devTools ? " --devtools" : "")
        + (AppRole.IsCompanion && !File.Exists(Path.Combine(AppContext.BaseDirectory, AppRole.MarkerFile)) ? " --companion" : "")
        + (AppPaths.DevDataDir is { } dir ? $" \"--data-dir={dir}\"" : "");

    /// <summary>Blocks until something asks Ready Network Watch to exit, starting the window process again if it goes away.</summary>
    public void RunHeadless(Func<bool> startUi)
    {
        var spawned = DateTime.UtcNow;
        var lastRespawn = DateTime.MinValue;
        int respawns = 0;
        while (!_exit.Wait(5000))
        {
            // The window process polls about once a second. If it has been silent for a while (it crashed or was
            // ended from Task Manager), start it again so the tray icon comes back. Give up after a few tries.
            var last = Ui.LastPoll ?? spawned;
            if (DateTime.UtcNow - last > TimeSpan.FromSeconds(45) && DateTime.UtcNow - lastRespawn > TimeSpan.FromMinutes(2) && respawns < 5)
            {
                Log.Warn("The Ready Network Watch window process stopped responding; starting it again");
                lastRespawn = spawned = DateTime.UtcNow;
                respawns++;
                startUi();
            }
        }
        // Let the window process pick up the "exit" command, so it closes rather than thinking the engine crashed.
        var until = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < until && (Ui.LastPoll ?? DateTime.MinValue) <= _exitAt) Thread.Sleep(100);
        Thread.Sleep(300);
    }

    private void StartCapture()
    {
        Engine.Elevated = EtwCaptureSource.IsElevated();
        if (Engine.Demo)
        {
            Engine.Mode = "demo";
            Engine.ModeDetail = "Showing generated sample traffic";
            _demo = new DemoCaptureSource(Engine);
            return;
        }
        if (Engine.Elevated)
        {
            try
            {
                _etw = new EtwCaptureSource(Engine);
                _etw.Start();
                Engine.Mode = "etw";
                Engine.ModeDetail = "Full capture: per-connection bytes via Windows event tracing";
                _poll = new PollingCaptureSource(Engine, primary: false);
                Log.Info("Capture: ETW");
                return;
            }
            catch (Exception ex)
            {
                Log.Error("ETW capture failed, falling back to polling", ex);
                _etw?.Dispose(); _etw = null;
                Engine.ModeDetail = "Event tracing unavailable (" + ex.Message + ") — showing connections only";
            }
        }
        else Engine.ModeDetail = "Limited mode: connections and totals only. Restart as administrator for per-app and per-host data volumes.";
        Engine.Mode = "polling";
        _poll = new PollingCaptureSource(Engine, primary: true);
        Log.Info("Capture: polling");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { _etw?.Dispose(); } catch { }
        try { _poll?.Dispose(); } catch { }
        try { _demo?.Dispose(); } catch { }
        try { Devices?.Dispose(); } catch { }
        try { Updates.Dispose(); } catch { }
        try { Companion?.DisposeAsync().AsTask().Wait(2000); } catch { }
        try { Engine.Dispose(); } catch { }
        try { Web.DisposeAsync().AsTask().Wait(2000); } catch { }
    }
}
