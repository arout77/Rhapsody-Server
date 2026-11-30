namespace RhapsodyServer.Core;

/// <summary>
/// Linux: PHP, nginx, Apache and Redis are the distro's own packages. They are "installed" by linking their files into
/// bin/{id}/{series}, so everything else finds them where it finds the Windows downloads.
/// </summary>
public sealed partial class Stack
{
    static bool FileThere(string p) => File.Exists(p);
    static IEnumerable<string> ListDir(string d) => Directory.Exists(d) ? Directory.EnumerateFileSystemEntries(d) : Array.Empty<string>();

    /// <summary>What the distro has installed for php / nginx / apache / redis, as packages the normal installer can link in.</summary>
    public async Task<IReadOnlyList<Package>> SystemPackagesAsync(string id, CancellationToken ct = default)
    {
        var shape = id == "redis" ? null : Catalog.ShapesFor(false)[id];
        var list = new List<Package>();
        switch (id)
        {
            case "php":
                foreach (var php in LinuxComponents.FindPhp(FileThere, ListDir))
                {
                    if (php.Fpm == null) continue;      // the command-line PHP alone can't serve pages; MissingSystemMessage says which package adds php-fpm
                    var branch = php.Branch;
                    var ver = await ProbeAsync(php.Cli, new[] { "-n", "-r", "echo PHP_VERSION;" }, ct);
                    if (branch == "?" ) branch = ver == null ? "?" : VersionUtil.Series(ver);
                    if (branch == "?") continue;
                    var ext = (await ProbeAsync(php.Cli, new[] { "-n", "-r", "echo PHP_EXTENSION_DIR;" }, ct))?.Trim();
                    list.Add(new Package("php", shape!.Name, branch, ver ?? branch, "", PackageKind.System, shape.Exe, Links: LinuxComponents.PhpLinks(php, ext)));
                }
                break;
            case "nginx":
                if (LinuxComponents.FindNginx(FileThere) is { } ng)
                {
                    var v = LinuxComponents.ParseNginxVersion(await ProbeAsync(ng.Exe, new[] { "-v" }, ct) ?? "");
                    if (v != null) list.Add(new Package("nginx", shape!.Name, VersionUtil.Series(v), v, "", PackageKind.System, shape.Exe, Links: LinuxComponents.NginxLinks(ng, FileThere)));
                }
                break;
            case "apache":
                if (LinuxComponents.FindApache(FileThere) is { } ap)
                {
                    var v = LinuxComponents.ParseApacheVersion(await ProbeAsync(ap.Exe, new[] { "-v" }, ct) ?? "");
                    if (v != null) list.Add(new Package("apache", shape!.Name, VersionUtil.Series(v), v, "", PackageKind.System, shape.Exe, Links: LinuxComponents.ApacheLinks(ap, FileThere)));
                }
                break;
            case "redis":
                if (LinuxComponents.FindRedis(FileThere) is { } rd)
                    list.Add(Catalog.Redis with { Links = LinuxComponents.RedisLinks(rd, FileThere) });
                break;
            default: throw new ArgumentException($"'{id}' has no system package.");
        }
        return list.OrderByDescending(p => p.Series, VersionUtil.Comparer).ToList();
    }

