using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using ReadyNetworkWatch.Core;
using ReadyNetworkWatch.UI;

namespace ReadyNetworkWatch;

/// <summary>
/// Ready Network Watch runs as up to two processes:
///  • the engine (capture, history, local web server), elevated when it can be, for full capture;
///  • the window process (tray icon, dashboard, widget), always with the user's normal rights, because Windows
///    keeps ordinary programs such as software KVMs from reaching elevated windows.
/// In limited mode (not elevated) both live in one process.
///
/// Launch rules (no arguments, e.g. the Start menu):
///  1. a window process is running → bring its dashboard forward;
///  2. an engine is running without one → become its window process;
///  3. elevated (the sign-in task, "Restart as administrator") → run the engine, start the window process through
///     the shell (unelevated);
///  4. the elevated sign-in task exists → start it (no permission prompt) and let it take over;
///  5. otherwise → limited mode, one process.
/// </summary>
internal static class Program
{
    private sealed record Names(string EngineMutex, string UiMutex, string ShowEvent)
    {
        public static Names For(bool demo)
        {
            var b = demo ? @"Local\ReadyNetworkWatch.Demo" : @"Local\ReadyNetworkWatch";
            // A test copy with its own data folder (--data-dir) runs beside the normal one.
            if (AppPaths.DevDataDir is { } dir)
                b += "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dir.ToLowerInvariant())))[..12];
            return new Names(b, b + ".UI", b + ".Show");
        }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--make-icon") { IconWriter.Write(args[1]); return; }
        if (args.Length == 2 && args[0] == "--render-tray") { IconWriter.RenderTray(args[1]); return; }
        // Checks of the update logic (no network): --test-updates=<report file>; the exit code is the number that failed.
        if (args.Length == 1 && args[0].StartsWith("--test-updates=", StringComparison.OrdinalIgnoreCase))
        {
            Environment.ExitCode = UpdateSelfTest.Run(args[0][15..].Trim('"'));
            return;
        }
        // Checks that personal details are masked in the log and the saved log file: --test-logs=<report file>.
        if (args.Length == 1 && args[0].StartsWith("--test-logs=", StringComparison.OrdinalIgnoreCase))
        {
            Environment.ExitCode = LogSelfTest.Run(args[0][12..].Trim('"'));
            return;
        }
        AppPaths.Ensure();
        // Setup: take Windows' 3-day limit and battery conditions off the sign-in task it just made (see Startup.FixTask).
        if (args.Length == 1 && args[0].StartsWith("--fix-startup-task", StringComparison.OrdinalIgnoreCase))
        {
            var task = args[0].Length > 19 && args[0][18] == '=' ? args[0][19..] : null;
            Environment.ExitCode = (task == null ? Startup.FixTask() : Startup.FixTask(task)) ? 0 : 1;
            return;
        }
        bool Flag(string f) => args.Contains(f, StringComparer.OrdinalIgnoreCase);
        string? Arg(string name) => args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..];
        bool demo = Flag("--demo"), minimized = Flag("--minimized"), devTools = Flag("--devtools");
        // Setup opens Ready Network Watch again with this after an update it was started for (installed or not).
        bool afterUpdate = Flag("--after-update");
        var names = Names.For(demo);
        // A test copy's programs (Setup, and the copy it opens again) keep to its data folder.
        if (AppPaths.DevDataDir is { } testData) Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, testData);

        Application.ThreadException += (_, e) => Log.Error("UI thread exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error("Unobserved task exception", e.Exception); e.SetObserved(); };

        // When restarting (elevated, or after the engine stopped), wait for the previous copies to exit first.
        var after = Arg("--after");
        foreach (var p in (after ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(p, out var pid)) try { using var old = Process.GetProcessById(pid); old.WaitForExit(15000); } catch { }

        if (Flag("--ui"))
        {
            Log.Role = "ui";
            int.TryParse(Arg("--port"), out var port);
            int.TryParse(Arg("--engine-pid"), out var enginePid);
            RunWindows(names, port, Arg("--token"), enginePid, demo, minimized, devTools);
            return;
        }

        if (MutexExists(names.UiMutex)) { if (!minimized) SignalShow(names.ShowEvent, allowForeground: true); return; }
        if (MutexExists(names.EngineMutex)) { Log.Role = "ui"; RunWindows(names, 0, null, 0, demo, minimized, devTools); return; }

        if (Flag("--engine") || Capture.EtwCaptureSource.IsElevated())
        {
            RunEngine(names, demo, minimized, devTools, afterUpdate);
            return;
        }

        // The elevated sign-in task (the installer's "full capture" option, or Settings → Start with Windows while
        // running as administrator) gives full capture with no permission prompt: start it and let it take over.
        // A test copy (its own data folder) never starts the installed copy's task.
        if (!demo && after == null && !Flag("--no-task") && AppPaths.DevDataDir == null && Startup.State() == "task" && Startup.RunTask())
        {
            for (var i = 0; i < 100; i++)                    // up to 25 s for the engine and its window process
            {
                Thread.Sleep(250);
                if (minimized ? EventExists(names.ShowEvent) : SignalShow(names.ShowEvent, allowForeground: true)) return;
            }
            if (MutexExists(names.UiMutex) || MutexExists(names.EngineMutex))
            {
                Log.Warn("The sign-in task started Ready Network Watch, but its window did not appear in time");
                return;
            }
            Log.Info("Sign-in task did not start Ready Network Watch; continuing in limited mode");
        }

        RunSingleProcess(names, demo, minimized, devTools, afterUpdate);
    }

    // ------------------------------------------------------------------ roles

    /// <summary>Engine only (normally elevated); the windows run in a normal process started through the shell.</summary>
    private static void RunEngine(Names names, bool demo, bool minimized, bool devTools, bool afterUpdate)
    {
        Log.Role = "engine";
        var mutex = TryOwn(names.EngineMutex, out var first);
        if (!first) { SignalShow(names.ShowEvent, allowForeground: true); return; }
        Log.Start($"Starting the engine{(demo ? " (demo)" : "")}");
        using var host = new EngineHost(demo, minimized, afterUpdate);
        if (!Start(host)) return;
        // Sign-in tasks made before 1.6.1 stop the engine after 3 days and on battery power: lift that once.
        if (!demo && host.Engine.Elevated && AppPaths.DevDataDir == null) ThreadPool.QueueUserWorkItem(_ => Startup.FixTask());

        bool StartUi(bool min) => ShellLauncher.Start(Environment.ProcessPath!, host.UiArgs(min, devTools), AppContext.BaseDirectory);
        if (StartUi(minimized))
        {
            host.RunHeadless(() => StartUi(true));
            Log.Info("The engine is closing");
        }
        else
        {
            // No shell to start it through (Explorer not running): show the windows from here instead.
            Log.Warn("Could not start the window process through the shell; showing windows from the engine process");
            var own = TryOwn(names.UiMutex, out _);
            RunUi(names, new EngineClient(host.Web.Port, host.Settings.Token), demo, minimized, devTools, Environment.ProcessId, inProcess: true);
            GC.KeepAlive(own);
        }
        GC.KeepAlive(mutex);
    }

    /// <summary>Limited mode: engine and windows in this one (unelevated) process.</summary>
    private static void RunSingleProcess(Names names, bool demo, bool minimized, bool devTools, bool afterUpdate)
    {
        var mutex = TryOwn(names.EngineMutex, out var first);
        if (!first) { SignalShow(names.ShowEvent, allowForeground: true); return; }
        var uiMutex = TryOwn(names.UiMutex, out _);
        Log.Start($"Starting in limited mode, engine and windows in one process{(demo ? " (demo)" : "")}");
        using var host = new EngineHost(demo, minimized, afterUpdate);
        if (!Start(host)) return;
        RunUi(names, new EngineClient(host.Web.Port, host.Settings.Token), demo, minimized, devTools, Environment.ProcessId, inProcess: true);
        GC.KeepAlive(mutex); GC.KeepAlive(uiMutex);
    }

    /// <summary>Window process for an engine running in another process.</summary>
    private static void RunWindows(Names names, int port, string? token, int enginePid, bool demo, bool minimized, bool devTools)
    {
        var mutex = TryOwn(names.UiMutex, out var first);
        if (!first) { if (!minimized) SignalShow(names.ShowEvent, allowForeground: false); return; }
        if (port == 0 || string.IsNullOrEmpty(token))
        {
            // Started by hand while an engine runs on its own: find it from the files it writes.
            (port, enginePid) = ReadSession(demo);
            token = ReadToken();
            if (port == 0 || token == null) { Log.Warn("No running engine found to attach the windows to"); return; }
        }
        Log.Start($"Starting the windows (engine process {enginePid}, port {port})");
        RunUi(names, new EngineClient(port, token), demo, minimized, devTools, enginePid, inProcess: false);
        GC.KeepAlive(mutex);
    }

    private static bool Start(EngineHost host)
    {
        try { host.StartAsync().GetAwaiter().GetResult(); return true; }
        catch (Exception ex)
        {
            Log.Error("Startup failed", ex);
            MessageBox.Show("Ready Network Watch could not start:\n\n" + ex.Message, "Ready Network Watch", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private static void RunUi(Names names, EngineClient client, bool demo, bool minimized, bool devTools, int enginePid, bool inProcess)
    {
        ApplicationConfiguration.Initialize();
        var settings = Task.Run(() => client.WaitForEngine(TimeSpan.FromSeconds(30))).GetAwaiter().GetResult();
        if (settings == null)
        {
            Log.Error("The Ready Network Watch engine did not answer");
            MessageBox.Show("Ready Network Watch could not reach its capture engine.", "Ready Network Watch", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var app = new AppHost(client, settings, demo, minimized, devTools, enginePid, inProcess);

        // A second launch signals this event so we bring the dashboard forward.
        var ev = CreateShowEvent(names.ShowEvent);
        new Thread(() =>
        {
            while (ev.WaitOne()) { if (app.Exiting) break; app.ShowDashboard(null); }
        }) { IsBackground = true, Name = "ShowSignal" }.Start();

        Application.Run(app);
        Log.Info("The windows are closed");
        client.Dispose();
    }

    // ------------------------------------------------------------------ helpers

    private static (int port, int pid) ReadSession(bool demo)
    {
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(AppPaths.SessionFile(demo)));
            return (d.RootElement.GetProperty("port").GetInt32(), d.RootElement.GetProperty("pid").GetInt32());
        }
        catch { return (0, 0); }
    }

    private static string? ReadToken()
    {
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(AppPaths.SettingsFile));
            return d.RootElement.GetProperty("token").GetString();
        }
        catch { return null; }
    }

    private static Mutex? TryOwn(string name, out bool first)
    {
        try { return new Mutex(true, name, out first); }
        catch (UnauthorizedAccessException) { first = false; return null; }   // an elevated copy owns it
    }

    private static bool MutexExists(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }                 // exists, owned by an elevated copy
        catch { return false; }
    }

    private static bool EventExists(string name)
    {
        try { if (EventWaitHandle.TryOpenExisting(name, out var ev)) { ev.Dispose(); return true; } } catch { }
        return false;
    }

    private static bool SignalShow(string name, bool allowForeground)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var ev)) return false;
            // This process was started by the user, so it may hand the right to come to the front to the window process.
            if (allowForeground) NativeWin.AllowSetForegroundWindow(NativeWin.ASFW_ANY);
            using (ev) ev.Set();
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// The "show the window" event, owned by the window process. Grant this user (and SYSTEM / Administrators) access
    /// explicitly so a launch at either privilege level can signal it.
    /// </summary>
    private static EventWaitHandle CreateShowEvent(string name)
    {
        try
        {
            var me = WindowsIdentity.GetCurrent().User!.Value;
            var sec = new EventWaitHandleSecurity();
            sec.SetSecurityDescriptorSddlForm($"D:(A;;0x1F0003;;;{me})(A;;0x1F0003;;;SY)(A;;0x1F0003;;;BA)");
            return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, sec);
        }
        catch (Exception ex)
        {
            Log.Error("Could not create the show event with explicit access; using defaults", ex);
            return new EventWaitHandle(false, EventResetMode.AutoReset, name);
        }
    }
}
