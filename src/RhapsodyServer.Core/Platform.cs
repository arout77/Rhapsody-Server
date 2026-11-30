using System.Diagnostics;

namespace RhapsodyServer.Core;

/// <summary>
/// The few places where the operating system changes what Rhapsody Server does. Everything else is shared code.
/// Methods that build a command (rather than run it) are pure, so each OS's behaviour is unit-tested on any machine.
/// </summary>
public static class Platform
{
    /// <summary>Tests only: true makes the code behave as it does on Windows, false as on Linux, null = the real OS. Lets every OS's paths be tested anywhere.</summary>
    public static bool? Pretend { get; set; }

    public static bool IsWindows => Pretend ?? OperatingSystem.IsWindows();
    public static bool IsLinux => Pretend is { } p ? !p : OperatingSystem.IsLinux();
    public static bool IsMac => OperatingSystem.IsMacOS();

    /// <summary>True where the hosts file can't be edited by a normal user and the person has to grant access once.</summary>
    public static bool HostsNeedsGrant => IsWindows || IsLinux || IsMac;

    /// <summary>Where Rhapsody Server keeps its files when RHAPSODY_SERVER_HOME isn't set.</summary>
    public static string DefaultHome(Func<string, string?>? env = null, bool? windows = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (windows ?? IsWindows)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RhapsodyServer");
        var home = env("HOME") is { Length: > 0 } h ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var data = env("XDG_DATA_HOME") is { Length: > 0 } x && Path.IsPathRooted(x) ? x : Path.Combine(home, ".local", "share");
        return Path.Combine(data, "rhapsody-server");
    }

    // ---- the hosts file
    public static string HostsPath(bool? windows = null) =>
        (windows ?? IsWindows)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts")
            : "/etc/hosts";

    /// <summary>
    /// The command that lets the current user edit the hosts file from then on. Windows: icacls with one UAC prompt.
    /// Linux: an ACL entry for just this user, through pkexec (a normal graphical password prompt). The file's owner and mode stay as they were.
    /// </summary>
    public static (string Exe, string[] Args, bool Elevate) HostsGrantCommand(string path, string user, bool? windows = null, bool setfaclAvailable = true)
    {
        if (windows ?? IsWindows)
            return ("icacls", new[] { path, "/grant", $"{Environment.UserDomainName}\\{user}:M" }, true);
        if (!IsSafeUserName(user)) throw new ArgumentException("Unexpected user name.");
        return setfaclAvailable
            ? ("pkexec", new[] { "setfacl", "-m", $"u:{user}:rw", path }, false)
            : ("pkexec", new[] { "chown", user, path }, false);
    }

    /// <summary>Linux user names are letters, digits, dot, dash, underscore. Anything else would be an odd thing to hand to a privileged command.</summary>
    public static bool IsSafeUserName(string? user) =>
        !string.IsNullOrEmpty(user) && user.Length <= 64 && user.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    // ---- ports below 1024
    public const string PortSysctl = "net.ipv4.ip_unprivileged_port_start";

    /// <summary>The lowest port a normal user may listen on (Linux default 1024). 0 where there is no such limit.</summary>
    public static int UnprivilegedPortStart()
    {
        try { return int.Parse(File.ReadAllText("/proc/sys/net/ipv4/ip_unprivileged_port_start").Trim()); }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException) { return IsLinux ? 1024 : 0; }
    }

    public static bool PortsNeedGrant(IEnumerable<int> ports, int unprivilegedStart) => ports.Any(p => p < unprivilegedStart);

    /// <summary>
    /// One-time, through pkexec: lets normal users listen from <paramref name="lowest"/> up (80 for http, so 80 and 443 both work) and keeps it across reboots.
    /// The script is fixed text; the number is the only thing that varies and is checked.
    /// </summary>
    public static (string Exe, string[] Args, bool Elevate) PortsGrantCommand(int lowest)
    {
        if (lowest is < 1 or > 1023) throw new ArgumentOutOfRangeException(nameof(lowest));
        var script = $"sysctl -w {PortSysctl}={lowest} && printf '{PortSysctl}={lowest}\\n' > /etc/sysctl.d/99-rhapsody-server.conf";
        return ("pkexec", new[] { "sh", "-c", script }, false);
    }

    // ---- opening files and folders in the desktop's own programs
    /// <summary>The program that opens a folder or file the way the desktop would (xdg-open on Linux, open on a Mac).</summary>
    public static string? OpenerProgram(bool? windows = null, bool? mac = null) =>
        (windows ?? IsWindows) ? "explorer.exe" : (mac ?? IsMac) ? "open" : "xdg-open";

    public static bool ProgramExists(string name, string? pathVar = null)
    {
        var dirs = (pathVar ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return dirs.Any(d => { try { return File.Exists(Path.Combine(d.Trim('"'), name)); } catch (ArgumentException) { return false; } });
    }

    public static async Task RunElevatedAsync((string Exe, string[] Args, bool Elevate) cmd)
    {
        var psi = new ProcessStartInfo(cmd.Exe) { UseShellExecute = cmd.Elevate };
        if (cmd.Elevate) { psi.Verb = "runas"; psi.WindowStyle = ProcessWindowStyle.Hidden; psi.Arguments = string.Join(" ", cmd.Args.Select(a => $"\"{a}\"")); }
        else foreach (var a in cmd.Args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {cmd.Exe}");
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{cmd.Exe} failed with code {p.ExitCode}");
    }
}