    static async Task<string?> ProbeAsync(string exe, string[] args, CancellationToken ct)
    {
        try
        {
            var r = await ProcessRunner.RunAsync(exe, args, timeout: TimeSpan.FromSeconds(15), ct: ct);
            return r.Ok || r.Output.Length > 0 ? r.Output.Trim() : null;   // nginx -v prints on stderr and exits 0; the runner merges both
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>Makes a Redis/Mailpit style fixed package present. On Linux Redis has nothing to download: it links in the distro's.</summary>
    async Task EnsureFixedAsync(Package pkg, IProgress<string>? p, CancellationToken ct)
    {
        if (pkg.Kind == PackageKind.System && !Installer.IsInstalled(pkg))
        {
            var found = (await SystemPackagesAsync(pkg.Id, ct)).FirstOrDefault()
                ?? throw new InvalidOperationException(MissingSystemMessage(pkg.Id, null));
            await Installer.InstallAsync(found, p, ct);
            return;
        }
        await Installer.EnsureAsync(pkg, p, ct);
    }

    public static LinuxFamily HostFamily()
    {
        try { return File.Exists("/etc/os-release") ? LinuxComponents.FamilyOf(File.ReadAllText("/etc/os-release")) : LinuxFamily.Unknown; }
        catch (IOException) { return LinuxFamily.Unknown; }
    }

    /// <summary>The message when the distro doesn't have what we need: says what to install, in the exact command.</summary>
    public static string MissingSystemMessage(string id, string? series)
    {
        var fam = HostFamily();
        var name = id == "php" ? $"PHP {series}" : id;
        try
        {
            var pk = LinuxComponents.PackagesFor(fam, id, id == "php" ? series : null);
            var cmd = LinuxComponents.InstallCommand(fam, pk);
            if (cmd is { } c)
                return $"{name} isn't installed on this computer. Install it with:\n  sudo {string.Join(' ', c.Args)}" +
                       (id == "php" ? "\n" + LinuxComponents.PhpRepositoryHint(fam) : "") +
                       "\nOr press \"Set up this computer\" on the Services tab.";
        }
        catch (ArgumentException) { }
        return $"{name} isn't installed on this computer, and this Linux distribution isn't one Rhapsody Server can install it for yet.";
    }

    // ---- first-run setup, and system services in the way ----

    public sealed record SystemSetupPlan(string[] Missing, string[] Packages, string[] Conflicts, bool CanInstall, string ManualCommand);

    /// <summary>What the distro still has to provide, and which of its services are running on our ports.</summary>
    public async Task<SystemSetupPlan> LinuxSetupPlanAsync(CancellationToken ct = default)
    {
        var fam = HostFamily();
        var missing = new List<string>();
        var found = LinuxComponents.FindPhp(FileThere, ListDir);
        var needPhp = !found.Any(x => x.Fpm != null);
        string? branch = null;
        if (needPhp)
        {
            // A PHP that has only its command-line half: add the matching php-fpm. None at all: the distro's own default PHP.
            branch = found.Where(x => x.Branch != "?").OrderByDescending(x => x.Branch, VersionUtil.Comparer).Select(x => x.Branch).FirstOrDefault();
            missing.Add(branch != null ? $"PHP {branch} FPM" : "PHP");
        }
        var needNginx = WebServerId == "nginx" && LinuxComponents.FindNginx(FileThere) == null;
        var needApache = WebServerId == "apache" && LinuxComponents.FindApache(FileThere) == null;
        var needRedis = LinuxComponents.FindRedis(FileThere) == null;
        if (needNginx) missing.Add("nginx");
        if (needApache) missing.Add("Apache");
        if (needRedis) missing.Add("Redis");
        var needTools = !Platform.ProgramExists("certutil");
        if (needTools) missing.Add("certutil (for HTTPS in browsers)");

        var packages = LinuxComponents.SetupPackages(fam, needNginx, needApache, needRedis, needPhp, branch, needTools);
        var canInstall = LinuxComponents.SetupCommand(fam, packages) != null;
        var manual = LinuxComponents.InstallCommand(fam, packages) is { } m ? "sudo " + string.Join(' ', m.Args) : "";
        return new SystemSetupPlan(missing.ToArray(), packages.ToArray(), await LinuxConflictsAsync(ct), canInstall, manual);
    }

    /// <summary>Installs what is missing in one password prompt, with the new services kept switched off.</summary>
    public async Task LinuxSetupAsync(IProgress<string>? p = null, CancellationToken ct = default)
    {
        var plan = await LinuxSetupPlanAsync(ct);
        if (plan.Packages.Length == 0) { p?.Report("Everything Rhapsody Server needs from your system is already installed."); return; }
        var cmd = LinuxComponents.SetupCommand(HostFamily(), plan.Packages)
            ?? throw new InvalidOperationException("This Linux distribution isn't one Rhapsody Server can install packages for yet. Install these yourself: " + string.Join(", ", plan.Packages));
        p?.Report($"Installing {string.Join(", ", plan.Missing)} (you will be asked for your password; this can take a minute)...");
        try { await Platform.RunElevatedAsync((cmd.Exe, cmd.Args, false)); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException($"The install didn't finish. Run this once in a terminal instead:\n  {plan.ManualCommand}", ex);
        }
        var after = await LinuxSetupPlanAsync(ct);
        if (after.Missing.Length > 0) throw new InvalidOperationException("Still missing after the install: " + string.Join(", ", after.Missing));
        p?.Report("Installed. They are switched off at the system level so they don't take your ports; Rhapsody Server runs its own copies.");
    }

    /// <summary>Names of the system services (apache2, nginx, mariadb, redis-server...) that are running right now.</summary>
    public async Task<string[]> LinuxConflictsAsync(CancellationToken ct = default)
    {
        if (!Platform.IsLinux || !Platform.ProgramExists("systemctl")) return Array.Empty<string>();
        var list = await ProbeAsync("systemctl", new[] { "list-unit-files", "--type=service", "--no-legend", "--no-pager" }, ct);
        if (list == null) return Array.Empty<string>();
        var active = new List<string>();
        foreach (var name in LinuxComponents.ConflictCandidates(list))
        {
            try
            {
                var r = await ProcessRunner.RunAsync("systemctl", new[] { "is-active", "--quiet", name }, timeout: TimeSpan.FromSeconds(10), ct: ct);
                if (r.Ok) active.Add(name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return active.ToArray();
    }

    /// <summary>Stops the running system services that hold our ports and keeps them from starting at login.</summary>
    public async Task ResolveConflictsAsync(IProgress<string>? p = null, CancellationToken ct = default)
    {
        var units = await LinuxConflictsAsync(ct);
        if (units.Length == 0) { p?.Report("No system services are in the way."); return; }
        var cmd = LinuxComponents.DisableUnitsCommand(units)!.Value;
        p?.Report($"Stopping {string.Join(", ", units)} (you will be asked for your password)...");
        try { await Platform.RunElevatedAsync((cmd.Exe, cmd.Args, false)); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException($"Couldn't stop them. Run this once in a terminal instead:\n  sudo systemctl disable --now {string.Join(' ', units)}", ex);
        }
        var left = await LinuxConflictsAsync(ct);
        if (left.Length > 0) throw new InvalidOperationException("Still running: " + string.Join(", ", left) + ".");
        p?.Report("Stopped. They won't start again at login; turn one back on with 'sudo systemctl enable --now <name>' if you need it.");
    }

    /// <summary>
    /// Linux: the default PHP is 8.3 until changed. If this computer has PHP with FPM but not that one, use the newest it has instead of
    /// failing, for the default and for sites still pinned to a version that isn't here. Says so in the progress text.
    /// </summary>
    async Task AdoptInstalledPhpAsync(IProgress<string>? p, CancellationToken ct)
    {
        if (Platform.IsWindows) return;
        var usable = (await SystemPackagesAsync("php", ct)).Select(x => x.Series).ToList();   // newest first, only the ones that can serve
        if (usable.Count == 0) return;                                                         // EnsurePhpAsync explains what to install
        var changed = false;
        if (!usable.Contains(Settings.DefaultPhp))
        {
            p?.Report($"PHP {Settings.DefaultPhp} isn't installed here; using PHP {usable[0]} as the default.");
            Settings.DefaultPhp = usable[0];
            changed = true;
        }
        foreach (var s in Settings.Sites.Where(x => !usable.Contains(x.Php)))
        {
            p?.Report($"{s.Name} was set to PHP {s.Php}, which isn't installed here; using PHP {Settings.DefaultPhp}.");
            s.Php = Settings.DefaultPhp;
            changed = true;
        }
        if (changed) Save();
    }

    // ---- PHP-FPM, one small pool per port ----

    string FpmConfPath(string branch, int port) => Path.Combine(Paths.Etc, "php", branch, $"fpm-{port}.conf");

    string WritePhpFpmConf(string branch, int port)
    {
        var file = FpmConfPath(branch, port);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, ConfigWriter.PhpFpm(branch, port,
            Path.Combine(Paths.Logs, $"php-{branch}-{port}.pid"), LogOf($"php-{branch}")));
        return file;
    }

    /// <summary>-F stays in the foreground (the supervisor owns the process), -y is the pool config, -R lets a root user run it (containers, CI).</summary>
    static string[] FpmArgs(string conf) =>
        Environment.UserName == "root" ? new[] { "-F", "-R", "-y", conf } : new[] { "-F", "-y", conf };

    // ---- Apache: process model module and which modules are built in ----

    LinuxApacheOptions? LinuxApacheFor(Package apache)
    {
        if (Platform.IsWindows) return null;
        var modules = Path.Combine(Installer.DirOf(apache), "modules");
        bool So(string m) => File.Exists(Path.Combine(modules, $"mod_{m}.so"));
        var wanted = ApacheModuleCatalog.Required.Concat(ApacheOptionalModules()).Concat(new[] { "headers", "setenvif" }).Distinct();
        return new LinuxApacheOptions(So("mpm_event") ? "event" : "prefork", LinuxComponents.CompiledInModules(wanted, So));
    }

    // ---- ports 80 and 443 ----

    /// <summary>Linux only lets a normal user listen below 1024 after a one-time system setting. Asked once (a normal password prompt), then it sticks across reboots.</summary>
    async Task EnsureLowPortsAsync(IProgress<string>? p)
    {
        if (!Platform.IsLinux) return;
        var ports = new[] { Settings.HttpPort, Settings.HttpsPort };
        if (!Platform.PortsNeedGrant(ports, Platform.UnprivilegedPortStart())) return;
        p?.Report("Allowing ports 80 and 443 without root (you will be asked for your password once)...");
        try { await Platform.RunElevatedAsync(Platform.PortsGrantCommand(ports.Min())); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException(
                $"Ports {string.Join(" and ", ports)} need a one-time setting. Allow it by running this once in a terminal:\n  sudo sysctl -w {Platform.PortSysctl}={ports.Min()}\n" +
                $"or change the ports in settings.json (for example 8080 and 8443).", ex);
        }
    }
}
