using System.Text.RegularExpressions;

namespace RhapsodyServer.Core;

/// <summary>
/// Per-site database versions.
///
/// The default MariaDB (the one on the Versions page marked active) is untouched: same service, same port, same data folder.
/// A site that picks another series gets that series as an extra server, <c>mariadb-10.6</c>, with its own data folder
/// (data\mariadb\10.6), its own port (assigned once, kept in settings.json) and its own log. Extra servers are started and stopped
/// with the rest of the stack, and only exist while a site uses them.
///
/// Databases are never shared between versions: a data folder written by one version can't safely be opened by an older one.
/// Switching a site can copy its databases across (a SQL dump and import), and never overwrites anything on the other side.
/// </summary>
public sealed partial class Stack
{
    public const string ExtraDbPrefix = "mariadb-";
    public static readonly Regex SeriesRx = new(@"^\d{1,3}(\.\d{1,3}){0,2}$");
    static readonly string[] SystemDatabases = { "mysql", "information_schema", "performance_schema", "sys" };

    public static bool IsExtraDbId(string id) => id.StartsWith(ExtraDbPrefix, StringComparison.Ordinal) && SeriesRx.IsMatch(id[ExtraDbPrefix.Length..]);
    public static string ExtraDbId(string series) => ExtraDbPrefix + series;
    public static string ExtraDbSeries(string id) => id[ExtraDbPrefix.Length..];

    readonly Dictionary<string, Profiling.MySqlProxy> _extraProxies = new();

    /// <summary>The series the default MariaDB runs, or null while none is installed.</summary>
    public string? DefaultDbSeries => EffectiveActive("mariadb");

    /// <summary>Which series a site's databases live on: its own choice, or the default.</summary>
    public string? SiteDbSeries(Site s) => string.IsNullOrEmpty(s.Db) ? DefaultDbSeries : s.Db;

    /// <summary>Series that need their own server right now: chosen by a site and different from the default one.</summary>
    public IReadOnlyList<string> ExtraDbSeriesInUse
    {
        get
        {
            var def = DefaultDbSeries;
            return Settings.Sites.Select(s => s.Db).Where(d => !string.IsNullOrEmpty(d) && d != def).Distinct()
                .OrderBy(d => d, VersionUtil.Comparer).ToList();
        }
    }

    // ------------------------------------------------------------------ ports
    /// <summary>How far an extra server's internal port sits above its public one (the same gap the default has while profiling).</summary>
    int DbInternalOffset => Math.Max(1, Settings.MariaDbInternalPort - Settings.MariaDbPort);

    /// <summary>The port apps use for a series. The default keeps its usual port; an extra one gets the next free port, once, and keeps it.</summary>
    public int DbPublicPort(string series)
    {
        if (series == DefaultDbSeries) return Settings.MariaDbPort;
        if (Settings.DbInstancePorts.TryGetValue(series, out var known)) return known;

        var taken = new HashSet<int>
        {
            Settings.MariaDbPort, Settings.MariaDbInternalPort, Settings.RedisPort, Settings.SmtpPort, Settings.MailUiPort,
            Settings.HttpPort, Settings.HttpsPort, Settings.UiPort, Settings.ProbePort
        };
        foreach (var p in Settings.DbInstancePorts.Values) { taken.Add(p); taken.Add(p + DbInternalOffset); }
        var port = Settings.MariaDbPort + 1;
        while (taken.Contains(port) || taken.Contains(port + DbInternalOffset) || PortProbe.IsListening(port) || PortProbe.IsListening(port + DbInternalOffset))
            port++;
        Settings.DbInstancePorts[series] = port;
        Save();
        return port;
    }

    /// <summary>The port MariaDB itself listens on: the public one, or (while profiling, when a recording proxy takes the public one) the internal one.</summary>
    public int DbBackendPortFor(string series) =>
        series == DefaultDbSeries ? DbBackendPort
        : Settings.ProfilingEnabled ? DbPublicPort(series) + DbInternalOffset : DbPublicPort(series);

    // ----------------------------------------------------------- the extra server
    string DbMyIniPath(string series) => Path.Combine(Paths.Etc, "mariadb", series, "my.ini");

