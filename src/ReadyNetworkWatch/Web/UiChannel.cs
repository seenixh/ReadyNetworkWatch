using System.Text.Json.Nodes;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Web;

/// <summary>
/// The engine's side of the link to the window process (tray icon, dashboard, widget).
/// The engine can run elevated for full capture, but its windows must not: Windows keeps ordinary programs
/// (software KVMs such as ReadyKVM, input tools, on-screen keyboards) from reaching elevated windows, so they stop
/// working while one has focus. So the windows live in a normal process that polls /api/ui/poll, and everything
/// the engine wants shown or opened is queued here.
/// </summary>
public sealed class UiChannel : IUiBridge
{
    private readonly AppSettings _settings;
    private readonly object _gate = new();
    private readonly List<(long seq, JsonObject cmd)> _queue = new();
    private long _seq;
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastPollTicks;

    /// <summary>Raised when something asks Ready Network Watch to quit (tray menu, dashboard, uninstaller).</summary>
    public event Action? ExitRequested;

    public UiChannel(AppSettings settings)
    {
        _settings = settings;
        AppSettings.Saved += () => Post("settings");
    }

    /// <summary>When a window process last asked for commands (UTC), or null if none has yet.</summary>
    public DateTime? LastPoll => Interlocked.Read(ref _lastPollTicks) is var t and > 0 ? new DateTime(t, DateTimeKind.Utc) : null;

    public void Post(string cmd, JsonObject? args = null)
    {
        var o = args ?? new JsonObject();
        o["cmd"] = cmd;
        TaskCompletionSource s;
        lock (_gate)
        {
            // Repeated "settings" nudges carry no data: one pending is enough.
            if (cmd == "settings" && _queue.Count > 0 && _queue[^1].cmd["cmd"]?.GetValue<string>() == "settings") return;
            _queue.Add((++_seq, o));
            if (_queue.Count > 100) _queue.RemoveRange(0, _queue.Count - 100);
            s = _signal;
            _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        s.TrySetResult();
    }

    /// <summary>Commands after <paramref name="since"/>, waiting up to <paramref name="waitMs"/> for one to arrive.
    /// since &lt; 0 starts a new listener: it gets the current position and no backlog.</summary>
    public async Task<(long seq, List<JsonObject> cmds)> Wait(long since, int waitMs, CancellationToken ct)
    {
        Interlocked.Exchange(ref _lastPollTicks, DateTime.UtcNow.Ticks);
        Task wait;
        lock (_gate)
        {
            if (since < 0) return (_seq, new());
            var pending = _queue.Where(q => q.seq > since).Select(q => (JsonObject)q.cmd.DeepClone()).ToList();
            if (pending.Count > 0 || waitMs <= 0) return (_seq, pending);
            wait = _signal.Task;
        }
        try { await wait.WaitAsync(TimeSpan.FromMilliseconds(waitMs), ct); } catch { }
        Interlocked.Exchange(ref _lastPollTicks, DateTime.UtcNow.Ticks);
        lock (_gate) return (_seq, _queue.Where(q => q.seq > since).Select(q => (JsonObject)q.cmd.DeepClone()).ToList());
    }

    public void Alert(AlertItem a)
    {
        if (!_settings.NotifyAlerts || a.Severity == "info") return;
        Post("alert", new JsonObject { ["title"] = a.Title, ["detail"] = a.Detail, ["severity"] = a.Severity });
    }

    // ------------------------------------------------------------------ IUiBridge

    public void ShowDashboard(string? route) => Post("show", new JsonObject { ["route"] = route });

    public void SetWidgetVisible(bool? visible)
    {
        _settings.Widget.Visible = visible ?? !_settings.Widget.Visible;
        _settings.Save();                       // the "settings" nudge makes the window process apply it
    }

    public void ApplyWidgetSettings() => Post("settings");
    public void RestartElevated() => Post("restartAdmin");
    public void OpenPath(string path) => Post("openPath", new JsonObject { ["path"] = path });
    public void OpenUrl(string url) => Post("openUrl", new JsonObject { ["url"] = url });

    public void ExitApp()
    {
        Post("exit");
        ExitRequested?.Invoke();
    }
}
