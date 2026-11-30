using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace RhapsodyServer.Core;

/// <summary>
/// The whole local stack. Design rules that keep it fast:
///  - nothing starts until asked (PHP workers only for versions that sites actually use)
///  - independent services install/start in parallel; the web server goes last
///  - status is event-driven; there are no background timers
///  - config files are regenerated from settings.json, never parsed back
///  - components come from the bundle shipped with the app first, the network second
/// </summary>
public sealed partial class Stack : IDisposable
{
    public static readonly Regex NameRx = new("^[a-z0-9]([a-z0-9-]{0,40}[a-z0-9])?$");
    static readonly string[] Reserved = { "phpmyadmin", "mail", "localhost" };
    public static readonly string[] CoreServiceIds = { "mariadb", "redis", "mailpit" };

    readonly object _saveLock = new();
    readonly SemaphoreSlim _opGate = new(1, 1);

    public ServerPaths Paths { get; }
    public Settings Settings { get; }
    public ProcessSupervisor Supervisor { get; } = new();
    public Installer Installer { get; }

    /// <summary>Recent requests and SQL queries seen while profiling is on.</summary>
    public Profiling.ProfileStore Profile { get; } = new();
    Profiling.MySqlProxy? _dbProxy;
    Profiling.AccessLogTailer? _tailer;
    Profiling.PhpLogTailer? _phpTailer;
    Profiling.ProbeServer? _probe;

    /// <summary>
    /// The port MariaDB itself listens on. With profiling on it sits behind the recording proxy,
    /// which owns the public <see cref="Settings.MariaDbPort"/>.
    /// </summary>
    public int DbBackendPort => Settings.ProfilingEnabled ? Settings.MariaDbInternalPort : Settings.MariaDbPort;
    public string ProfileLogPath => Path.Combine(Paths.Etc, WebServerId, "logs", "profile.tsv");

    /// <summary>The PHP collector's own log (one line per PHP request) and the script that writes it.</summary>
    public string PhpProfileLogPath => Path.Combine(Paths.Etc, "profiler", "php-profile.tsv");
    public string CollectorPath => Path.Combine(Paths.Etc, "profiler", Profiling.PhpCollectorScript.FileName);
    /// <summary>Where Xdebug writes its profiler files.</summary>
    public string XdebugDir => Path.Combine(Paths.Data, "xdebug");
    /// <summary>True while the browser probe is really being served (profiling on, the option on, and its port free).</summary>
    public bool BrowserProbeActive => Settings.ProfilingEnabled && Settings.ProfilingBrowserProbe && _probe != null;

    /// <summary>Title of the long-running operation in progress (start, install, scaffold...), if any.</summary>
    public string? CurrentOperation { get; private set; }
    public event Action? OperationChanged;

    public Stack(ServerPaths? paths = null, Installer? installer = null)
    {
        Paths = paths ?? new ServerPaths();
        Paths.EnsureCreated();
        Settings = SettingsStore.Load(Paths.SettingsFile);
        Installer = installer ?? new Installer(Paths);
        Installer.Bundle ??= BundleSource.Locate();

        if (string.IsNullOrEmpty(Settings.UiToken))
        {
            Settings.UiToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            Save();
        }
    }

    public void Save()
    {
        lock (_saveLock) SettingsStore.Save(Paths.SettingsFile, Settings);
        RefreshShims();
    }

    /// <summary>One long operation at a time, shared by the tray and the dashboard so they can't trip over each other.</summary>
    public async Task RunExclusiveAsync(string title, Func<Task> work)
    {
        if (!await _opGate.WaitAsync(0))
            throw new InvalidOperationException($"Rhapsody Server is busy ({CurrentOperation}). Try again in a moment.");
        CurrentOperation = title;
        OperationChanged?.Invoke();
        try { await work(); }
        finally { CurrentOperation = null; _opGate.Release(); OperationChanged?.Invoke(); }
    }

    // ------------------------------------------------------------ naming / paths
    public string WebServerId => Settings.WebServer == WebServerKind.Nginx ? "nginx" : "apache";
    public static readonly string[] WebServerIds = { "nginx", "apache" };

    /// <summary>The web server that serves this site: its pin if it has one, else the default.</summary>
    public string ServerOf(Site s) => s.Server is "nginx" or "apache" ? s.Server : WebServerId;

    /// <summary>The second web server that has to run behind the default one because a site is pinned to it. Null when none is.</summary>
    public string? BackServerId =>
        Settings.Sites.Any(s => ServerOf(s) != WebServerId) ? (WebServerId == "nginx" ? "apache" : "nginx") : null;

    public bool IsBackServer(string id) => id == BackServerId;
    bool WebUp => WebServerIds.Any(i => Supervisor.Get(i)?.State is ServiceState.Running or ServiceState.Starting);
    public string Domain(string name) => $"{name}.{Settings.Tld}";
    string LogOf(string id) => Path.Combine(Paths.Logs, id + ".log");
    string CertOf(string domain) => Path.Combine(Paths.Certs, domain + ".pem");
    string KeyOf(string domain) => Path.Combine(Paths.Certs, domain + "-key.pem");

    public IEnumerable<string> BranchesInUse =>
        Settings.Sites.Select(s => s.Php).Append(Settings.DefaultPhp).Distinct();

    public string PhpDir(string branch) => Paths.ComponentDir("php", branch);
    public string PhpExe(string branch) => Path.Combine(PhpDir(branch), Util.Exe("php"));
    /// <summary>The program that serves PHP over FastCGI: php-cgi on Windows, PHP-FPM on Linux.</summary>
    public string PhpServerExe(string branch) => Path.Combine(PhpDir(branch), Platform.IsWindows ? "php-cgi.exe" : "php-fpm");
    public string MariaDbCli() => Path.Combine(Installer.DirOf(ActivePkg("mariadb")), "bin", Util.Exe("mariadb"));

    public IReadOnlyDictionary<string, string> PhpEnv(string branch, bool forComposer = false)
    {
        var env = new Dictionary<string, string>
        {
            ["PHPRC"] = Path.Combine(Paths.Etc, "php", branch),
            ["PHP_FCGI_MAX_REQUESTS"] = "0"   // php-cgi's default of 500 makes the worker quit and look like a crash
        };
        // The distro's PHP also reads its own conf.d folder, which would load every extension a second time. Empty = read nothing extra.
        if (!Platform.IsWindows) env["PHP_INI_SCAN_DIR"] = "";
        if (forComposer)
        {
            env["COMPOSER_HOME"] = Path.Combine(Paths.Data, "composer");
            env["COMPOSER_NO_INTERACTION"] = "1";
        }
        return env;
    }

    public IReadOnlyList<SiteSpec> BuildSiteSpecs()
    {
        var list = new List<SiteSpec>();
        foreach (var s in Settings.Sites)
        {
            var d = Domain(s.Name);
            var doc = string.IsNullOrEmpty(s.PublicDir) ? s.Root : Path.Combine(s.Root, s.PublicDir);
            list.Add(new SiteSpec(d, doc, null, s.Php, s.Https, CertOf(d), KeyOf(d), ServerOf(s) != WebServerId ? Settings.WebBackPort : 0,
                IsShared(s.Name) ? Settings.SharePorts.GetValueOrDefault(s.Name) : 0));
        }
        var pma = Domain("phpmyadmin");
        list.Add(new SiteSpec(pma, Installer.DirOf(Catalog.PhpMyAdmin), null, Settings.DefaultPhp, true, CertOf(pma), KeyOf(pma)));
        var mail = Domain("mail");
        list.Add(new SiteSpec(mail, null, $"127.0.0.1:{Settings.MailUiPort}", Settings.DefaultPhp, true, CertOf(mail), KeyOf(mail)));
        return list;
    }

    public IEnumerable<string> AllDomains() => BuildSiteSpecs().Select(s => s.Domain);

    // --------------------------------------------------------- opening sites from a phone (same network)
    public bool IsShared(string siteName) =>
        Settings.SharedSites.Contains(siteName, StringComparer.OrdinalIgnoreCase) && Settings.SharePorts.ContainsKey(siteName);

    /// <summary>The port a site is (or would be) shared on: the one it was given before, otherwise the next free one in the shared range.</summary>
    int AssignSharePort(string siteName)
    {
        if (Settings.SharePorts.TryGetValue(siteName, out var have)) return have;
        var taken = new HashSet<int>(Settings.SharePorts.Values) { Settings.HttpPort, Settings.HttpsPort, Settings.WebBackPort, Settings.UiPort, Settings.ProbePort,
            Settings.MariaDbPort, Settings.MariaDbInternalPort, Settings.RedisPort, Settings.SmtpPort, Settings.MailUiPort };
        for (var port = Settings.SharePortStart; port < Settings.SharePortStart + LanShare.PortCount; port++)
            if (!taken.Contains(port) && !PortProbe.IsListening(port)) { Settings.SharePorts[siteName] = port; return port; }
        throw new InvalidOperationException($"No free port left in {Settings.SharePortStart}-{Settings.SharePortStart + LanShare.PortCount - 1} for another shared site.");
    }

