using System.Text;

namespace RhapsodyServer.Core;

public enum HostCommand { Open, Serve, Stop, Status, Install, Uninstall, Help }

public sealed record HostArgs(HostCommand Command, bool NoOpen = false, bool Enable = false, string? Error = null);

/// <summary>Where the Linux files go (XDG folders). A record so tests can point it at a temp folder.</summary>
public sealed record XdgDirs(string Config, string Data)
{
    public static XdgDirs FromEnvironment(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var home = env("HOME") is { Length: > 0 } h ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Pick(string key, params string[] fallback) => env(key) is { Length: > 0 } v && Path.IsPathRooted(v) ? v : Path.Combine(new[] { home }.Concat(fallback).ToArray());
        return new XdgDirs(Pick("XDG_CONFIG_HOME", ".config"), Pick("XDG_DATA_HOME", ".local", "share"));
    }

    public string UnitFile => Path.Combine(Config, "systemd", "user", "rhapsody-server.service");
    public string DesktopFile => Path.Combine(Data, "applications", "rhapsody-server.desktop");
    public string IconFile => Path.Combine(Data, "icons", "hicolor", "256x256", "apps", "rhapsody-server.png");
}

/// <summary>
/// The Linux program: one background process that owns the services and the dashboard, started from the app menu or at login.
/// There is no tray icon; the app-menu entry opens the dashboard in the browser. Everything here is plain logic, tested on any OS.
/// </summary>
public static class LinuxHost
{
    public const string UnitName = "rhapsody-server.service";

    // ---------------------------------------------------------------- command line
    public static HostArgs Parse(string[] args)
    {
        var cmd = HostCommand.Open; var noOpen = false; var enable = false; string? error = null;
        foreach (var a in args)
        {
            switch (a)
            {
                case "open" or "--open": cmd = HostCommand.Open; break;
                case "serve" or "--serve": cmd = HostCommand.Serve; break;
                case "stop": cmd = HostCommand.Stop; break;
                case "status": cmd = HostCommand.Status; break;
                case "install": cmd = HostCommand.Install; break;
                case "uninstall": cmd = HostCommand.Uninstall; break;
                case "help" or "--help" or "-h": cmd = HostCommand.Help; break;
                case "--no-open": noOpen = true; break;
                case "--enable": enable = true; break;
                default:
                    if (a.StartsWith("rhapsody://", StringComparison.OrdinalIgnoreCase)) { cmd = HostCommand.Open; break; }   // a rhapsody:// link from the browser
                    error = $"Unknown option: {a}"; break;
            }
        }
        return new HostArgs(cmd, noOpen, enable, error);
    }

    public const string HelpText = """
        Rhapsody Server

        rhapsody-server              Open the dashboard (starts Rhapsody Server first if it isn't running)
        rhapsody-server serve        Run in the foreground (what the background service does); --no-open skips the browser
        rhapsody-server stop         Stop the running Rhapsody Server and its services
        rhapsody-server status       Say whether it is running, and where the dashboard is
        rhapsody-server install      Add the app-menu entry and the background service for this user; --enable also starts it at login
        rhapsody-server uninstall    Remove them again (your sites and data are kept)
        """;

    // ---------------------------------------------------------------- one instance
    /// <summary>Holds the "I am the running one" lock for as long as it lives. The lock goes away with the process, so a crash never leaves a stale one.</summary>
    public sealed class InstanceLock : IDisposable
    {
        readonly FileStream _fs;
        InstanceLock(FileStream fs) { _fs = fs; }

