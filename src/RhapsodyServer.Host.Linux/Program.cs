using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using RhapsodyServer.Core;
using RhapsodyServer.Core.Web;

namespace RhapsodyServer.Host;

/// <summary>The Linux program. No window and no tray icon: one background process, opened through the app menu or `rhapsody-server`.</summary>
static class Program
{
    static async Task<int> Main(string[] args)
    {
        var a = LinuxHost.Parse(args);
        if (a.Error != null) { Console.Error.WriteLine(a.Error + "\n\n" + LinuxHost.HelpText); return 2; }
        try
        {
            return a.Command switch
            {
                HostCommand.Serve => await Serve(a),
                HostCommand.Open => await Open(),
                HostCommand.Stop => await Stop(),
                HostCommand.Status => Status(),
                HostCommand.Install => await Install(a),
                HostCommand.Uninstall => await Uninstall(),
                _ => Help()
            };
        }
        catch (Exception ex) { Console.Error.WriteLine("Rhapsody Server: " + ex.Message); return 1; }
    }

    static int Help() { Console.WriteLine(LinuxHost.HelpText); return 0; }

    static ServerPaths NewPaths() { var p = new ServerPaths(); p.EnsureCreated(); return p; }

    // ------------------------------------------------------------------ serve
    static async Task<int> Serve(HostArgs a)
    {
        var paths = NewPaths();
        using var instance = LinuxHost.InstanceLock.TryAcquire(LinuxHost.LockFile(paths));
        if (instance == null)
        {
            Console.WriteLine("Rhapsody Server is already running.");
            if (!a.NoOpen && LinuxHost.RunningUrl(paths) is { } running) OpenInBrowser(running);
            return 0;
        }

        using var stack = new Stack(paths);
        var backend = new StackBackend(stack, LinuxFolderPicker.IsAvailable ? new LinuxFolderPicker() : null);
        var dash = new DashboardServer(backend, stack.Settings.UiToken);
        dash.Start(stack.Settings.UiPort);
        LinuxHost.WriteRunning(paths, dash.OpenUrl, Environment.ProcessId);
        Console.WriteLine($"Rhapsody Server is running. Dashboard: {dash.Url}");

        stack.Supervisor.StateChanged += s =>
        {
            if (s.State == ServiceState.Crashed) Console.Error.WriteLine($"{s.Spec.Name} stopped unexpectedly. Open the dashboard to see its log.");
        };

        var stop = new TaskCompletionSource();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
        using var intr = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); });
        using var hup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, c => { c.Cancel = true; stop.TrySetResult(); });

        if (!a.NoOpen) OpenInBrowser(dash.OpenUrl);
        await stop.Task;

        Console.WriteLine("Stopping services...");
        LinuxHost.ClearRunning(paths);
        dash.Dispose();
        await stack.StopAllAsync();
        return 0;
    }

    // ------------------------------------------------------------------ open
    /// <summary>Opens the dashboard. If Rhapsody Server isn't running it is started first: through the user's background service when it is installed, otherwise as a detached process.</summary>
    static async Task<int> Open()
    {
        var paths = NewPaths();
        var url = LinuxHost.RunningUrl(paths);
        if (url == null)
        {
            await StartInBackground();
            for (var i = 0; i < 100 && url == null; i++) { await Task.Delay(200); url = LinuxHost.RunningUrl(paths); }
            if (url == null) { Console.Error.WriteLine("Rhapsody Server didn't start. Run 'rhapsody-server serve' in a terminal to see why."); return 1; }
        }
        OpenInBrowser(url);
        return 0;
    }

    static async Task StartInBackground()
    {
        var unit = XdgDirs.FromEnvironment().UnitFile;
        if (File.Exists(unit) && Platform.ProgramExists("systemctl"))
        {
            var r = await ProcessRunner.RunAsync("systemctl", new[] { "--user", "start", LinuxHost.UnitName }, timeout: TimeSpan.FromSeconds(20));
            if (r.Ok) return;
        }
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the program's own path.");
        // setsid gives it its own session, so closing the terminal or launcher that started it doesn't stop it.
        var psi = Platform.ProgramExists("setsid") ? new ProcessStartInfo("setsid") { ArgumentList = { "-f", exe, "serve", "--no-open" } } : new ProcessStartInfo(exe) { ArgumentList = { "serve", "--no-open" } };
        psi.UseShellExecute = false; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        Process.Start(psi)?.Dispose();
    }

    static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(Platform.OpenerProgram()!) { ArgumentList = { url }, UseShellExecute = false })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { Console.WriteLine("Open this address in your browser:\n" + url); }
    }

    // ------------------------------------------------------------------ stop / status
    static async Task<int> Stop()
    {
        var paths = NewPaths();
        if (LinuxHost.RunningUrl(paths) == null) { Console.WriteLine("Rhapsody Server isn't running."); return 0; }
        if (File.Exists(XdgDirs.FromEnvironment().UnitFile) && Platform.ProgramExists("systemctl"))
        {
            var active = await ProcessRunner.RunAsync("systemctl", new[] { "--user", "is-active", "--quiet", LinuxHost.UnitName });
            if (active.Ok) { await ProcessRunner.RunAsync("systemctl", new[] { "--user", "stop", LinuxHost.UnitName }, timeout: TimeSpan.FromSeconds(90)); Console.WriteLine("Stopped."); return 0; }
        }
        if (LinuxHost.RunningPid(paths) is { } pid) await ProcessRunner.RunAsync("kill", new[] { "-TERM", pid.ToString() });
        for (var i = 0; i < 300; i++)
        {
            if (LinuxHost.RunningUrl(paths) == null) { Console.WriteLine("Stopped."); return 0; }
            await Task.Delay(200);
        }
        Console.Error.WriteLine("It is taking a long time to stop. Its services may still be shutting down.");
        return 1;
    }

    static int Status()
    {
        var url = LinuxHost.RunningUrl(NewPaths());
        Console.WriteLine(url == null ? "Rhapsody Server isn't running." : "Rhapsody Server is running. Dashboard: " + url.Split('#')[0]);
        return url == null ? 3 : 0;
    }

    // ------------------------------------------------------------------ install / uninstall
    static byte[]? EmbeddedIcon()
    {
        using var s = typeof(Stack).Assembly.GetManifestResourceStream("assets/icon.png");
        if (s == null) return null;
        using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
    }

    static async Task<int> Install(HostArgs a)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the program's own path.");
        var dirs = XdgDirs.FromEnvironment();
        foreach (var f in LinuxHost.WriteInstallFiles(dirs, exe, EmbeddedIcon())) Console.WriteLine("Wrote " + f);

        async Task Try(string program, params string[] arguments)
        {
            if (!Platform.ProgramExists(program)) return;
            try { await ProcessRunner.RunAsync(program, arguments, timeout: TimeSpan.FromSeconds(30)); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        await Try("systemctl", "--user", "daemon-reload");
        if (a.Enable) { await Try("systemctl", "--user", "enable", "--now", LinuxHost.UnitName); Console.WriteLine("Rhapsody Server now starts when you log in."); }
        await Try("update-desktop-database", Path.GetDirectoryName(dirs.DesktopFile)!);
        await Try("xdg-mime", "default", "rhapsody-server.desktop", "x-scheme-handler/rhapsody");
        Console.WriteLine("Installed. Find \"Rhapsody Server\" in your applications menu" + (a.Enable ? "." : ", or run 'rhapsody-server install --enable' to start it at login."));
        return 0;
    }

    static async Task<int> Uninstall()
    {
        var dirs = XdgDirs.FromEnvironment();
        if (Platform.ProgramExists("systemctl"))
        {
            try { await ProcessRunner.RunAsync("systemctl", new[] { "--user", "disable", "--now", LinuxHost.UnitName }, timeout: TimeSpan.FromSeconds(90)); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        foreach (var f in LinuxHost.RemoveInstallFiles(dirs)) Console.WriteLine("Removed " + f);
        if (Platform.ProgramExists("systemctl")) try { await ProcessRunner.RunAsync("systemctl", new[] { "--user", "daemon-reload" }, timeout: TimeSpan.FromSeconds(20)); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        Console.WriteLine("Your sites and data were left where they are.");
        return 0;
    }
}
