namespace RhapsodyServer.Core;

/// <summary>System: nothing to download, the files are the distro's own and get linked into place (Linux PHP, nginx, Apache, Redis).</summary>
public enum PackageKind { Zip, SingleFile, TarGz, System }

/// <summary>One installable thing at one specific version.</summary>
/// <param name="Series">Folder key under bin/{id}/. For versioned tools it's the major.minor line (8.4, 11.8, 2.4).</param>
/// <param name="Exe">File that proves it is installed, relative to its folder.</param>
/// <param name="InnerRoot">Folder inside the zip to use as the root (Apache Lounge ships "Apache24/" beside readme files).</param>
public sealed record Package(
    string Id, string Name, string Series, string Version, string Url, PackageKind Kind, string Exe,
    string? FileName = null, string? InnerRoot = null, string? Sha256 = null,
    IReadOnlyDictionary<string, string>? Links = null)
{
    /// <summary>Name used in downloads/ and in the bundle. Identical on purpose, so a bundled file satisfies a download.</summary>
    public string CacheFile => Kind switch { PackageKind.Zip => $"{Id}-{Version}.zip", PackageKind.TarGz => $"{Id}-{Version}.tar.gz", _ => FileName! };
}

public sealed record Shape(string Name, string Exe, string? InnerRoot);

/// <summary>
/// Tools that exist in several versions (php, apache, nginx, mariadb) are resolved at runtime (see Resolvers.cs).
/// Everything else is pinned here. NOTE: these URLs follow each project's published layout but were not
/// verifiable from the build sandbox; if one 404s, bump it here or drop the file into downloads/.
/// </summary>
public static class Catalog
{
    public static readonly string[] VersionedIds = { "php", "apache", "nginx", "mariadb" };

    /// <summary>
    /// Windows: zips with the .exe files inside. Linux: PHP, nginx and Apache are the distro's own, linked into bin/{id}/{series}
    /// under fixed names (php-fpm, nginx, httpd), and MariaDB is the vendor's tarball.
    /// </summary>
    public static IReadOnlyDictionary<string, Shape> ShapesFor(bool windows) => windows
        ? new Dictionary<string, Shape>
        {
            ["php"] = new("PHP", "php-cgi.exe", null),
            ["apache"] = new("Apache", "bin/httpd.exe", "Apache24"),
            ["nginx"] = new("nginx", "nginx.exe", null),
            ["mariadb"] = new("MariaDB", "bin/mariadbd.exe", null),
        }
        : new Dictionary<string, Shape>
        {
            ["php"] = new("PHP", "php-fpm", null),
            ["apache"] = new("Apache", "httpd", null),
            ["nginx"] = new("nginx", "nginx", null),
            ["mariadb"] = new("MariaDB", "bin/mariadbd", null),
        };

    public static IReadOnlyDictionary<string, Shape> Shapes => ShapesFor(Platform.IsWindows);

    public static Package Versioned(string id, string series, string version, string url, string? sha = null, PackageKind kind = PackageKind.Zip)
    {
        var s = Shapes[id];
        return new Package(id, s.Name, series, version, url, kind, s.Exe, null, s.InnerRoot, sha);
    }

    // Last Windows port of Redis by tporadowski (5.0.x). Newer Redis/Valkey need WSL or Memurai.
    static readonly Package RedisWindows = new("redis", "Redis", "5.0.14.1", "5.0.14.1",
        "https://github.com/tporadowski/redis/releases/download/v5.0.14.1/Redis-x64-5.0.14.1.zip",
        PackageKind.Zip, "redis-server.exe");

    /// <summary>Linux: the distro's own Redis (or Valkey), linked in by the installer. Series "system".</summary>
    static readonly Package RedisLinux = new("redis", "Redis", "system", "system", "", PackageKind.System, "redis-server");

    public static Package Redis => Platform.IsWindows ? RedisWindows : RedisLinux;

    static readonly Package MailpitWindows = new("mailpit", "Mailpit", "latest", "latest",
        "https://github.com/axllent/mailpit/releases/latest/download/mailpit-windows-amd64.zip",
        PackageKind.Zip, "mailpit.exe");

    static readonly Package MailpitLinux = new("mailpit", "Mailpit", "latest", "latest",
        "https://github.com/axllent/mailpit/releases/latest/download/mailpit-linux-amd64.tar.gz",
        PackageKind.TarGz, "mailpit");

    public static Package Mailpit => Platform.IsWindows ? MailpitWindows : MailpitLinux;

    public static readonly Package PhpMyAdmin = new("phpmyadmin", "phpMyAdmin", "5.2.3", "5.2.3",
        "https://files.phpmyadmin.net/phpMyAdmin/5.2.3/phpMyAdmin-5.2.3-all-languages.zip",
        PackageKind.Zip, "index.php");

    static readonly Package MkcertWindows = new("mkcert", "mkcert", "1.4.4", "1.4.4",
        "https://github.com/FiloSottile/mkcert/releases/download/v1.4.4/mkcert-v1.4.4-windows-amd64.exe",
        PackageKind.SingleFile, "mkcert.exe", FileName: "mkcert.exe");

    static readonly Package MkcertLinux = new("mkcert", "mkcert", "1.4.4", "1.4.4",
        "https://github.com/FiloSottile/mkcert/releases/download/v1.4.4/mkcert-v1.4.4-linux-amd64",
        PackageKind.SingleFile, "mkcert", FileName: "mkcert");

    public static Package Mkcert => Platform.IsWindows ? MkcertWindows : MkcertLinux;

    public static readonly Package Composer = new("composer", "Composer", "stable", "stable",
        "https://getcomposer.org/download/latest-stable/composer.phar",
        PackageKind.SingleFile, "composer.phar", FileName: "composer.phar");

    /// <summary>Microsoft's VC++ 2015-2022 x64 runtime. PHP, Apache and MariaDB builds all need it.</summary>
    public static readonly Package VcRedist = new("vcredist", "VC++ runtime", "latest", "latest",
        "https://aka.ms/vs/17/release/vc_redist.x64.exe",
        PackageKind.SingleFile, "vc_redist.x64.exe", FileName: "vc_redist.x64.exe");

    /// <summary>Small fixed tools that go into every bundle.</summary>
    public static IEnumerable<Package> Fixed => Platform.IsWindows
        ? new[] { Redis, Mailpit, PhpMyAdmin, Mkcert, Composer, VcRedist }
        : new[] { Mailpit, PhpMyAdmin, Mkcert, Composer };
}

public static class VersionUtil
{
    public static int Compare(string a, string b)
    {
        var pa = a.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        var pb = b.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var d = (i < pa.Length ? pa[i] : 0).CompareTo(i < pb.Length ? pb[i] : 0);
            if (d != 0) return d;
        }
        return 0;
    }

    public static readonly Comparer<string> Comparer = Comparer<string>.Create(Compare);
    public static string Series(string version) => string.Join('.', version.Split('.').Take(2));
}