    ServiceSpec ExtraDbSpec(string series)
    {
        var id = ExtraDbId(series);
        var pkg = InstalledPkg("mariadb", series);
        var dir = Installer.DirOf(pkg);
        var admin = Path.Combine(dir, "bin", Util.Exe("mariadb-admin"));
        var port = DbBackendPortFor(series);
        return new ServiceSpec(id, $"MariaDB {series}", Installer.PathOf(pkg),
            new[] { "--defaults-file=" + DbMyIniPath(series), "--console" },
            dir, LogOf(id), null, port,
            new StopCommand(admin, new[] { "--host=127.0.0.1", $"--port={port}", "-uroot", "shutdown" }));
    }

    /// <summary>Writes my.ini and creates the data folder (first use) for one installed MariaDB.</summary>
    async Task PrepareDbAsync(Package pkg, int backendPort, CancellationToken ct)
    {
        var dir = Installer.DirOf(pkg);
        var data = Path.Combine(Paths.Data, "mariadb", pkg.Series);   // one data dir per series: a downgrade can't corrupt it
        var etc = Path.Combine(Paths.Etc, "mariadb", pkg.Series);
        Directory.CreateDirectory(etc);
        File.WriteAllText(Path.Combine(etc, "my.ini"), ConfigWriter.MyIni(dir, data, backendPort,
            Platform.IsWindows ? null : Path.Combine(Paths.Data, "mariadb", pkg.Series + ".sock")));
        if (!Directory.Exists(Path.Combine(data, "mysql")))
        {
            Directory.CreateDirectory(data);
            var installDb = LinuxComponents.MariaDbInstallDbCandidates(Platform.IsWindows)
                .Select(n => Path.Combine(dir, n)).FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException("MariaDB's database initialiser was not found in " + dir);
            var r = await ProcessRunner.RunAsync(installDb, LinuxComponents.MariaDbInstallDbArgs(Platform.IsWindows, dir, data), dir, ct: ct);
            if (!r.Ok) throw new InvalidOperationException("MariaDB initialisation failed:\n" + r.Output);
        }
    }

    async Task StartExtraDbAsync(string series, IProgress<string>? p, CancellationToken ct)
    {
        if (!SeriesRx.IsMatch(series)) throw new ArgumentException($"'{series}' isn't a MariaDB version.");
        await EnsureRuntimeAsync(p, ct);
        if (!IsSeriesInstalled("mariadb", series))
        {
            p?.Report($"Preparing MariaDB {series}...");
            await InstallVersionAsync("mariadb", series, p, ct);
        }
        var id = ExtraDbId(series);
        await PrepareDbAsync(InstalledPkg("mariadb", series), DbBackendPortFor(series), ct);
        if (Supervisor.Get(id)?.State is ServiceState.Running or ServiceState.Starting) return;

        var spec = ExtraDbSpec(series);
        ThrowIfPortBusy($"MariaDB {series}", Settings.ProfilingEnabled ? new[] { spec.ReadyPort!.Value, DbPublicPort(series) } : new[] { spec.ReadyPort!.Value });
        p?.Report($"Starting MariaDB {series}...");
        await Supervisor.Register(spec).StartAsync(ct: ct);
        if (Settings.ProfilingEnabled) StartExtraProxy(series);
    }

    void StartExtraProxy(string series)
    {
        if (_extraProxies.ContainsKey(series)) return;
        Profiling.IConnectionOwners owners = Profiling.ConnectionOwners.Create();
        var proxy = new Profiling.MySqlProxy(DbPublicPort(series), DbBackendPortFor(series), Profile, owners);
        proxy.Start();
        _extraProxies[series] = proxy;
    }

    void StopExtraProxy(string series)
    {
        if (_extraProxies.Remove(series, out var proxy)) proxy.Dispose();
    }

    void StopAllExtraProxies()
    {
        foreach (var p in _extraProxies.Values) p.Dispose();
        _extraProxies.Clear();
    }

    bool ServiceUp(string id) => Supervisor.Get(id)?.State is ServiceState.Running or ServiceState.Starting;