    /// <summary>
    /// Turns "open this site from my phone" on or off. On: the site gets its own network port, the firewall is opened for the local network
    /// (Windows, one administrator prompt, once), and the web server restarts to listen there. Returns notes for the person.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetSiteSharedAsync(string siteName, bool on, IProgress<string>? p = null, CancellationToken ct = default)
    {
        var site = Settings.Sites.FirstOrDefault(x => x.Name.Equals(siteName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There is no site called \"{siteName}\".");
        var notes = new List<string>();
        Settings.SharedSites.RemoveAll(x => x.Equals(site.Name, StringComparison.OrdinalIgnoreCase));
        if (on)
        {
            AssignSharePort(site.Name);
            Settings.SharedSites.Add(site.Name);
            if (Settings.SharePasswordOn && string.IsNullOrEmpty(Settings.SharePassword)) Settings.SharePassword = LanShare.NewPassword();
            if (Platform.IsWindows && !Settings.ShareFirewallDone)
            {
                p?.Report("Letting your local network reach the shared ports (Windows will ask for permission once)...");
                try { await Platform.RunElevatedAsync(LanShare.FirewallCommand(Settings.SharePortStart)); Settings.ShareFirewallDone = true; }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
                { notes.Add("The firewall rule wasn't added, so your phone may not get through. Windows may ask once when the web server first starts; allow it for private networks."); }
            }
            if (LanShare.BestAddress() == null) notes.Add("This computer doesn't seem to be on a home or office network right now, so there's no address to open from a phone yet.");
        }
        Save();
        await ApplyAsync(p, ct);
        return notes;
    }

    /// <summary>Asks for a user name and password on shared sites (or stops asking). The password is made the first time.</summary>
    public async Task SetSharePasswordAsync(bool on, IProgress<string>? p = null, CancellationToken ct = default)
    {
        Settings.SharePasswordOn = on;
        if (on && string.IsNullOrEmpty(Settings.SharePassword)) Settings.SharePassword = LanShare.NewPassword();
        Save();
        await ApplyAsync(p, ct);
    }

    // --------------------------------------------------------- versioned packages
    public IReadOnlyList<string> InstalledSeries(string id)
    {
        var root = Path.Combine(Paths.Bin, id);
        if (!Directory.Exists(root)) return Array.Empty<string>();
        var exe = Catalog.Shapes[id].Exe;
        return Directory.GetDirectories(root)
            .Where(d => Util.RealFile(Path.Combine(d, exe)))
            .Select(d => Path.GetFileName(d)!)
            .OrderByDescending(x => x, VersionUtil.Comparer)
            .ToList();
    }

    public bool IsSeriesInstalled(string id, string series) =>
        Util.RealFile(Path.Combine(Paths.ComponentDir(id, series), Catalog.Shapes[id].Exe));

    /// <summary>The series that will actually run: the chosen one if installed, otherwise the newest installed. Null if none.</summary>
    public string? EffectiveActive(string id)
    {
        if (id == "php") return IsSeriesInstalled("php", Settings.DefaultPhp) ? Settings.DefaultPhp : InstalledSeries("php").FirstOrDefault();
        if (Settings.Active.TryGetValue(id, out var s) && IsSeriesInstalled(id, s)) return s;
        return InstalledSeries(id).FirstOrDefault();
    }

    public Package InstalledPkg(string id, string series)
    {
        var sh = Catalog.Shapes[id];
        var ver = Settings.Versions.GetValueOrDefault($"{id}-{series}") ?? series;
        return new Package(id, sh.Name, series, ver, "", PackageKind.Zip, sh.Exe, null, sh.InnerRoot);
    }

    public Package ActivePkg(string id)
    {
        var series = EffectiveActive(id)
            ?? throw new InvalidOperationException($"{Catalog.Shapes[id].Name} is not installed yet.");
        return InstalledPkg(id, series);
    }

    public async Task<IReadOnlyList<Package>> AvailableAsync(string id, CancellationToken ct = default) =>
        !Platform.IsWindows && id != "mariadb"
            ? await SystemPackagesAsync(id, ct)       // Linux: what the distro has installed, no network
            : await PackageSources.ListAsync(Installer.Http, id, ct);

    /// <summary>Bundle first (works offline), then the newest the network offers.</summary>
    async Task<Package> ResolveLatestAsync(string id, CancellationToken ct)
    {
        var bundled = Installer.Bundle?.Entries.Where(e => e.Id == id)
            .OrderByDescending(e => e.Series, VersionUtil.Comparer).FirstOrDefault();
        if (id == "nginx" && Installer.Bundle != null)
            bundled = Installer.Bundle.Entries.Where(e => e.Id == id && NginxResolver.IsStable(e.Series))
                .OrderByDescending(e => e.Series, VersionUtil.Comparer).FirstOrDefault();
        if (bundled != null) return Installer.Bundle!.ToPackage(bundled);

        var list = await AvailableAsync(id, ct);
        return PackageSources.Latest(id, list)
            ?? throw new InvalidOperationException(Platform.IsWindows ? $"No {Catalog.Shapes[id].Name} download was found." : MissingSystemMessage(id, null));
    }

    /// <param name="preferBundle">true: use the copy that ships with the app when there is one (no download). false: ask the vendor for the newest first.</param>
    async Task<Package> ResolveSeriesAsync(string id, string series, bool preferBundle, CancellationToken ct)
    {
        var bundled = Installer.Bundle?.Find(id, series);
        if (preferBundle && bundled != null) return Installer.Bundle!.ToPackage(bundled);
        try
        {
            var online = (await AvailableAsync(id, ct)).FirstOrDefault(p => p.Series == series);
            if (online != null) return online;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && bundled != null) { /* offline: fall back */ }
        if (bundled != null) return Installer.Bundle!.ToPackage(bundled);
        throw new InvalidOperationException(Platform.IsWindows ? $"{Catalog.Shapes[id].Name} {series} isn't bundled and wasn't found online." : MissingSystemMessage(id, series));
    }

    async Task InstallPackageAsync(Package pkg, IProgress<string>? p, CancellationToken ct)
    {
        await Installer.InstallAsync(pkg, p, ct);
        Settings.Versions[$"{pkg.Id}-{pkg.Series}"] = pkg.Version;
        Save();
    }

    /// <summary>Makes sure some version of apache/nginx/mariadb is installed and active, installing the bundled/latest one if not.</summary>
    public async Task<Package> EnsureActiveAsync(string id, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (EffectiveActive(id) == null)
        {
            var pkg = await ResolveLatestAsync(id, ct);
            await InstallPackageAsync(pkg, p, ct);
        }
        var series = EffectiveActive(id)!;
        if (id != "php" && Settings.Active.GetValueOrDefault(id) != series) { Settings.Active[id] = series; Save(); }
        return ActivePkg(id);
    }

    public async Task EnsurePhpAsync(string branch, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (!PhpResolver.SupportedBranches.Contains(branch))
            throw new ArgumentException($"Unsupported PHP version '{branch}'");
        if (!IsSeriesInstalled("php", branch))
        {
            p?.Report($"Preparing PHP {branch}...");
            await InstallPackageAsync(await ResolveSeriesAsync("php", branch, preferBundle: true, ct), p, ct);
        }
        WritePhpIni(branch);
    }

    /// <summary>The php.ini that PHP really loads: PhpEnv points PHPRC at its folder.</summary>
    public string PhpIniPath(string branch) => Path.Combine(Paths.Etc, "php", branch, "php.ini");

    /// <summary>The path of this PHP's php.ini, writing a fresh one first if it isn't there yet. Throws if that PHP isn't installed.</summary>
    public string EnsurePhpIni(string branch)
    {
        if (!IsSeriesInstalled("php", branch)) throw new InvalidOperationException($"PHP {branch} isn't installed.");
        if (!File.Exists(PhpIniPath(branch))) WritePhpIni(branch);
        return PhpIniPath(branch);
    }

    void WritePhpIni(string branch)
    {
        var etc = Path.Combine(Paths.Etc, "php", branch);
        var tmp = Path.Combine(Paths.Data, "php-tmp");
        Directory.CreateDirectory(etc);
        Directory.CreateDirectory(Path.Combine(tmp, "sessions"));
        var file = PhpIniPath(branch);
        // Whatever the person wrote under the "Your settings" line is carried into the new file.
        string? mine = null;
        try { if (File.Exists(file)) mine = ConfigWriter.ExtractPhpIniUserBlock(File.ReadAllText(file)); } catch (IOException) { }
        File.WriteAllText(file, ConfigWriter.PhpIni(branch, PhpDir(branch), tmp, Settings, PhpIniOptionsFor(branch), mine));
    }

    /// <summary>
    /// What php.ini should say, decided from the files that are really on disk: only extensions this PHP has,
    /// and OPcache as a module only if its DLL exists (PHP 8.5 has it built in, so there is nothing to load).
    /// </summary>
    PhpIniOptions PhpIniOptionsFor(string branch)
    {
        var available = PhpExtensions.Discover(PhpDir(branch), branch);
        var on = PhpExtensions.Effective(Settings.PhpExtensions.GetValueOrDefault(branch), branch, available);
        var opcacheOn = on.Contains("opcache");
        var dll = File.Exists(Path.Combine(PhpDir(branch), "ext", PhpExtensions.OpcacheFile));
        return new PhpIniOptions(on, LoadOpcacheModule: dll && opcacheOn, OpcacheEnabled: opcacheOn,
            PrependFile: Settings.ProfilingEnabled ? WriteCollector() : null,
            Xdebug: XdebugIniFor(branch), Linux: !Platform.IsWindows, LoadFirst: LinuxLoadFirst(branch, on));
    }

    /// <summary>Linux: the shared extensions that must be loaded before the ones built on them (only those this PHP really has).</summary>
    IReadOnlyList<string> LinuxLoadFirst(string branch, IEnumerable<string> on)
    {
        if (Platform.IsWindows) return Array.Empty<string>();
        var ext = Path.Combine(PhpDir(branch), "ext");
        bool Has(string n) => File.Exists(Path.Combine(ext, n + ".so"));
        var all = on.ToList();
        var first = new List<string>();
        if (all.Any(e => e is "mysqli" or "pdo_mysql") && Has("mysqlnd")) first.Add("mysqlnd");
        if (all.Any(e => e.StartsWith("pdo", StringComparison.Ordinal)) && Has("pdo")) first.Add("pdo");
        if (all.Any(e => e is "dom" or "simplexml" or "xmlreader" or "xmlwriter" or "xsl") && Has("xml")) first.Add("xml");
        return first;
    }

    /// <summary>Writes the collector PHP script (it holds the log path and this run's beacon key) and returns its path.</summary>
    string WriteCollector()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CollectorPath)!);
        File.WriteAllText(CollectorPath, Profiling.PhpCollectorScript.Generate(PhpProfileLogPath, Profile.BeaconKey, BrowserProbeActive, TemplateHintHosts(), Settings.TemplateHintBlocks));
        return CollectorPath;
    }

    // ---- template hints: borders and file labels around each template on a page. The collector switches them on per site.
    public bool TemplateHintsOn(string siteName) => Settings.TemplateHintSites.Contains(siteName, StringComparer.OrdinalIgnoreCase);

    /// <summary>Host names the collector should switch hints on for. Empty unless profiling and the browser probe (which loads the overlay) are running.</summary>
    public List<string> TemplateHintHosts() => !Settings.ProfilingEnabled || !BrowserProbeActive
        ? new List<string>()
        : Settings.Sites.Where(x => TemplateHintsOn(x.Name)).Select(x => Domain(x.Name).ToLowerInvariant()).ToList();

    /// <summary>No restart: the collector script is read on every request, so this takes effect on the next page load.</summary>
    public void SetTemplateHints(string siteName, bool on)
    {
        var site = Settings.Sites.FirstOrDefault(x => x.Name.Equals(siteName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There is no site called {siteName}.");
        Settings.TemplateHintSites.RemoveAll(x => x.Equals(site.Name, StringComparison.OrdinalIgnoreCase));
        if (on) Settings.TemplateHintSites.Add(site.Name);
        Save();
        if (Settings.ProfilingEnabled) WriteCollector();
    }

    public void SetTemplateHintBlocks(bool on)
    {
        Settings.TemplateHintBlocks = on;
        Save();
        if (Settings.ProfilingEnabled) WriteCollector();
    }

    public bool XdebugInstalled(string branch) => File.Exists(Path.Combine(PhpDir(branch), "ext", PhpExtensions.XdebugFile));
    public bool XdebugOn(string branch) => Settings.XdebugBranches.Contains(branch) && XdebugInstalled(branch) && Profiling.XdebugResolver.Supports(branch);

    XdebugIniOptions? XdebugIniFor(string branch)
    {
        if (!XdebugOn(branch)) return null;
        Directory.CreateDirectory(XdebugDir);
        return new XdebugIniOptions(EnsureXdebugTrigger(), XdebugDir);
    }

    string EnsureXdebugTrigger()
    {
        if (string.IsNullOrEmpty(Settings.XdebugTrigger))
        {
            Settings.XdebugTrigger = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            Save();
        }
        return Settings.XdebugTrigger;
    }

    /// <summary>
    /// Turns Xdebug's profiler on or off for one PHP version. On: downloads Xdebug's DLL for that PHP the first time
    /// (from xdebug.org), writes php.ini, and restarts that version's workers. Xdebug only profiles a request that
    /// carries the secret, so it costs nothing for ordinary requests.
    /// </summary>
    public async Task SetXdebugAsync(string branch, bool on, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (!IsSeriesInstalled("php", branch)) throw new InvalidOperationException($"PHP {branch} isn't installed.");
        if (!Profiling.XdebugResolver.Supports(branch)) throw new InvalidOperationException($"Xdebug profiling needs PHP 7.4 or newer (this is PHP {branch}).");
        if (on)
        {
            if (!Platform.IsWindows && !XdebugInstalled(branch))
                throw new InvalidOperationException($"Xdebug isn't installed for PHP {branch}. Install your distribution's package (php{branch}-xdebug on Ubuntu, Mint and Debian; php{branch.Replace(".", "")}-php-pecl-xdebug3 from Remi on Fedora), then try again.");
            if (!XdebugInstalled(branch))
            {
                p?.Report($"Finding Xdebug for PHP {branch}...");
                var build = await Profiling.XdebugResolver.ResolveAsync(Installer.Http, branch, ct);
                p?.Report($"Downloading Xdebug {build.Version}...");
                var bytes = await Profiling.XdebugResolver.FetchAsync(Installer.Http, build.Url, ct);
                if (bytes.Length < 100_000 || bytes[0] != (byte)'M' || bytes[1] != (byte)'Z')
                    throw new InvalidOperationException("The file xdebug.org sent isn't a Windows DLL.");
                var target = Path.Combine(PhpDir(branch), "ext", "php_xdebug.dll");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var tmp = target + ".part";
                await File.WriteAllBytesAsync(tmp, bytes, ct);
                File.Move(tmp, target, overwrite: true);
            }
            EnsureXdebugTrigger();
            if (!Settings.XdebugBranches.Contains(branch)) Settings.XdebugBranches.Add(branch);
        }
        else Settings.XdebugBranches.Remove(branch);
        Save();
        PruneXdebugFiles(keep: 30);
        WritePhpIni(branch);
        await RestartPhpAsync(branch, p, ct);
    }

    /// <summary>Turns the browser probe on or off. If profiling is running, the web server and PHP restart so the pages pick the change up.</summary>
    public async Task SetBrowserProbeAsync(bool on, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (Settings.ProfilingBrowserProbe == on) return;
        bool Up(string id) => Supervisor.Get(id)?.State is ServiceState.Running or ServiceState.Starting;
        var webWas = Up(WebServerId);
        if (webWas && Settings.ProfilingEnabled) await StopServiceAsync(WebServerId);
        Settings.ProfilingBrowserProbe = on;
        Save();
        p?.Report(on ? "Browser probe on" : "Browser probe off");
        if (webWas && Settings.ProfilingEnabled) await StartServiceAsync(WebServerId, p, ct);
    }

    /// <summary>Profiler files are big; only the newest few are kept.</summary>
    public void PruneXdebugFiles(int keep)
    {
        try
        {
            if (!Directory.Exists(XdebugDir)) return;
            foreach (var f in new DirectoryInfo(XdebugDir).GetFiles("cachegrind.out.*").OrderByDescending(f => f.LastWriteTimeUtc).Skip(keep))
                f.Delete();
        }
        catch (IOException) { }
    }

    // ------------------------------------------------------------ modules / extensions
    public IReadOnlyList<string> InstalledPhpBranches() => InstalledSeries("php");

    /// <summary>The extensions of one installed PHP, with their on/off state.</summary>
    public IReadOnlyList<ModuleInfo> PhpExtensionList(string branch)
    {
        if (!IsSeriesInstalled("php", branch)) throw new InvalidOperationException($"PHP {branch} isn't installed.");
        var available = PhpExtensions.Discover(PhpDir(branch), branch);
        var on = PhpExtensions.Effective(Settings.PhpExtensions.GetValueOrDefault(branch), branch, available).ToHashSet();
        return available.Select(n => new ModuleInfo(n, PhpExtensions.Describe(n), on.Contains(n),
            PhpExtensions.Essential.Contains(n), PhpExtensions.Essential.Contains(n) ? PhpExtensions.EssentialReason : PhpExtensions.NoteFor(n))).ToList();
    }

    public async Task SetPhpExtensionsAsync(string branch, IEnumerable<string> enabled, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (!IsSeriesInstalled("php", branch)) throw new InvalidOperationException($"PHP {branch} isn't installed.");
        var available = PhpExtensions.Discover(PhpDir(branch), branch);
        var wanted = enabled.Select(x => x.Trim().ToLowerInvariant()).Distinct().ToList();
        var unknown = wanted.Where(x => !available.Contains(x)).ToList();
        if (unknown.Count > 0) throw new ArgumentException($"PHP {branch} has no extension named {string.Join(", ", unknown)}.");

        Settings.PhpExtensions[branch] = PhpExtensions.Effective(wanted, branch, available).ToList();
        Save();
        WritePhpIni(branch);

        await RestartPhpAsync(branch, p, ct);
    }

    /// <summary>Running PHP workers read php.ini once, when they start: restart this version's so a changed php.ini takes effect. Does nothing if none are running.</summary>
    public async Task RestartPhpAsync(string branch, IProgress<string>? p = null, CancellationToken ct = default)
    {
        var workers = Supervisor.All.Where(w => w.Spec.Id.StartsWith($"php-{branch}-") && w.State is ServiceState.Running or ServiceState.Starting).ToList();
        if (workers.Count > 0)
        {
            p?.Report($"Restarting PHP {branch}...");
            await Task.WhenAll(workers.Select(w => w.StopAsync()));
            await StartPhpWorkersAsync(ct);
        }
    }

    /// <summary>Every module the installed Apache ships, with on/off state. Null when Apache isn't installed yet.</summary>
    public IReadOnlyList<ModuleInfo>? ApacheModuleList()
    {
        var series = EffectiveActive("apache");
        if (series == null) return null;
        var available = ApacheModuleCatalog.Discover(Installer.DirOf(ActivePkg("apache"))) ?? new List<string>();
        var on = ApacheModuleCatalog.Optional(Settings.ApacheModules, available).ToHashSet();
        var all = available.Concat(ApacheModuleCatalog.Required).Distinct().OrderBy(x => x, StringComparer.Ordinal);
        return all.Select(n =>
        {
            var required = ApacheModuleCatalog.Required.Contains(n);
            return new ModuleInfo(n, ApacheModuleCatalog.Describe(n), required || on.Contains(n), required,
                required ? ApacheModuleCatalog.RequiredReason : null);
        }).ToList();
    }

    public async Task SetApacheModulesAsync(IEnumerable<string> enabled, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (EffectiveActive("apache") == null) throw new InvalidOperationException("Apache isn't installed yet. Install it from the Versions page first.");
        var available = ApacheModuleCatalog.Discover(Installer.DirOf(ActivePkg("apache"))) ?? new List<string>();
        var wanted = enabled.Select(x => x.Trim().ToLowerInvariant()).Distinct()
            .Where(x => !ApacheModuleCatalog.Required.Contains(x)).ToList();
        var unknown = wanted.Where(x => !available.Contains(x)).ToList();
        if (unknown.Count > 0) throw new ArgumentException($"This Apache has no module named {string.Join(", ", unknown)}.");

        Settings.ApacheModules = ApacheModuleCatalog.Optional(wanted, available).ToList();   // adds the base module of any that need one
        Save();

        // The change is picked up when Apache next starts. If it is serving right now, restart it so it applies.
        if (Supervisor.Get("apache")?.State == ServiceState.Running)
        {
            p?.Report("Restarting Apache...");
            await WriteWebConfigAsync(p, ct);
            await ReloadWebServerAsync(ct);
        }
        await SyncDbInstancesAsync(p, ct);
    }

    IReadOnlyList<string> ApacheOptionalModules()
    {
        var available = ApacheModuleCatalog.Discover(Installer.DirOf(ActivePkg("apache")));
        return ApacheModuleCatalog.Optional(Settings.ApacheModules, available);
    }

    // -- the "Versions" page actions
    public async Task InstallVersionAsync(string id, string series, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (!Catalog.Shapes.ContainsKey(id)) throw new ArgumentException($"Unknown component '{id}'");
        if (IsSeriesInstalled(id, series)) return;
        await InstallPackageAsync(await ResolveSeriesAsync(id, series, preferBundle: true, ct), p, ct);   // bundled = no download
        if (id == "php") WritePhpIni(series);
    }

    public async Task SetActiveAsync(string id, string series, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (!IsSeriesInstalled(id, series))
            throw new InvalidOperationException($"{Catalog.Shapes[id].Name} {series} isn't installed.");
        if (id == "php")
        {
            Settings.DefaultPhp = series;
            Save();
            await ApplyAsync(p, ct);          // phpMyAdmin and mail.test follow the default PHP
            return;
        }
        var wasRunning = Supervisor.Get(id)?.State == ServiceState.Running;
        if (wasRunning) await StopServiceAsync(id);
        Settings.Active[id] = series;
        Save();
        if (wasRunning) await StartServiceAsync(id, p, ct);
    }

    // -- updating and importing web servers
    /// <summary>Tools whose newest build can be swapped in place. (PHP keeps several branches side by side; MariaDB upgrades need care.)</summary>
    public static readonly string[] UpdatableIds = { "apache", "nginx" };

    /// <summary>
    /// Swaps in a different build of a series that may already be installed: stops the server if it is serving from that folder,
    /// replaces the files, and starts it again.
    /// </summary>
    async Task ReplaceBuildAsync(Package pkg, IProgress<string>? p, CancellationToken ct)
    {
        var running = EffectiveActive(pkg.Id) == pkg.Series && Supervisor.Get(pkg.Id)?.State is ServiceState.Running or ServiceState.Starting;
        if (running) { p?.Report($"Stopping {pkg.Name}..."); await StopServiceAsync(pkg.Id); }
        await InstallPackageAsync(pkg, p, ct);
        if (running) await StartServiceAsync(pkg.Id, p, ct);
    }

    /// <summary>Installs the newest build the vendor offers for a series that is already installed.</summary>
    public async Task UpdateVersionAsync(string id, string series, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (!UpdatableIds.Contains(id)) throw new ArgumentException($"{Catalog.Shapes.GetValueOrDefault(id)?.Name ?? id} can't be updated in place.");
        if (!IsSeriesInstalled(id, series)) throw new InvalidOperationException($"{Catalog.Shapes[id].Name} {series} isn't installed.");
        var have = InstalledPkg(id, series).Version;
        p?.Report($"Looking for a newer {Catalog.Shapes[id].Name}...");
        var online = (await AvailableAsync(id, ct)).FirstOrDefault(x => x.Series == series)
            ?? throw new InvalidOperationException($"No {Catalog.Shapes[id].Name} {series} download was found.");
        if (VersionUtil.Compare(online.Version, have) <= 0)
        {
            p?.Report($"{Catalog.Shapes[id].Name} {have} is already the newest.");
            return;
        }
        await ReplaceBuildAsync(online, p, ct);
    }

    /// <summary>Largest archive the dashboard will accept. Apache's zip is about 12 MB.</summary>
    public const long MaxImportBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Installs an Apache Lounge zip the person downloaded themselves, which is the way to get a specific or older build
    /// (Apache Lounge keeps no archive and sometimes blocks scripted downloads). It replaces the build in that 2.x series.
    /// </summary>
    public async Task ImportApacheAsync(string fileName, Stream data, IProgress<string>? p = null, CancellationToken ct = default)
    {
        var version = ApacheResolver.VersionFromArchiveName(fileName)
            ?? throw new ArgumentException("That doesn't look like an Apache Lounge download. The file name should be like httpd-2.4.66-251206-win64-VS17.zip.");
        if (fileName.Contains("win32", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("That is the 32-bit build. Rhapsody Server needs the Win64 one.");

        var target = Path.Combine(Paths.Downloads, $"apache-{version}.zip");
        Directory.CreateDirectory(Paths.Downloads);
        var part = target + ".part";
        p?.Report("Receiving the file...");
        try
        {
            await using (var dst = File.Create(part))
            {
                var buf = new byte[81920]; long total = 0; int n;
                while ((n = await data.ReadAsync(buf, ct)) > 0)
                {
                    total += n;
                    if (total > MaxImportBytes) throw new InvalidDataException("That file is far bigger than an Apache download. Nothing was installed.");
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                }
            }
            p?.Report("Checking the archive...");
            if (!ApacheResolver.LooksLikeApacheZip(part))
                throw new InvalidDataException("That zip doesn't contain Apache24/bin/httpd.exe, so it isn't an Apache for Windows download. Nothing was installed.");
            File.Move(part, target, overwrite: true);
        }
        finally { try { if (File.Exists(part)) File.Delete(part); } catch { /* best effort */ } }

        var pkg = Catalog.Versioned("apache", VersionUtil.Series(version), version, "");
        p?.Report($"Installing Apache {version}...");
        await ReplaceBuildAsync(pkg, p, ct);
    }

    public Task UninstallVersionAsync(string id, string series)
    {
        if (id == "php" && (Settings.DefaultPhp == series || Settings.Sites.Any(s => s.Php == series)))
            throw new InvalidOperationException($"PHP {series} is the default or used by a site. Switch those first.");
        if (id == "mariadb" && Settings.Sites.Any(s => s.Db == series))
            throw new InvalidOperationException($"MariaDB {series} is used by a site. Move that site to another database first.");
        if (id != "php" && EffectiveActive(id) == series)
            throw new InvalidOperationException($"{Catalog.Shapes[id].Name} {series} is the active version. Make another one active first.");
        var dir = Paths.ComponentDir(id, series);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Settings.Versions.Remove($"{id}-{series}");
        Save();
        return Task.CompletedTask;   // note: database files under data/ are never deleted
    }

    // -------------------------------------------------------------- service specs
    public ServiceSpec SpecFor(string id)
    {
        if (IsExtraDbId(id)) return ExtraDbSpec(ExtraDbSeries(id));
        switch (id)
        {
            case "nginx":
            {
                var pkg = ActivePkg("nginx");
                var dir = Installer.DirOf(pkg);
                var exe = Installer.PathOf(pkg);
                var args = new[]
                {
                    "-p", Util.Fwd(Path.Combine(Paths.Etc, "nginx")) + "/",
                    "-c", Util.Fwd(Path.Combine(Paths.Etc, "nginx", "nginx.conf"))
                };
                // A distro's nginx opens its compiled-in error log (/var/log/nginx) before it reads our config; -e redirects that early log.
                if (!Platform.IsWindows) args = args.Concat(new[] { "-e", Util.Fwd(Path.Combine(Paths.Logs, "nginx-start.log")) }).ToArray();
                return new ServiceSpec(id, "nginx", exe, args, dir, LogOf(id), null, IsBackServer(id) ? Settings.WebBackPort : Settings.HttpPort,
                    new StopCommand(exe, args.Concat(new[] { "-s", "quit" }).ToArray()));
            }
            case "apache":
            {
                var pkg = ActivePkg("apache");
                var dir = Installer.DirOf(pkg);
                var args = new[] { "-d", Util.Fwd(dir), "-f", Util.Fwd(Path.Combine(Paths.Etc, "apache", "httpd.conf")) };
                if (!Platform.IsWindows) args = args.Concat(new[] { "-DFOREGROUND" }).ToArray();   // Apache on Linux forks into the background unless told not to
                return new ServiceSpec(id, "Apache", Installer.PathOf(pkg), args, dir, LogOf(id), null, IsBackServer(id) ? Settings.WebBackPort : Settings.HttpPort);
            }
            case "mariadb":
            {
                var pkg = ActivePkg("mariadb");
                var dir = Installer.DirOf(pkg);
                var admin = Path.Combine(dir, "bin", Util.Exe("mariadb-admin"));
                return new ServiceSpec(id, "MariaDB", Installer.PathOf(pkg),
                    new[] { "--defaults-file=" + Path.Combine(Paths.Etc, "mariadb", pkg.Series, "my.ini"), "--console" },
                    dir, LogOf(id), null, DbBackendPort,
                    new StopCommand(admin, new[] { "--host=127.0.0.1", $"--port={DbBackendPort}", "-uroot", "shutdown" }));
            }
            case "redis":
            {
                var dir = Installer.DirOf(Catalog.Redis);
                var cli = Path.Combine(dir, Util.Exe("redis-cli"));
                return new ServiceSpec(id, "Redis", Installer.PathOf(Catalog.Redis),
                    new[] { Path.Combine(Paths.Etc, "redis", "redis.conf") },
                    dir, LogOf(id), null, Settings.RedisPort,
                    new StopCommand(cli, new[] { "-p", Settings.RedisPort.ToString(), "shutdown", "nosave" }));
            }
            case "mailpit":
            {
                var dir = Installer.DirOf(Catalog.Mailpit);
                return new ServiceSpec(id, "Mailpit", Installer.PathOf(Catalog.Mailpit),
                    new[]
                    {
                        "--smtp", $"127.0.0.1:{Settings.SmtpPort}",
                        "--listen", $"127.0.0.1:{Settings.MailUiPort}",
                        "--database", Path.Combine(Paths.Data, "mailpit.db")
                    },
                    dir, LogOf(id), null, Settings.MailUiPort);
            }
            default:
                throw new ArgumentException($"Unknown service '{id}'");
        }
    }

    ServiceSpec PhpWorkerSpec(string branch, int port, int index)
    {
        // php-cgi takes the port on its command line; PHP-FPM wants a small config file per pool.
        var args = Platform.IsWindows
            ? new[] { "-b", $"127.0.0.1:{port}" }
            : FpmArgs(WritePhpFpmConf(branch, port));
        return new($"php-{branch}-{index}", $"PHP {branch} #{index}", PhpServerExe(branch), args,
            PhpDir(branch), LogOf($"php-{branch}"), PhpEnv(branch), port);
    }

    async Task PrepareAsync(string id, CancellationToken ct)
    {
        if (id == "mariadb")
        {
            await PrepareDbAsync(ActivePkg("mariadb"), DbBackendPort, ct);
        }
        else if (id == "redis")
        {
            var etc = Path.Combine(Paths.Etc, "redis");
            var data = Path.Combine(Paths.Data, "redis");
            Directory.CreateDirectory(etc);
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(etc, "redis.conf"), ConfigWriter.RedisConf(data, Settings.RedisPort));
        }
    }

    void ThrowIfPortBusy(string name, params int[] ports)
    {
        var busy = PortProbe.ListeningAmong(ports);
        if (busy.Length > 0)
            throw new InvalidOperationException(
                $"{name} can't start: port {string.Join(", ", busy)} is already in use by another program " +
                (Platform.IsLinux
                    ? "(often a system apache2, nginx, mariadb or redis-server). Press \"Stop system services\" on the Services tab, or change the port in settings.json."
                    : "(IIS, Skype, another MySQL/Apache?). Change the port in settings.json or stop that program."));
    }

    async Task EnsureRuntimeAsync(IProgress<string>? p, CancellationToken ct)
    {
        if (VcRedist.IsInstalled()) return;
        try
        {
            p?.Report("Installing the Microsoft VC++ runtime (Windows will ask for approval)...");
            await Installer.EnsureAsync(Catalog.VcRedist, p, ct);
            await VcRedist.InstallAsync(Installer.PathOf(Catalog.VcRedist), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            p?.Report("Couldn't install the VC++ runtime automatically; continuing. If PHP won't start, install it from aka.ms/vs/17/release/vc_redist.x64.exe");
        }
    }

    // --------------------------------------------------------------- start / stop
    public async Task StartServiceAsync(string id, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (id == WebServerId) { await StartWebAsync(p, ct); return; }
        if (IsBackServer(id)) { await StartWebAsync(p, ct); return; }   // it only ever runs together with the front server
        if (IsExtraDbId(id)) { await StartExtraDbAsync(ExtraDbSeries(id), p, ct); return; }
        if (IsWorkerId(id)) { await StartWorkerAsync(id, p, ct); return; }

        await EnsureRuntimeAsync(p, ct);
        string name;
        if (id == "mariadb") name = (await EnsureActiveAsync("mariadb", p, ct)).Name;
        else
        {
            var pkg = id switch { "redis" => Catalog.Redis, "mailpit" => Catalog.Mailpit, _ => throw new ArgumentException($"Unknown service '{id}'") };
            await EnsureFixedAsync(pkg, p, ct);
            name = pkg.Name;
        }
        await PrepareAsync(id, ct);

        if (Supervisor.Get(id)?.State is ServiceState.Running or ServiceState.Starting) return;
        var spec = SpecFor(id);
        ThrowIfPortBusy(name, id == "mailpit" ? new[] { Settings.SmtpPort, Settings.MailUiPort }
            : id == "mariadb" && Settings.ProfilingEnabled ? new[] { spec.ReadyPort!.Value, Settings.MariaDbPort }
            : new[] { spec.ReadyPort!.Value });

        p?.Report($"Starting {name}...");
        await Supervisor.Register(spec).StartAsync(ct: ct);
        if (id == "mariadb" && Settings.ProfilingEnabled) StartDbProxy();
        // The sites that chose another MariaDB version need their own server up too. Done here, one after the other, so two
        // starts never initialise the same data folder at once.
        if (id == "mariadb") foreach (var s in ExtraDbSeriesInUse) await StartExtraDbAsync(s, p, ct);
    }

    async Task StartWebAsync(IProgress<string>? p, CancellationToken ct)
    {
        if (Supervisor.Get(WebServerId)?.State is ServiceState.Running or ServiceState.Starting) return;

        await EnsureRuntimeAsync(p, ct);
        await AdoptInstalledPhpAsync(p, ct);
        if (Settings.ProfilingEnabled) StartProbe();   // before php.ini is written: the collector only adds the probe tag if it is being served
        await Task.WhenAll(
            EnsureActiveAsync(WebServerId, p, ct),
            Installer.EnsureAsync(Catalog.PhpMyAdmin, p, ct),
            Installer.EnsureAsync(Catalog.Mkcert, p, ct),
            Task.WhenAll(BranchesInUse.Select(b => EnsurePhpAsync(b, p, ct))));

        await EnsureLowPortsAsync(p);
        ThrowIfPortBusy(ActivePkg(WebServerId).Name, Settings.HttpPort, Settings.HttpsPort);
        await WriteWebConfigAsync(p, ct);
        await StartBackServerAsync(p, ct);
        if (Settings.ProfilingEnabled) StartTailer();
        HostsFile.Apply(AllDomains());   // phpmyadmin.test / mail.test need entries from the very first start
        await StartPhpWorkersAsync(ct);
        p?.Report($"Starting {ActivePkg(WebServerId).Name}...");
        await Supervisor.Register(SpecFor(WebServerId)).StartAsync(ct: ct);
        await StartEnabledWorkersAsync(p, ct);
    }

    /// <summary>Starts the second web server (the one some sites are pinned to), if there is one. Its config has to be written already.</summary>
    async Task StartBackServerAsync(IProgress<string>? p, CancellationToken ct)
    {
        if (BackServerId is not { } b || Supervisor.Get(b)?.State is ServiceState.Running or ServiceState.Starting) return;
        ThrowIfPortBusy(ActivePkg(b).Name, Settings.WebBackPort);
        p?.Report($"Starting {ActivePkg(b).Name} for the sites pinned to it...");
        await Supervisor.Register(SpecFor(b)).StartAsync(ct: ct);
    }

    /// <summary>Starts everything. One service that can't start doesn't hide the others: it reports what started and what didn't, with each reason.</summary>
    public async Task StartAllAsync(IProgress<string>? p = null, CancellationToken ct = default)
    {
        var ids = CoreServiceIds.Append(WebServerId).ToArray();
        var tasks = ids.Select(id => StartServiceAsync(id, p, ct)).ToArray();
        try { await Task.WhenAll(tasks); } catch { /* each result is read below */ }
        ct.ThrowIfCancellationRequested();

        var failed = ids.Zip(tasks, (id, t) => (id, t)).Where(x => x.t.IsFaulted).ToList();
        if (failed.Count == 0) return;
        string Nice(string id) => id switch { "mariadb" => "MariaDB", "redis" => "Redis", "mailpit" => "Mailpit", "nginx" => "nginx", "apache" => "Apache", _ => id };
        var reasons = failed.Select(x => (Name: Nice(x.id), Why: x.t.Exception!.GetBaseException().Message)).ToList();
        foreach (var r in reasons) p?.Report($"{r.Name}: {r.Why}");
        var started = ids.Except(failed.Select(x => x.id)).Select(Nice).ToList();
        if (reasons.Count == 1 && started.Count == 0) throw new InvalidOperationException(reasons[0].Why);
        throw new InvalidOperationException(
            (started.Count > 0 ? $"Started: {string.Join(", ", started)}.\n\n" : "") +
            "Couldn't start:\n" + string.Join("\n\n", reasons.Select(r => $"{r.Name}: {r.Why}")));
    }

    public async Task StopServiceAsync(string id)
    {
        if (IsExtraDbId(id))
        {
            StopExtraProxy(ExtraDbSeries(id));
            await (Supervisor.Get(id)?.StopAsync() ?? Task.CompletedTask);
            return;
        }
        if (id == "mariadb") StopDbProxy();                 // drop app connections first, then MariaDB
        if (id == WebServerId)
        {
            StopTailer();
            StopProbe();
            await (Supervisor.Get(id)?.StopAsync() ?? Task.CompletedTask);
            foreach (var other in WebServerIds.Where(x => x != id)) await (Supervisor.Get(other)?.StopAsync() ?? Task.CompletedTask);
            await StopWorkersAsync();
            await Task.WhenAll(Supervisor.All.Where(s => s.Spec.Id.StartsWith("php-")).Select(s => s.StopAsync()));
        }
        else await (Supervisor.Get(id)?.StopAsync() ?? Task.CompletedTask);
    }

    public Task StopAllAsync()
    {
        StopDbProxy();
        StopAllExtraProxies();
        StopTailer();
        StopProbe();
        return Supervisor.StopAllAsync();
    }

    // ------------------------------------------------------------------ profiling
    void StartDbProxy()
    {
        if (_dbProxy != null) return;
        Profiling.IConnectionOwners owners = Profiling.ConnectionOwners.Create();
        var proxy = new Profiling.MySqlProxy(Settings.MariaDbPort, Settings.MariaDbInternalPort, Profile, owners);
        proxy.Start();
        _dbProxy = proxy;
    }

    void StopDbProxy() { _dbProxy?.Dispose(); _dbProxy = null; }

    void StartTailer()
    {
        StopTailer();
        try { File.Delete(ProfileLogPath); } catch { /* still in use: the tailer starts at the end anyway */ }
        try { File.Delete(PhpProfileLogPath); } catch { }
        _tailer = new Profiling.AccessLogTailer(ProfileLogPath, Settings.WebServer, Profile);
        _tailer.Start();
        _phpTailer = new Profiling.PhpLogTailer(PhpProfileLogPath, Profile);
        _phpTailer.Start();
    }

    /// <summary>Reads whatever PHP has logged since the last look (the tailers also poll once a second).</summary>
    public void PollProfileLogs() { _tailer?.PollOnce(); _phpTailer?.PollOnce(); }

    /// <summary>Starts the browser probe's local server. If its port is taken, profiling simply runs without the browser probe.</summary>
    void StartProbe()
    {
        StopProbe();
        if (!Settings.ProfilingEnabled || !Settings.ProfilingBrowserProbe) return;
        var probe = new Profiling.ProbeServer(Profile, Settings.ProbePort, Settings.Tld);
        if (probe.TryStart()) _probe = probe; else probe.Dispose();
    }

    void StopProbe() { _probe?.Dispose(); _probe = null; }

    void StopTailer() { _tailer?.Dispose(); _tailer = null; _phpTailer?.Dispose(); _phpTailer = null; }

    /// <summary>
    /// Switching profiling moves MariaDB's port and changes the web server's logging, so whatever was running
    /// is restarted. Off by default: with it off nothing is logged, proxied or parsed.
    /// </summary>
    public async Task SetProfilingAsync(bool on, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (Settings.ProfilingEnabled == on) return;
        bool Up(string id) => Supervisor.Get(id)?.State is ServiceState.Running or ServiceState.Starting;
        var dbWas = Up("mariadb");
        var webWas = Up(WebServerId);
        var extrasWas = Supervisor.All.Select(x => x.Spec.Id).Where(IsExtraDbId).Where(Up).ToList();   // their ports move too

        foreach (var e in extrasWas) await StopServiceAsync(e);
        if (dbWas) await StopServiceAsync("mariadb");
        if (webWas) await StopServiceAsync(WebServerId);
        Settings.ProfilingEnabled = on;
        Save();
        if (!on) Profile.Clear();
        p?.Report(on ? "Profiling on" : "Profiling off");
        if (dbWas) await StartServiceAsync("mariadb", p, ct);
        foreach (var e in extrasWas) await StartServiceAsync(e, p, ct);
        if (webWas) await StartServiceAsync(WebServerId, p, ct);
    }

    Task StartPhpWorkersAsync(CancellationToken ct) => Task.WhenAll(
        BranchesInUse
            .SelectMany(b => PhpPorts.Ports(b, Settings.PhpWorkersPerVersion).Select((port, i) => (b, port, i)))
            .Select(x => Supervisor.Register(PhpWorkerSpec(x.b, x.port, x.i)).StartAsync(ct: ct)));

    // ---------------------------------------------------------------- web config
    async Task WriteWebConfigAsync(IProgress<string>? p, CancellationToken ct)
    {
        var certs = new CertManager(Paths, Installer.PathOf(Catalog.Mkcert));
        if (!Settings.CaInstalled)
        {
            p?.Report(Platform.IsWindows ? "Installing local certificate authority (Windows may ask you to confirm)..." : "Installing local certificate authority (you may be asked for your password)...");
            await certs.InstallCaAsync(ct);
            Settings.CaInstalled = true;
            Save();
        }

        var specs = BuildSiteSpecs();
        foreach (var s in specs.Where(s => s.Https)) await certs.EnsureAsync(s.Domain, ct);
        if (BackServerId is { } backId) await EnsureActiveAsync(backId, p, ct);

        var defaultRoot = Path.Combine(Paths.Etc, "default-site");
        Directory.CreateDirectory(defaultRoot);
        File.WriteAllText(Path.Combine(defaultRoot, "index.html"), ConfigWriter.DefaultPageHtml(specs.Select(x => x.Domain)));

        WriteServerConfig(WebServerId, specs, defaultRoot, back: false);
        if (BackServerId is { } b2)
            WriteServerConfig(b2, specs.Where(x => x.BackPort > 0).ToList(), null, back: true);
        WritePhpMyAdminConfig();
    }

    bool? _nginxSubFilter;
    /// <summary>
    /// Whether this nginx can rewrite page content (the sub_filter module), which shared sites use to turn their .test links into the
    /// address the phone used. The nginx we download for Windows has it; a distro's build might not, and an unknown directive stops nginx.
    /// </summary>
    bool NginxHasSubFilter()
    {
        if (_nginxSubFilter is { } known) return known;
        if (Platform.IsWindows) return (_nginxSubFilter = true).Value;
        try
        {
            var r = ProcessRunner.RunAsync(Installer.PathOf(ActivePkg("nginx")), new[] { "-V" }, timeout: TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            _nginxSubFilter = r.Output.Contains("http_sub_module", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or OperationCanceledException)
        { _nginxSubFilter = false; }
        return _nginxSubFilter.Value;
    }

    void WriteServerConfig(string id, IReadOnlyList<SiteSpec> specs, string? defaultRoot, bool back)
    {
        var prefix = Path.Combine(Paths.Etc, id);
        Directory.CreateDirectory(Path.Combine(prefix, "logs"));
        Directory.CreateDirectory(Path.Combine(prefix, "temp"));
        var listen = back ? Settings.WebBackPort : 0;
        var htpasswd = Path.Combine(prefix, "share.htpasswd");
        if (Settings.SharePasswordOn && !string.IsNullOrEmpty(Settings.SharePassword))
            File.WriteAllText(htpasswd, LanShare.HtpasswdLine(LanShare.User, Settings.SharePassword) + "\n");
        else if (File.Exists(htpasswd))
            File.WriteAllText(htpasswd, "");   // empty file: nobody can log in, and the config never points at it anyway
        if (id == "nginx")
        {
            var fcgi = Path.Combine(prefix, "fastcgi_params");
            File.WriteAllText(fcgi, back ? ConfigWriter.FastCgiParamsBack : ConfigWriter.FastCgiParams);
            File.WriteAllText(Path.Combine(prefix, "nginx.conf"),
                ConfigWriter.Nginx(Settings, specs, Installer.DirOf(ActivePkg("nginx")), prefix, fcgi, Settings.ProfilingEnabled, defaultRoot, BrowserProbeActive, listen,
                    tempDir: Platform.IsWindows ? null : Path.Combine(prefix, "temp"), subFilter: NginxHasSubFilter()));
        }
        else
        {
            File.WriteAllText(Path.Combine(prefix, "httpd.conf"),
                ConfigWriter.Apache(Settings, specs, Installer.DirOf(ActivePkg("apache")), prefix, Settings.ProfilingEnabled, ApacheOptionalModules(), defaultRoot, BrowserProbeActive, listen, LinuxApacheFor(ActivePkg("apache"))));
        }
    }

    void WritePhpMyAdminConfig()
    {
        var dir = Installer.DirOf(Catalog.PhpMyAdmin);
        if (!File.Exists(Path.Combine(dir, "index.php"))) return;
        if (string.IsNullOrEmpty(Settings.PmaSecret))
        {
            Settings.PmaSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            Save();
        }
        var tmp = Path.Combine(Paths.Data, "pma-tmp");
        Directory.CreateDirectory(tmp);
        File.WriteAllText(Path.Combine(dir, "config.inc.php"),
            ConfigWriter.PhpMyAdminConfig(Settings.PmaSecret, tmp, DbBackendPort,
                ExtraDbSeriesInUse.Select(x => ($"MariaDB {x}", DbBackendPortFor(x))).ToList(),
                DefaultDbSeries is { } d ? $"MariaDB {d} (default)" : null));
        // php-cgi reads .user.ini from the script's folder before the script runs. phpMyAdmin is older than the newest PHP,
        // and a single deprecation notice printed before it starts its session is enough to break its login page.
        File.WriteAllText(Path.Combine(dir, ".user.ini"), ConfigWriter.PhpMyAdminUserIni);
    }

    public async Task ReloadWebServerAsync(CancellationToken ct = default)
    {
        if (Supervisor.Get(WebServerId) is not { State: ServiceState.Running } front)
        {
            // The front isn't up, but a leftover back server (its pin was just removed, say) shouldn't linger.
            foreach (var i in WebServerIds) await (Supervisor.Get(i)?.StopAsync() ?? Task.CompletedTask);
            return;
        }

        // A full restart for both. nginx's "-s reload" on Windows leaves the old worker processes alive and still accepting
        // connections, so a newly added site can keep getting the old configuration. Restarting takes about a second.
        foreach (var i in WebServerIds.Where(x => x != WebServerId)) await (Supervisor.Get(i)?.StopAsync() ?? Task.CompletedTask);
        await front.StopAsync();
        await StartBackServerAsync(null, ct);
        await Supervisor.Register(SpecFor(WebServerId)).StartAsync(ct: ct);
    }

    public async Task SwitchWebServerAsync(WebServerKind kind, IProgress<string>? p = null, CancellationToken ct = default)
    {
        if (kind == Settings.WebServer) return;
        var wasRunning = Supervisor.Get(WebServerId)?.State == ServiceState.Running;
        await StopServiceAsync(WebServerId);
        Settings.WebServer = kind;
        Save();
        if (wasRunning) await StartWebAsync(p, ct);
    }

    // -------------------------------------------------------------------- sites
    public void ValidateSite(Site s)
    {
        if (!NameRx.IsMatch(s.Name))
            throw new ArgumentException("Site name: lowercase letters, digits and hyphens only (e.g. 'my-app').");
        if (Reserved.Contains(s.Name))
            throw new ArgumentException($"'{s.Name}' is reserved.");
        if (!PhpResolver.SupportedBranches.Contains(s.Php))
            throw new ArgumentException($"Unsupported PHP version '{s.Php}'.");
        if (!Directory.Exists(s.Root))
            throw new DirectoryNotFoundException($"Project folder not found: {s.Root}");
        s.Db = (s.Db ?? "").Trim();
        if (s.Db.Length > 0 && !SeriesRx.IsMatch(s.Db))
            throw new ArgumentException($"Database version '{s.Db}' isn't a MariaDB version (use something like 11.4).");
        ValidateWorkers(s.Workers);
        s.Server = (s.Server ?? "").Trim().ToLowerInvariant();
        if (s.Server.Length > 0 && s.Server is not ("nginx" or "apache"))
            throw new ArgumentException($"Web server '{s.Server}' must be nginx or apache (or blank to follow the default).");
        s.PublicDir = Site.NormalizePublicDir(s.PublicDir);   // blank or "/" = serve the project folder itself
        if (s.PublicDir.Length > 0 && !Directory.Exists(Path.Combine(s.Root, s.PublicDir)))
            throw new DirectoryNotFoundException(
                $"There is no \"{s.PublicDir}\" folder inside {s.Root}. Leave the public folder blank to serve the project folder itself.");
    }

    /// <param name="useManifest">
    /// True when a person adds an existing folder: if the folder has a rhapsody-server.json, its PHP version, public folder, HTTPS
    /// choice and extensions are used, and anything that differs on this machine is reported through <paramref name="p"/>.
    /// False for changes the person makes by hand (such as switching PHP in the table), which must not be undone by the file.
    /// </param>
    public async Task<Site> AddSiteAsync(Site site, IProgress<string>? p = null, CancellationToken ct = default, bool useManifest = false)
    {
        ProjectManifest? manifest = null;
        if (useManifest && Directory.Exists(site.Root))
        {
            manifest = ProjectManifest.Load(site.Root);   // a broken file throws a plain message instead of being ignored
            if (manifest != null) foreach (var n in ApplyManifestFields(manifest, site)) p?.Report(n);
        }
        ValidateSite(site);
        await EnsurePhpAsync(site.Php, p, ct);
        await EnsureSiteDbAsync(site, lenient: manifest != null, p, ct);
        if (manifest != null) foreach (var n in await ApplyManifestExtensionsAsync(manifest, site.Php, p, ct)) p?.Report(n);
        if (manifest != null) foreach (var n in await ApplyManifestModulesAsync(manifest, site, p, ct)) p?.Report(n);
        if (manifest != null) foreach (var n in await ApplyManifestServicesAsync(manifest, p, ct)) p?.Report(n);
        Settings.Sites.RemoveAll(x => x.Name == site.Name);
        Settings.Sites.Add(site);
        Save();
        await ApplyAsync(p, ct);
        return site;
    }

    // ----------------------------------------------------- project manifest (rhapsody-server.json)
    /// <summary>Copies the manifest's PHP, public folder and HTTPS choice onto the site, and returns sentences about what it did and what differs here.</summary>
    public IReadOnlyList<string> ApplyManifestFields(ProjectManifest m, Site site)
    {
        var problems = m.Problems();
        if (problems.Count > 0)
            throw new ArgumentException($"{ProjectManifest.FileName} has a problem: " + string.Join(" ", problems));

        var notes = new List<string> { $"Using {ProjectManifest.FileName} from the project." };
        if (m.Php != null && m.Php != site.Php) { notes.Add($"PHP {m.Php} (the project's choice, instead of {site.Php})."); site.Php = m.Php; }
        if (m.PublicDir != null) site.PublicDir = m.PublicDir;
        if (m.Https.HasValue) site.Https = m.Https.Value;

        if (m.Db?.Engine != null && !m.Db.Engine.Equals("mariadb", StringComparison.OrdinalIgnoreCase))
            notes.Add($"The project asks for the {m.Db.Engine} database; only MariaDB is bundled so far, so the site will use MariaDB.");
        else if (m.Db?.Version != null)
        {
            site.Db = m.Db.Version;
            var active = DefaultDbSeries;
            notes.Add(active == m.Db.Version
                ? $"MariaDB {m.Db.Version}, as the project asks."
                : $"MariaDB {m.Db.Version}, as the project asks (this machine's default is {active ?? "not installed yet"}). It runs next to the default as its own server, with its own databases, which start empty.");
        }
        if (m.Workers is { Count: > 0 })
        {
            var before = site.Workers;
            site.Workers = m.Workers.Select(w =>
            {
                var cmd = (w.Command ?? "").Trim();
                var same = before.FirstOrDefault(x => x.Name == (w.Name ?? "").Trim().ToLowerInvariant() && x.Command == cmd);
                return new SiteWorker { Name = (w.Name ?? "").Trim().ToLowerInvariant(), Command = cmd, EverySeconds = w.Every ?? 0, Enabled = same?.Enabled ?? false };
            }).ToList();
            var fresh = site.Workers.Where(w => !w.Enabled).Select(w => w.Name).ToList();
            if (fresh.Count > 0)
                notes.Add($"The project defines background workers ({string.Join(", ", fresh)}). They are off until you turn them on (Sites, Workers), because they run commands on this computer.");
        }
        if (m.Web?.Server != null)
        {
            site.Server = m.Web.Server.ToLowerInvariant();
            notes.Add(site.Server == WebServerId
                ? $"Served by {site.Server}, as the project asks."
                : $"Served by {site.Server}, as the project asks (this machine's default is {WebServerId}). {char.ToUpper(site.Server[0])}{site.Server[1..]} runs behind the default one for this site.");
        }
        return notes;
    }

    /// <summary>Turns on the Apache modules the manifest lists, if the site is served by Apache and this Apache has them (never turns any off).</summary>
    public async Task<IReadOnlyList<string>> ApplyManifestModulesAsync(ProjectManifest m, Site site, IProgress<string>? p, CancellationToken ct)
    {
        var notes = new List<string>();
        if (m.Web?.Modules is not { Count: > 0 } || ServerOf(site) != "apache") return notes;
        await EnsureActiveAsync("apache", p, ct);
        var available = ApacheModuleCatalog.Discover(Installer.DirOf(ActivePkg("apache"))) ?? new List<string>();
        var have = ApacheModuleCatalog.Optional(Settings.ApacheModules, available).ToHashSet();
        var wanted = m.Web.Modules.Select(x => x.Trim().ToLowerInvariant()).Distinct().Where(x => !ApacheModuleCatalog.Required.Contains(x)).ToList();
        var absent = wanted.Where(x => !available.Contains(x)).ToList();
        var add = wanted.Except(absent).Where(x => !have.Contains(x)).ToList();
        if (absent.Count > 0) notes.Add($"This Apache has no module named: {string.Join(", ", absent)}.");
        if (add.Count > 0)
        {
            Settings.ApacheModules = ApacheModuleCatalog.Optional(have.Concat(add), available).ToList();
            Save();
            notes.Add($"Turned on Apache modules: {string.Join(", ", add)}.");
        }
        return notes;
    }

    /// <summary>Starts the services the manifest says the project needs (Redis, the mail catcher). A failure is a note, never a refusal.</summary>
    public async Task<IReadOnlyList<string>> ApplyManifestServicesAsync(ProjectManifest m, IProgress<string>? p, CancellationToken ct)
    {
        var notes = new List<string>();
        foreach (var id in (m.Services ?? new()).Select(x => x.Trim().ToLowerInvariant()).Distinct().Where(x => ProjectManifest.ServiceNames.Contains(x)))
        {
            if (Supervisor.Get(id)?.State is ServiceState.Running or ServiceState.Starting) continue;
            try { await StartServiceAsync(id, p, ct); notes.Add($"Started {id}, which the project needs."); }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException)
            { notes.Add($"The project needs {id}, but it didn't start: {ex.Message}"); }
        }
        return notes;
    }

    /// <summary>Pins a site to nginx or Apache, or (blank) lets it follow the default. A running web server restarts to pick it up.</summary>
    public async Task SetSiteServerAsync(string siteName, string server, IProgress<string>? p = null, CancellationToken ct = default)
    {
        var site = Settings.Sites.FirstOrDefault(x => x.Name.Equals(siteName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There is no site called \"{siteName}\".");
        server = (server ?? "").Trim().ToLowerInvariant();
        if (server.Length > 0 && server is not ("nginx" or "apache"))
            throw new ArgumentException($"'{server}' isn't a web server (use nginx or apache).");
        if (server == WebServerId) server = "";   // same as the default: just follow it
        if (server.Length > 0) await EnsureActiveAsync(server, p, ct);   // download first, so a failure leaves the site as it was
        site.Server = server;
        Save();
        await ApplyAsync(p, ct);
    }

    /// <summary>Turns on the extensions the manifest lists (never turns any off). PHP must already be installed.</summary>
    public async Task<IReadOnlyList<string>> ApplyManifestExtensionsAsync(ProjectManifest m, string branch, IProgress<string>? p, CancellationToken ct)
    {
        var notes = new List<string>();
        if (m.Extensions is not { Count: > 0 }) return notes;
        var available = PhpExtensions.Discover(PhpDir(branch), branch);
        var on = PhpExtensions.Effective(Settings.PhpExtensions.GetValueOrDefault(branch), branch, available).ToHashSet();
        var wanted = m.Extensions.Select(x => x.Trim().ToLowerInvariant()).Distinct().ToList();
        var missing = wanted.Where(x => !on.Contains(x)).ToList();
        var absent = missing.Where(x => !available.Contains(x)).ToList();
        var toAdd = missing.Except(absent).ToList();
        if (absent.Count > 0) notes.Add($"PHP {branch} has no build of: {string.Join(", ", absent)}.");
        if (toAdd.Count > 0)
        {
            await SetPhpExtensionsAsync(branch, on.Concat(toAdd), p, ct);
            notes.Add($"Turned on PHP extensions: {string.Join(", ", toAdd)}.");
        }
        return notes;
    }

    /// <summary>What this site's environment looks like right now, as a manifest. Keeps keys already in the project's file that this app doesn't know.</summary>
    public ProjectManifest BuildManifest(Site site)
    {
        ProjectManifest m;
        try { m = ProjectManifest.Load(site.Root) ?? new ProjectManifest(); }
        catch (ArgumentException) { m = new ProjectManifest(); }   // a broken file is replaced by a good one when the person asks to save
        m.Version = ProjectManifest.CurrentVersion;
        m.Php = site.Php;
        m.PublicDir = site.PublicDir;
        m.Https = site.Https;
        if (IsSeriesInstalled("php", site.Php))
        {
            var available = PhpExtensions.Discover(PhpDir(site.Php), site.Php);
            m.Extensions = PhpExtensions.Effective(Settings.PhpExtensions.GetValueOrDefault(site.Php), site.Php, available)
                .Where(e => !PhpExtensions.Essential.Contains(e)).OrderBy(e => e, StringComparer.Ordinal).ToList();
        }
        m.Db ??= new ProjectManifest.ManifestDb();
        m.Db.Engine = "mariadb";
        m.Db.Version = SiteDbSeries(site) ?? m.Db.Version;
        m.Workers = site.Workers.Count == 0 ? null
            : site.Workers.Select(w => new ProjectManifest.ManifestWorker { Name = w.Name, Command = w.Command, Every = w.EverySeconds > 0 ? w.EverySeconds : null }).ToList();
        m.Web ??= new ProjectManifest.ManifestWeb();
        m.Web.Server = ServerOf(site);
        if (ServerOf(site) == "apache") m.Web.Modules = ApacheModuleCatalog.Optional(Settings.ApacheModules, null).OrderBy(x => x, StringComparer.Ordinal).ToList();

        return m;
    }

    /// <summary>Writes rhapsody-server.json into the site's folder and returns its path.</summary>
    public string WriteManifest(string siteName)
    {
        var site = Settings.Sites.FirstOrDefault(x => x.Name.Equals(siteName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There is no site called \"{siteName}\".");
        if (!Directory.Exists(site.Root)) throw new DirectoryNotFoundException($"Project folder not found: {site.Root}");
        BuildManifest(site).Save(site.Root);
        return ProjectManifest.PathIn(site.Root);
    }

    // ------------------------------------------------------------------ terminal shims
    public string ShimsDir => Path.Combine(Paths.Root, "shims");

    /// <summary>Keeps the shim folder's map of sites and default PHP current. Quiet: a failure here never blocks anything else.</summary>
    public void RefreshShims()
    {
        try
        {
            new CliShims(ShimsDir).Write(
                Settings.Sites.Select(s => new CliShims.Site(s.Root, s.Php)),
                EffectiveActive("php") ?? Settings.DefaultPhp,
                Installer.PathOf(Catalog.Composer),
                Path.Combine(Paths.Data, "composer"),
                Paths.Bin, Path.Combine(Paths.Etc));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public bool CliOnPath => UserPath.Contains(ShimsDir);

    /// <summary>Puts the shim folder at the front of the user's PATH, or takes it out. Terminals opened afterwards see the change.</summary>
    public void SetCliOnPath(bool on)
    {
        if (!UserPath.IsAvailable) throw new InvalidOperationException("The terminal commands are only available on Windows and Linux.");
        RefreshShims();
        if (on) UserPath.Add(ShimsDir); else UserPath.Remove(ShimsDir);
    }

    public async Task RemoveSiteAsync(string name, IProgress<string>? p = null, CancellationToken ct = default)
    {
        await StopWorkersAsync(name);
        Settings.SharedSites.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
        Settings.Sites.RemoveAll(x => x.Name == name);
        Save();
        await ApplyAsync(p, ct);
    }

    /// <summary>Re-sync hosts file and (if the web server is up) its config. Safe to call again after granting hosts access.</summary>
    public async Task ApplyAsync(IProgress<string>? p = null, CancellationToken ct = default)
    {
        HostsFile.Apply(AllDomains());
        if (Supervisor.Get(WebServerId)?.State == ServiceState.Running)
        {
            foreach (var b in BranchesInUse) await EnsurePhpAsync(b, p, ct);
            await WriteWebConfigAsync(p, ct);
            await StartPhpWorkersAsync(ct);
            await ReloadWebServerAsync(ct);
        }
    }

    public void Dispose()
    {
        StopDbProxy();
        StopAllExtraProxies();
        StopTailer();
        StopProbe();
        Supervisor.Dispose();
    }
}
