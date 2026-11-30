namespace RhapsodyServer.Core;

/// <summary>The Linux families we support. Debian covers Ubuntu, Mint and anything else that says "debian" in ID_LIKE.</summary>
public enum LinuxFamily { Unknown, Debian, Fedora }

/// <summary>A PHP the distro (or Sury / Remi) installed. <see cref="Fpm"/> is null if only the CLI is there.</summary>
public sealed record SystemPhp(string Branch, string Cli, string? Fpm, string Source);

/// <summary>A web server or Redis found in a system location.</summary>
public sealed record SystemTool(string Id, string Exe, string? ModuleDir = null);

/// <summary>
/// Where things live on Linux. On Windows the app downloads everything into bin/{id}/{series}; on Linux the
/// big components (PHP, nginx, Apache, Redis) come from the distro's own packages and we run our own
/// unprivileged instances of them. Everything here is pure (the file system is passed in) so it is tested on any OS.
/// </summary>
public static class LinuxComponents
{
    // ---- distro ----

    /// <summary>Reads /etc/os-release text. "ubuntu", "linuxmint" and "debian" are Debian-family; "fedora" (and rhel-likes) are Fedora-family.</summary>
    public static LinuxFamily FamilyOf(string osRelease)
    {
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in osRelease.Split('\n'))
        {
            var i = raw.IndexOf('=');
            if (i <= 0) continue;
            kv[raw[..i].Trim()] = raw[(i + 1)..].Trim().Trim('"', '\'');
        }
        var ids = (kv.GetValueOrDefault("ID", "") + " " + kv.GetValueOrDefault("ID_LIKE", ""))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => s.ToLowerInvariant()).ToHashSet();
        if (ids.Overlaps(new[] { "debian", "ubuntu", "linuxmint" })) return LinuxFamily.Debian;
        if (ids.Overlaps(new[] { "fedora", "rhel", "centos" })) return LinuxFamily.Fedora;
        return LinuxFamily.Unknown;
    }

    // ---- PHP ----

    /// <summary>
    /// Finds installed PHP versions. Debian/Ubuntu/Mint with Sury: /usr/bin/php8.4 + /usr/sbin/php-fpm8.4.
    /// Fedora with Remi: /opt/remi/php84/root/usr/bin/php + .../sbin/php-fpm. Fedora's own PHP: /usr/bin/php (its
    /// branch has to be asked of the binary, so it comes back with Branch "?" for the caller to fill in).
    /// </summary>
    public static IReadOnlyList<SystemPhp> FindPhp(Func<string, bool> fileExists, Func<string, IEnumerable<string>> listDir)
    {
        var found = new List<SystemPhp>();

        foreach (var f in listDir("/usr/bin"))
        {
            var n = Path.GetFileName(f);
            if (!n.StartsWith("php", StringComparison.Ordinal) || n.Length < 6) continue;
            var branch = n[3..];
            if (!IsBranch(branch)) continue;
            var fpm = $"/usr/sbin/php-fpm{branch}";
            found.Add(new SystemPhp(branch, $"/usr/bin/php{branch}", fileExists(fpm) ? fpm : null, "debian"));
        }

        foreach (var d in listDir("/opt/remi"))
        {
            var n = Path.GetFileName(d.TrimEnd('/'));                       // php84
            if (!n.StartsWith("php", StringComparison.Ordinal) || n.Length != 5 || !n[3..].All(char.IsDigit)) continue;
            var branch = $"{n[3]}.{n[4]}";
            var cli = $"{d.TrimEnd('/')}/root/usr/bin/php";
            var fpm = $"{d.TrimEnd('/')}/root/usr/sbin/php-fpm";
            if (fileExists(cli)) found.Add(new SystemPhp(branch, cli, fileExists(fpm) ? fpm : null, "remi"));
        }

        if (found.Count == 0 && fileExists("/usr/bin/php"))
            found.Add(new SystemPhp("?", "/usr/bin/php", fileExists("/usr/sbin/php-fpm") ? "/usr/sbin/php-fpm" : null, "system"));

        return found.OrderByDescending(p => p.Branch, VersionUtil.Comparer).ToList();
    }

    static bool IsBranch(string s)
    {
        var p = s.Split('.');
        return p.Length == 2 && p.All(x => x.Length > 0 && x.All(char.IsDigit));
    }

    // ---- web servers and Redis ----

    public static SystemTool? FindNginx(Func<string, bool> fileExists) =>
        new[] { "/usr/sbin/nginx", "/usr/bin/nginx" }.Where(fileExists).Select(p => new SystemTool("nginx", p)).FirstOrDefault();

    /// <summary>Debian calls it apache2 and keeps modules in /usr/lib/apache2/modules; Fedora calls it httpd with /usr/lib64/httpd/modules.</summary>
    public static SystemTool? FindApache(Func<string, bool> fileExists)
    {
        if (fileExists("/usr/sbin/apache2")) return new SystemTool("apache", "/usr/sbin/apache2", "/usr/lib/apache2/modules");
        if (fileExists("/usr/sbin/httpd")) return new SystemTool("apache", "/usr/sbin/httpd", "/usr/lib64/httpd/modules");
        return null;
    }

    /// <summary>Redis, or Valkey, which Fedora ships instead.</summary>
    public static SystemTool? FindRedis(Func<string, bool> fileExists) =>
        new[] { "/usr/bin/redis-server", "/usr/bin/valkey-server" }.Where(fileExists).Select(p => new SystemTool("redis", p)).FirstOrDefault();

    // ---- prerequisite packages ----

    /// <summary>
    /// The one command that installs what a Linux user is missing. Debian-family needs the Sury PPA/repo for older and
    /// newer PHP than the distro default; that is added by <see cref="PhpRepositoryHint"/> because it differs per distro.
    /// </summary>
    public static (string Exe, string[] Args)? InstallCommand(LinuxFamily family, IEnumerable<string> packages)
    {
        var list = packages.Distinct().ToArray();
        if (list.Length == 0) return null;
        if (list.Any(p => !IsSafePackage(p))) throw new ArgumentException("Unsafe package name.");
        return family switch
        {
            LinuxFamily.Debian => ("pkexec", new[] { "apt-get", "install", "-y" }.Concat(list).ToArray()),
            LinuxFamily.Fedora => ("pkexec", new[] { "dnf", "install", "-y" }.Concat(list).ToArray()),
            _ => null,
        };
    }

    static bool IsSafePackage(string p) => p.Length > 0 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-' or '_');

    /// <summary>Package names for what the stack needs, per family. Only what is missing is asked for.</summary>
    public static IReadOnlyList<string> PackagesFor(LinuxFamily family, string component, string? phpBranch = null)
    {
        switch (component)
        {
            case "nginx": return new[] { "nginx" };
            case "apache": return family == LinuxFamily.Fedora ? new[] { "httpd", "mod_ssl" } : new[] { "apache2" };
            case "redis": return family == LinuxFamily.Fedora ? new[] { "redis" } : new[] { "redis-server" };
            case "tools": return family == LinuxFamily.Fedora ? new[] { "nss-tools" } : new[] { "libnss3-tools" };
            case "php":
                if (phpBranch == null || !IsBranch(phpBranch)) throw new ArgumentException("A PHP branch like 8.4 is needed.");
                if (family == LinuxFamily.Fedora)
                {
                    var n = "php" + phpBranch.Replace(".", "");
                    return new[] { $"{n}-php-cli", $"{n}-php-fpm", $"{n}-php-mysqlnd", $"{n}-php-mbstring", $"{n}-php-xml", $"{n}-php-gd", $"{n}-php-intl", $"{n}-php-opcache", $"{n}-php-pecl-zip" };
                }
                return new[] { $"php{phpBranch}-cli", $"php{phpBranch}-fpm", $"php{phpBranch}-mysql", $"php{phpBranch}-mbstring", $"php{phpBranch}-xml", $"php{phpBranch}-gd", $"php{phpBranch}-curl", $"php{phpBranch}-intl", $"php{phpBranch}-zip" };
            default: throw new ArgumentException("Unknown component " + component);
        }
    }

    /// <summary>What to tell the user when the PHP they want is newer or older than their distro offers.</summary>
    public static string PhpRepositoryHint(LinuxFamily family) => family switch
    {
        LinuxFamily.Debian => "Several PHP versions side by side come from the Sury repository (packages.sury.org). On Ubuntu and Mint add it with: sudo add-apt-repository ppa:ondrej/php",
        LinuxFamily.Fedora => "Several PHP versions side by side come from the Remi repository (rpms.remirepo.net).",
        _ => "This distribution isn't supported yet; Ubuntu, Mint, Debian and Fedora are.",
    };

    // ---- first-run setup, and system services that would take our ports ----

    static string[] GenericPhp(LinuxFamily family) => family == LinuxFamily.Fedora
        ? new[] { "php-cli", "php-fpm", "php-mysqlnd", "php-mbstring", "php-xml", "php-gd", "php-intl", "php-opcache", "php-pecl-zip" }
        : new[] { "php-cli", "php-fpm", "php-mysql", "php-mbstring", "php-xml", "php-gd", "php-curl", "php-intl", "php-zip" };

    /// <summary>Everything the stack still needs from the distro. <paramref name="phpBranch"/> null with needPhp means the distro's own default PHP.</summary>
    public static IReadOnlyList<string> SetupPackages(LinuxFamily family, bool needNginx, bool needApache, bool needRedis, bool needPhp, string? phpBranch, bool needCertTools = false)
    {
        var list = new List<string>();
        if (needNginx) list.AddRange(PackagesFor(family, "nginx"));
        if (needApache) list.AddRange(PackagesFor(family, "apache"));
        if (needRedis) list.AddRange(PackagesFor(family, "redis"));
        if (needCertTools) list.AddRange(PackagesFor(family, "tools"));   // certutil: lets mkcert tell Firefox and Chrome to trust the local certificates
        if (needPhp) list.AddRange(phpBranch != null && IsBranch(phpBranch) ? PackagesFor(family, "php", phpBranch) : GenericPhp(family));
        return list.Distinct().ToList();
    }

    static bool IsServicePackage(string p) =>
        p is "apache2" or "nginx" or "redis-server"
        || (p.StartsWith("php", StringComparison.Ordinal) && p.EndsWith("-fpm", StringComparison.Ordinal) && p != "php-fpm");

    /// <summary>
    /// Installs the packages without letting their services start (Debian would start and enable every one of them, and they would
    /// then hold ports 80, 3306 and 6379 against the copies this app runs), and switches off the ones it just installed.
    /// Fedora's dnf starts nothing by itself.
    /// </summary>
    public static (string Exe, string[] Args)? SetupCommand(LinuxFamily family, IEnumerable<string> packages)
    {
        var list = packages.Distinct().ToArray();
        if (list.Length == 0) return null;
        if (list.Any(p => !IsSafePackage(p))) throw new ArgumentException("Unsafe package name.");
        if (family != LinuxFamily.Debian) return InstallCommand(family, list);
        var units = list.Where(IsServicePackage).ToList();
        var generic = list.Contains("php-fpm");
        var script = "own=0; if [ ! -e /usr/sbin/policy-rc.d ]; then printf '#!/bin/sh\\nexit 101\\n' > /usr/sbin/policy-rc.d && chmod 755 /usr/sbin/policy-rc.d && own=1; fi; " +
                     "DEBIAN_FRONTEND=noninteractive apt-get install -y \"$@\"; rc=$?; " +
                     "if [ \"$own\" = 1 ]; then rm -f /usr/sbin/policy-rc.d; fi; ";
        if (units.Count > 0 || generic)
            script += $"for u in {string.Join(' ', units)}{(generic ? " $(systemctl list-unit-files 'php*-fpm.service' --no-legend 2>/dev/null | cut -d' ' -f1)" : "")}; " +
                      "do systemctl disable --now \"$u\" >/dev/null 2>&1 || true; done; ";
        script += "exit $rc";
        return ("pkexec", new[] { "sh", "-c", script, "sh" }.Concat(list).ToArray());
    }

    /// <summary>Services that listen on the ports this app uses (80/443, 3306, 6379).</summary>
    static readonly string[] ConflictNames = { "apache2", "httpd", "nginx", "mariadb", "mysql", "mysqld", "redis-server", "redis", "valkey", "valkey-server" };

    /// <summary>The services in `systemctl list-unit-files` output that could be in the way. Aliases (redis.service for redis-server) are skipped.</summary>
    public static IReadOnlyList<string> ConflictCandidates(string listUnitFiles)
    {
        var names = new List<string>();
        foreach (var line in listUnitFiles.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !parts[0].EndsWith(".service", StringComparison.Ordinal)) continue;
            if (parts[1] is "alias" or "masked" or "generated" or "transient") continue;
            var n = parts[0][..^8];
            if (ConflictNames.Contains(n) && !names.Contains(n)) names.Add(n);
        }
        return names;
    }

    /// <summary>Stops those services now and keeps them from starting at login. Only the known names are accepted.</summary>
    public static (string Exe, string[] Args)? DisableUnitsCommand(IEnumerable<string> units)
    {
        var list = units.Distinct().ToArray();
        if (list.Length == 0) return null;
        if (list.Any(u => !ConflictNames.Contains(u))) throw new ArgumentException("Unexpected service name.");
        return ("pkexec", new[] { "sh", "-c", "for u in \"$@\"; do systemctl disable --now \"$u\" || true; done", "sh" }.Concat(list).ToArray());
    }

    // ---- MariaDB tarballs ----

    /// <summary>MariaDB's own binary tarball name for a version. The same archive runs on any glibc distro; no root needed.</summary>
    public static string MariaDbTarball(string version) => $"mariadb-{version}-linux-systemd-x86_64.tar.gz";

    public static string MariaDbUrl(string version) => $"https://archive.mariadb.org/mariadb-{version}/bintar-linux-systemd-x86_64/{MariaDbTarball(version)}";

    // ---- version text ----

    /// <summary>"nginx version: nginx/1.24.0 (Ubuntu)" gives "1.24.0". Null if it isn't that.</summary>
    public static string? ParseNginxVersion(string text) => Match(text, @"nginx/(\d+\.\d+\.\d+)");

    /// <summary>"Server version: Apache/2.4.58 (Ubuntu)" gives "2.4.58".</summary>
    public static string? ParseApacheVersion(string text) => Match(text, @"Apache/(\d+\.\d+\.\d+)");

    /// <summary>First three numbers of PHP's version, e.g. "8.3.6".</summary>
    public static string? ParsePhpVersion(string text) => Match(text, @"(\d+\.\d+\.\d+)");

    static string? Match(string text, string pattern)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, pattern);
        return m.Success ? m.Groups[1].Value : null;
    }

    // ---- what to link into bin/{id}/{series} ----

    public static IReadOnlyDictionary<string, string> PhpLinks(SystemPhp php, string? extensionDir)
    {
        var d = new Dictionary<string, string> { ["php"] = php.Cli };
        if (php.Fpm != null) d["php-fpm"] = php.Fpm;
        if (!string.IsNullOrEmpty(extensionDir)) d["ext"] = extensionDir;
        return d;
    }

    /// <summary>nginx reads conf/mime.types from its own folder in our generated config.</summary>
    public static IReadOnlyDictionary<string, string> NginxLinks(SystemTool nginx, Func<string, bool> fileExists)
    {
        var d = new Dictionary<string, string> { ["nginx"] = nginx.Exe };
        var mime = new[] { "/etc/nginx/mime.types", "/etc/mime.types" }.FirstOrDefault(fileExists);
        if (mime != null) d["conf/mime.types"] = mime;
        return d;
    }

    /// <summary>Apache needs its modules folder and a mime.types beside ServerRoot (the generated config says conf/mime.types).</summary>
    public static IReadOnlyDictionary<string, string> ApacheLinks(SystemTool apache, Func<string, bool> fileExists)
    {
        var d = new Dictionary<string, string> { ["httpd"] = apache.Exe };
        if (apache.ModuleDir != null) d["modules"] = apache.ModuleDir;
        var mime = new[] { "/etc/apache2/mime.types", "/etc/httpd/conf/mime.types", "/etc/mime.types" }.FirstOrDefault(fileExists);
        if (mime != null) d["conf/mime.types"] = mime;
        return d;
    }

    public static IReadOnlyDictionary<string, string> RedisLinks(SystemTool redis, Func<string, bool> fileExists)
    {
        var d = new Dictionary<string, string> { ["redis-server"] = redis.Exe };
        var cli = redis.Exe.Replace("redis-server", "redis-cli").Replace("valkey-server", "valkey-cli");
        if (fileExists(cli)) d["redis-cli"] = cli;
        return d;
    }

    /// <summary>Modules the generated Apache config asks for that this Apache has built in (no .so to load). Debian builds log_config in; the rest are separate files.</summary>
    public static IReadOnlySet<string> CompiledInModules(IEnumerable<string> wanted, Func<string, bool> soExists) =>
        wanted.Where(m => !soExists(m)).ToHashSet();

    // ---- MariaDB data folder setup ----

    /// <summary>Where the database initialiser lives, relative to the MariaDB folder. The Windows zip has it in bin\; the Linux tarball in scripts/ (and, in newer ones, bin/).</summary>
    public static string[] MariaDbInstallDbCandidates(bool windows) => windows
        ? new[] { "bin/mariadb-install-db.exe", "bin/mysql_install_db.exe" }
        : new[] { "scripts/mariadb-install-db", "bin/mariadb-install-db", "scripts/mysql_install_db", "bin/mysql_install_db" };

    /// <summary>
    /// Windows: just the data folder (as always). Linux: the tarball isn't installed in /usr, so it has to be told where it lives, and the
    /// root account must not be locked to the unix_socket plugin (the app and phpMyAdmin log in as root with no password over TCP).
    /// </summary>
    public static string[] MariaDbInstallDbArgs(bool windows, string baseDir, string dataDir) => windows
        ? new[] { "--datadir=" + dataDir }
        : new[] { "--no-defaults", "--basedir=" + baseDir, "--datadir=" + dataDir, "--auth-root-authentication-method=normal", "--skip-test-db" };
}