    /// <summary>
    /// Brings the extra servers in line with the sites: starts the ones sites need (when the default database is up) and stops
    /// the ones nobody uses any more. Also refreshes phpMyAdmin's server list. Does nothing while the database is stopped.
    /// </summary>
    public async Task SyncDbInstancesAsync(IProgress<string>? p = null, CancellationToken ct = default)
    {
        WritePhpMyAdminConfig();
        if (!ServiceUp("mariadb")) return;
        var wanted = ExtraDbSeriesInUse;
        foreach (var s in wanted)
        {
            try { await StartExtraDbAsync(s, p, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Adding or changing a site must not fail because one extra database couldn't start; say why and carry on.
                p?.Report($"MariaDB {s} couldn't start: {ex.Message.Split('\n')[0]}");
            }
        }
        foreach (var running in Supervisor.All.Select(x => x.Spec.Id).Where(IsExtraDbId).ToList())
            if (!wanted.Contains(ExtraDbSeries(running)) && ServiceUp(running)) await StopServiceAsync(running);
    }

    // ------------------------------------------------------------ choosing a version for a site
    /// <summary>
    /// Makes sure the site's chosen MariaDB is installed (bundled copy first, no download). With <paramref name="lenient"/> (a manifest asked for it)
    /// a version that can't be had is reported and the site uses the default instead of failing to be added.
    /// </summary>
    public async Task EnsureSiteDbAsync(Site site, bool lenient, IProgress<string>? p, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(site.Db)) return;
        try { await InstallVersionAsync("mariadb", site.Db, p, ct); }
        catch (Exception ex) when (lenient && ex is InvalidOperationException or HttpRequestException or FileNotFoundException or InvalidDataException or TaskCanceledException)
        {
            p?.Report($"MariaDB {site.Db} isn't available here ({ex.Message.Split('\n')[0]}). The site will use the default database for now.");
            site.Db = "";
        }
    }

    /// <summary>
    /// Moves a site to another MariaDB series ("" = follow the default). Returns plain sentences about what changed.
    /// </summary>
    /// <param name="copyData">Also copy the databases from the server the site was using. Refuses (and changes nothing) if the target already has a database of the same name.</param>
    public async Task<IReadOnlyList<string>> SetSiteDbAsync(string siteName, string series, bool copyData, IProgress<string>? p = null, CancellationToken ct = default)
    {
        var site = Settings.Sites.FirstOrDefault(x => x.Name.Equals(siteName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There is no site called \"{siteName}\".");
        series = (series ?? "").Trim();
        if (series.Length > 0 && !SeriesRx.IsMatch(series)) throw new ArgumentException($"'{series}' isn't a MariaDB version (use something like 11.4).");

        if (DefaultDbSeries == null) await EnsureActiveAsync("mariadb", p, ct);
        var from = SiteDbSeries(site);
        var to = series.Length == 0 ? DefaultDbSeries! : series;
        var notes = new List<string>();

        if (series.Length > 0) await InstallVersionAsync("mariadb", series, p, ct);   // first, so a failure leaves the site as it was
        if (copyData && from != null && from != to) notes.Add(await CopyDatabasesAsync(from, to, p, ct));

        site.Db = series;
        Save();
        var port = DbPublicPort(to);
        notes.Add($"{Domain(site.Name)} now uses MariaDB {to} on 127.0.0.1:{port}.");
        if (SetEnvDbPort(site.Root, port)) notes.Add($"DB_PORT in the project's .env now says {port}.");
        await ApplyAsync(p, ct);        // starts the server it needs, stops ones nobody uses, refreshes phpMyAdmin
        return notes;
    }

    /// <summary>Changes the number on a <c>DB_PORT=</c> line in the project's .env. Returns false when there is no such line (or it isn't a plain number), so nothing else is ever touched.</summary>
    public static bool SetEnvDbPort(string projectRoot, int port)
    {
        var path = Path.Combine(projectRoot, ".env");
        if (!File.Exists(path)) return false;
        var text = File.ReadAllText(path);
        var rx = new Regex(@"^(?<pre>[ \t]*DB_PORT[ \t]*=[ \t]*[""']?)(?<num>\d+)(?<post>[""']?[ \t]*)(?=\r?$)", RegexOptions.Multiline);
        var m = rx.Match(text);
        if (!m.Success) return false;
        if (m.Groups["num"].Value == port.ToString()) return true;
        File.WriteAllText(path, text[..m.Groups["num"].Index] + port + text[(m.Groups["num"].Index + m.Groups["num"].Length)..]);
        return true;
    }

    // ---------------------------------------------------------------- copying databases
    string DbTool(string series, params string[] names)
    {
        var bin = Path.Combine(Installer.DirOf(InstalledPkg("mariadb", series)), "bin");
        return names.Select(n => Path.Combine(bin, n)).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"MariaDB {series} has no {names[0]} in {bin}.");
    }

