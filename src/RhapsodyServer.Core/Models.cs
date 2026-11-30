using System.Text.Json;
using System.Text.Json.Serialization;

namespace RhapsodyServer.Core;

public enum WebServerKind { Nginx, Apache }

public sealed class Site
{
    public string Name { get; set; } = "";            // "myapp" -> myapp.test
    public string Root { get; set; } = "";            // project folder
    public string PublicDir { get; set; } = "";       // docroot relative to Root ("" = the project folder itself)
    public string Php { get; set; } = "8.3";          // PHP branch
    public bool Https { get; set; } = true;
    /// <summary>MariaDB series this site's databases live on (e.g. "10.6"). Blank = follow the default MariaDB.</summary>
    public string Db { get; set; } = "";
    /// <summary>Web server this site is pinned to: "nginx" or "apache". Blank = whichever server is the default.</summary>
    public string Server { get; set; } = "";
    /// <summary>Background processes (queue worker, scheduler) that run while this site is served.</summary>
    public List<SiteWorker> Workers { get; set; } = new();

    /// <summary>
    /// What the user types in the "public folder" box. Blank, "/" and "." all mean "serve the project folder itself"
    /// (Rhapsody and other apps with a root front controller). Anything else is a sub-folder like "public" or "web/public".
    /// Throws for paths that would leave the project folder.
    /// </summary>
    public static string NormalizePublicDir(string? raw)
    {
        var t = (raw ?? "").Trim().Trim('"').Trim();
        if (t.Length == 0) return "";
        if (t.Contains(':') || t.StartsWith(@"\\"))
            throw new ArgumentException("The public folder is relative to the project, e.g. \"public\". Leave it blank to serve the project folder itself.");
        var parts = t.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x != ".").ToList();
        if (parts.Any(x => x == ".."))
            throw new ArgumentException("The public folder has to be inside the project folder (no \"..\").");
        if (parts.Any(x => x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ArgumentException("The public folder name has characters Windows doesn't allow.");
        return string.Join('/', parts);
    }
}

public sealed class Settings
{
    public string Tld { get; set; } = "test";
    public WebServerKind WebServer { get; set; } = WebServerKind.Nginx;
    public string DefaultPhp { get; set; } = "8.3";
    public string Timezone { get; set; } = "UTC";
    public string SitesRoot { get; set; } = "";
    public string RhapsodyPackage { get; set; } = "arout/rhapsody-app";

    public int HttpPort { get; set; } = 80;
    public int HttpsPort { get; set; } = 443;
    /// <summary>Local port of the second web server, used only while some site is pinned to the server that isn't the default.</summary>
    public int WebBackPort { get; set; } = 8081;
    public int MariaDbPort { get; set; } = 3306;
    public int RedisPort { get; set; } = 6379;
    public int SmtpPort { get; set; } = 1025;
    public int MailUiPort { get; set; } = 8025;
    public int PhpWorkersPerVersion { get; set; } = 2;

    /// <summary>
    /// Built-in profiler. When on, MariaDB moves to <see cref="MariaDbInternalPort"/> and a recording proxy
    /// takes over <see cref="MariaDbPort"/>, so apps keep using the port they always did.
    /// </summary>
    public bool ProfilingEnabled { get; set; }
    public int MariaDbInternalPort { get; set; } = 3316;

    /// <summary>While profiling: add the small browser probe (Web Vitals) to HTML pages. On by default; it only runs while profiling is on.</summary>
    public bool ProfilingBrowserProbe { get; set; } = true;
    /// <summary>Local port of the tiny server that serves the probe script and receives its measurements (reached through each site's own address).</summary>
    public int ProbePort { get; set; } = 7767;
    /// <summary>PHP branches that have Xdebug's profiler switched on.</summary>
    public List<string> XdebugBranches { get; set; } = new();
    /// <summary>The secret that makes Xdebug profile a request (cookie XDEBUG_TRIGGER). Made once; only this app and your php.ini know it.</summary>
    public string XdebugTrigger { get; set; } = "";
    /// <summary>Names of sites that have template hints on (a border and file label around every template on the page).</summary>
    public List<string> TemplateHintSites { get; set; } = new();
    /// <summary>Template hints also mark blocks, not only whole templates.</summary>
    public bool TemplateHintBlocks { get; set; }

    /// <summary>Sites the person chose to open from other devices on the same network (a phone, say). Off for every site until switched on.</summary>
    public List<string> SharedSites { get; set; } = new();
    /// <summary>The network port each shared site is reachable on. Assigned once per site, then kept, so a saved link or QR code keeps working.</summary>
    public Dictionary<string, int> SharePorts { get; set; } = new();
    /// <summary>First port handed out to shared sites. Each site takes the next free one (this many, at most <see cref="LanShare.PortCount"/>).</summary>
    public int SharePortStart { get; set; } = 8180;
    /// <summary>Ask for a user name and password before showing a shared site. Applies to every shared site.</summary>
    public bool SharePasswordOn { get; set; }
    /// <summary>The password for shared sites (user name is <see cref="LanShare.User"/>). Made once; it only guards a development site on your own network.</summary>
    public string SharePassword { get; set; } = "";
    /// <summary>Windows: the firewall rule that lets the network reach the shared ports has been added.</summary>
    public bool ShareFirewallDone { get; set; }

    /// <summary>The optional AI helper ("Explain this error"). Off until the person turns it on.</summary>
    public Ai.AiSettings Ai { get; set; } = new();

    public int UiPort { get; set; } = 7766;
    public string UiToken { get; set; } = "";   // generated once; lets a bookmarked dashboard keep working

    /// <summary>Which installed series is active for apache / nginx / mariadb (PHP uses DefaultPhp).</summary>
    public Dictionary<string, string> Active { get; set; } = new();

    /// <summary>Port of each extra MariaDB server (a series that a site chose which isn't the default). Assigned once, then kept.</summary>
    public Dictionary<string, int> DbInstancePorts { get; set; } = new();

    public bool CaInstalled { get; set; }
    public string PmaSecret { get; set; } = "";
    public Dictionary<string, string> Versions { get; set; } = new();
    public List<Site> Sites { get; set; } = new();

    /// <summary>PHP extensions the user enabled, per PHP branch. A branch that isn't listed uses the defaults.</summary>
    public Dictionary<string, List<string>> PhpExtensions { get; set; } = new();

    /// <summary>Optional Apache modules the user enabled. Null means the defaults (rewrite, headers, setenvif).</summary>
    public List<string>? ApacheModules { get; set; }

    public string ResolveSitesRoot() => string.IsNullOrWhiteSpace(SitesRoot)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Sites")
        : SitesRoot;
}

public static class SettingsStore
{
    static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static Settings Load(string path) =>
        File.Exists(path)
            ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Opts) ?? new Settings()
            : new Settings();

    public static void Save(string path, Settings s)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, Opts));
        File.Move(tmp, path, overwrite: true);   // atomic replace: never a half-written file
    }
}