        public static InstanceLock? TryAcquire(string lockFile)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lockFile)!);
            try { return new InstanceLock(new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException) { return null; }
        }

        public void Dispose() => _fs.Dispose();
    }

    public static string LockFile(ServerPaths p) => Path.Combine(p.Root, "host.lock");
    public static string UrlFile(ServerPaths p) => Path.Combine(p.Root, "host.url");
    public static string PidFile(ServerPaths p) => Path.Combine(p.Root, "host.pid");

    /// <summary>Records where the dashboard is and which process runs it. The address carries the access token, so only this user may read it.</summary>
    public static void WriteRunning(ServerPaths p, string url, int pid)
    {
        foreach (var (file, text) in new[] { (UrlFile(p), url), (PidFile(p), pid.ToString()) })
        {
            File.WriteAllText(file, text);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public static void ClearRunning(ServerPaths p)
    {
        foreach (var f in new[] { UrlFile(p), PidFile(p) }) try { File.Delete(f); } catch (IOException) { }
    }

    /// <summary>The dashboard address if another process is running Rhapsody Server right now, otherwise null.</summary>
    public static string? RunningUrl(ServerPaths p)
    {
        using var l = InstanceLock.TryAcquire(LockFile(p));
        if (l != null) return null;                       // we got the lock, so nobody else holds it
        try { return File.Exists(UrlFile(p)) ? File.ReadAllText(UrlFile(p)).Trim() : null; }
        catch (IOException) { return null; }
    }

    public static int? RunningPid(ServerPaths p)
    {
        try { return File.Exists(PidFile(p)) && int.TryParse(File.ReadAllText(PidFile(p)).Trim(), out var n) ? n : null; }
        catch (IOException) { return null; }
    }

    // ---------------------------------------------------------------- the files `install` writes
    /// <summary>Quotes one argument for a systemd ExecStart= line: double quotes, backslash escapes, and % doubled (systemd expands it).</summary>
    public static string SystemdQuote(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%").Replace("$", "$$") + "\"";

    public static string UnitText(string exe) => string.Join('\n', new[]
    {
        "[Unit]",
        "Description=Rhapsody Server (local development stack)",
        "After=network.target",
        "",
        "[Service]",
        "Type=simple",
        $"ExecStart={SystemdQuote(exe)} serve --no-open",
        "Restart=on-failure",
        "RestartSec=3",
        "TimeoutStopSec=60",          // stopping the services (MariaDB flushes its data) can take a moment
        "KillMode=mixed",             // SIGTERM to the app first; whatever is still around after the timeout is removed
        "",
        "[Install]",
        "WantedBy=default.target",
        ""
    });

    /// <summary>Quotes one argument for a .desktop Exec= line (Desktop Entry spec: double quotes; \ ` $ " escaped with a backslash; % doubled).</summary>
    public static string DesktopQuote(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$").Replace("%", "%%") + "\"";

    public static string DesktopText(string exe) => string.Join('\n', new[]
    {
        "[Desktop Entry]",
        "Type=Application",
        "Name=Rhapsody Server",
        "GenericName=Local development stack",
        "Comment=PHP, web server and database for local development",
        $"Exec={DesktopQuote(exe)} open %u",
        "Icon=rhapsody-server",
        "Terminal=false",
        "Categories=Development;WebDevelopment;",
        "Keywords=PHP;nginx;Apache;MariaDB;localhost;WAMP;XAMPP;",
        "MimeType=x-scheme-handler/rhapsody;",
        "StartupNotify=false",
        ""
    });

    /// <summary>Writes the app-menu entry, the icon and the background-service unit for this user. Returns the files written.</summary>
    public static IReadOnlyList<string> WriteInstallFiles(XdgDirs dirs, string exe, byte[]? icon)
    {
        var written = new List<string>();
        void Put(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            written.Add(path);
        }
        Put(dirs.UnitFile, Encoding.UTF8.GetBytes(UnitText(exe)));
        Put(dirs.DesktopFile, Encoding.UTF8.GetBytes(DesktopText(exe)));
        if (icon is { Length: > 0 }) Put(dirs.IconFile, icon);
        return written;
    }

    public static IReadOnlyList<string> RemoveInstallFiles(XdgDirs dirs)
    {
        var gone = new List<string>();
        foreach (var f in new[] { dirs.UnitFile, dirs.DesktopFile, dirs.IconFile })
            if (File.Exists(f)) { File.Delete(f); gone.Add(f); }
        return gone;
    }
}