    async Task EnsureDbUpAsync(string series, IProgress<string>? p, CancellationToken ct)
    {
        if (series == DefaultDbSeries) await StartServiceAsync("mariadb", p, ct);
        else await StartExtraDbAsync(series, p, ct);
    }

    async Task<List<string>> UserDatabasesAsync(string series, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(DbTool(series, Util.Exe("mariadb"), Util.Exe("mysql")),
            new[] { "--host=127.0.0.1", $"--port={DbBackendPortFor(series)}", "-uroot", "-N", "-B", "-e", "SHOW DATABASES" }, ct: ct);
        if (!r.Ok) throw new InvalidOperationException($"Couldn't list MariaDB {series}'s databases:\n{r.Output.Trim()}");
        return r.Output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)
            .Where(l => !SystemDatabases.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// Copies every non-system database from one running server to another through a SQL dump file. The target must not already have a
    /// database with any of the same names: nothing is ever overwritten. The dump file is removed afterwards.
    /// </summary>
    public async Task<string> CopyDatabasesAsync(string fromSeries, string toSeries, IProgress<string>? p, CancellationToken ct)
    {
        if (!SeriesRx.IsMatch(fromSeries) || !SeriesRx.IsMatch(toSeries)) throw new ArgumentException("Not a MariaDB version.");
        if (!IsSeriesInstalled("mariadb", fromSeries)) throw new InvalidOperationException($"MariaDB {fromSeries} isn't installed, so there is nothing to copy from.");
        if (!IsSeriesInstalled("mariadb", toSeries)) await InstallVersionAsync("mariadb", toSeries, p, ct);

        p?.Report($"Starting MariaDB {fromSeries} and {toSeries}...");
        await EnsureDbUpAsync(fromSeries, p, ct);
        await EnsureDbUpAsync(toSeries, p, ct);

        var source = await UserDatabasesAsync(fromSeries, ct);
        if (source.Count == 0) return $"MariaDB {fromSeries} has no databases of yours, so there was nothing to copy.";
        var target = await UserDatabasesAsync(toSeries, ct);
        var clash = source.Intersect(target, StringComparer.OrdinalIgnoreCase).ToList();
        if (clash.Count > 0)
            throw new InvalidOperationException($"MariaDB {toSeries} already has a database called {string.Join(", ", clash)}. Nothing was copied, so nothing there was overwritten. Rename or drop it first, or switch without copying.");

        var dir = Path.Combine(Paths.Data, "db-copy");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"{fromSeries}-to-{toSeries}-{DateTime.Now:yyyyMMdd-HHmmss}.sql");
        try
        {
            p?.Report($"Copying {source.Count} database{(source.Count == 1 ? "" : "s")} ({string.Join(", ", source)})...");
            var dumpArgs = new List<string> { "--host=127.0.0.1", $"--port={DbBackendPortFor(fromSeries)}", "-uroot",
                "--single-transaction", "--routines", "--events", "--triggers", "--default-character-set=utf8mb4", "--result-file=" + file, "--databases" };
            dumpArgs.AddRange(source);
            var dump = await ProcessRunner.RunAsync(DbTool(fromSeries, Util.Exe("mariadb-dump"), Util.Exe("mysqldump")), dumpArgs, timeout: TimeSpan.FromMinutes(30), ct: ct);
            if (!dump.Ok) throw new InvalidOperationException($"Exporting from MariaDB {fromSeries} failed:\n{dump.Output.Trim()}");

            var load = await ProcessRunner.RunAsync(DbTool(toSeries, Util.Exe("mariadb"), Util.Exe("mysql")),
                new[] { "--host=127.0.0.1", $"--port={DbBackendPortFor(toSeries)}", "-uroot", "--default-character-set=utf8mb4", "-e", "source " + Util.Fwd(file) },
                timeout: TimeSpan.FromMinutes(30), ct: ct);
            if (!load.Ok) throw new InvalidOperationException($"Importing into MariaDB {toSeries} failed:\n{load.Output.Trim()}\nThe databases on MariaDB {fromSeries} are untouched.");
        }
        finally { try { File.Delete(file); } catch (IOException) { } }
        return $"Copied {source.Count} database{(source.Count == 1 ? "" : "s")} from MariaDB {fromSeries} to {toSeries}. The originals are still on {fromSeries}.";
    }
}
