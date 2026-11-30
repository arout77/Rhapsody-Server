using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RhapsodyServer.Core;
using RhapsodyServer.Core.Ai;
using RhapsodyServer.Core.Profiling;
using RhapsodyServer.Core.Web;

// Dependency-free smoke tests (no NuGet needed).
//   dotnet run --project tests/RhapsodyServer.SmokeTests            run the tests
//   dotnet run --project tests/RhapsodyServer.SmokeTests -- --demo 7799 secret   serve the dashboard on fake data
static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

if (args.Length >= 3 && args[0] == "--demo")
{
    var demoBackend = new FakeBackend(); demoBackend.SeedDemo();
    var demo = new DashboardServer(demoBackend, args[2]);
    demo.Start(int.Parse(args[1]));
    Console.WriteLine($"demo at {demo.OpenUrl}");
    await Task.Delay(Timeout.Infinite);
}

int passed = 0, failed = 0;
async Task Check(string name, Func<Task> body)
{
    try { await body(); passed++; Console.WriteLine($"  PASS  {name}"); }
    catch (Exception ex) { failed++; Console.WriteLine($"  FAIL  {name}\n        {ex.GetType().Name}: {ex.Message}"); }
}
void CheckS(string name, Action body) => Check(name, () => { body(); return Task.CompletedTask; }).GetAwaiter().GetResult();
void True(bool cond, string msg = "assertion failed") { if (!cond) throw new Exception(msg); }
void Eq<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected [{expected}] got [{actual}]"); }

var tmpRoot = Path.Combine(Path.GetTempPath(), "rhapsody-server-tests-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tmpRoot);
Platform.Pretend = true;   // the existing sections build Windows-style fixtures (zips of .exe files); the Linux sections turn this off

static byte[] MakeZip(params (string path, string content)[] files)
{
    using var ms = new MemoryStream();
    using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        foreach (var (path, content) in files)
        {
            using var w = new StreamWriter(z.CreateEntry(path).Open());
            w.Write(content);
        }
    return ms.ToArray();
}

// ======================================================================= resolvers
Console.WriteLine("PHP resolver");
CheckS("releases.json: picks NTS x64 zip and version", () =>
{
    var json = """
    {"8.3":{"version":"8.3.14","nts-vs16-x64":{"zip":{"path":"php-8.3.14-nts-Win32-vs16-x64.zip","sha256":"ABC"}},"ts-vs16-x64":{"zip":{"path":"php-8.3.14-Win32-vs16-x64.zip"}}}}
    """;
    var b = PhpResolver.FromReleasesJson(json, "8.3")!;
    Eq("8.3.14", b.Version); Eq("vs16", b.Runtime); Eq("ABC", b.Sha256);
    True(b.Url.EndsWith("php-8.3.14-nts-Win32-vs16-x64.zip"));
    True(PhpResolver.FromReleasesJson(json, "7.1") == null);
    True(PhpResolver.FromReleasesJson("not json", "8.3") == null);
    Eq("php", b.ToPackage().Id); Eq("8.3", b.ToPackage().Series);
});
CheckS("archive listing: numeric patch order, ignores other packs/branches", () =>
{
    var html = """
    <a href="php-7.4.9-nts-Win32-vc15-x64.zip">x</a>
    <a href="php-7.4.33-nts-Win32-vc15-x64.zip">x</a>
    <a href="php-7.4.33-Win32-vc15-x64.zip">ts build</a>
    <a href="php-devel-pack-7.4.33-nts-Win32-vc15-x64.zip">devel</a>
    <a href="php-7.41.0-nts-Win32-vc15-x64.zip">other branch</a>
    <a href="php-7.1.33-nts-Win32-VC14-x64.zip">7.1</a>
    """;
    Eq("7.4.33", PhpResolver.FromArchiveListing(html, "7.4")!.Version);
    var b71 = PhpResolver.FromArchiveListing(html, "7.1")!;
    Eq("7.1.33", b71.Version); Eq("vc14", b71.Runtime);
    True(b71.Url.Contains("/archives/"));
    True(PhpResolver.FromArchiveListing(html, "8.0") == null);
});
CheckS("worker ports are readable and don't collide", () =>
{
    Eq(9840, PhpPorts.BasePort("8.4")); Eq(9710, PhpPorts.BasePort("7.1"));
    var all = PhpResolver.SupportedBranches.SelectMany(b => PhpPorts.Ports(b, 10)).ToList();
    Eq(all.Count, all.Distinct().Count());
});

Console.WriteLine("Apache / nginx / MariaDB resolvers (page shapes are assumptions; see README)");
CheckS("apache: newest win64 build, newest VS, ignores win32, absolute URL", () =>
{
    var html = """
    <a href="/download/VS17/binaries/httpd-2.4.62-240904-win64-VS17.zip">2.4.62</a>
    <a href="/download/VS17/binaries/httpd-2.4.63-250207-win64-VS17.zip">2.4.63 VS17</a>
    <a href="/download/VS16/binaries/httpd-2.4.63-250207-win64-VS16.zip">2.4.63 VS16</a>
    <a href="/download/VS17/binaries/httpd-2.4.64-250301-win32-VS17.zip">32-bit</a>
    """;
    var l = ApacheResolver.FromDownloadPage(html);
    Eq(1, l.Count); Eq("2.4", l[0].Series); Eq("2.4.63", l[0].Version);
    Eq("https://www.apachelounge.com/download/VS17/binaries/httpd-2.4.63-250207-win64-VS17.zip", l[0].Url);
    Eq("Apache24", l[0].InnerRoot);
});
CheckS("nginx: highest patch per series; latest stable skips mainline", () =>
{
    var html = """
    nginx-1.29.1.zip nginx-1.29.0.zip nginx-1.28.1.zip nginx-1.28.0.zip nginx-1.26.3.zip nginx/Windows-1.28.1
    """;
    var l = NginxResolver.FromDownloadPage(html);
    Eq("1.29,1.28,1.26", string.Join(",", l.Select(p => p.Series)));
    Eq("1.28.1", l.First(p => p.Series == "1.28").Version);
    Eq("1.28", PackageSources.Latest("nginx", l)!.Series);
    Eq("1.29", PackageSources.Latest("php", l)!.Series);   // non-nginx: plain newest
});
CheckS("mariadb: only LTS series, highest patch, archive URL", () =>
{
    var html = """
    <a href="mariadb-11.8.1/">x</a><a href="mariadb-11.8.2/">x</a><a href="mariadb-12.0.1/">rolling</a>
    <a href="mariadb-10.11.9/">x</a><a href="mariadb-10.11.10/">x</a><a href="mariadb-5.5.1/">old</a>
    """;
    var l = MariaDbResolver.FromArchiveListing(html);
    Eq("11.8,10.11", string.Join(",", l.Select(p => p.Series)));
    Eq("10.11.10", l[1].Version);
    Eq("https://archive.mariadb.org/mariadb-11.8.2/winx64-packages/mariadb-11.8.2-winx64.zip", l[0].Url);
});
CheckS("version compare is numeric", () =>
{
    True(VersionUtil.Compare("10.11", "10.6") > 0); True(VersionUtil.Compare("8.3.2", "8.3.10") < 0);
    Eq("11.8", VersionUtil.Series("11.8.2"));
});

// ===================================================================== hosts / config
Console.WriteLine("Hosts file");
CheckS("merge is idempotent and preserves user lines + CRLF", () =>
{
    var original = "# my hosts\r\n127.0.0.1 localhost\r\n10.0.0.5 nas.lan\r\n";
    var once = HostsFile.Merge(original, new[] { "b.test", "a.test" });
    Eq(once, HostsFile.Merge(once, new[] { "b.test", "a.test" }));
    True(once.StartsWith(original.TrimEnd()), "user content must stay first");
    True(once.Contains("127.0.0.1 a.test\r\n127.0.0.1 b.test"), "sorted, CRLF kept");
});
CheckS("merge removes stale entries and block when empty", () =>
{
    var s1 = HostsFile.Merge("127.0.0.1 localhost\n", new[] { "a.test", "b.test" });
    var s2 = HostsFile.Merge(s1, new[] { "a.test" });
    True(!s2.Contains("b.test") && s2.Contains("a.test"));
    Eq("127.0.0.1 localhost\n", HostsFile.Merge(s2, Array.Empty<string>()));
});
CheckS("Apply writes once then no-ops; CanWrite reflects reality", () =>
{
    var f = Path.Combine(tmpRoot, "hosts");
    File.WriteAllText(f, "127.0.0.1 localhost\n");
    True(HostsFile.CanWrite(f)); True(!HostsFile.CanWrite(Path.Combine(tmpRoot, "nope")));
    True(HostsFile.Apply(new[] { "x.test" }, f)); True(!HostsFile.Apply(new[] { "x.test" }, f));
});

Platform.Pretend = null;
Console.WriteLine("Platform (Linux and Windows behaviour, tested on any machine)");
CheckS("default home: Windows keeps AppData; Linux follows XDG, then ~/.local/share", () =>
{
    Eq("/home/a/.local/share/rhapsody-server".Replace('/', Path.DirectorySeparatorChar), Platform.DefaultHome(k => k == "HOME" ? "/home/a" : null, windows: false));
    Eq("/x/data/rhapsody-server".Replace('/', Path.DirectorySeparatorChar), Platform.DefaultHome(k => k == "XDG_DATA_HOME" ? "/x/data" : "/home/a", windows: false));
    Eq("/home/a/.local/share/rhapsody-server".Replace('/', Path.DirectorySeparatorChar), Platform.DefaultHome(k => k == "XDG_DATA_HOME" ? "relative/path" : "/home/a", windows: false));   // a relative XDG value is ignored, as the spec says
    True(Platform.DefaultHome(null, windows: true).EndsWith("RhapsodyServer"));
    Eq("/etc/hosts", Platform.HostsPath(windows: false)); True(Platform.HostsPath(windows: true).EndsWith("hosts"));
});
CheckS("hosts access: Windows asks UAC via icacls; Linux asks pkexec for an ACL on this user only, and refuses odd user names", () =>
{
    var w = Platform.HostsGrantCommand("C:\\hosts", "andre", windows: true);
    Eq("icacls", w.Exe); True(w.Elevate && w.Args[1] == "/grant" && w.Args[2].EndsWith("\\andre:M"));
    var l = Platform.HostsGrantCommand("/etc/hosts", "andre", windows: false);
    Eq("pkexec", l.Exe); Eq("setfacl|-m|u:andre:rw|/etc/hosts", string.Join("|", l.Args)); True(!l.Elevate);
    Eq("pkexec|chown|andre|/etc/hosts", "pkexec|" + string.Join("|", Platform.HostsGrantCommand("/etc/hosts", "andre", windows: false, setfaclAvailable: false).Args));
    foreach (var bad in new[] { "", "a b", "a;rm", "$(x)", "../x", new string('a', 70) })
    { try { Platform.HostsGrantCommand("/etc/hosts", bad, windows: false); throw new Exception("should refuse: " + bad); } catch (ArgumentException) { } }
    Eq("xdg-open", Platform.OpenerProgram(windows: false, mac: false)); Eq("open", Platform.OpenerProgram(windows: false, mac: true)); Eq("explorer.exe", Platform.OpenerProgram(windows: true));
});
CheckS("hosts file merge keeps Unix line endings and the rest of /etc/hosts untouched", () =>
{
    var etc = "127.0.0.1 localhost\n127.0.1.1 mybox\n::1 ip6-localhost\n";
    var merged = HostsFile.Merge(etc, new[] { "b.test", "a.test" });
    True(merged.StartsWith(etc) && !merged.Contains('\r') && merged.Contains("127.0.0.1 a.test\n127.0.0.1 b.test"));
    Eq(etc, HostsFile.Merge(merged, Array.Empty<string>()));
});
CheckS("Linux connection lookup: finds the socket inode of one connection in /proc/net/tcp text", () =>
{
    const string tcp = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
        "   0: 0100007F:E2A0 0100007F:0CEA 01 00000000:00000000 00:00000000 00000000  1000        0 424242 1 0000000000000000 100 0 0 10 0\n" +
        "   1: 0100007F:0CEA 0100007F:E2A0 01 00000000:00000000 00:00000000 00000000  1000        0 424243 1 0000000000000000 100 0 0 10 0\n";
    Eq(424242L, LinuxConnectionOwners.FindInode(tcp, 0xE2A0, 0x0CEA));
    Eq(null, LinuxConnectionOwners.FindInode(tcp, 0xE2A0, 80)); Eq(null, LinuxConnectionOwners.FindInode("", 1, 2));
    Eq(null, new LinuxConnectionOwners().Lookup(1, 2).Pid);                  // nothing owns this: no crash, no answer
});
CheckS("file-based key protection round-trips, is not plain text, rejects tampering, and the key file is private (Linux)", () =>
{
    var dir = Path.Combine(tmpRoot, "keyprot"); Directory.CreateDirectory(dir);
    var kf = Path.Combine(dir, "ai-keys.key");
    var prot = new FileSecretProtector(kf);
    var secret = System.Text.Encoding.UTF8.GetBytes("sk-test-1234567890");
    var blob = prot.Protect(secret);
    True(!blob.AsSpan().IndexOf(secret).Equals(0) && System.Text.Encoding.UTF8.GetString(blob).IndexOf("sk-test", StringComparison.Ordinal) < 0);
    Eq("sk-test-1234567890", System.Text.Encoding.UTF8.GetString(new FileSecretProtector(kf).Unprotect(blob)));   // a new instance reads the same key file
    blob[^1] ^= 1;
    try { prot.Unprotect(blob); throw new Exception("tampering went unnoticed"); } catch (System.Security.Cryptography.CryptographicException) { }
    if (!OperatingSystem.IsWindows()) Eq(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(kf));
    var store = new AiKeyStore(Path.Combine(dir, "ai-keys.json"));           // the default protector is chosen by OS
    store.Set("groq", "https://api.groq.com", "sk-live-abc");
    Eq("sk-live-abc", store.Get("groq", "https://api.groq.com")); Eq(null, store.Get("groq", "https://evil.example"));
});
CheckS("desktop folder opener: only offered where the opener program exists; Windows keeps Explorer", () =>
{
    True(FolderOpeners.Create() is ShellFolderOpener == OperatingSystem.IsWindows());
    True(Platform.ProgramExists("sh", "/bin:/usr/bin") == OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
    True(!Platform.ProgramExists("definitely-not-a-program", "/bin"));
});
Console.WriteLine("Linux components");
CheckS("distro family from os-release: Ubuntu, Mint, Debian, Fedora", () =>
{
    Eq(LinuxFamily.Debian, LinuxComponents.FamilyOf("NAME=\"Ubuntu\"\nID=ubuntu\nID_LIKE=debian\n"));
    Eq(LinuxFamily.Debian, LinuxComponents.FamilyOf("ID=linuxmint\nID_LIKE=\"ubuntu debian\"\n"));
    Eq(LinuxFamily.Debian, LinuxComponents.FamilyOf("ID=debian\n"));
    Eq(LinuxFamily.Fedora, LinuxComponents.FamilyOf("ID=fedora\nVERSION_ID=41\n"));
    Eq(LinuxFamily.Unknown, LinuxComponents.FamilyOf("ID=arch\n"));
});
CheckS("system PHP: Sury names, Remi folders, plain Fedora php; newest first; FPM optional", () =>
{
    var files = new HashSet<string> { "/usr/bin/php8.3", "/usr/sbin/php-fpm8.3", "/usr/bin/php8.4", "/opt/remi/php82/root/usr/bin/php", "/opt/remi/php82/root/usr/sbin/php-fpm" };
    IEnumerable<string> Dir(string d) => d switch
    {
        "/usr/bin" => new[] { "/usr/bin/php8.3", "/usr/bin/php8.4", "/usr/bin/php", "/usr/bin/phpize8.3", "/usr/bin/php-config" },
        "/opt/remi" => new[] { "/opt/remi/php82", "/opt/remi/other" },
        _ => Array.Empty<string>()
    };
    var l = LinuxComponents.FindPhp(files.Contains, Dir);
    Eq("8.4,8.3,8.2", string.Join(",", l.Select(x => x.Branch)));
    Eq(null, l[0].Fpm); Eq("/usr/sbin/php-fpm8.3", l[1].Fpm); Eq("/opt/remi/php82/root/usr/sbin/php-fpm", l[2].Fpm); Eq("remi", l[2].Source);
    var plain = LinuxComponents.FindPhp(new HashSet<string> { "/usr/bin/php", "/usr/sbin/php-fpm" }.Contains, _ => Array.Empty<string>());
    Eq("?", plain.Single().Branch); Eq("/usr/sbin/php-fpm", plain.Single().Fpm);
});
CheckS("system web servers and Redis: Debian vs Fedora names and module folders", () =>
{
    Eq("/usr/lib/apache2/modules", LinuxComponents.FindApache(new HashSet<string> { "/usr/sbin/apache2" }.Contains)!.ModuleDir);
    Eq("/usr/lib64/httpd/modules", LinuxComponents.FindApache(new HashSet<string> { "/usr/sbin/httpd" }.Contains)!.ModuleDir);
    Eq(null, LinuxComponents.FindApache(_ => false)); Eq(null, LinuxComponents.FindNginx(_ => false));
    Eq("/usr/sbin/nginx", LinuxComponents.FindNginx(new HashSet<string> { "/usr/sbin/nginx" }.Contains)!.Exe);
    Eq("/usr/bin/valkey-server", LinuxComponents.FindRedis(new HashSet<string> { "/usr/bin/valkey-server" }.Contains)!.Exe);
});
CheckS("install commands: apt/dnf through pkexec, package names validated, per-family names", () =>
{
    var a = LinuxComponents.InstallCommand(LinuxFamily.Debian, LinuxComponents.PackagesFor(LinuxFamily.Debian, "php", "8.4"))!.Value;
    Eq("pkexec", a.Exe); Eq("apt-get|install|-y|php8.4-cli", string.Join("|", a.Args.Take(4))); True(a.Args.Contains("php8.4-fpm"));
    var f = LinuxComponents.InstallCommand(LinuxFamily.Fedora, LinuxComponents.PackagesFor(LinuxFamily.Fedora, "php", "8.4"))!.Value;
    Eq("dnf", f.Args[0]); True(f.Args.Contains("php84-php-fpm"));
    Eq("httpd,mod_ssl", string.Join(",", LinuxComponents.PackagesFor(LinuxFamily.Fedora, "apache")));
    Eq(null, LinuxComponents.InstallCommand(LinuxFamily.Unknown, new[] { "nginx" })); Eq(null, LinuxComponents.InstallCommand(LinuxFamily.Debian, Array.Empty<string>()));
    try { LinuxComponents.InstallCommand(LinuxFamily.Debian, new[] { "nginx; rm -rf /" }); throw new Exception("should refuse"); } catch (ArgumentException) { }
    try { LinuxComponents.PackagesFor(LinuxFamily.Debian, "php", "8.4 && x"); throw new Exception("should refuse"); } catch (ArgumentException) { }
});
CheckS("first-run setup: only what is missing; Debian installs with services held off and switches the new ones off; Fedora is plain dnf", () =>
{
    Eq("php8.5-cli,php8.5-fpm", string.Join(",", LinuxComponents.SetupPackages(LinuxFamily.Debian, false, false, false, true, "8.5").Take(2)));
    Eq("nginx,redis-server", string.Join(",", LinuxComponents.SetupPackages(LinuxFamily.Debian, true, false, true, false, null)));
    True(LinuxComponents.SetupPackages(LinuxFamily.Debian, false, false, false, true, null).Contains("php-fpm"), "no PHP at all: the distro's default");
    Eq(0, LinuxComponents.SetupPackages(LinuxFamily.Debian, false, false, false, false, null).Count);
    Eq("libnss3-tools", string.Join(",", LinuxComponents.SetupPackages(LinuxFamily.Debian, false, false, false, false, null, true)));
    Eq("nss-tools", string.Join(",", LinuxComponents.SetupPackages(LinuxFamily.Fedora, false, false, false, false, null, true)));
    var d = LinuxComponents.SetupCommand(LinuxFamily.Debian, new[] { "php8.5-fpm", "redis-server" })!.Value;
    Eq("pkexec", d.Exe); Eq("sh|-c", string.Join("|", d.Args.Take(2))); Eq("sh|php8.5-fpm|redis-server", string.Join("|", d.Args.Skip(3)));
    True(d.Args[2].Contains("policy-rc.d") && d.Args[2].Contains("exit 101"), "services are not started by the install");
    True(d.Args[2].Contains("for u in php8.5-fpm redis-server;") && d.Args[2].Contains("disable --now"), "and the ones it installed are switched off");
    True(!d.Args[2].Contains("php8.5-fpm redis-server redis"), "only its own units");
    True(LinuxComponents.SetupCommand(LinuxFamily.Debian, new[] { "php-fpm" })!.Value.Args[2].Contains("list-unit-files 'php*-fpm.service'"), "the generic php-fpm's unit name is looked up");
    Eq("dnf", LinuxComponents.SetupCommand(LinuxFamily.Fedora, new[] { "redis" })!.Value.Args[0]);
    Eq(null, LinuxComponents.SetupCommand(LinuxFamily.Unknown, new[] { "nginx" })); Eq(null, LinuxComponents.SetupCommand(LinuxFamily.Debian, Array.Empty<string>()));
    try { LinuxComponents.SetupCommand(LinuxFamily.Debian, new[] { "nginx; reboot" }); throw new Exception("should refuse"); } catch (ArgumentException) { }
});
CheckS("system services in the way: only the known names, aliases skipped, disable command refuses anything else", () =>
{
    var list = "apache2.service            enabled  enabled\nredis.service              alias    -\nredis-server.service       enabled  enabled\nmariadb.service            disabled enabled\nssh.service                enabled  enabled\nphp8.5-fpm.service         enabled  enabled\n";
    Eq("apache2,redis-server,mariadb", string.Join(",", LinuxComponents.ConflictCandidates(list)));
    Eq(0, LinuxComponents.ConflictCandidates("").Count);
    var c = LinuxComponents.DisableUnitsCommand(new[] { "apache2", "mariadb", "apache2" })!.Value;
    Eq("pkexec", c.Exe); Eq("sh|apache2|mariadb", string.Join("|", c.Args.Skip(3))); True(c.Args[2].Contains("systemctl disable --now"));
    Eq(null, LinuxComponents.DisableUnitsCommand(Array.Empty<string>()));
    try { LinuxComponents.DisableUnitsCommand(new[] { "ssh" }); throw new Exception("should refuse"); } catch (ArgumentException) { }
});
CheckS("php.ini on Linux: mysqlnd and pdo load before mysqli / pdo_mysql, once each", () =>
{
    var ini = ConfigWriter.PhpIni("8.5", "/p", "/t", new Settings(), new PhpIniOptions(new[] { "curl", "mbstring", "mysqli", "pdo_mysql", "pdo" }, false, Linux: true, LoadFirst: new[] { "mysqlnd", "pdo" }));
    var lines = ini.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("extension=")).ToList();
    Eq("extension=mysqlnd,extension=pdo,extension=curl,extension=mbstring,extension=mysqli,extension=pdo_mysql", string.Join(",", lines));
    Eq("extension=curl,extension=mbstring,extension=mysqli", string.Join(",", ConfigWriter.PhpIni("8.5", "/p", "/t", new Settings(), new PhpIniOptions(new[] { "mysqli", "curl", "mbstring" }, false, Linux: true)).Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("extension="))));
});
CheckS("PHP extensions: Composer's phar and friends are always on when this PHP has them as files, and left out when it doesn't (Windows builds them in)", () =>
{
    var linux = new[] { "curl", "mbstring", "mysqli", "openssl", "phar", "ctype", "tokenizer", "iconv", "xml", "gd" };
    var on = PhpExtensions.Effective(new[] { "gd" }, "8.5", linux);
    True(new[] { "phar", "ctype", "tokenizer", "iconv", "xml" }.All(on.Contains), "present as files: switched on");
    Eq("curl,mbstring,mysqli,openssl", string.Join(",", PhpExtensions.Effective(null, "8.5", new[] { "curl", "mbstring", "mysqli", "openssl" })));
});
CheckS("MariaDB tarball name and URL", () =>
{
    Eq("mariadb-11.8.2-linux-systemd-x86_64.tar.gz", LinuxComponents.MariaDbTarball("11.8.2"));
    True(LinuxComponents.MariaDbUrl("11.8.2").EndsWith("/bintar-linux-systemd-x86_64/mariadb-11.8.2-linux-systemd-x86_64.tar.gz"));
});
CheckS("tar.gz install: unpacks, flattens the wrapper folder, keeps the execute bit", () =>
{
    if (OperatingSystem.IsWindows()) return;
    var work = Path.Combine(tmpRoot, "tar"); Directory.CreateDirectory(work);
    var src = Path.Combine(work, "src", "pkg-1.0", "bin"); Directory.CreateDirectory(src);
    var exe = Path.Combine(src, "tool"); File.WriteAllText(exe, "#!/bin/sh\necho hi\n");
    File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var tgz = Path.Combine(work, "pkg.tar.gz");
    using (var o = File.Create(tgz)) using (var gz = new System.IO.Compression.GZipStream(o, System.IO.Compression.CompressionMode.Compress))
        System.Formats.Tar.TarFile.CreateFromDirectory(Path.Combine(work, "src"), gz, includeBaseDirectory: false);
    var dest = Path.Combine(work, "out");
    Installer.ExtractFlatten(tgz, dest, null, PackageKind.TarGz);
    True(File.Exists(Path.Combine(dest, "bin", "tool")), "flattened");
    True((File.GetUnixFileMode(Path.Combine(dest, "bin", "tool")) & UnixFileMode.UserExecute) != 0, "exec bit kept");
    Eq("mariadb-1.tar.gz", new Package("mariadb", "MariaDB", "1.0", "1", "", PackageKind.TarGz, "bin/x").CacheFile);
});
CheckS("version text from nginx, Apache and PHP", () =>
{
    Eq("1.24.0", LinuxComponents.ParseNginxVersion("nginx version: nginx/1.24.0 (Ubuntu)"));
    Eq("2.4.58", LinuxComponents.ParseApacheVersion("Server version: Apache/2.4.58 (Ubuntu)\nServer built: x"));
    Eq("8.3.6", LinuxComponents.ParsePhpVersion("8.3.6")); Eq(null, LinuxComponents.ParseNginxVersion("nope"));
});
CheckS("links: PHP, nginx, Apache and Redis map to fixed names (php-fpm, nginx, httpd, modules, conf/mime.types)", () =>
{
    var php = LinuxComponents.PhpLinks(new SystemPhp("8.3", "/usr/bin/php8.3", "/usr/sbin/php-fpm8.3", "debian"), "/usr/lib/php/20230831");
    Eq("/usr/sbin/php-fpm8.3", php["php-fpm"]); Eq("/usr/lib/php/20230831", php["ext"]); Eq("/usr/bin/php8.3", php["php"]);
    Eq(false, LinuxComponents.PhpLinks(new SystemPhp("8.3", "/usr/bin/php8.3", null, "debian"), null).ContainsKey("php-fpm"));
    var ap = LinuxComponents.ApacheLinks(new SystemTool("apache", "/usr/sbin/apache2", "/usr/lib/apache2/modules"), f => f == "/etc/apache2/mime.types");
    Eq("/usr/sbin/apache2", ap["httpd"]); Eq("/usr/lib/apache2/modules", ap["modules"]); Eq("/etc/apache2/mime.types", ap["conf/mime.types"]);
    var ng = LinuxComponents.NginxLinks(new SystemTool("nginx", "/usr/sbin/nginx"), f => f == "/etc/nginx/mime.types");
    Eq("/usr/sbin/nginx", ng["nginx"]); Eq("/etc/nginx/mime.types", ng["conf/mime.types"]);
    var rd = LinuxComponents.RedisLinks(new SystemTool("redis", "/usr/bin/valkey-server"), f => f == "/usr/bin/valkey-cli");
    Eq("/usr/bin/valkey-cli", rd["redis-cli"]);
});
CheckS("system install: a folder of symlinks stands in for the download; a link to nothing is refused", () =>
{
    if (OperatingSystem.IsWindows()) return;
    var d = Path.Combine(tmpRoot, "sys"); Directory.CreateDirectory(d);
    var real = Path.Combine(d, "real-nginx"); File.WriteAllText(real, "x");
    var mime = Path.Combine(d, "mime.types"); File.WriteAllText(mime, "types {}");
    var pkg = new Package("nginx", "nginx", "1.24", "1.24.0", "", PackageKind.System, "nginx",
        Links: new Dictionary<string, string> { ["nginx"] = real, ["conf/mime.types"] = mime });
    var dest = Path.Combine(d, "bin", "nginx", "1.24");
    Installer.LinkSystem(pkg, dest);
    True(File.Exists(Path.Combine(dest, "nginx")) && File.Exists(Path.Combine(dest, "conf", "mime.types")));
    Eq(real, new FileInfo(Path.Combine(dest, "nginx")).LinkTarget);
    var bad = pkg with { Links = new Dictionary<string, string> { ["nginx"] = Path.Combine(d, "missing") } };
    try { Installer.LinkSystem(bad, Path.Combine(d, "bin", "nginx", "1.99")); throw new Exception("should refuse"); } catch (InvalidOperationException) { }
});
CheckS("Linux shapes: fixed names; Windows shapes unchanged", () =>
{
    Eq("php-fpm", Catalog.ShapesFor(false)["php"].Exe); Eq("httpd", Catalog.ShapesFor(false)["apache"].Exe); Eq("bin/mariadbd", Catalog.ShapesFor(false)["mariadb"].Exe);
    Eq("php-cgi.exe", Catalog.ShapesFor(true)["php"].Exe); Eq("bin/httpd.exe", Catalog.ShapesFor(true)["apache"].Exe); Eq("Apache24", Catalog.ShapesFor(true)["apache"].InnerRoot);
    Eq("mariadb.exe", Util.Exe("mariadb", true)); Eq("mariadb", Util.Exe("mariadb", false));
    var l = MariaDbResolver.FromArchiveListing("<a href=\"mariadb-11.8.2/\">", windows: false).Single();
    Eq(PackageKind.TarGz, l.Kind); True(l.Url.Contains("bintar-linux-systemd-x86_64"));
    Eq(PackageKind.Zip, MariaDbResolver.FromArchiveListing("<a href=\"mariadb-11.8.2/\">", windows: true).Single().Kind);
});
CheckS("nginx on Linux: stays in the foreground and keeps its temp folders; the Windows config has neither", () =>
{
    var st = new Settings(); var ss = new List<SiteSpec> { new("a.test", "/srv/a", null, "8.3", false, "", "") };
    var lin = ConfigWriter.Nginx(st, ss, "/n", "/etc/rs/nginx", "/f", tempDir: "/etc/rs/nginx/temp");
    True(lin.Contains("daemon off;") && lin.Contains("fastcgi_temp_path \"/etc/rs/nginx/temp/fastcgi\";") && lin.Contains("client_body_temp_path"));
    var win = ConfigWriter.Nginx(st, ss, "C:/n", "C:/rs/nginx", "C:/f");
    True(!win.Contains("daemon off") && !win.Contains("_temp_path"));
});
CheckS("apache on Linux: process model module, FPM backend, built-in modules not loaded; Windows keeps GENERIC", () =>
{
    var st = new Settings(); var ss = new List<SiteSpec> { new("a.test", "/srv/a", null, "8.3", false, "", "") };
    var lin = ConfigWriter.Apache(st, ss, "/a", "/etc/rs/apache", linux: new LinuxApacheOptions("event", new HashSet<string> { "log_config" }));
    True(lin.Contains("LoadModule mpm_event_module modules/mod_mpm_event.so"));
    True(lin.Contains("Mutex \"file:/etc/rs/apache/logs\" default"));
    True(lin.Contains("ProxyFCGIBackendType FPM") && !lin.Contains("GENERIC"));
    True(!lin.Contains("log_config_module") && lin.Contains("proxy_fcgi_module"));
    var win = ConfigWriter.Apache(st, ss, "C:/a", "C:/rs/apache");
    True(win.Contains("ProxyFCGIBackendType GENERIC") && win.Contains("log_config_module") && !win.Contains("mpm_"));
});
CheckS("shared sites (nginx): one extra network port, private networks only, password only on that port; unshared sites get none of it", () =>
{
    var st = new Settings();
    var ss = new List<SiteSpec> { new("a.test", "/srv/a", null, "8.3", false, "", "", 0, 8181), new("b.test", "/srv/b", null, "8.3", false, "", "") };
    var n = ConfigWriter.Nginx(st, ss, "/n", "/etc/rs/nginx", "/f");
    True(n.Contains("listen 0.0.0.0:8181;") && n.Contains("allow 192.168.0.0/16;") && n.Contains("allow 127.0.0.0/8;") && n.Contains("deny all;"));
    True(!n.Contains("auth_basic") && !n.Contains("$rs_auth"), "no password unless asked for");
    Eq(1, n.Split("listen 0.0.0.0:").Length - 1);   // only the one shared site opens a network port
    st.SharePasswordOn = true;
    var pw = ConfigWriter.Nginx(st, ss, "/n", "/etc/rs/nginx", "/f");
    True(pw.Contains("auth_basic \"Rhapsody Server\";") && pw.Contains("auth_basic_user_file \"/etc/rs/nginx/share.htpasswd\";"));
    var lanBlock = pw[pw.IndexOf("listen 0.0.0.0:8181;", StringComparison.Ordinal)..];
    lanBlock = lanBlock[..lanBlock.IndexOf("\n    }\n", StringComparison.Ordinal)];
    True(lanBlock.Contains("auth_basic ") && !pw[..pw.IndexOf("listen 0.0.0.0:8181;", StringComparison.Ordinal)].Contains("auth_basic "), "the password is only on the shared server block");
    // the site's own .test links and redirects become the address the phone used, on the shared block only
    True(lanBlock.Contains("sub_filter 'https://a.test' 'http://$http_host';") && lanBlock.Contains("sub_filter '//a.test' '//$http_host';") && lanBlock.Contains("sub_filter_once off;"));
    True(lanBlock.Contains("sub_filter 'https:\\/\\/a.test' 'http:\\/\\/$http_host';"), "JSON-escaped links too");
    True(lanBlock.Contains("fastcgi_hide_header Location;") && lanBlock.Contains("add_header Location $rs_loc_0 always;"));
    True(pw.Contains("map $upstream_http_location $rs_loc_0") && pw.Contains("http://$http_host$rest"));
    True(!pw[..pw.IndexOf("listen 0.0.0.0:8181;", StringComparison.Ordinal)].Contains("sub_filter"), "the normal .test address is never rewritten");
    var noSub = ConfigWriter.Nginx(st, ss, "/n", "/etc/rs/nginx", "/f", subFilter: false);
    True(!noSub.Contains("sub_filter") && noSub.Contains("listen 0.0.0.0:8181;"), "an nginx without the sub module still shares, just without rewriting");
    var none = ConfigWriter.Nginx(st, new List<SiteSpec> { ss[1] }, "/n", "/etc/rs/nginx", "/f");
    True(!none.Contains("listen 0.0.0.0:") && !none.Contains("auth_basic"));
    var back = ConfigWriter.Nginx(st, ss, "/n", "/etc/rs/nginx", "/f", backListen: 8081);
    True(!back.Contains("listen 0.0.0.0:") && !back.Contains("sub_filter"), "the server behind the front one never opens a network port");
    var proxied = ConfigWriter.Nginx(new Settings(), new List<SiteSpec> { new("c.test", "/srv/c", null, "8.3", false, "", "", 8081, 8182) }, "/n", "/etc/rs/nginx", "/f");
    var pLan = proxied[proxied.IndexOf("listen 0.0.0.0:8182;", StringComparison.Ordinal)..];
    True(pLan.Contains("proxy_set_header Host c.test;") && pLan.Contains("proxy_redirect ~^https?://c\\.test"), "a site on the other server is reached by its own name");
});
CheckS("shared sites (apache): own Listen and VirtualHost, ranges instead of 'Require all granted', password modules only when asked", () =>
{
    var st = new Settings();
    var ss = new List<SiteSpec> { new("a.test", "/srv/a", null, "8.3", false, "", "", 0, 8181), new("b.test", "/srv/b", null, "8.3", false, "", "") };
    var a = ConfigWriter.Apache(st, ss, "/a", "/etc/rs/apache");
    True(a.Contains("Listen 0.0.0.0:8181") && a.Contains("<VirtualHost *:8181>"));
    True(a.Contains("Require ip 127.0.0.0/8 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 169.254.0.0/16 100.64.0.0/10"));
    True(!a.Contains("AuthType") && !a.Contains("auth_basic_module"));
    var lanVhost = a[a.IndexOf("<VirtualHost *:8181>", StringComparison.Ordinal)..];
    lanVhost = lanVhost[..lanVhost.IndexOf("</VirtualHost>", StringComparison.Ordinal)];
    True(!lanVhost.Contains("Require all granted"), "the shared port never says 'all granted'");
    var normal = a[..a.IndexOf("<VirtualHost *:8181>", StringComparison.Ordinal)];
    True(normal.Contains("Require all granted"), "the normal vhosts keep it");
    Eq(1, a.Split("Listen 0.0.0.0").Length - 1);
    st.SharePasswordOn = true;
    var pw = ConfigWriter.Apache(st, ss, "/a", "/etc/rs/apache");
    True(pw.Contains("AuthType Basic") && pw.Contains("AuthUserFile \"/etc/rs/apache/share.htpasswd\"") && pw.Contains("<RequireAll>") && pw.Contains("Require valid-user"));
    foreach (var m in new[] { "authn_core", "authn_file", "auth_basic", "authz_user" }) True(pw.Contains($"LoadModule {m}_module"), m);
    True(pw.IndexOf("authn_core_module", StringComparison.Ordinal) < pw.IndexOf("auth_basic_module", StringComparison.Ordinal), "authn_core first");
    var proxied = ConfigWriter.Apache(new Settings(), new List<SiteSpec> { new("c.test", "/srv/c", null, "8.3", false, "", "", 8081, 8182) }, "/a", "/etc/rs/apache");
    var pv = proxied[proxied.IndexOf("<VirtualHost *:8182>", StringComparison.Ordinal)..];
    True(pv.Contains("ProxyPass \"/\" \"http://127.0.0.1:8081/\"") && pv.Contains("<Location \"/\">") && pv.Contains("Require ip "), "a site on the other server is restricted too");
    var back = ConfigWriter.Apache(st, ss, "/a", "/etc/rs/apache", backListen: 8081);
    True(!back.Contains("Listen 0.0.0.0") && !back.Contains("*:8181"));
    // the shared vhost rewrites the site's own .test links and redirects; the normal ones never do
    True(lanVhost.Contains("AddOutputFilterByType SUBSTITUTE") && lanVhost.Contains("Substitute \"s|https?://a\\.test") && lanVhost.Contains("Header always edit Location") && lanVhost.Contains("Header edit Location"));
    True(lanVhost.Contains("https?:\\\\\\\\/\\\\\\\\/a\\.test"), "JSON-escaped links too");
    True(!normal.Contains("Substitute"), "the normal .test address is never rewritten");
    foreach (var m in new[] { "filter", "substitute", "headers" }) True(a.Contains($"LoadModule {m}_module"), m);
    True(pv.Contains("RequestHeader set Host \"c.test\""), "a site on the other server is reached by its own name");
});
CheckS("LAN sharing helpers: htpasswd line, private address test, password shape, firewall rule", () =>
{
    Eq("dev:{SHA}W6ph5Mm5Pz8GgiULbPgzG37mj9g=", LanShare.HtpasswdLine("dev", "password"));
    foreach (var ok in new[] { "10.1.2.3", "172.16.0.1", "172.31.255.1", "192.168.0.9", "169.254.3.3", "100.64.0.1", "100.127.1.1" })
        True(LanShare.IsPrivate(System.Net.IPAddress.Parse(ok)), ok);
    foreach (var no in new[] { "8.8.8.8", "172.32.0.1", "172.15.0.1", "100.128.0.1", "100.63.0.1", "192.169.0.1", "127.0.0.1" })
        True(!LanShare.IsPrivate(System.Net.IPAddress.Parse(no)), no);
    True(!LanShare.IsPrivate(System.Net.IPAddress.Parse("fe80::1")));
    var pw = LanShare.NewPassword();
    Eq(8, pw.Length); True(pw.All(c => "abcdefghjkmnpqrstuvwxyz23456789".Contains(c)));
    True(LanShare.NewPassword() != LanShare.NewPassword());
    var fw = LanShare.FirewallCommand(8180);
    True(fw.Elevate && fw.Exe == "netsh" && fw.Args.Contains("localport=8180-8279") && fw.Args.Contains("remoteip=LocalSubnet"));
    True(LanShare.Addresses().All(a => LanShare.IsPrivate(System.Net.IPAddress.Parse(a.Address))), "only private addresses are ever offered");
});
CheckS("PHP-FPM pool: one child on a loopback port; php.ini on Linux uses plain extension names even for 7.1", () =>
{
    var f = ConfigWriter.PhpFpm("8.3", 9830, "/l/p.pid", "/l/e.log");
    True(f.Contains("listen = 127.0.0.1:9830") && f.Contains("pm = static") && f.Contains("pm.max_children = 1") && f.Contains("daemonize = no") && f.Contains("clear_env = no"));
    var ini = ConfigWriter.PhpIni("7.1", "/p", "/t", new Settings(), new PhpIniOptions(new[] { "gd" }, true, Linux: true));
    True(ini.Contains("extension=gd") && !ini.Contains(".dll") && ini.Contains("zend_extension=opcache"));
    True(ConfigWriter.PhpIni("7.1", "C:/p", "C:/t", new Settings(), new PhpIniOptions(new[] { "gd" }, true)).Contains("php_gd2.dll"));
});
CheckS("MariaDB on Linux: own socket per series; initialiser told where it lives and root stays passwordless over TCP; Windows unchanged", () =>
{
    True(ConfigWriter.MyIni("/b", "/d", 3306, "/s/11.8.sock").Contains("socket=/s/11.8.sock"));
    True(!ConfigWriter.MyIni("C:/b", "C:/d", 3306).Contains("socket"));
    Eq("--datadir=C:/d", string.Join("|", LinuxComponents.MariaDbInstallDbArgs(true, "C:/b", "C:/d")));
    var l = LinuxComponents.MariaDbInstallDbArgs(false, "/b", "/d");
    True(l.Contains("--basedir=/b") && l.Contains("--auth-root-authentication-method=normal") && l.Contains("--no-defaults"));
    Eq("bin/mariadb-install-db.exe", LinuxComponents.MariaDbInstallDbCandidates(true)[0]); Eq("scripts/mariadb-install-db", LinuxComponents.MariaDbInstallDbCandidates(false)[0]);
});
Check("Linux terminal shims: the php script picks the PHP by .php-version, then site, then default (run for real)", async () =>
{
    if (OperatingSystem.IsWindows()) return;
    var root = Path.Combine(tmpRoot, "shx"); Directory.CreateDirectory(root);
    foreach (var b in new[] { "8.2", "8.3", "8.4" })
    {
        var d = Path.Combine(root, "bin", "php", b); Directory.CreateDirectory(d);
        var fake = Path.Combine(d, "php"); File.WriteAllText(fake, $"#!/bin/sh\necho \"php{b} PHPRC=$PHPRC SCAN=[$PHP_INI_SCAN_DIR] ARGS=$*\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    var proj = Path.Combine(root, "my proj"); var sub = Path.Combine(proj, "src", "deep"); Directory.CreateDirectory(sub);
    var other = Path.Combine(root, "other"); Directory.CreateDirectory(other);
    var versioned = Path.Combine(root, "pinned"); Directory.CreateDirectory(versioned); File.WriteAllText(Path.Combine(versioned, ".php-version"), "8.2\r\n");
    var shims = Path.Combine(root, "shims");
    new CliShims(shims).Write(new[] { new CliShims.Site(proj, "8.3") }, "8.4", Path.Combine(root, "composer.phar"), Path.Combine(root, "chome"), Path.Combine(root, "bin"), Path.Combine(root, "etc"), windows: false);
    async Task<string> Run(string cwd, string prog, params string[] a) => (await ProcessRunner.RunAsync("sh", new[] { Path.Combine(shims, prog) }.Concat(a), cwd)).Output.Trim();
    var inSite = await Run(sub, "php", "-v", "a b");
    True(inSite.StartsWith("php8.3 ") && inSite.Contains("PHPRC=" + Path.Combine(root, "etc", "php", "8.3")) && inSite.Contains("SCAN=[]") && inSite.EndsWith("ARGS=-v a b"), inSite);
    True((await Run(versioned, "php")).StartsWith("php8.2 "), "a .php-version wins");
    True((await Run(other, "php")).StartsWith("php8.4 "), "default elsewhere");
    var noPhp = await ProcessRunner.RunAsync("sh", new[] { Path.Combine(shims, "php") }, Path.Combine(root, "bin"));
    True(noPhp.Ok);   // bin/ itself falls back to the default (8.4), which exists
    File.WriteAllText(Path.Combine(other, ".php-version"), "7.4");
    var missing = await ProcessRunner.RunAsync("sh", new[] { Path.Combine(shims, "php") }, other);
    Eq(127, missing.ExitCode); True(missing.Output.Contains("PHP 7.4 is not installed"));
    File.Delete(Path.Combine(other, ".php-version"));
    var noComposer = await ProcessRunner.RunAsync("sh", new[] { Path.Combine(shims, "composer") }, other);
    Eq(127, noComposer.ExitCode); True(noComposer.Output.Contains("Composer is not installed"));
    File.WriteAllText(Path.Combine(root, "composer.phar"), "x");
    var c = await Run(other, "composer", "install"); True(c.Contains("composer.phar") && c.EndsWith("install"), c);
    True((File.GetUnixFileMode(Path.Combine(shims, "php")) & UnixFileMode.UserExecute) != 0);
    Eq("'a'\\''b'", CliShims.ShQuote("a'b"));
}).GetAwaiter().GetResult();
CheckS("shell PATH block: added once, replaced not duplicated, removed exactly, other lines untouched", () =>
{
    var orig = "export A=1\nalias x=y";
    var a = ShellProfile.Add(orig, "/h/rs/shims");
    True(ShellProfile.Has(a) && a.StartsWith(orig + "\n") && a.Contains("export PATH='/h/rs/shims'\":$PATH\""));
    var twice = ShellProfile.Add(a, "/h/other/shims");
    Eq(1, twice.Split(ShellProfile.Begin).Length - 1); True(twice.Contains("/h/other/shims") && !twice.Contains("/h/rs/shims"));
    Eq(orig + "\n", ShellProfile.Remove(a)); Eq("", ShellProfile.Remove(ShellProfile.Add("", "/x")));
    Eq("unrelated", ShellProfile.Remove("unrelated"));
    Eq(".profile,.bashrc", string.Join(",", ShellProfile.Files("/h", _ => false).Select(Path.GetFileName)));
    Eq(".profile,.bashrc,.zshrc", string.Join(",", ShellProfile.Files("/h", _ => true).Select(Path.GetFileName)));
    // the line really is valid sh and puts the folder first
    if (!OperatingSystem.IsWindows())
    {
        var f = Path.Combine(tmpRoot, "profile-test.sh"); File.WriteAllText(f, ShellProfile.Add("", "/my dir/shims") + "echo \"$PATH\"\n");
        var r = ProcessRunner.RunAsync("sh", new[] { f }, env: new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" }).GetAwaiter().GetResult();
        True(r.Output.Trim().StartsWith("/my dir/shims:/usr/bin"), r.Output);
    }
});
CheckS("ports below 1024 and certificate trust: exact privileged commands, fixed scripts", () =>
{
    True(Platform.PortsNeedGrant(new[] { 80, 443 }, 1024)); True(!Platform.PortsNeedGrant(new[] { 80, 443 }, 80)); True(!Platform.PortsNeedGrant(new[] { 8080 }, 1024));
    var g = Platform.PortsGrantCommand(80);
    Eq("pkexec", g.Exe); Eq("sh|-c", g.Args[0] + "|" + g.Args[1]);
    True(g.Args[2].Contains("sysctl -w net.ipv4.ip_unprivileged_port_start=80") && g.Args[2].Contains("/etc/sysctl.d/99-rhapsody-server.conf"));
    foreach (var bad in new[] { 0, 1024, -5 }) { try { Platform.PortsGrantCommand(bad); throw new Exception("should refuse"); } catch (ArgumentOutOfRangeException) { } }
    var d = CertManager.SystemTrustCommand(LinuxFamily.Debian, "/ca/rootCA.pem")!.Value;
    True(d.Args[2].Contains("update-ca-certificates") && d.Args[^1] == "/ca/rootCA.pem" && !d.Args[2].Contains("/ca/rootCA.pem"), "path is an argument, not part of the script");
    True(CertManager.SystemTrustCommand(LinuxFamily.Fedora, "/ca/rootCA.pem")!.Value.Args[2].Contains("update-ca-trust"));
    Eq(null, CertManager.SystemTrustCommand(LinuxFamily.Unknown, "/x"));
    Eq("libnss3-tools", string.Join(",", LinuxComponents.PackagesFor(LinuxFamily.Debian, "tools"))); Eq("nss-tools", string.Join(",", LinuxComponents.PackagesFor(LinuxFamily.Fedora, "tools")));
});
CheckS("Linux host command line: open is the default, serve/stop/status/install, rhapsody:// links open, unknown words are named", () =>
{
    Eq(HostCommand.Open, LinuxHost.Parse(Array.Empty<string>()).Command);
    Eq(HostCommand.Serve, LinuxHost.Parse(new[] { "serve", "--no-open" }).Command); True(LinuxHost.Parse(new[] { "serve", "--no-open" }).NoOpen);
    True(LinuxHost.Parse(new[] { "install", "--enable" }).Enable); Eq(HostCommand.Uninstall, LinuxHost.Parse(new[] { "uninstall" }).Command);
    Eq(HostCommand.Stop, LinuxHost.Parse(new[] { "stop" }).Command); Eq(HostCommand.Status, LinuxHost.Parse(new[] { "status" }).Command);
    Eq(HostCommand.Open, LinuxHost.Parse(new[] { "rhapsody://open" }).Command); Eq(null, LinuxHost.Parse(new[] { "rhapsody://open" }).Error);
    Eq(HostCommand.Help, LinuxHost.Parse(new[] { "--help" }).Command);
    Eq("Unknown option: bogus", LinuxHost.Parse(new[] { "bogus" }).Error);
});
CheckS("Linux host: one instance at a time; the address file is private and only trusted while the lock is held", () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "hostlock")); paths.EnsureCreated();
    Eq(null, LinuxHost.RunningUrl(paths));
    var first = LinuxHost.InstanceLock.TryAcquire(LinuxHost.LockFile(paths));
    True(first != null, "first gets the lock");
    True(LinuxHost.InstanceLock.TryAcquire(LinuxHost.LockFile(paths)) == null, "second is refused");
    LinuxHost.WriteRunning(paths, "http://localhost:7766/#t=abc", 4242);
    Eq("http://localhost:7766/#t=abc", LinuxHost.RunningUrl(paths)); Eq(4242, LinuxHost.RunningPid(paths));
    if (!OperatingSystem.IsWindows()) Eq(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(LinuxHost.UrlFile(paths)));
    first!.Dispose();
    // a left-over address file from a crashed run is ignored: nobody holds the lock
    Eq(null, LinuxHost.RunningUrl(paths));
    using (var again = LinuxHost.InstanceLock.TryAcquire(LinuxHost.LockFile(paths))) True(again != null, "free again after release");
    LinuxHost.ClearRunning(paths); True(!File.Exists(LinuxHost.UrlFile(paths)) && !File.Exists(LinuxHost.PidFile(paths)));
});
CheckS("systemd unit and .desktop file: quoting, stop behaviour, URL handler; install writes and uninstall removes only ours", () =>
{
    Eq("\"/opt/my app/rs\"", LinuxHost.SystemdQuote("/opt/my app/rs")); Eq("\"/a%%b$$c\"", LinuxHost.SystemdQuote("/a%b$c"));
    Eq("\"/a\\\"b\\$c%%\"", LinuxHost.DesktopQuote("/a\"b$c%"));
    var unit = LinuxHost.UnitText("/opt/rs/rhapsody-server");
    True(unit.Contains("ExecStart=\"/opt/rs/rhapsody-server\" serve --no-open") && unit.Contains("Restart=on-failure") && unit.Contains("TimeoutStopSec=60") && unit.Contains("WantedBy=default.target"));
    var desk = LinuxHost.DesktopText("/opt/rs/rhapsody-server");
    True(desk.Contains("Exec=\"/opt/rs/rhapsody-server\" open %u") && desk.Contains("Icon=rhapsody-server") && desk.Contains("x-scheme-handler/rhapsody") && desk.Contains("Terminal=false"));
    var home = Path.Combine(tmpRoot, "xdg"); 
    var dirs = XdgDirs.FromEnvironment(k => k == "HOME" ? home : null);
    Eq(Path.Combine(home, ".config", "systemd", "user", "rhapsody-server.service"), dirs.UnitFile);
    Eq(Path.Combine(home, ".local", "share", "applications", "rhapsody-server.desktop"), dirs.DesktopFile);
    Eq(Path.Combine("/x", "systemd", "user", "rhapsody-server.service"), XdgDirs.FromEnvironment(k => k == "XDG_CONFIG_HOME" ? "/x" : home).UnitFile);
    Eq(Path.Combine(home, ".config", "systemd", "user", "rhapsody-server.service"), XdgDirs.FromEnvironment(k => k == "XDG_CONFIG_HOME" ? "relative" : home).UnitFile);   // a relative XDG value is ignored
    Directory.CreateDirectory(Path.GetDirectoryName(dirs.DesktopFile)!); File.WriteAllText(Path.Combine(Path.GetDirectoryName(dirs.DesktopFile)!, "other.desktop"), "keep");
    Eq(3, LinuxHost.WriteInstallFiles(dirs, "/opt/rs/rhapsody-server", new byte[] { 1, 2, 3 }).Count);
    Eq(2, LinuxHost.WriteInstallFiles(new XdgDirs(Path.Combine(tmpRoot, "xdg2", "c"), Path.Combine(tmpRoot, "xdg2", "d")), "/x", null).Count);   // no icon, no icon file
    Eq(3, LinuxHost.RemoveInstallFiles(dirs).Count);
    True(File.Exists(Path.Combine(Path.GetDirectoryName(dirs.DesktopFile)!, "other.desktop")), "someone else's launcher is untouched");
    Eq(0, LinuxHost.RemoveInstallFiles(dirs).Count);
});
CheckS("Linux folder picker: zenity first, then kdialog, nothing otherwise; the start folder is passed only if it exists", () =>
{
    var tmp = Path.Combine(tmpRoot, "pick"); Directory.CreateDirectory(tmp);
    var z = LinuxFolderPicker.Command(n => n is "zenity" or "kdialog", tmp)!.Value;
    Eq("zenity", z.Exe); True(z.Args.Contains("--directory") && z.Args.Contains("--filename=" + tmp + "/"));
    True(!LinuxFolderPicker.Command(n => n == "zenity", Path.Combine(tmp, "nope"))!.Value.Args.Any(a => a.StartsWith("--filename")));
    var k = LinuxFolderPicker.Command(n => n == "kdialog", tmp)!.Value; Eq("kdialog", k.Exe); Eq(tmp + "/", k.Args[1]);
    Eq(null, LinuxFolderPicker.Command(_ => false, null));
});
Platform.Pretend = true;
Console.WriteLine("Config generation");
var settings = new Settings();
var sites = new List<SiteSpec>
{
    new("shop.test", "C:\\Sites\\shop\\public", null, "8.4", true, "C:\\c\\shop.pem", "C:\\c\\shop-key.pem"),
    new("old.test", "C:\\Sites\\old", null, "7.1", false, "", ""),
    new("mail.test", null, "127.0.0.1:8025", "8.3", true, "C:\\c\\mail.pem", "C:\\c\\mail-key.pem"),
};
CheckS("nginx: upstream per PHP branch, vhosts, forward slashes, loopback only", () =>
{
    var c = ConfigWriter.Nginx(settings, sites, "C:\\o\\nginx", "C:\\o\\etc\\nginx", "C:\\o\\etc\\nginx\\fastcgi_params");
    True(c.Contains("upstream php_8_4") && c.Contains("upstream php_7_1") && !c.Contains("upstream php_8_3"));
    True(c.Contains("server 127.0.0.1:9840;") && c.Contains("server 127.0.0.1:9841;"));
    True(c.Contains("fastcgi_pass php_7_1;") && c.Contains("root \"C:/Sites/shop/public\";"));
    True(c.Contains("proxy_pass http://127.0.0.1:8025;") && c.Contains("listen 127.0.0.1:80;"));
    True(!c.Contains("C:\\"), "no backslash paths in nginx.conf");
    Eq(2, c.Split("ssl_certificate ").Length - 1);
});
CheckS("apache: always talks to the first PHP worker directly (the balancer route 500'd on Apache Lounge 2.4.69); nginx still balances", () =>
{
    foreach (var workers in new[] { 1, 2 })
    {
        var ap = ConfigWriter.Apache(new Settings { PhpWorkersPerVersion = workers }, sites, "C:\\o\\apache", "C:\\o\\etc\\apache");
        True(!ap.Contains("balancer"), "no balancer in the Apache config");
        True(ap.Contains("ProxyFCGIBackendType GENERIC"), "php-cgi is not PHP-FPM; without GENERIC every page is 'No input file specified.'");
        True(ap.Contains("SetHandler \"proxy:fcgi://127.0.0.1:9840/\"") && ap.Contains("SCRIPT_FILENAME \"%{DOCUMENT_ROOT}%{reqenv:SCRIPT_NAME}\"") && ap.Contains("<VirtualHost 127.0.0.1:443>"));
    }
    var ng = ConfigWriter.Nginx(new Settings { PhpWorkersPerVersion = 2 }, sites, "C:\\o\\nginx", "C:\\o\\etc\\nginx", "C:\\o\\etc\\nginx\\fastcgi_params");
    True(ng.Contains("server 127.0.0.1:9840;") && ng.Contains("server 127.0.0.1:9841;"));
});
CheckS("catch-all: unknown names get their own first server/vhost, not whichever site is listed first", () =>
{
    var n = ConfigWriter.Nginx(settings, sites, "C:\\o\\nginx", "C:\\o\\etc\\nginx", "C:\\o\\etc\\nginx\\fastcgi_params", false, "C:\\o\\etc\\default-site");
    True(n.IndexOf("default_server;") is var d && d > 0 && d < n.IndexOf("server_name shop.test;"), "default server comes before every site");
    True(n.Contains("listen 127.0.0.1:443 ssl default_server;") && n.Contains("root \"C:/o/etc/default-site\";") && n.Contains("return 404;"));
    var a = ConfigWriter.Apache(settings, sites, "C:\\o\\apache", "C:\\o\\etc\\apache", false, null, "C:\\o\\etc\\default-site");
    var first80 = a.IndexOf("<VirtualHost 127.0.0.1:80>"); var first443 = a.IndexOf("<VirtualHost 127.0.0.1:443>");
    True(a.IndexOf("ServerName default.invalid") is var dn && dn > first80 && dn < a.IndexOf("ServerName shop.test"), "default vhost first on port 80");
    True(a.IndexOf("ServerName default.invalid", dn + 1) is var d2 && d2 > first443 && d2 < a.IndexOf("ServerName shop.test", a.IndexOf("ServerName shop.test") + 1), "default vhost first on port 443");
    True(!ConfigWriter.Nginx(settings, sites, "C:\\o\\nginx", "C:\\o\\etc\\nginx", "C:\\o\\etc\\nginx\\fastcgi_params").Contains("default_server"), "no default unless asked for");
    var page = ConfigWriter.DefaultPageHtml(new[] { "shop.test", "<b>x</b>.test" });
    True(page.Contains("shop.test") && !page.Contains("<b>x</b>") && page.Contains("&lt;b&gt;"), "names are HTML-escaped");
});
CheckS("php.ini: 7.1 uses prefixed dll names, 8.x doesn't", () =>
{
    var old = ConfigWriter.PhpIni("7.1", "C:\\php", "C:\\tmp", settings);
    var cur = ConfigWriter.PhpIni("8.4", "C:\\php", "C:\\tmp", settings);
    True(old.Contains("extension=php_gd2.dll") && old.Contains("zend_extension=php_opcache.dll") && !old.Contains("sodium"));
    True(cur.Contains("zend_extension=opcache") && cur.Contains("extension=sodium") && cur.Contains("smtp_port=1025"));
    True(cur.Contains("extension_dir=\"C:/php/ext\""));
});
CheckS("my.ini / redis.conf / pma config render", () =>
{
    var my = ConfigWriter.MyIni("C:\\m", "C:\\d", 3306);
    True(my.Contains("datadir=C:/d") && my.Contains("skip-name-resolve"));
    True(ConfigWriter.RedisConf("C:\\r", 6379).Contains("port 6379"));
    True(ConfigWriter.PhpMyAdminConfig("secret", "C:\\t", 3306).Contains("'secret'"));
});

// ================================================================== scaffold / env
Console.WriteLine("Rhapsody .env");
const string RealisticEnv = """
# Rhapsody Environment Configuration
APP_URL="https://old.test"
APP_NAME="Rhapsody Framework"
APP_KEY=""
DB_HOST="localhost"
DB_PORT="3306"
DB_NAME="marketplace"
DB_USER="root"
DB_PASS=""
DB_DRIVER="mysql" # Supported databases: mysql, pgsql, sqlite, or sqlsrv
MAIL_HOST="smtp.example.com"
MAIL_PORT="587"
MAIL_USERNAME="someone@example.com"
MAIL_PASSWORD="hunter2"
CACHE_DRIVER=redis
REDIS_HOST=127.0.0.1
REDIS_PORT=6379
REDIS_PASSWORD=oldsecret
VITE_PORT=5173
""";
CheckS("UpsertEnv keeps quote style, inline comments and untouched keys", () =>
{
    var vals = RhapsodyScaffold.EnvValues(new Settings(), "my-app", "my-app.test");
    // Git on Windows checks this file out with CRLF, which turns the raw string above into CRLF too (UpsertEnv
    // correctly preserves that). Compare on LF so the test doesn't depend on the checkout's line endings.
    var r = RhapsodyScaffold.UpsertEnv(RealisticEnv, vals).Replace("\r\n", "\n");
    True(r.Contains("DB_NAME=\"my_app\"") && r.Contains("DB_HOST=\"127.0.0.1\"") && r.Contains("DB_PORT=\"3306\""), "quoted keys stay quoted");
    True(r.Contains("DB_DRIVER=\"mysql\" # Supported databases: mysql, pgsql, sqlite, or sqlsrv"), "inline comment survives");
    True(r.Contains("MAIL_PORT=\"1025\"") && r.Contains("MAIL_USERNAME=\"\"") && !r.Contains("hunter2") && !r.Contains("someone@example.com"));
    True(r.Contains("REDIS_PASSWORD=\n") || r.EndsWith("REDIS_PASSWORD=\n"), "unquoted stays unquoted, now empty");
    True(r.Contains("CACHE_DRIVER=redis") && r.Contains("VITE_PORT=5173") && r.Contains("# Rhapsody Environment Configuration"));
    True(r.Contains("APP_NAME=\"My App\"") && r.Contains("APP_URL=\"https://my-app.test\""));
    True(r.Contains("MAIL_TRANSPORT=smtp") || r.Contains("MAIL_TRANSPORT=\"smtp\""), "missing key appended");
    Eq(1, r.Split("DB_NAME").Length - 1);
});
CheckS("APP_KEY is 128 hex chars and differs each time; db name sanitised", () =>
{
    var k = RhapsodyScaffold.NewAppKey();
    Eq(128, k.Length); True(k.All(Uri.IsHexDigit)); True(k != RhapsodyScaffold.NewAppKey());
    Eq("my_app", RhapsodyScaffold.DbName("my-app")); Eq("My Cool App", RhapsodyScaffold.TitleOf("my-cool-app"));
    var written = RhapsodyScaffold.UpsertEnv(RealisticEnv, RhapsodyScaffold.EnvValues(new Settings(), "x", "x.test"));
    var keyLine = written.Split('\n').First(l => l.StartsWith("APP_KEY="));
    Eq(128, keyLine["APP_KEY=".Length..].Trim('"', '\r').Length);   // existing empty "" was replaced by a real key, quotes kept
    True(keyLine.StartsWith("APP_KEY=\""));
});
CheckS("Rhapsody PHP minimum: 8.4.1 passes, 8.4.0 and older fail, compared by number not text", () =>
{
    Eq("8.4.1", RhapsodyScaffold.MinPhp);
    True(RhapsodyScaffold.MeetsMinPhp("8.4.1") && RhapsodyScaffold.MeetsMinPhp("8.4.10") && RhapsodyScaffold.MeetsMinPhp("8.5.0") && RhapsodyScaffold.MeetsMinPhp("9.0.0"));
    True(!RhapsodyScaffold.MeetsMinPhp("8.4.0") && !RhapsodyScaffold.MeetsMinPhp("8.3.30") && !RhapsodyScaffold.MeetsMinPhp("7.4.33"));
    // an installed build is judged by its exact version, a branch that isn't installed by its series
    True(RhapsodyScaffold.BranchCanRunRhapsody("8.4", "8.4.2") && !RhapsodyScaffold.BranchCanRunRhapsody("8.4", "8.4.0"));
    True(RhapsodyScaffold.BranchCanRunRhapsody("8.4") && RhapsodyScaffold.BranchCanRunRhapsody("8.5") && RhapsodyScaffold.BranchCanRunRhapsody("8.5", "8.5"));
    True(!RhapsodyScaffold.BranchCanRunRhapsody("8.3") && !RhapsodyScaffold.BranchCanRunRhapsody("8.1", "8.1.30") && !RhapsodyScaffold.BranchCanRunRhapsody("7.4"));
});
CheckS("PickPhp: keeps a good choice, falls back to the default, then the newest that can run Rhapsody", () =>
{
    var all = PhpResolver.SupportedBranches;
    Eq("8.5", RhapsodyScaffold.PickPhp("8.5", "8.1", all));
    Eq("8.4", RhapsodyScaffold.PickPhp("8.1", "8.4", all));              // default is fine -> use it
    Eq("8.5", RhapsodyScaffold.PickPhp("8.1", "8.0", all));              // neither is -> newest
    Eq("8.5", RhapsodyScaffold.PickPhp("8.4", "8.3", all, b => b == "8.4" ? "8.4.0" : null));   // installed 8.4 is 8.4.0 -> too old
    Eq<string?>(null, RhapsodyScaffold.PickPhp("8.1", "8.0", new[] { "7.4", "8.1" }));
});
CheckS("settings round-trip (enum as string, new fields)", () =>
{
    var f = Path.Combine(tmpRoot, "settings.json");
    var s = new Settings { WebServer = WebServerKind.Apache, PhpWorkersPerVersion = 3 };
    s.Active["mariadb"] = "11.8"; s.Sites.Add(new Site { Name = "x", Root = "C:\\x", Php = "8.1" });
    SettingsStore.Save(f, s);
    True(File.ReadAllText(f).Contains("\"Apache\""));
    var l = SettingsStore.Load(f);
    Eq(WebServerKind.Apache, l.WebServer); Eq("8.1", l.Sites[0].Php); Eq("11.8", l.Active["mariadb"]); Eq(7766, l.UiPort);
    True(!File.Exists(f + ".tmp"));
});

// ================================================================ installer / bundle
Console.WriteLine("Installer and bundle");
await Check("ExtractFlatten: wrapper folder flattened; innerRoot beside readme files", () =>
{
    var a = MakeZip(("nginx-1.28.0/nginx.exe", "x"), ("nginx-1.28.0/conf/mime.types", "x"));
    File.WriteAllBytes(Path.Combine(tmpRoot, "a.zip"), a);
    Installer.ExtractFlatten(Path.Combine(tmpRoot, "a.zip"), Path.Combine(tmpRoot, "outA"));
    True(File.Exists(Path.Combine(tmpRoot, "outA", "nginx.exe")) && !Directory.Exists(Path.Combine(tmpRoot, "outA.extracting")));
    File.WriteAllBytes(Path.Combine(tmpRoot, "b.zip"), MakeZip(("Apache24/bin/httpd.exe", "x"), ("ReadMe.txt", "hi")));
    Installer.ExtractFlatten(Path.Combine(tmpRoot, "b.zip"), Path.Combine(tmpRoot, "outB"), "Apache24");
    True(File.Exists(Path.Combine(tmpRoot, "outB", "bin", "httpd.exe")) && !File.Exists(Path.Combine(tmpRoot, "outB", "ReadMe.txt")));
    return Task.CompletedTask;
});

// A fake vendor: serves zips by URL so BundleBuilder and the installer run with no real network.
var payloads = new Dictionary<string, byte[]>
{
    ["https://v/nginx-1.28.0.zip"] = MakeZip(("nginx-1.28.0/nginx.exe", "n")),
    ["https://v/apache-2.4.63.zip"] = MakeZip(("Apache24/bin/httpd.exe", "a"), ("ReadMe.txt", "r")),
    ["https://v/mariadb-11.8.2.zip"] = MakeZip(("mariadb-11.8.2-winx64/bin/mariadbd.exe", "m")),
    ["https://v/php-8.5.1.zip"] = MakeZip(("php-cgi.exe", "p"), ("php.exe", "p")),
    ["https://v/php-8.4.1.zip"] = MakeZip(("php-cgi.exe", "p"), ("php.exe", "p")),
};
var vendorHttp = () => new HttpClient(new MapHandler(payloads));
var pkgs = new[]
{
    Catalog.Versioned("nginx", "1.28", "1.28.0", "https://v/nginx-1.28.0.zip"),
    Catalog.Versioned("apache", "2.4", "2.4.63", "https://v/apache-2.4.63.zip"),
    Catalog.Versioned("mariadb", "11.8", "11.8.2", "https://v/mariadb-11.8.2.zip"),
    Catalog.Versioned("php", "8.5", "8.5.1", "https://v/php-8.5.1.zip"),
};
var bundleDir = Path.Combine(tmpRoot, "bundle");
await Check("BundleBuilder downloads, hashes and writes a manifest that round-trips", async () =>
{
    var inst = new Installer(new ServerPaths(Path.Combine(tmpRoot, "builder")), vendorHttp());
    var m = await BundleBuilder.BuildAsync(inst, pkgs, bundleDir);
    Eq(4, m.Entries.Count);
    var src = BundleSource.Locate(bundleDir)!;
    Eq("2.4.63", src.Find("apache")!.Version); Eq("11.8", src.Find("mariadb", "11.8")!.Series);
    True(src.Find("php", "8.4") == null);
    foreach (var e in src.Entries) { True(File.Exists(src.PathOf(e))); Eq(64, e.Sha256.Length); src.Verify(e); }
    True(BundleSource.Locate(Path.Combine(tmpRoot, "no-bundle")) == null);
});
await Check("fresh install from the bundle works with the network completely unavailable", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "fresh")); paths.EnsureCreated();
    var inst = new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir));
    using var stack = new Stack(paths, inst);
    True(stack.EffectiveActive("apache") == null);
    var apache = await stack.EnsureActiveAsync("apache");
    await stack.EnsureActiveAsync("mariadb"); await stack.EnsureActiveAsync("nginx"); await stack.EnsurePhpAsync("8.5");
    Eq("2.4.63", apache.Version); Eq("2.4", stack.EffectiveActive("apache")); Eq("11.8", stack.EffectiveActive("mariadb"));
    True(File.Exists(Path.Combine(paths.Bin, "apache", "2.4", "bin", "httpd.exe")), "InnerRoot honoured");
    True(File.Exists(Path.Combine(paths.Bin, "mariadb", "11.8", "bin", "mariadbd.exe")), "wrapper folder flattened");
    True(File.Exists(Path.Combine(paths.Etc, "php", "8.5", "php.ini")), "php.ini written on install");
    Eq("11.8.2", stack.Settings.Versions["mariadb-11.8"]);
    True(!Directory.GetFiles(paths.Downloads).Any(), "unpacked straight from the bundle, no second copy");
    var reload = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler())));   // settings persisted
    Eq("2.4", reload.Settings.Active["apache"]);
});
await Check("a corrupted bundle file is refused, not installed", async () =>
{
    var badDir = Path.Combine(tmpRoot, "badbundle"); Directory.CreateDirectory(badDir);
    foreach (var f in Directory.GetFiles(bundleDir)) File.Copy(f, Path.Combine(badDir, Path.GetFileName(f)));
    File.AppendAllText(Path.Combine(badDir, "apache-2.4.63.zip"), "garbage");
    var paths = new ServerPaths(Path.Combine(tmpRoot, "corrupt")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(badDir)));
    try { await stack.EnsureActiveAsync("apache"); throw new Exception("should have thrown"); }
    catch (InvalidDataException ex) { True(ex.Message.Contains("corrupt")); }
    True(stack.EffectiveActive("apache") == null);
});
await Check("no bundle + no download link gives an actionable message", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "nolink")); paths.EnsureCreated();
    var inst = new Installer(paths, new HttpClient(new ThrowingHandler()));
    try { await inst.InstallAsync(Catalog.Versioned("apache", "2.4", "2.4.66", "")); throw new Exception("should have thrown"); }
    catch (FileNotFoundException ex) { True(ex.Message.Contains("apache-2.4.66.zip")); }
});

Console.WriteLine("Versions (install more, switch, remove)");
await Check("install a non-bundled version online; offline falls back to bundle only when it has one", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "ver")); paths.EnsureCreated();
    // resolver pages served by the fake vendor, so the "list available" path runs for real
    var web = new Dictionary<string, byte[]>(payloads)
    {
        [PhpResolver.ReleasesBase + "releases.json"] = System.Text.Encoding.UTF8.GetBytes(
            """{"8.4":{"version":"8.4.1","nts-vs17-x64":{"zip":{"path":"php-8.4.1-nts-Win32-vs17-x64.zip"}}}}"""),
        [PhpResolver.ReleasesBase + "archives/"] = System.Text.Encoding.UTF8.GetBytes("<html></html>"),
        [PhpResolver.ReleasesBase + "php-8.4.1-nts-Win32-vs17-x64.zip"] = payloads["https://v/php-8.4.1.zip"],
    };
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new MapHandler(web)), BundleSource.Locate(bundleDir)));
    await stack.EnsurePhpAsync("8.5");
    Eq("8.5,", string.Join(",", stack.InstalledSeries("php")) + ",");
    await stack.InstallVersionAsync("php", "8.4");
    Eq("8.5,8.4", string.Join(",", stack.InstalledSeries("php")));
    Eq("8.4.1", stack.Settings.Versions["php-8.4"]);
    try { await stack.InstallVersionAsync("php", "7.1"); throw new Exception("should have thrown"); }
    catch (InvalidOperationException ex) { True(ex.Message.Contains("7.1")); }
});
await Check("set active / uninstall guards protect the default, in-use and active versions", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "guard")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    await stack.EnsurePhpAsync("8.5");
    Directory.CreateDirectory(Path.Combine(paths.Bin, "php", "8.1")); File.WriteAllText(Path.Combine(paths.Bin, "php", "8.1", "php-cgi.exe"), "x");
    Directory.CreateDirectory(Path.Combine(paths.Bin, "php", "8.0")); File.WriteAllText(Path.Combine(paths.Bin, "php", "8.0", "php-cgi.exe"), "x");
    var proj = Path.Combine(tmpRoot, "guard-proj"); Directory.CreateDirectory(proj);
    stack.Settings.DefaultPhp = "8.5";
    stack.Settings.Sites.Add(new Site { Name = "s", Root = proj, Php = "8.1" });
    foreach (var s in new[] { "8.5", "8.1" })
        try { await stack.UninstallVersionAsync("php", s); throw new Exception($"{s} should be protected"); } catch (InvalidOperationException) { }
    await stack.UninstallVersionAsync("php", "8.0");
    True(!stack.IsSeriesInstalled("php", "8.0"));
    try { await stack.SetActiveAsync("php", "7.4"); throw new Exception("not installed"); } catch (InvalidOperationException) { }
    await stack.EnsureActiveAsync("mariadb");
    try { await stack.UninstallVersionAsync("mariadb", "11.8"); throw new Exception("active"); } catch (InvalidOperationException) { }
});

// ===================================================================== project manifest + terminal shims
Console.WriteLine("Project manifest (rhapsody-server.json)");
CheckS("parses comments, trailing commas and any key casing; keeps unknown keys when rewritten", () =>
{
    var m = ProjectManifest.Parse("""
    { // the stack this project needs
      "Version": 1, "PHP": "8.4", "publicDir": "public", "https": false,
      "extensions": ["intl","gd",], "db": {"engine":"mariadb","version":"11.4","charset":"utf8mb4"},
      "web": {"server":"Nginx"}, "team": {"owner":"andrew"}
    }
    """);
    Eq("8.4", m.Php); Eq("public", m.PublicDir); Eq(false, m.Https ?? true); Eq(2, m.Extensions!.Count);
    Eq("11.4", m.Db!.Version);
    var back = ProjectManifest.Parse(m.ToJson());
    True(back.Extra!.ContainsKey("team"), "unknown top-level key kept");
    True(back.Db!.Extra!.ContainsKey("charset"), "unknown nested key kept");
    True(m.Problems().Count == 0, string.Join("; ", m.Problems()));
});
CheckS("unusable manifests say why", () =>
{
    try { ProjectManifest.Parse("{ not json"); throw new Exception("should throw"); } catch (ArgumentException ex) { True(ex.Message.Contains("valid JSON")); }
    try { ProjectManifest.Parse("{\"version\": 99}"); throw new Exception("should throw"); } catch (ArgumentException ex) { True(ex.Message.Contains("Update Rhapsody Server")); }
    var bad = ProjectManifest.Parse("{\"php\":\"5.6\",\"publicDir\":\"../x\",\"web\":{\"server\":\"iis\"}}");
    Eq(3, bad.Problems().Count);
});
await Check("adding a folder uses its manifest, reports differences, and the site's later hand edits are not undone", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "manifest")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    await stack.EnsureActiveAsync("mariadb"); await stack.EnsurePhpAsync("8.5");
    var proj = Path.Combine(tmpRoot, "manifest-proj"); Directory.CreateDirectory(Path.Combine(proj, "web"));
    File.WriteAllText(Path.Combine(proj, ProjectManifest.FileName),
        "{\"php\":\"8.5\",\"publicDir\":\"web\",\"https\":false,\"db\":{\"engine\":\"mariadb\",\"version\":\"10.6\"},\"web\":{\"server\":\"apache\"},\"extensions\":[\"nosuchext\"]}");

    var notes = new List<string>();
    var site = new Site { Name = "demo", Root = proj, PublicDir = "", Php = "8.5", Https = true };
    var fieldNotes = stack.ApplyManifestFields(ProjectManifest.Load(proj)!, site);
    notes.AddRange(fieldNotes);
    notes.AddRange(await stack.ApplyManifestExtensionsAsync(ProjectManifest.Load(proj)!, "8.5", null, default));
    Eq("web", site.PublicDir); Eq(false, site.Https);
    True(notes.Any(n => n.Contains("10.6") && n.Contains("11.8")), "database mismatch named both versions");
    True(notes.Any(n => n.Contains("apache") && n.Contains("nginx")), "web server mismatch reported");
    True(notes.Any(n => n.Contains("nosuchext")), "missing extension reported, not thrown");

    // broken file: a clear error, never silently ignored
    var broken = Path.Combine(tmpRoot, "manifest-broken"); Directory.CreateDirectory(broken);
    File.WriteAllText(Path.Combine(broken, ProjectManifest.FileName), "{\"php\":\"4.0\"}");
    try { stack.ApplyManifestFields(ProjectManifest.Load(broken)!, new Site { Name = "b", Root = broken }); throw new Exception("should throw"); }
    catch (ArgumentException ex) { True(ex.Message.Contains("4.0")); }
});
await Check("Save config writes what this machine runs, keeps hand-added keys, and the shims follow the site", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "manifest2")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    await stack.EnsureActiveAsync("mariadb"); await stack.EnsurePhpAsync("8.5");
    var proj = Path.Combine(tmpRoot, "manifest2-proj"); Directory.CreateDirectory(proj);
    File.WriteAllText(Path.Combine(proj, ProjectManifest.FileName), "{\"team\":{\"owner\":\"andrew\"}}");
    stack.Settings.Sites.Add(new Site { Name = "demo", Root = proj, Php = "8.5", PublicDir = "", Https = true });
    stack.Save();
    var written = stack.WriteManifest("demo");
    Eq(Path.Combine(proj, ProjectManifest.FileName), written);
    var m = ProjectManifest.Load(proj)!;
    Eq("8.5", m.Php); Eq("11.8", m.Db!.Version); Eq("mariadb", m.Db.Engine); Eq("nginx", m.Web!.Server);
    True(m.Extra!.ContainsKey("team"), "hand-added key survived");
    True(m.Extensions!.Count > 0 && !m.Extensions.Contains("openssl"), "extensions listed, essentials left out");
    // shims: map + default + both scripts exist and know this site
    True(File.ReadAllText(Path.Combine(stack.ShimsDir, "sites.map")).Contains(CliShims.Norm(proj) + "|8.5"));
    Eq("8.5", File.ReadAllText(Path.Combine(stack.ShimsDir, "default.php")).Trim());
    True(File.Exists(Path.Combine(stack.ShimsDir, "php.cmd")) && File.Exists(Path.Combine(stack.ShimsDir, "composer.cmd")));
    try { stack.WriteManifest("nope"); throw new Exception("should throw"); } catch (ArgumentException) { }
});

Console.WriteLine("Terminal shims");
CheckS("the folder you are in decides the PHP: .php-version first, then the site, then the default", () =>
{
    var sites = new List<CliShims.Site> { new(@"C:\Sites\shop", "8.1"), new(@"C:\Sites\blog", "8.4") };
    string R(string dir, Dictionary<string, string>? files = null) =>
        CliShims.ResolveBranch(dir, sites, "8.5", d => files != null && files.TryGetValue(d, out var v) ? v : null);
    Eq("8.1", R(@"C:\Sites\shop"));
    Eq("8.1", R(@"C:\Sites\shop\app\Http\Controllers"));   // deep inside a site
    Eq("8.4", R(@"c:\sites\BLOG\"));                          // case and trailing slash ignored
    Eq("8.5", R(@"C:\Other"));                                   // not a site: default
    Eq("8.5", R(@"C:\"));                                        // drive root terminates
    Eq("7.4", R(@"C:\Sites\shop\legacy", new() { [@"C:\Sites\shop\legacy"] = "7.4\r\n" }));   // .php-version beats the site
});
CheckS("the .cmd files carry the lookup, use CRLF and keep ! in arguments safe", () =>
{
    var dir = Path.Combine(tmpRoot, "shimfiles");
    new CliShims(dir).Write(new[] { new CliShims.Site(@"C:\Sites\shop", "8.1") }, "8.5", @"C:\rs\bin\composer\stable\composer.phar", @"C:\rs\data\composer", @"C:\rs\bin", @"C:\rs\etc");
    var php = File.ReadAllText(Path.Combine(dir, "php.cmd")); var comp = File.ReadAllText(Path.Combine(dir, "composer.cmd"));
    True(php.Contains(".php-version") && php.Contains("sites.map") && php.Contains("PHPRC"));
    True(php.Contains("DisableDelayedExpansion") && comp.Contains("DisableDelayedExpansion"), "! in arguments must survive");
    True(comp.Contains("COMPOSER_HOME") && comp.Contains("%RS_composer%"));
    True(!php.Replace("\r\n", "").Contains('\n'), "CRLF only");
    var stamp = File.GetLastWriteTimeUtc(Path.Combine(dir, "php.cmd"));
    Thread.Sleep(20);
    new CliShims(dir).Write(new[] { new CliShims.Site(@"C:\Sites\shop", "8.1") }, "8.5", @"C:\rs\bin\composer\stable\composer.phar", @"C:\rs\data\composer", @"C:\rs\bin", @"C:\rs\etc");
    Eq(stamp, File.GetLastWriteTimeUtc(Path.Combine(dir, "php.cmd")));   // unchanged files aren't rewritten
});
CheckS("PATH editing puts the shim folder first, never twice, and removes only itself", () =>
{
    var path = @"C:\Windows;C:\Tools\php8\;C:\Git\cmd";
    var shims = @"C:\rs\shims";
    var on = PathList.Prepend(path, shims);
    Eq(@"C:\rs\shims;C:\Windows;C:\Tools\php8\;C:\Git\cmd", on);
    Eq(on, PathList.Prepend(on, shims + @"\"));          // trailing slash variant is the same entry
    True(PathList.Contains(on, shims.ToUpperInvariant()));
    Eq(path, PathList.Remove(on, shims));
    Eq(path, PathList.Remove(path, shims));
});

// ===================================================================== per-site database versions
Console.WriteLine("Per-site database versions");
CheckS("series names are checked everywhere they could end up in a path", () =>
{
    foreach (var ok in new[] { "10.6", "11.8", "11.4.2", "5" }) True(Stack.SeriesRx.IsMatch(ok), ok);
    foreach (var bad in new[] { "", "10.6/..", @"..\x", "10.6;calc", "latest", "1.2.3.4", "10.", " 10.6" }) True(!Stack.SeriesRx.IsMatch(bad), "[" + bad + "]");
    True(Stack.IsExtraDbId("mariadb-10.6") && !Stack.IsExtraDbId("mariadb") && !Stack.IsExtraDbId("mariadb-../x") && !Stack.IsExtraDbId("redis"));
    Eq("10.6", Stack.ExtraDbSeries(Stack.ExtraDbId("10.6")));
});
CheckS("phpMyAdmin lists every server; with only the default its config has no extras", () =>
{
    var one = ConfigWriter.PhpMyAdminConfig("sec", @"C:\t", 3316);
    True(one.Contains("['port'] = 3316") && !one.Contains("verbose") && !one.Contains("Servers'][2]"));
    var many = ConfigWriter.PhpMyAdminConfig("sec", @"C:\t", 3316, new[] { ("MariaDB 10.6", 3317), ("MariaDB 10.4", 3327) }, "MariaDB 11.8 (default)");
    True(many.Contains("Servers'][1]['verbose'] = 'MariaDB 11.8 (default)'") && many.Contains("Servers'][1]['port'] = 3316"));
    True(many.Contains("Servers'][2]['port'] = 3317") && many.Contains("Servers'][3]['verbose'] = 'MariaDB 10.4'"));
});
CheckS(".env DB_PORT is the only thing touched, and only when it is a plain number", () =>
{
    var dir = Path.Combine(tmpRoot, "envport"); Directory.CreateDirectory(dir);
    var env = Path.Combine(dir, ".env");
    File.WriteAllText(env, "APP_URL=https://a.test\r\nDB_HOST=127.0.0.1\r\nDB_PORT=3306\r\nDB_NAME=a\r\n");
    True(Stack.SetEnvDbPort(dir, 3307));
    Eq("APP_URL=https://a.test\r\nDB_HOST=127.0.0.1\r\nDB_PORT=3307\r\nDB_NAME=a\r\n", File.ReadAllText(env));   // CRLF and neighbours intact
    File.WriteAllText(env, "DB_PORT=\"3306\"  \nOTHER_DB_PORT=1\n");
    True(Stack.SetEnvDbPort(dir, 3308)); Eq("DB_PORT=\"3308\"  \nOTHER_DB_PORT=1\n", File.ReadAllText(env));
    File.WriteAllText(env, "DB_PORT=${PORT}\n"); True(!Stack.SetEnvDbPort(dir, 3309)); Eq("DB_PORT=${PORT}\n", File.ReadAllText(env));
    File.WriteAllText(env, "APP=1\n"); True(!Stack.SetEnvDbPort(dir, 3309)); Eq("APP=1\n", File.ReadAllText(env));
    True(!Stack.SetEnvDbPort(Path.Combine(tmpRoot, "no-env-here"), 3309));
});
await Check("sharing a site: gets a stable port, shows up in the site specs, survives a restart, is dropped with the site; password file follows the setting", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "share")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    var proj = Path.Combine(tmpRoot, "share-proj"); Directory.CreateDirectory(proj);
    var scratch = Path.Combine(tmpRoot, "share-cwd"); Directory.CreateDirectory(Path.Combine(scratch, "drivers", "etc"));
    File.WriteAllText(Path.Combine(scratch, "drivers", "etc", "hosts"), "");   // the hosts file the stack syncs, kept out of the real one
    var cwd = Environment.CurrentDirectory;
    Environment.CurrentDirectory = scratch;
    try
    {
    stack.Settings.Sites.Add(new Site { Name = "one", Root = proj, Php = "8.5" });
    stack.Settings.Sites.Add(new Site { Name = "two", Root = proj, Php = "8.5" });
    True(stack.BuildSiteSpecs().All(x => x.SharePort == 0), "nothing is shared until asked");
    var notes = await stack.SetSiteSharedAsync("two", true);
    var port = stack.Settings.SharePorts["two"];
    True(port >= stack.Settings.SharePortStart && port < stack.Settings.SharePortStart + LanShare.PortCount, $"port {port}");
    Eq(port, stack.BuildSiteSpecs().Single(x => x.Domain == stack.Domain("two")).SharePort);
    Eq(0, stack.BuildSiteSpecs().Single(x => x.Domain == stack.Domain("one")).SharePort);
    True(stack.IsShared("two") && !stack.IsShared("one"));
    await stack.SetSiteSharedAsync("one", true);
    True(stack.Settings.SharePorts["one"] != port, "each site its own port");
    await stack.SetSiteSharedAsync("two", false);
    True(!stack.IsShared("two") && stack.BuildSiteSpecs().Single(x => x.Domain == stack.Domain("two")).SharePort == 0);
    await stack.SetSiteSharedAsync("two", true);
    Eq(port, stack.Settings.SharePorts["two"]);   // the same port again: a saved link or QR code keeps working
    var reload = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler())));
    True(reload.IsShared("two") && reload.IsShared("one"));
    await stack.SetSharePasswordAsync(true);
    True(stack.Settings.SharePasswordOn && stack.Settings.SharePassword.Length == 8);
    var pw = stack.Settings.SharePassword;
    await stack.SetSharePasswordAsync(false); await stack.SetSharePasswordAsync(true);
    Eq(pw, stack.Settings.SharePassword);   // not changed every time it's switched
    await stack.RemoveSiteAsync("two");
    True(!stack.IsShared("two"));
    var threw = false; try { await stack.SetSiteSharedAsync("nope", true); } catch (ArgumentException) { threw = true; }
    True(threw, "an unknown site is refused");
    }
    finally { Environment.CurrentDirectory = cwd; }
});
await Check("extra servers: their own port, data folder, log and config; the default is untouched; profiling moves the port", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "dbx")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    await stack.EnsureActiveAsync("mariadb");
    var fakeDir = Path.Combine(paths.Bin, "mariadb", "10.6", "bin"); Directory.CreateDirectory(fakeDir);
    File.WriteAllText(Path.Combine(fakeDir, "mariadbd.exe"), "x");
    var proj = Path.Combine(tmpRoot, "dbx-proj"); Directory.CreateDirectory(proj);
    stack.Settings.Sites.Add(new Site { Name = "old", Root = proj, Php = "8.5", Db = "10.6" });
    stack.Settings.Sites.Add(new Site { Name = "new", Root = proj, Php = "8.5" });
    stack.Settings.Sites.Add(new Site { Name = "pinned", Root = proj, Php = "8.5", Db = "11.8" });   // same as the default: no extra server

    Eq("11.8", stack.DefaultDbSeries);
    Eq("10.6", string.Join(",", stack.ExtraDbSeriesInUse));
    Eq("10.6", stack.SiteDbSeries(stack.Settings.Sites[0])); Eq("11.8", stack.SiteDbSeries(stack.Settings.Sites[1]));
    Eq(3306, stack.DbPublicPort("11.8"));
    var port = stack.DbPublicPort("10.6");
    True(port > 3306 && port != stack.Settings.MariaDbInternalPort, $"extra port {port}");
    Eq(port, stack.DbPublicPort("10.6"));                                   // stable
    Eq(port, new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()))).DbPublicPort("10.6"));   // and remembered across restarts
    stack.Settings.Sites.Add(new Site { Name = "older", Root = proj, Php = "8.5", Db = "10.4" });
    var p2 = stack.DbPublicPort("10.4");
    True(p2 != port && p2 != port + 10 && p2 + 10 != port, "ports don't collide, public or internal");

    var spec = stack.SpecFor("mariadb-10.6");
    Eq("MariaDB 10.6", spec.Name); Eq(port, spec.ReadyPort);
    True(spec.Args.Any(a => a.EndsWith(Path.Combine("etc", "mariadb", "10.6", "my.ini"))), "own config");
    True(spec.LogFile.EndsWith("mariadb-10.6.log"));
    Eq(3306, stack.SpecFor("mariadb").ReadyPort);

    stack.Settings.ProfilingEnabled = true;                                  // a recording proxy takes the public port
    Eq(port + 10, stack.DbBackendPortFor("10.6")); Eq(port + 10, stack.SpecFor("mariadb-10.6").ReadyPort);
    Eq(3316, stack.DbBackendPortFor("11.8"));
});
await Check("moving a site: validates, installs first, updates .env, refuses a version in use on uninstall", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "dbsw")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    await stack.EnsureActiveAsync("mariadb"); await stack.EnsurePhpAsync("8.5");
    Directory.CreateDirectory(Path.Combine(paths.Bin, "mariadb", "10.6", "bin")); File.WriteAllText(Path.Combine(paths.Bin, "mariadb", "10.6", "bin", "mariadbd.exe"), "x");
    var proj = Path.Combine(tmpRoot, "dbsw-proj"); Directory.CreateDirectory(proj);
    File.WriteAllText(Path.Combine(proj, ".env"), "DB_PORT=3306\n");
    stack.Settings.Sites.Add(new Site { Name = "demo", Root = proj, Php = "8.5" });

    var cwd = Environment.CurrentDirectory;                                  // HostsFile writes a relative path off Windows: keep it in a scratch folder
    var scratch = Path.Combine(tmpRoot, "dbsw-cwd"); Directory.CreateDirectory(Path.Combine(scratch, "drivers", "etc"));
    File.WriteAllText(Path.Combine(scratch, "drivers", "etc", "hosts"), "");
    Environment.CurrentDirectory = scratch;
    try
    {
        try { await stack.SetSiteDbAsync("demo", "10.6/../x", false); throw new Exception("should throw"); } catch (ArgumentException) { }
        try { await stack.SetSiteDbAsync("nope", "10.6", false); throw new Exception("should throw"); } catch (ArgumentException) { }
        try { await stack.SetSiteDbAsync("demo", "9.9", false); throw new Exception("not installable offline"); } catch (HttpRequestException) { }
        Eq("", stack.Settings.Sites[0].Db);                                  // a failed move changes nothing

        var notes = await stack.SetSiteDbAsync("demo", "10.6", false);
        Eq("10.6", stack.Settings.Sites[0].Db);
        var port = stack.DbPublicPort("10.6");
        True(notes.Any(n => n.Contains("10.6") && n.Contains(port.ToString())), string.Join(" | ", notes));
        True(File.ReadAllText(Path.Combine(proj, ".env")).Contains($"DB_PORT={port}"));
        try { await stack.UninstallVersionAsync("mariadb", "10.6"); throw new Exception("should be protected"); } catch (InvalidOperationException ex) { True(ex.Message.Contains("used by a site")); }

        await stack.SetSiteDbAsync("demo", "", false);                       // back to following the default
        Eq("", stack.Settings.Sites[0].Db);
        True(File.ReadAllText(Path.Combine(proj, ".env")).Contains("DB_PORT=3306"));
        await stack.UninstallVersionAsync("mariadb", "10.6");
    }
    finally { Environment.CurrentDirectory = cwd; }
});
await Check("a manifest's database version that can't be had falls back to the default and says so; one that is installed is used", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "dbman")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    await stack.EnsureActiveAsync("mariadb"); await stack.EnsurePhpAsync("8.5");
    Directory.CreateDirectory(Path.Combine(paths.Bin, "mariadb", "10.6", "bin")); File.WriteAllText(Path.Combine(paths.Bin, "mariadb", "10.6", "bin", "mariadbd.exe"), "x");
    var cwd = Environment.CurrentDirectory;
    var scratch = Path.Combine(tmpRoot, "dbman-cwd"); Directory.CreateDirectory(Path.Combine(scratch, "drivers", "etc"));
    File.WriteAllText(Path.Combine(scratch, "drivers", "etc", "hosts"), "");
    Environment.CurrentDirectory = scratch;
    try
    {
        var a = Path.Combine(tmpRoot, "dbman-a"); Directory.CreateDirectory(a);
        File.WriteAllText(Path.Combine(a, ProjectManifest.FileName), "{\"php\":\"8.5\",\"db\":{\"engine\":\"mariadb\",\"version\":\"9.9\"}}");
        var msgs = new List<string>();
        var sa = await stack.AddSiteAsync(new Site { Name = "a", Root = a, Php = "8.5" }, new Progress<string>(msgs.Add), default, useManifest: true);
        await Task.Delay(50);
        Eq("", sa.Db);
        True(msgs.Any(m => m.Contains("9.9") && m.Contains("default")), string.Join(" | ", msgs));

        var b = Path.Combine(tmpRoot, "dbman-b"); Directory.CreateDirectory(b);
        File.WriteAllText(Path.Combine(b, ProjectManifest.FileName), "{\"php\":\"8.5\",\"db\":{\"version\":\"10.6\"}}");
        var sb = await stack.AddSiteAsync(new Site { Name = "b", Root = b, Php = "8.5" }, null, default, useManifest: true);
        Eq("10.6", sb.Db);
        Eq("10.6", stack.BuildManifest(sb).Db!.Version);                    // and saving the config writes what the site really runs
        Eq("11.8", stack.BuildManifest(sa).Db!.Version);

        var bad = Path.Combine(tmpRoot, "dbman-c"); Directory.CreateDirectory(bad);
        File.WriteAllText(Path.Combine(bad, ProjectManifest.FileName), "{\"db\":{\"version\":\"../evil\"}}");
        try { await stack.AddSiteAsync(new Site { Name = "c", Root = bad, Php = "8.5" }, null, default, useManifest: true); throw new Exception("should throw"); }
        catch (ArgumentException ex) { True(ex.Message.Contains("11.4") || ex.Message.Contains("db.version")); }
    }
    finally { Environment.CurrentDirectory = cwd; }
});

// ========================================================================== ports / supervisor
Console.WriteLine("Ports and supervisor");
CheckS("PortProbe sees a real listener appear and disappear", () =>
{
    var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
    var port = ((IPEndPoint)l.LocalEndpoint).Port;
    True(PortProbe.IsListening(port)); l.Stop(); True(!PortProbe.IsListening(port));
});
await Check("start -> Running -> stop -> Stopped, events fire in order", async () =>
{
    var states = new List<ServiceState>();
    var svc = new ManagedService(new ServiceSpec("t1", "sleeper", "sleep", new[] { "30" }, tmpRoot, Path.Combine(tmpRoot, "logs", "t1.log")));
    svc.StateChanged += s => { lock (states) states.Add(s.State); };
    await svc.StartAsync(); Eq(ServiceState.Running, svc.State);
    await svc.StopAsync(); Eq(ServiceState.Stopped, svc.State);
    Eq("Starting,Running,Stopped", string.Join(",", states));
});
await Check("unexpected exit is reported as Crashed with exit code", async () =>
{
    var svc = new ManagedService(new ServiceSpec("t2", "crasher", "sh", new[] { "-c", "sleep 0.4; exit 3" }, tmpRoot, Path.Combine(tmpRoot, "logs", "t2.log")));
    await svc.StartAsync();
    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (svc.State == ServiceState.Running && DateTime.UtcNow < deadline) await Task.Delay(50);
    Eq(ServiceState.Crashed, svc.State); Eq(3, svc.LastExitCode);
});
await Check("instant crash during startup throws with a log pointer", async () =>
{
    var svc = new ManagedService(new ServiceSpec("t3", "dud", "sh", new[] { "-c", "exit 1" }, tmpRoot, Path.Combine(tmpRoot, "logs", "t3.log")));
    try { await svc.StartAsync(); throw new Exception("should have thrown"); } catch (InvalidOperationException ex) { True(ex.Message.Contains("t3.log")); }
    Eq(ServiceState.Crashed, svc.State);
});
await Check("ReadyPort gates Running; child output lands in the log", async () =>
{
    var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var port = ((IPEndPoint)l.LocalEndpoint).Port;
    var log = Path.Combine(tmpRoot, "logs", "t4.log");
    var svc = new ManagedService(new ServiceSpec("t4", "echoer", "sh", new[] { "-c", "echo hello-from-child; sleep 30" }, tmpRoot, log, ReadyPort: port));
    await svc.StartAsync(); Eq(ServiceState.Running, svc.State);
    // The port is already open, so Running is instant; on Windows sh can take a while to start and print.
    // Wait for the output to arrive before stopping, otherwise the child gets killed before it says anything.
    var seen = false;
    for (var i = 0; i < 100 && !seen; i++)
    {
        try { using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var sr = new StreamReader(fs); seen = sr.ReadToEnd().Contains("hello-from-child"); }
        catch (IOException) { }
        if (!seen) await Task.Delay(100);
    }
    await svc.StopAsync(); l.Stop();
    True(File.ReadAllText(log).Contains("hello-from-child"), "child output should reach the log");
});
await Check("custom stop command runs before kill", async () =>
{
    var marker = Path.Combine(tmpRoot, "stopped.marker");
    var svc = new ManagedService(new ServiceSpec("t5", "graceful", "sleep", new[] { "30" }, tmpRoot, Path.Combine(tmpRoot, "logs", "t5.log"),
        Stop: new StopCommand("sh", new[] { "-c", $"touch '{marker}'" })));
    await svc.StartAsync(); await svc.StopAsync(TimeSpan.FromMilliseconds(300));
    True(File.Exists(marker)); Eq(ServiceState.Stopped, svc.State);
});

Console.WriteLine("Stack");
CheckS("site specs include user sites + phpmyadmin + mail; validation; shared op gate", () =>
{
    using var stack = new Stack(new ServerPaths(Path.Combine(tmpRoot, "home2")));
    var dir = Path.Combine(tmpRoot, "proj"); Directory.CreateDirectory(dir);
    stack.Settings.Sites.Add(new Site { Name = "demo", Root = dir, Php = "8.1" });
    var specs = stack.BuildSiteSpecs();
    Eq("demo.test,phpmyadmin.test,mail.test", string.Join(",", specs.Select(s => s.Domain)));
    Eq(dir, specs[0].DocRoot);   // no public folder = the project folder itself (Rhapsody)
    foreach (var bad in new[] { "mail", "Bad_Name" })
        try { stack.ValidateSite(new Site { Name = bad, Root = dir }); throw new Exception("should reject " + bad); } catch (ArgumentException) { }
    try { stack.ValidateSite(new Site { Name = "ok", Root = dir, Php = "5.6" }); throw new Exception("should reject"); } catch (ArgumentException) { }
    stack.ValidateSite(new Site { Name = "ok-1", Root = dir, Php = "8.5" });
    True(stack.Settings.UiToken.Length >= 30, "UI token generated on first run");
    var gate = new ManualResetEventSlim();
    var first = stack.RunExclusiveAsync("one", () => Task.Run(() => gate.Wait(2000)));
    Eq("one", stack.CurrentOperation);
    try { stack.RunExclusiveAsync("two", () => Task.CompletedTask).GetAwaiter().GetResult(); throw new Exception("should be busy"); }
    catch (InvalidOperationException ex) { True(ex.Message.Contains("busy")); }
    gate.Set(); first.GetAwaiter().GetResult(); True(stack.CurrentOperation == null);
});
CheckS("service specs: nginx quit command, mariadb per-series datadir, php worker env", () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "home3"));
    using var stack = new Stack(paths);
    foreach (var (id, series) in new[] { ("nginx", "1.28"), ("mariadb", "11.8") })
    { var d = Path.Combine(paths.Bin, id, series); Directory.CreateDirectory(Path.Combine(d, "bin")); File.WriteAllText(Path.Combine(d, Catalog.Shapes[id].Exe), "x"); }
    var n = stack.SpecFor("nginx");
    True(n.Stop!.Args.Contains("quit") && n.ReadyPort == 80);
    True(stack.SpecFor("mariadb").Args[0].Contains(Path.Combine("mariadb", "11.8", "my.ini")));
    True(stack.SpecFor("mailpit").Args.Contains("127.0.0.1:1025"));
    Eq("0", stack.PhpEnv("8.4")["PHP_FCGI_MAX_REQUESTS"]);
});



// ============================================ opcache on 8.5, modules, docroot, bundle check
Console.WriteLine("PHP 8.5 opcache, extension and module toggles");
CheckS("php.ini 8.5: OPcache is built in, so no zend_extension line (the 'Failed loading Zend extension' warning)", () =>
{
    var ini85 = ConfigWriter.PhpIni("8.5", "C:\\php", "C:\\tmp", settings);
    True(!ini85.Contains("zend_extension"), "8.5 must not ask for an opcache DLL");
    True(ini85.Contains("opcache.enable=1") && ini85.Contains("extension=mbstring"));
    True(ConfigWriter.PhpIni("8.4", "C:\\php", "C:\\tmp", settings).Contains("zend_extension=opcache"), "8.4 still loads the DLL");
    var off = ConfigWriter.PhpIni("8.5", "C:\\php", "C:\\tmp", settings, new PhpIniOptions(new[] { "mbstring" }, false, false));
    True(off.Contains("opcache.enable=0") && !off.Contains("extension=gd") && off.Contains("extension=mbstring"));
    var old = ConfigWriter.PhpIni("7.1", "C:\\php", "C:\\tmp", settings, new PhpIniOptions(new[] { "gd" }, true));
    True(old.Contains("extension=php_gd2.dll") && old.Contains("zend_extension=php_opcache.dll"));
});
CheckS("extension names: gd2 -> gd, opcache and xdebug are not plain extensions, essentials can't be dropped", () =>
{
    Eq("gd", PhpExtensions.NameOfDll("php_gd2.dll")); Eq("pdo_mysql", PhpExtensions.NameOfDll("php_pdo_mysql.dll"));
    var dir = Path.Combine(tmpRoot, "phpx"); Directory.CreateDirectory(Path.Combine(dir, "ext"));
    foreach (var f in new[] { "php_gd.dll", "php_curl.dll", "php_opcache.dll", "php_xdebug.dll", "php_zip.dll" }) File.WriteAllText(Path.Combine(dir, "ext", f), "x");
    var found = PhpExtensions.Discover(dir, "8.4");
    Eq("curl,gd,opcache,zip", string.Join(",", found));
    True(PhpExtensions.Discover(dir, "8.5").Contains("opcache"), "8.5 always offers opcache (built in)");
    var eff = PhpExtensions.Effective(new[] { "gd" }, "8.4", new[] { "curl", "gd", "openssl", "mbstring", "mysqli", "zip" });
    True(new[] { "curl", "openssl", "mbstring", "mysqli", "gd" }.All(eff.Contains) && !eff.Contains("zip"));
});
CheckS("apache config: required modules always, chosen extras, bases first, dotfiles never served", () =>
{
    var def = ConfigWriter.Apache(settings, sites, "C:\\o\\apache", "C:\\o\\etc\\apache");
    True(def.Contains("LoadModule ssl_module modules/mod_ssl.so") && def.Contains("LoadModule rewrite_module") && def.Contains("LoadModule headers_module"));
    True(!def.Contains("deflate_module"));
    True(def.Contains("<FilesMatch \"^\\.\">") && def.Contains("<DirectoryMatch \"/\\.(?!well-known)\">"), "dotfile rules");
    var more = ConfigWriter.Apache(settings, sites, "C:\\o\\apache", "C:\\o\\etc\\apache", false, new[] { "deflate", "cache_disk" });
    True(more.Contains("deflate_module") && !more.Contains("LoadModule rewrite_module"), "only what was chosen");
    True(more.IndexOf("LoadModule cache_module") is var a && a > 0 && a < more.IndexOf("LoadModule cache_disk_module"), "cache before cache_disk");
    Eq(1, more.Split("LoadModule ssl_module").Length - 1);
    var none = ConfigWriter.Apache(settings, sites, "C:\\o\\apache", "C:\\o\\etc\\apache", false, new[] { "ssl", "proxy" });
    Eq(1, none.Split("LoadModule ssl_module").Length - 1);   // asking for a required one doesn't duplicate it
});
CheckS("public folder: blank, '/' and '.' mean the project root; names stay; '..' and drive paths are refused", () =>
{
    foreach (var root in new[] { null, "", "  ", "/", "\\", ".", "./", "\"\"" }) Eq("", Site.NormalizePublicDir(root));
    Eq("public", Site.NormalizePublicDir("public")); Eq("public", Site.NormalizePublicDir("/public/")); Eq("web/public", Site.NormalizePublicDir("web\\public"));
    foreach (var bad in new[] { "..", "../x", "a/../../b", "C:\\x", "\\\\server\\share" })
        try { Site.NormalizePublicDir(bad); throw new Exception("should reject " + bad); } catch (ArgumentException) { }
});
CheckS("sites: root by default, a named sub-folder must exist, Rhapsody scaffold registers the root", () =>
{
    using var stack = new Stack(new ServerPaths(Path.Combine(tmpRoot, "home-docroot")));
    var proj = Path.Combine(tmpRoot, "rh-proj"); Directory.CreateDirectory(proj);
    var site = new Site { Name = "rh", Root = proj, PublicDir = "/" };
    stack.ValidateSite(site); Eq("", site.PublicDir);
    try { stack.ValidateSite(new Site { Name = "rh", Root = proj, PublicDir = "public" }); throw new Exception("missing folder should fail"); }
    catch (DirectoryNotFoundException ex) { True(ex.Message.Contains("blank")); }
    Directory.CreateDirectory(Path.Combine(proj, "public"));
    var sub = new Site { Name = "rh", Root = proj, PublicDir = "public" }; stack.ValidateSite(sub); Eq("public", sub.PublicDir);
    Eq("", new Site().PublicDir);
    True(File.ReadAllText(FindUp("src/RhapsodyServer.Core/RhapsodyScaffold.cs")).Contains("PublicDir = \"\""), "scaffold uses the root");
});
CheckS("stack: extension toggles rewrite php.ini from the files on disk (8.5 has no opcache DLL)", () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "home-ext"));
    using var stack = new Stack(paths);
    foreach (var (b, dll) in new[] { ("8.5", false), ("8.4", true) })
    {
        var d = Path.Combine(paths.Bin, "php", b); Directory.CreateDirectory(Path.Combine(d, "ext"));
        File.WriteAllText(Path.Combine(d, "php-cgi.exe"), "x");
        foreach (var f in new[] { "curl", "gd", "mbstring", "mysqli", "openssl", "zip", "intl" }.Select(x => $"php_{x}.dll").Concat(dll ? new[] { "php_opcache.dll" } : Array.Empty<string>()))
            File.WriteAllText(Path.Combine(d, "ext", f), "x");
    }
    stack.SetPhpExtensionsAsync("8.5", new[] { "gd" }).GetAwaiter().GetResult();
    var ini = File.ReadAllText(Path.Combine(paths.Etc, "php", "8.5", "php.ini"));
    True(!ini.Contains("zend_extension") && ini.Contains("extension=gd") && !ini.Contains("extension=zip") && !ini.Contains("extension=intl"), ini);
    True(ini.Contains("extension=openssl") && ini.Contains("extension=mysqli"), "essentials stay on");
    stack.SetPhpExtensionsAsync("8.4", new[] { "gd", "opcache" }).GetAwaiter().GetResult();
    True(File.ReadAllText(Path.Combine(paths.Etc, "php", "8.4", "php.ini")).Contains("zend_extension=opcache"));
    stack.SetPhpExtensionsAsync("8.4", new[] { "gd" }).GetAwaiter().GetResult();
    var off = File.ReadAllText(Path.Combine(paths.Etc, "php", "8.4", "php.ini"));
    True(!off.Contains("zend_extension") && off.Contains("opcache.enable=0"), "opcache off = not loaded");
    try { stack.SetPhpExtensionsAsync("8.5", new[] { "nonsense" }).GetAwaiter().GetResult(); throw new Exception("should reject"); } catch (ArgumentException) { }
    var list = stack.PhpExtensionList("8.5");
    True(list.Single(m => m.Name == "openssl").Locked && !list.Single(m => m.Name == "zip").Enabled && list.Single(m => m.Name == "gd").Enabled);
    var again = new Stack(paths);
    True(again.Settings.PhpExtensions["8.5"].Contains("gd"), "choice survives a restart");
});
CheckS("stack: apache module toggles are saved, bases come along, unknown ones refused", () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "home-mod"));
    using var stack = new Stack(paths);
    True(stack.ApacheModuleList() == null, "nothing to list before Apache is installed");
    var d = Path.Combine(paths.Bin, "apache", "2.4"); Directory.CreateDirectory(Path.Combine(d, "bin")); Directory.CreateDirectory(Path.Combine(d, "modules"));
    File.WriteAllText(Path.Combine(d, "bin", "httpd.exe"), "x");
    foreach (var m in new[] { "rewrite", "headers", "setenvif", "deflate", "cache", "cache_disk", "ssl", "proxy" }) File.WriteAllText(Path.Combine(d, "modules", $"mod_{m}.so"), "x");
    var before = stack.ApacheModuleList()!;
    True(before.Single(m => m.Name == "rewrite").Enabled && !before.Single(m => m.Name == "deflate").Enabled && before.Single(m => m.Name == "ssl").Locked);
    stack.SetApacheModulesAsync(new[] { "deflate", "cache_disk", "ssl" }).GetAwaiter().GetResult();
    var after = stack.ApacheModuleList()!;
    True(after.Single(m => m.Name == "deflate").Enabled && after.Single(m => m.Name == "cache").Enabled && !after.Single(m => m.Name == "rewrite").Enabled);
    True(!stack.Settings.ApacheModules!.Contains("ssl"), "required modules aren't stored as a choice");
    try { stack.SetApacheModulesAsync(new[] { "mod_nonsense" }).GetAwaiter().GetResult(); throw new Exception("should reject"); } catch (ArgumentException) { }
});
CheckS("bundle check: complete bundle passes; a missing Apache, missing file or bad checksum is reported", () =>
{
    var dir = Path.Combine(tmpRoot, "bundle-check"); Directory.CreateDirectory(dir);
    BundleEntry E(string id, string file, string? sha = null)
    {
        File.WriteAllText(Path.Combine(dir, file), "data-" + id);
        return new BundleEntry(id, "1.0", "1.0.0", file, sha ?? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("data-" + id))).ToLowerInvariant(), "Zip", "x.exe", null);
    }
    var all = BundleCheck.RequiredIds.Select(id => E(id, id + ".zip")).ToList();
    void Write(IEnumerable<BundleEntry> es) => File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new BundleManifest { Entries = es.ToList() }));
    Write(all); Eq(0, BundleCheck.Problems(dir).Count);
    Write(all.Where(e => e.Id != "apache"));
    True(BundleCheck.Problems(dir).Single().Contains("Apache is not in the bundle"));
    Write(all); File.Delete(Path.Combine(dir, "nginx.zip"));
    True(BundleCheck.Problems(dir).Single().Contains("missing"));
    Write(all.Select(e => e.Id == "php" ? e with { Sha256 = new string('0', 64) } : e)); File.WriteAllText(Path.Combine(dir, "nginx.zip"), "data-nginx");
    True(BundleCheck.Problems(dir).Single().Contains("corrupt"));
    True(BundleCheck.Problems(Path.Combine(tmpRoot, "no-such-bundle")).Single().Contains("Run bundle.cmd"));
});
CheckS("versions: installing a bundled series needs no network (the bundle is used first)", () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "home-offline-apache"));
    var zip = MakeZip(("Apache24/bin/httpd.exe", "x"), ("Apache24/modules/mod_rewrite.so", "x"));
    var bdir = Path.Combine(tmpRoot, "bundle-offline"); Directory.CreateDirectory(bdir);
    File.WriteAllBytes(Path.Combine(bdir, "apache-2.4.66.zip"), zip);
    var entry = new BundleEntry("apache", "2.4", "2.4.66", "apache-2.4.66.zip",
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zip)).ToLowerInvariant(), "Zip", "bin/httpd.exe", "Apache24");
    var bundle = new BundleSource(bdir, new BundleManifest { Entries = { entry } });
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), bundle));
    stack.InstallVersionAsync("apache", "2.4").GetAwaiter().GetResult();
    True(stack.IsSeriesInstalled("apache", "2.4") && stack.ApacheModuleList()!.Any(m => m.Name == "rewrite"));
});

static string FindUp(string rel)
{
    for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, rel))) return Path.Combine(d.FullName, rel);
    throw new FileNotFoundException(rel);
}


// ======================================================================== profiler
Console.WriteLine("Profiler");
static byte[] Pkt(byte seq, params byte[] payload) =>
    new byte[] { (byte)payload.Length, (byte)(payload.Length >> 8), (byte)(payload.Length >> 16), seq }.Concat(payload).ToArray();
static byte[] Cmd(byte cmd, string text) => Pkt(0, new[] { cmd }.Concat(System.Text.Encoding.UTF8.GetBytes(text)).ToArray());
static byte[] Ok() => Pkt(1, 0x00, 0, 0, 2, 0, 0, 0);
static byte[] Err(int code, string msg) =>
    Pkt(1, new byte[] { 0xFF, (byte)code, (byte)(code >> 8), (byte)'#' }.Concat(System.Text.Encoding.ASCII.GetBytes("42S02" + msg)).ToArray());
static void Feed(MySqlTap t, bool fromClient, byte[] bytes) { if (fromClient) t.FromClient(bytes, bytes.Length); else t.FromServer(bytes, bytes.Length); }

CheckS("packet reader: reassembles packets split across reads and reports sequence + length", () =>
{
    var got = new List<(byte seq, string text, int len)>();
    var r = new PacketReader();
    var data = Cmd(0x03, "SELECT 1").Concat(Pkt(5, 1, 2, 3)).Concat(Pkt(7)).ToArray();
    foreach (var b in data)                                            // worst case: one byte at a time
        r.Feed(new[] { b }, (seq, payload, len) => got.Add((seq, System.Text.Encoding.UTF8.GetString(payload.ToArray()), len)));
    Eq(3, got.Count);
    Eq((byte)0, got[0].seq); Eq(9, got[0].len); True(got[0].text.EndsWith("SELECT 1"));
    Eq((byte)5, got[1].seq); Eq(3, got[1].len);
    Eq((byte)7, got[2].seq); Eq(0, got[2].len);                        // empty packets still count
});
CheckS("tap: a query answered with OK becomes one record with its SQL and timings", () =>
{
    var store = new ProfileStore();
    var tap = new MySqlTap(1, 50000, store, () => (4242, "php-cgi"));
    Feed(tap, true, Cmd(0x03, "SELECT * FROM users WHERE id = 7"));
    Thread.Sleep(30);
    Feed(tap, false, Ok());
    var q = store.Snapshot(true).Queries.Single();
    Eq("SELECT * FROM users WHERE id = 7", q.Sql);
    True(q.FirstByteMs >= 25 && q.FirstByteMs < 1000, $"first byte {q.FirstByteMs}");
    Eq(4242, q.Pid!.Value); Eq("php-cgi", q.Process); True(q.Error == null && !q.Prepared);
});
CheckS("tap: errors carry code and message; a streaming result set grows the total time", () =>
{
    var store = new ProfileStore();
    var tap = new MySqlTap(1, 50001, store, () => (null, null));
    Feed(tap, true, Cmd(0x03, "SELECT * FROM nope"));
    Feed(tap, false, Err(1146, " Table 'x.nope' doesn't exist"));
    var bad = store.Snapshot(true).Queries.Single();
    True(bad.Error!.StartsWith("#1146") && bad.Error.Contains("doesn't exist"), bad.Error);

    Feed(tap, true, Cmd(0x03, "SELECT * FROM big"));
    Feed(tap, false, Pkt(1, 0x02));                                    // column count: a result set
    var q = store.Snapshot(true).Queries.First();
    var first = q.TotalMs;
    Thread.Sleep(40);
    Feed(tap, false, Pkt(2, 1, 2, 3, 4));                              // a row arrives later
    True(q.TotalMs >= first + 30, $"total {q.TotalMs} vs first {first}");
    Eq(q.FirstByteMs, q.FirstByteMs);
    True(q.FirstByteMs < q.TotalMs);
});
CheckS("tap: prepared statements show their SQL on EXECUTE; the PREPARE itself is not listed; CLOSE forgets it", () =>
{
    var store = new ProfileStore();
    var tap = new MySqlTap(1, 50002, store, () => (null, null));
    Feed(tap, true, Cmd(0x16, "SELECT name FROM users WHERE id = ?"));
    Feed(tap, false, Pkt(1, 0x00, 9, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0));    // PREPARE OK, statement id 9
    Eq(0, store.Snapshot(true).Queries.Length);
    Feed(tap, true, Pkt(0, 0x17, 9, 0, 0, 0, 0, 1, 0, 0, 0));           // EXECUTE #9
    Feed(tap, false, Ok());
    var q = store.Snapshot(true).Queries.Single();
    Eq("SELECT name FROM users WHERE id = ?", q.Sql); True(q.Prepared);
    Feed(tap, true, Pkt(0, 0x19, 9, 0, 0, 0));                          // CLOSE #9 (no reply)
    Feed(tap, true, Pkt(0, 0x17, 9, 0, 0, 0, 0, 1, 0, 0, 0));
    Feed(tap, false, Ok());
    True(store.Snapshot(true).Queries[0].Sql.Contains("#9"), "unknown id is labelled, not guessed");
});
CheckS("tap: handshake traffic is ignored and a long SQL text is truncated, not dropped", () =>
{
    var store = new ProfileStore();
    var tap = new MySqlTap(1, 50003, store, () => (null, null));
    Feed(tap, true, Pkt(1, new byte[40]));                              // client handshake response (seq 1)
    Feed(tap, false, Pkt(2, 0x00, 0, 0, 2, 0, 0, 0));                   // auth OK, no command pending
    Eq(0, store.Snapshot(true).Queries.Length);
    Feed(tap, true, Cmd(0x03, "INSERT INTO t VALUES ('" + new string('x', 40000) + "')"));
    Feed(tap, false, Ok());
    var q = store.Snapshot(true).Queries.Single();
    True(q.Sql.StartsWith("INSERT INTO t") && q.Sql.EndsWith("…") && q.Sql.Length < 20000);
});

await Check("proxy: forwards bytes untouched, clears TLS/compression in the greeting, logs queries with the owning process", async () =>
{
    // a tiny fake MariaDB: greeting, then OK for every command after a 30 ms "execution"
    var fakeDb = new TcpListener(IPAddress.Loopback, 0); fakeDb.Start();
    var dbPort = ((IPEndPoint)fakeDb.LocalEndpoint).Port;
    var dbTask = Task.Run(async () =>
    {
        using var c = await fakeDb.AcceptTcpClientAsync(); var ns = c.GetStream();
        var greet = new List<byte> { 10 }; greet.AddRange(System.Text.Encoding.ASCII.GetBytes("11.8.2-MariaDB")); greet.Add(0);
        greet.AddRange(new byte[] { 1, 0, 0, 0 }); greet.AddRange(new byte[8]); greet.Add(0);
        greet.AddRange(new byte[] { 0xFF, 0xFF }); greet.AddRange(new byte[20]);   // capabilities: everything on
        await ns.WriteAsync(Pkt(0, greet.ToArray()));
        var buf = new byte[4096];
        while (true)
        {
            var n = await ns.ReadAsync(buf); if (n == 0) break;
            await Task.Delay(30);
            await ns.WriteAsync(Ok());
        }
    });
    var store = new ProfileStore();
    using var proxy = new MySqlProxy(0, dbPort, store, new FakeOwners());
    proxy.Start();

    using var cl = new TcpClient(); await cl.ConnectAsync(IPAddress.Loopback, proxy.Port);
    var s = cl.GetStream(); s.ReadTimeout = 5000;
    var hdr = new byte[4]; await ReadAll(s, hdr);
    var payload = new byte[hdr[0] | (hdr[1] << 8)]; await ReadAll(s, payload);
    var capsAt = 1 + "11.8.2-MariaDB".Length + 1 + 4 + 8 + 1;
    Eq(0, payload[capsAt] & 0x20); Eq(0, payload[capsAt + 1] & 0x08);   // compression + TLS cleared
    Eq(0xDF, (int)payload[capsAt]); Eq(0xF7, (int)payload[capsAt + 1]); // nothing else touched

    await s.WriteAsync(Cmd(0x03, "SELECT SLEEP(0.03)"));
    var reply = new byte[Ok().Length]; await ReadAll(s, reply);
    True(reply.SequenceEqual(Ok()), "client receives the server's bytes unchanged");

    var q = store.Snapshot(true).Queries.Single();
    Eq("SELECT SLEEP(0.03)", q.Sql); Eq(4242, q.Pid!.Value); Eq("php-cgi", q.Process);
    True(q.FirstByteMs >= 25, $"measured {q.FirstByteMs} ms");
    cl.Dispose(); fakeDb.Stop();
    try { await dbTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
});
static async Task ReadAll(NetworkStream s, byte[] buf) { var got = 0; while (got < buf.Length) { var n = await s.ReadAsync(buf.AsMemory(got)); if (n == 0) throw new Exception("closed"); got += n; } }

await Check("proxy: an unreachable database drops the client instead of crashing the proxy", async () =>
{
    var dead = FreePort();
    using var proxy = new MySqlProxy(0, dead, new ProfileStore());
    proxy.Start();
    using var cl = new TcpClient(); await cl.ConnectAsync(IPAddress.Loopback, proxy.Port);
    var n = await cl.GetStream().ReadAsync(new byte[16]);
    Eq(0, n);                                                          // closed
    using var again = new TcpClient(); await again.ConnectAsync(IPAddress.Loopback, proxy.Port);   // still accepting
});

CheckS("access log: nginx and Apache lines parse; the profiler's own requests are skipped", () =>
{
    var ng = AccessLogTailer.Parse("1700000000.500\t0.250\t0.240\tGET\tiwf.test\t/matches?id=3\t200\t5120\tabc123", WebServerKind.Nginx)!;
    Eq("GET", ng.Method); Eq("iwf.test", ng.Host); Eq("/matches?id=3", ng.Uri); Eq(200, ng.Status);
    True(Math.Abs(ng.DurationMs - 250) < 0.01 && Math.Abs(ng.UpstreamMs!.Value - 240) < 0.01);
    Eq(1700000000500L, ng.EndedAt.ToUnixTimeMilliseconds()); Eq(1700000000250L, ng.StartedAt.ToUnixTimeMilliseconds());
    Eq("abc123", ng.RequestId);
    True(AccessLogTailer.Parse("1700000000.500\t0.010\t-\tGET\ta.test\t/\t304\t0\tx", WebServerKind.Nginx)!.UpstreamMs == null);
    True(Math.Abs(AccessLogTailer.Parse("1700000000.5\t0.1\t0.01, 0.09\tGET\ta.test\t/\t200\t0\tx", WebServerKind.Nginx)!.UpstreamMs!.Value - 10) < 0.01, "first upstream hop");

    var ap = AccessLogTailer.Parse("1700000001000\t125000\tPOST\tbible.test\t/api/save\t201\t88\t-", WebServerKind.Apache)!;
    Eq("POST", ap.Method); Eq(201, ap.Status); True(Math.Abs(ap.DurationMs - 125) < 0.01);
    Eq(1700000000875L, ap.StartedAt.ToUnixTimeMilliseconds());

    True(AccessLogTailer.Parse("1700000000.5\t0.1\t-\tGET\ta.test\t/__rs/beacon\t204\t0\tx", WebServerKind.Nginx) == null);
    True(AccessLogTailer.Parse("garbage", WebServerKind.Nginx) == null && AccessLogTailer.Parse("", WebServerKind.Apache) == null);
});
CheckS("access log: static files and dev-server modules are not profiled; pages and API calls are", () =>
{
    string L(string uri) => "1700000000.500\t0.010\t0.009\tGET\ta.test\t" + uri + "\t200\t10\tx";
    foreach (var asset in new[] { "/favicon.ico", "/marketplace/favicon-96x96.png", "/assets/app.js?v=3", "/css/site.CSS", "/fonts/a.woff2", "/site.webmanifest", "/@vite/client", "/node_modules/.vite/deps/react.js" })
        True(AccessLogTailer.Parse(L(asset), WebServerKind.Nginx) == null, asset);
    foreach (var page in new[] { "/", "/marketplace/categories", "/api/items.json", "/docs/v1.2/intro", "/search?q=a.png" })
        True(AccessLogTailer.Parse(L(page), WebServerKind.Nginx) != null, page);
    True(AccessLogTailer.Parse("1700000000.5\t0.0\t-\t-\t-\t-\t408\t0\t-", WebServerKind.Nginx) == null, "a 408 that never sent a request");
});
CheckS("access log: follows appended lines, waits for a half-written line, survives truncation", () =>
{
    var file = Path.Combine(tmpRoot, "tail", "profile.tsv"); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllText(file, "1700000000.000\t0.001\t-\tGET\told.test\t/old\t200\t0\tx\n");     // history: not replayed
    var store = new ProfileStore();
    using var tail = new AccessLogTailer(file, WebServerKind.Nginx, store); tail.Start();
    tail.PollOnce(); Eq(0, store.Snapshot(true).Requests.Length);

    File.AppendAllText(file, "1700000001.000\t0.100\t0.09\tGET\ta.test\t/one\t200\t10\tr1\n1700000002.000\t0.2");   // second line cut off
    tail.PollOnce(); Eq(1, store.Snapshot(true).Requests.Length);
    File.AppendAllText(file, "00\t0.19\tGET\ta.test\t/two\t200\t10\tr2\n");
    tail.PollOnce(); var reqs = store.Snapshot(true).Requests;
    Eq(2, reqs.Length); Eq("/two", reqs[0].Request.Uri); Eq("/one", reqs[1].Request.Uri);   // newest first

    File.WriteAllText(file, "1700000009.000\t0.050\t-\tGET\ta.test\t/after-rotate\t200\t1\tr3\n");   // log truncated
    tail.PollOnce(); Eq("/after-rotate", store.Snapshot(true).Requests[0].Request.Uri);
});
CheckS("store: keeps only the newest entries and matches queries to the request that was running", () =>
{
    var store = new ProfileStore(maxRequests: 3, maxQueries: 4);
    var t0 = DateTimeOffset.UtcNow;
    for (var i = 0; i < 5; i++)
        store.Add(new RequestRecord { StartedAt = t0.AddSeconds(i), DurationMs = 100, Method = "GET", Host = "a.test", Uri = "/" + i, Status = 200 });
    store.Add(new QueryRecord { StartedAt = t0.AddSeconds(4).AddMilliseconds(40), Sql = "SELECT 'in request 4'", TotalMs = 12 });
    store.Add(new QueryRecord { StartedAt = t0.AddSeconds(4).AddMilliseconds(500), Sql = "SELECT 'between requests'", TotalMs = 1 });
    var snap = store.Snapshot(true);
    Eq(3, snap.Requests.Length); Eq("/4", snap.Requests[0].Request.Uri); Eq(5L, snap.TotalRequests);
    Eq(1, snap.Requests[0].Queries.Count); Eq("SELECT 'in request 4'", snap.Requests[0].Queries[0].Sql); Eq(12.0, snap.Requests[0].SqlMs);
    Eq(0, snap.Requests[1].Queries.Count);
    for (var i = 0; i < 10; i++) store.Add(new QueryRecord { StartedAt = t0, Sql = "q" + i });
    Eq(4, store.Snapshot(true, maxQueries: 100).Queries.Length);
    store.Clear(); Eq(0, store.Snapshot(true).Requests.Length);
});
CheckS("store: pages come newest first, and deleting a request takes its own SQL with it", () =>
{
    var store = new ProfileStore();
    var t0 = DateTimeOffset.UtcNow;
    for (var i = 0; i < 7; i++)
        store.Add(new RequestRecord { StartedAt = t0.AddSeconds(i), DurationMs = 100, Method = "GET", Host = "a.test", Uri = "/" + i, Status = 200 });
    store.Add(new QueryRecord { StartedAt = t0.AddSeconds(6).AddMilliseconds(40), Sql = "SELECT 'in request 6'", TotalMs = 3 });
    var p1 = store.SnapshotPage(true, 1, 3);
    Eq(3, p1.PageCount); Eq(7, p1.StoredRequests); Eq(3, p1.Requests.Length); Eq("/6", p1.Requests[0].Request.Uri);
    var p3 = store.SnapshotPage(true, 3, 3);
    Eq(1, p3.Requests.Length); Eq("/0", p3.Requests[0].Request.Uri);
    Eq(3, store.SnapshotPage(true, 99, 3).Page);                       // past the end: the last page
    var id = p1.Requests[0].Request.Id;
    True(store.Remove(id)); True(!store.Remove(id), "already gone");
    Eq(6, store.SnapshotPage(true, 1, 10).StoredRequests); Eq(0, store.Snapshot(true).Queries.Length);
});
CheckS("inspect request: the prompt carries the time split and repeated SQL as shapes, never row values", () =>
{
    var t0 = DateTimeOffset.UtcNow;
    var req = new RequestRecord { StartedAt = t0, DurationMs = 400, Method = "GET", Host = "a.test", Uri = "/products", Status = 200, UpstreamMs = 380 };
    var qs = Enumerable.Range(1, 5).Select(i => new QueryRecord { StartedAt = t0.AddMilliseconds(i), Sql = $"SELECT * FROM prices WHERE product_id = {i} AND note = 'secret-{i}'", TotalMs = 20 }).ToList();
    var view = new RequestView(req, qs, qs.Sum(q => q.TotalMs));
    var p = RequestInspector.Build(view, new[] { view }, "Windows, PHP 8.4", new AiRedactor());
    True(p.User.Contains("x5") && p.User.Contains("product_id = ?") && !p.User.Contains("secret-3"), p.User);
    True(p.User.Contains("web server and network: 20 ms") && p.User.Contains("PHP: 380 ms"), p.User);
    True(p.System.Contains("Inspect this request"));
});
CheckS("config: profiling adds the profile log; off leaves logging off", () =>
{
    var st = new Settings();
    var site = new SiteSpec("a.test", @"C:\sites\a", null, "8.3", false, "", "");
    var off = ConfigWriter.Nginx(st, new[] { site }, @"C:\nginx", @"C:\etc\nginx", @"C:\etc\nginx\fastcgi_params");
    True(off.Contains("access_log off;") && !off.Contains("rs_profile"));
    var on = ConfigWriter.Nginx(st, new[] { site }, @"C:\nginx", @"C:\etc\nginx", @"C:\etc\nginx\fastcgi_params", true);
    True(on.Contains("log_format rs_profile") && on.Contains("access_log \"C:/etc/nginx/logs/profile.tsv\" rs_profile;") && !on.Contains("access_log off;"));
    True(on.Contains("$request_time") && on.Contains("$upstream_response_time") && on.Contains("$sent_http_x_rs_request_id"));
    var apOff = ConfigWriter.Apache(st, new[] { site }, @"C:\apache", @"C:\etc\apache");
    True(!apOff.Contains("CustomLog"));
    var apOn = ConfigWriter.Apache(st, new[] { site }, @"C:\apache", @"C:\etc\apache", true);
    True(apOn.Contains("LogFormat \"%{end:msec}t") && apOn.Contains("CustomLog \"C:/etc/apache/logs/profile.tsv\" rs_profile") && apOn.Contains("%{X-RS-Request-Id}o"));
});
CheckS("stack: with profiling on MariaDB moves to the internal port and the proxy owns the public one", () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "home-prof"));
    using var stack = new Stack(paths);
    var d = Path.Combine(paths.Bin, "mariadb", "11.8"); Directory.CreateDirectory(Path.Combine(d, "bin"));
    File.WriteAllText(Path.Combine(d, Catalog.Shapes["mariadb"].Exe), "x");
    Eq(3306, stack.DbBackendPort); Eq(3306, stack.SpecFor("mariadb").ReadyPort!.Value);
    stack.Settings.ProfilingEnabled = true;
    Eq(3316, stack.DbBackendPort); Eq(3316, stack.SpecFor("mariadb").ReadyPort!.Value);
    True(stack.SpecFor("mariadb").Stop!.Args.Contains("--port=3316"), "shutdown goes straight to MariaDB, not through the proxy");
    Eq(3306, stack.Settings.MariaDbPort);                               // apps keep using the port they always did
    True(new Settings().ProfilingEnabled == false, "off by default");
});


// ---------------------------------------------------------------- profiler phase 2
Console.WriteLine("Profiler phase 2");
CheckS("php log: parses a collector line; refuses wrong versions and broken numbers", () =>
{
    var r = PhpLogTailer.Parse("v1\t0123456789abcdef\t4242\t1700000000123\t55.25\t2097152\t31\t200\tGET\tshop.test\t/cart?x=1\t");
    True(r != null); Eq("0123456789abcdef", r!.RequestId); Eq(4242, r.Pid); Eq(55.25, r.DurationMs);
    Eq(2097152L, r.PeakMemoryBytes); Eq(31, r.Includes); Eq(200, r.Status); Eq("shop.test", r.Host); Eq("/cart?x=1", r.Uri);
    True(r.ProfileFile == null, "no xdebug file");
    Eq(1700000000123L, r.StartedAt.ToUnixTimeMilliseconds());
    var x = PhpLogTailer.Parse("v1\tabcdef0123456789\t1\t1700000000000\t1\t1\t1\t200\tGET\ta.test\t/\tC:\\x\\cachegrind.out.1");
    Eq("C:\\x\\cachegrind.out.1", x!.ProfileFile);
    True(PhpLogTailer.Parse("v2\ta\t1\t1\t1\t1\t1\t200\tGET\ta\t/") == null, "unknown version");
    True(PhpLogTailer.Parse("v1\ta\t1\tnope\t1\t1\t1\t200\tGET\ta\t/") == null, "bad start");
    True(PhpLogTailer.Parse("v1\ta\t1\t1\t-5\t1\t1\t200\tGET\ta\t/") == null, "negative duration");
    True(PhpLogTailer.Parse("v1\ta\t1") == null, "too short");
});
CheckS("access log: reads the request id the PHP collector set, for nginx and Apache; '-' means none", () =>
{
    var ng = AccessLogTailer.Parse("1700000001.000\t0.100\t0.090\tGET\ta.test\t/one\t200\t10\t0123456789abcdef", WebServerKind.Nginx)!;
    Eq("0123456789abcdef", ng.RequestId);
    var none = AccessLogTailer.Parse("1700000001.000\t0.100\t0.090\tGET\ta.test\t/one\t200\t10\t-", WebServerKind.Nginx)!;
    Eq("", none.RequestId);
});
CheckS("collector script: sets the id header, Server-Timing, the log line and the beacon key; the probe is optional", () =>
{
    var on = PhpCollectorScript.Generate(@"C:\etc\profiler\php-profile.tsv", "k3y", true);
    True(on.Contains("X-RS-Request-Id") && on.Contains("Server-Timing") && on.Contains("header_register_callback"));
    True(on.Contains("C:/etc/profiler/php-profile.tsv") || on.Contains(@"C:\etc\profiler\php-profile.tsv"), "log path");
    True(on.Contains("k3y") && on.Contains("/__rs/probe.js") && on.Contains("ob_start"));
    var off = PhpCollectorScript.Generate(@"C:\x.tsv", "k3y", false);
    True(on.Contains("$probe = true") && off.Contains("$probe = false"), "injection is switched by the setting");
    Eq(24, PhpCollectorScript.NewBeaconKey().Length);
});
CheckS("store: with a PHP record, SQL is matched by worker pid, not by overlapping time", () =>
{
    var store = new ProfileStore();
    var t0 = DateTimeOffset.UtcNow;
    store.Add(new RequestRecord { StartedAt = t0, DurationMs = 200, Method = "GET", Host = "a.test", Uri = "/a", Status = 200, RequestId = "aaaaaaaaaaaaaaaa" });
    store.Add(new RequestRecord { StartedAt = t0.AddMilliseconds(10), DurationMs = 200, Method = "GET", Host = "a.test", Uri = "/b", Status = 200, RequestId = "bbbbbbbbbbbbbbbb" });
    store.Add(new PhpRecord { RequestId = "aaaaaaaaaaaaaaaa", Pid = 11, StartedAt = t0.AddMilliseconds(5), DurationMs = 180, Includes = 3 });
    store.Add(new PhpRecord { RequestId = "bbbbbbbbbbbbbbbb", Pid = 22, StartedAt = t0.AddMilliseconds(15), DurationMs = 180 });
    store.Add(new QueryRecord { StartedAt = t0.AddMilliseconds(50), Sql = "SELECT 'from a'", TotalMs = 4, Pid = 11 });
    store.Add(new QueryRecord { StartedAt = t0.AddMilliseconds(60), Sql = "SELECT 'from b'", TotalMs = 6, Pid = 22 });
    var snap = store.Snapshot(true);
    var a = snap.Requests.Single(x => x.Request.Uri == "/a"); var b = snap.Requests.Single(x => x.Request.Uri == "/b");
    Eq(1, a.Queries.Count); Eq("SELECT 'from a'", a.Queries[0].Sql); Eq(4.0, a.SqlMs); Eq(3, a.Php!.Includes);
    Eq(1, b.Queries.Count); Eq("SELECT 'from b'", b.Queries[0].Sql);
    store.Add(new BrowserRecord { RequestId = "aaaaaaaaaaaaaaaa", LcpMs = 1200 });
    Eq(1200.0, store.Snapshot(true).Requests.Single(x => x.Request.Uri == "/a").Browser!.LcpMs!.Value);
    True(store.Snapshot(true).Requests.Single(x => x.Request.Uri == "/b").Browser == null);
    var id = a.Request.Id; store.Remove(id);
    True(store.FindPhp("aaaaaaaaaaaaaaaa") == null, "removing a request drops its PHP record");
    store.Clear(); True(store.FindPhp("bbbbbbbbbbbbbbbb") == null);
});
CheckS("browser beacon: only the exact shape with the right key is accepted; numbers are clamped; origin is checked", () =>
{
    var ok = BrowserProbe.ParseBeacon("{\"key\":\"k3y\",\"id\":\"0123456789abcdef\",\"fcp\":812.5,\"lcp\":99999999999,\"cls\":0.02,\"bytes\":5000,\"res\":12}", "k3y");
    True(ok != null); Eq("0123456789abcdef", ok!.RequestId); Eq(812.5, ok.FcpMs!.Value);
    True(ok.LcpMs!.Value <= 3_600_000, "clamped"); Eq(5000L, ok.TransferBytes!.Value); Eq(12, ok.Resources!.Value);
    True(BrowserProbe.ParseBeacon("{\"key\":\"nope\",\"id\":\"0123456789abcdef\"}", "k3y") == null, "wrong key");
    True(BrowserProbe.ParseBeacon("{\"key\":\"k3y\",\"id\":\"../../etc\"}", "k3y") == null, "bad id");
    True(BrowserProbe.ParseBeacon("{\"key\":\"k3y\",\"id\":\"0123456789ABCDEF\"}", "k3y") == null, "upper-case id");
    True(BrowserProbe.ParseBeacon("[1,2]", "k3y") == null && BrowserProbe.ParseBeacon("not json", "k3y") == null && BrowserProbe.ParseBeacon("", "k3y") == null);
    True(BrowserProbe.ParseBeacon(new string('x', BrowserProbe.MaxBeaconBytes + 1), "k3y") == null, "too big");
    var neg = BrowserProbe.ParseBeacon("{\"key\":\"k3y\",\"id\":\"0123456789abcdef\",\"fcp\":-4}", "k3y")!;
    True(neg.FcpMs == null, "negative numbers dropped");
    True(BrowserProbe.OriginAllowed("https://shop.test", "test") && BrowserProbe.OriginAllowed(null, "test"));
    True(!BrowserProbe.OriginAllowed("https://evil.com", "test") && !BrowserProbe.OriginAllowed("https://shop.test.evil.com", "test"));
    True(!BrowserProbe.OriginAllowed("file:///x", "test") && !BrowserProbe.OriginAllowed("garbage", "test"));
});
await Check("probe server: serves the script and takes beacons end-to-end; wrong key and foreign origin are ignored", async () =>
{
    var store = new ProfileStore(); var key = store.BeaconKey;
    var port = FreePort();
    using var srv = new ProbeServer(store, port, "test");
    True(srv.TryStart(), "starts");
    using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    var js = await http.GetAsync(BrowserProbe.ScriptPath);
    Eq(HttpStatusCode.OK, js.StatusCode); True((await js.Content.ReadAsStringAsync()).Contains("PerformanceObserver"));
    async Task<HttpStatusCode> Beacon(string json, string? origin = null)
    {
        var rq = new HttpRequestMessage(HttpMethod.Post, BrowserProbe.BeaconPath) { Content = new StringContent(json, Encoding.UTF8, "text/plain") };
        if (origin != null) rq.Headers.Add("Origin", origin);
        return (await http.SendAsync(rq)).StatusCode;
    }
    Eq(HttpStatusCode.NoContent, await Beacon("{\"key\":\"" + key + "\",\"id\":\"0123456789abcdef\",\"lcp\":900}", "https://a.test"));
    Eq(HttpStatusCode.NoContent, await Beacon("{\"key\":\"bad\",\"id\":\"fedcba9876543210\",\"lcp\":1}"));
    Eq(HttpStatusCode.Forbidden, await Beacon("{\"key\":\"" + key + "\",\"id\":\"aaaaaaaaaaaaaaaa\",\"lcp\":1}", "https://evil.com"));
    store.Add(new RequestRecord { StartedAt = DateTimeOffset.UtcNow, DurationMs = 1, Method = "GET", Host = "a.test", Uri = "/", RequestId = "0123456789abcdef" });
    Eq(900.0, store.Snapshot(true).Requests[0].Browser!.LcpMs!.Value);
    True(store.FindRequest(-1) == null);
    var other = new ProbeServer(store, port, "test");
    True(!other.TryStart(), "a busy port is reported, not thrown"); other.Dispose();
});
CheckS("rhapsody commands: the fixed list is consistent, and only it can be run", () =>
{
    var all = RhapsodyCli.Groups.SelectMany(g => g.Commands).ToList();
    Eq(all.Count, all.Select(c => c.Id).Distinct().Count());
    True(all.Any(c => c.Id == "build:proxies" && c.Args.SequenceEqual(new[] { "build:proxies" })), "build:proxies is offered");
    True(all.Where(c => c.Id.StartsWith("make:")).All(c => c.NeedsName) && all.Where(c => !c.Id.StartsWith("make:")).All(c => !c.NeedsName), "only the generators take a name");
    True(all.All(c => c.Args.Length > 0 && !c.Args[0].StartsWith('-') && c.Args.All(a => a.Length > 0 && a.All(ch => !char.IsWhiteSpace(ch)))), "fixed, space-free arguments");
    True(RhapsodyCli.Find("migrate") != null && RhapsodyCli.Find("rm -rf /") == null && RhapsodyCli.Find("") == null && RhapsodyCli.Find("MIGRATE") == null);
    // The commands that wait on a person (they ask "are you sure?") are not on the list.
    True(all.All(c => c.Id != "queue:flush" && c.Id != "module:uninstall"), "no prompting commands");
});
CheckS("rhapsody commands: names for the generators are checked", () =>
{
    foreach (var ok in new[] { "UserController", "Post", "Admin/UserController", "Admin\\Post", "create_posts_table" })
        Eq(ok, RhapsodyCli.CheckName("  " + ok + " "));
    foreach (var bad in new[] { "", "  ", null, "../x", "..", "-f", "--help", "a b", "A;rm", "1abc", "a//b", "a/", "x\\\\y", "a&b", "a`b", new string('a', 81) })
    {
        var threw = false; try { RhapsodyCli.CheckName(bad); } catch (ArgumentException) { threw = true; }
        True(threw, "rejects [" + bad + "]");
    }
});
CheckS("rhapsody commands: output is cleaned, and failure is spotted even when the exit code is 0", () =>
{
    Eq("Done.\nNext", RhapsodyCli.CleanOutput("\u001b[32mDone.\u001b[0m\r\nNext\r\n"));
    True(RhapsodyCli.CleanOutput(new string('x', RhapsodyCli.MaxOutput + 500)).Length < RhapsodyCli.MaxOutput + 60, "long output is capped");
    True(RhapsodyCli.Succeeded(0, "Building lazy proxies...\nDone. Generated 3 proxies."));
    True(!RhapsodyCli.Succeeded(1, "anything"), "non-zero exit");
    True(!RhapsodyCli.Succeeded(0, "[Runtime Error] SQLSTATE[HY000] [1045] Access denied"), "the runner prints this and exits 0");
    True(!RhapsodyCli.Succeeded(0, "\nRhapsody Framework CLI Engine\nAvailable Commands:\n  cache:clear   Flush"), "an unknown command prints the list");
    True(!RhapsodyCli.Succeeded(0, "PHP Fatal error:  Uncaught Error: Class X not found"));
    True(!RhapsodyCli.Succeeded(0, "  [InvalidArgumentException]\n  nope"));
});
CheckS("rhapsody commands: a folder counts as a Rhapsody project only with the launcher and the core package", () =>
{
    var d = Path.Combine(Path.GetTempPath(), "rs-proj-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(d);
        True(!RhapsodyCli.IsRhapsodyProject(d) && !RhapsodyCli.IsRhapsodyProject("") && !RhapsodyCli.IsRhapsodyProject(null));
        File.WriteAllText(Path.Combine(d, "rhapsody"), "<?php");
        True(!RhapsodyCli.IsRhapsodyProject(d), "launcher alone is not enough");
        Directory.CreateDirectory(Path.Combine(d, "vendor", "arout", "rhapsody-core"));
        True(RhapsodyCli.IsRhapsodyProject(d));
        True(!RhapsodyCli.IsRhapsodyProject(Path.Combine(d, "missing")));
    }
    finally { try { Directory.Delete(d, true); } catch { } }
});
CheckS("scaffold options: defaults, order, and a bad id is refused before anything is made", () =>
{
    Eq("proxies", string.Join(",", RhapsodyScaffold.ResolveSteps(null).Select(x => x.Id)));
    Eq(0, RhapsodyScaffold.ResolveSteps(Array.Empty<string>()).Count);
    Eq("auth,queue,proxies", string.Join(",", RhapsodyScaffold.ResolveSteps(new[] { "proxies", "queue", "auth", "auth" }).Select(x => x.Id)));
    var threw = false; try { RhapsodyScaffold.ResolveSteps(new[] { "auth", "format-disk" }); } catch (ArgumentException e) { threw = e.Message.Contains("format-disk"); }
    True(threw, "unknown id");
    var ids = RhapsodyCli.ScaffoldSteps.Select(x => x.Id).ToList(); Eq(ids.Count, ids.Distinct().Count());
    True(RhapsodyCli.ScaffoldSteps.Single(x => x.Id == "proxies").Args.SequenceEqual(new[] { "build:proxies" }), "build:proxies is a setup option");
    True(RhapsodyCli.ScaffoldSteps.Single(x => x.Id == "queue").Args.SequenceEqual(new[] { "queue:install", "--migrate" }));
});
CheckS("template hints: the collector flags only the listed hosts, and loads the overlay only for them", () =>
{
    var none = PhpCollectorScript.Generate(@"C:\x.tsv", "k3y", true);
    True(none.Contains("$hintHosts = array()"), "no hosts by default");
    var on = PhpCollectorScript.Generate(@"C:\x.tsv", "k3y", true, new[] { "Shop.Test", "o'brien.test" }, hintBlocks: false);
    True(on.Contains("'shop.test'"), "host lower-cased"); True(on.Contains(TemplateHintsOverlay.EnvFlag), "sets the env flag");
    True(on.Contains("'templates'") && !on.Contains("'blocks'"), "templates mode");
    True(on.Contains("o\\'brien.test"), "a quote in a host name cannot break out of the PHP string");
    True(on.Contains("data-hints"), "the probe tag carries the hints marker");
    var blocks = PhpCollectorScript.Generate(@"C:\x.tsv", "k3y", true, new[] { "shop.test" }, hintBlocks: true);
    True(blocks.Contains("'blocks'"), "blocks mode");
});
await Check("template hints: the probe script loads the overlay only when asked, and the probe server serves it", async () =>
{
    True(BrowserProbe.Script.Contains("data-hints") && BrowserProbe.Script.Contains(TemplateHintsOverlay.ScriptPath), "probe loads the overlay on request");
    True(TemplateHintsOverlay.Script.Contains("rs:tpl") && TemplateHintsOverlay.Script.Contains("attachShadow"), "overlay reads the framework markers inside a shadow root");
    var store = new ProfileStore(); var port = FreePort();
    using var srv = new ProbeServer(store, port, "test");
    True(srv.TryStart(), "starts");
    using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    var res = await http.GetAsync(TemplateHintsOverlay.ScriptPath);
    Eq(HttpStatusCode.OK, res.StatusCode); True((await res.Content.ReadAsStringAsync()).Contains("rs:tpl"));
    True(res.Headers.CacheControl?.NoStore == true, "never cached");
});
CheckS("xdebug: picks the newest stable build for each PHP, skips prereleases, and says no to PHP older than 7.4", () =>
{
    var html = "<a href=\"/files/php_xdebug-3.5.3-8.0-nts-vs16-x86_64.dll\">a</a>" +
               "<a href=\"/files/php_xdebug-3.5.1-8.0-nts-vs16-x86_64.dll\">b</a>" +
               "<a href=\"/files/php_xdebug-3.6.0alpha1-8.0-nts-vs16-x86_64.dll\">c</a>" +
               "<a href=\"/files/php_xdebug-3.5.3-8.0-ts-vs16-x86_64.dll\">ts</a>" +
               "<a href=\"/files/php_xdebug-3.1.6-7.4-vc15-nts-x86_64.dll\">d</a>" +
               "<a href=\"/files/php_xdebug-3.1.6-7.4-vc15-nts.dll\">32-bit</a>";
    var b80 = XdebugResolver.FromListing(html, "8.0")!;
    Eq("3.5.3", b80.Version); True(b80.FileName.EndsWith("8.0-nts-vs16-x86_64.dll") && !b80.FileName.Contains("-ts-"), b80.FileName);
    True(b80.Url.StartsWith("https://xdebug.org/files/"), b80.Url);
    var b74 = XdebugResolver.FromListing(html, "7.4")!;
    Eq("3.1.6", b74.Version); True(b74.FileName.Contains("vc15-nts-x86_64"), b74.FileName);
    True(XdebugResolver.FromListing(html, "8.4") == null, "no build for that PHP");
    True(XdebugResolver.Supports("7.4") && XdebugResolver.Supports("8.5") && !XdebugResolver.Supports("7.3") && !XdebugResolver.Supports("5.6"));
});
await Check("xdebug: downloads use their own connection and survive a listing page that sends more than it declares", async () =>
{
    // A tiny server that answers like xdebug.org: Content-Length smaller than the body, then keeps the connection open.
    var port = FreePort(); var l = new TcpListener(IPAddress.Loopback, port); l.Start();
    var conns = 0;
    var srv = Task.Run(async () =>
    {
        for (var i = 0; i < 2; i++)
        {
            using var c = await l.AcceptTcpClientAsync(); conns++;
            var st = c.GetStream(); var buf = new byte[4096]; await st.ReadAsync(buf);
            var body = "OKAY"; var extra = "56:&nbsp;deadbeef href='/files/x.tgz'>source</a></li>";
            await st.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}{extra}"));
        }
    });
    using var http = new HttpClient();
    var a = await XdebugResolver.FetchAsync(http, $"http://127.0.0.1:{port}/a");
    var b = await XdebugResolver.FetchAsync(http, $"http://127.0.0.1:{port}/b");
    Eq("OKAY", Encoding.ASCII.GetString(a)); Eq("OKAY", Encoding.ASCII.GetString(b));
    await srv; l.Stop(); Eq(2, conns);
});
CheckS("cachegrind: names, calls, self and inclusive time come out of a compressed Xdebug profile", () =>
{
    const string cg = "version: 1\ncreator: xdebug 3.5.3\ncmd: /var/www/index.php\npart: 1\n\npositions: line\nevents: Time_(10ns) Memory_(bytes)\n\n" +
        "fl=(1) /var/www/index.php\nfn=(1) {main}\n1 100 0\ncfl=(2) /var/www/lib.php\ncfn=(2) heavy\ncalls=2 0 0\n5 900000 0\n\n" +
        "fl=(2)\nfn=(2)\n10 600000 0\n\nfl=(1)\nfn=(3) strlen\n7 300 0\n";
    var sum = CachegrindParser.Parse(new StringReader(cg), "test");
    Eq("/var/www/index.php", sum.Command);
    var heavy = sum.Functions.Single(f => f.Name == "heavy");
    Eq(2L, heavy.Calls); True(Math.Abs(heavy.SelfMs - 6.0) < 0.01, $"self {heavy.SelfMs}"); True(heavy.File.EndsWith("lib.php"), heavy.File);
    Eq("heavy", sum.Functions[0].Name);                                // sorted by self time
    var main = sum.Functions.Single(f => f.Name == "{main}");
    True(main.InclusiveMs > heavy.SelfMs, $"main inclusive {main.InclusiveMs}");
    True(sum.Functions.Length == 3 && sum.TotalMs > 0);
});
CheckS("lighthouse: scores and the main timings come out of a report; the command line is fixed", () =>
{
    const string rep = "{\"lighthouseVersion\":\"12.0.0\",\"categories\":{\"performance\":{\"title\":\"Performance\",\"score\":0.93},\"seo\":{\"title\":\"SEO\",\"score\":0.5},\"accessibility\":{\"title\":\"Accessibility\",\"score\":null}}," +
        "\"audits\":{\"largest-contentful-paint\":{\"displayValue\":\"1.2 s\",\"score\":0.95},\"cumulative-layout-shift\":{\"displayValue\":\"0.4\",\"score\":0.1}}}";
    var r = LighthouseRunner.ParseReport(rep, "https://a.test/", "r.html");
    Eq("12.0.0", r.Version); Eq("https://a.test/", r.Url);
    Eq(93, r.Scores.Single(x => x.Id == "performance").Score); Eq(50, r.Scores.Single(x => x.Id == "seo").Score);
    True(!r.Scores.Any(x => x.Id == "accessibility"), "a null score is left out");
    Eq("good", r.Metrics.Single(m => m.Id == "largest-contentful-paint").Rating);
    Eq("poor", r.Metrics.Single(m => m.Id == "cumulative-layout-shift").Rating);
    var args = LighthouseRunner.Arguments("https://a.test/", "out/base");
    True(args.Contains("https://a.test/") && args.Any(a => a.Contains("headless")), string.Join(" ", args));
    Eq("C:\\b\\chrome.exe", LighthouseRunner.FindBrowser(f => f == "C:\\b\\chrome.exe", k => k == "CHROME_PATH" ? "C:\\b\\chrome.exe" : null));
});
CheckS("php.ini (profiling): prepend file and the Xdebug section appear only when asked", () =>
{
    var st = new Settings();
    var plain = ConfigWriter.PhpIni("8.3", @"C:\php\8.3", @"C:\tmp", st);
    True(!plain.Contains("auto_prepend_file") && !plain.Contains("xdebug"));
    var o = PhpIniOptions.Default("8.3") with { PrependFile = @"C:\etc\profiler\rs_collect.php", Xdebug = new XdebugIniOptions("s3cret", @"C:\data\xdebug") };
    var on = ConfigWriter.PhpIni("8.3", @"C:\php\8.3", @"C:\tmp", st, o);
    True(on.Contains("auto_prepend_file=\"C:/etc/profiler/rs_collect.php\"") || on.Contains("auto_prepend_file=\"C:\\etc\\profiler\\rs_collect.php\""), on);
    True(on.Contains("zend_extension=xdebug") && on.Contains("xdebug.mode=profile") && on.Contains("xdebug.start_with_request=trigger") && on.Contains("xdebug.trigger_value=\"s3cret\""));
    True(on.IndexOf("zend_extension=xdebug") < on.IndexOf("[xdebug]"));
});
CheckS("nginx and Apache: the /__rs/ proxy to the probe exists only for PHP sites with profiling and the probe on", () =>
{
    var st = new Settings { ProbePort = 7767 };
    var php = new SiteSpec("a.test", @"C:\sites\a", null, "8.3", false, "", "");
    var offN = ConfigWriter.Nginx(st, new[] { php }, @"C:\nginx", @"C:\etc\nginx", @"C:\etc\nginx\fastcgi_params", true);
    True(!offN.Contains("/__rs/"), "probe off");
    var onN = ConfigWriter.Nginx(st, new[] { php }, @"C:\nginx", @"C:\etc\nginx", @"C:\etc\nginx\fastcgi_params", true, browserProbe: true);
    Eq(1, System.Text.RegularExpressions.Regex.Matches(onN, @"location \^~ /__rs/").Count);
    True(onN.Contains("127.0.0.1:7767"));
    var onA = ConfigWriter.Apache(st, new[] { php }, @"C:\apache", @"C:\etc\apache", true, browserProbe: true);
    True(onA.Contains("ProxyPass \"/__rs/\"") && onA.Contains("7767"), "apache");
    True(!ConfigWriter.Apache(st, new[] { php }, @"C:\apache", @"C:\etc\apache", true, browserProbe: false).Contains("/__rs/"));
});

// ===================================================================== dashboard API
Console.WriteLine("Dashboard API (real HTTP server, fake backend)");
const string Tok = "test-token-123";
var fake = new FakeBackend { StepMs = 60 };
using var server = new DashboardServer(fake, Tok);
server.Start(FreePort());
using var http = new HttpClient { BaseAddress = new Uri(server.Url) };
HttpRequestMessage Req(HttpMethod m, string path, object? body = null, bool token = true)
{
    var r = new HttpRequestMessage(m, path);
    if (token) r.Headers.Add("X-Rhapsody-Server-Token", Tok);
    if (body != null) r.Content = JsonContent.Create(body);
    return r;
}
async Task<(HttpStatusCode, JsonElement)> Call(HttpRequestMessage r)
{
    using var res = await http.SendAsync(r);
    var txt = await res.Content.ReadAsStringAsync();
    return (res.StatusCode, txt.StartsWith('{') || txt.StartsWith('[') ? JsonDocument.Parse(txt).RootElement.Clone() : default);
}

await Check("page: served with a per-response CSP nonce that matches the inline tags", async () =>
{
    using var res = await http.GetAsync("/");
    var html = await res.Content.ReadAsStringAsync();
    var csp = res.Headers.GetValues("Content-Security-Policy").Single();
    var nonce = System.Text.RegularExpressions.Regex.Match(csp, "script-src 'nonce-([^']+)'").Groups[1].Value;
    True(nonce.Length > 10 && html.Contains($"<script nonce=\"{nonce}\">") && html.Contains($"<style nonce=\"{nonce}\">"));
    True(!html.Contains("__NONCE__") && csp.Contains("default-src 'none'") && csp.Contains("frame-ancestors 'none'"));
    using var res2 = await http.GetAsync("/");
    True(res2.Headers.GetValues("Content-Security-Policy").Single() != csp, "nonce changes per response");
    True(!html.Contains("style=\""), "no inline style attributes (CSP would block them)");
});
await Check("auth: missing/wrong token is 401, right token works", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Get, "/api/state", token: false))).Item1);
    var wrong = Req(HttpMethod.Get, "/api/state", token: false); wrong.Headers.Add("X-Rhapsody-Server-Token", "nope");
    Eq(HttpStatusCode.Unauthorized, (await Call(wrong)).Item1);
    var (code, body) = await Call(Req(HttpMethod.Get, "/api/state"));
    Eq(HttpStatusCode.OK, code); True(body.GetProperty("state").GetProperty("services").GetArrayLength() >= 4);
});
await Check("a site's database version can be changed over the API; a bad request is refused", async () =>
{
    var (code, _) = await Call(Req(HttpMethod.Put, "/api/sites/iwf/db", new { series = "10.6", copyData = false }));
    Eq(HttpStatusCode.OK, code);
    for (var i = 0; i < 50; i++) { var (_, st0) = await Call(Req(HttpMethod.Get, "/api/state")); if (!st0.GetProperty("op").GetProperty("running").GetBoolean()) break; await Task.Delay(40); }
    var (_, st) = await Call(Req(HttpMethod.Get, "/api/state"));
    var site = st.GetProperty("state").GetProperty("sites").EnumerateArray().First(x => x.GetProperty("name").GetString() == "iwf");
    Eq("10.6", site.GetProperty("db").GetString()); Eq(3307, site.GetProperty("dbPort").GetInt32());
    Eq("11.8", st.GetProperty("state").GetProperty("settings").GetProperty("defaultDb").GetString());
    var (noTok, _) = await Call(Req(HttpMethod.Put, "/api/sites/iwf/db", new { series = "" }, token: false));
    Eq(HttpStatusCode.Unauthorized, noTok);
});
CheckS("per-site web server: the front proxies a pinned site to the back server; the back is plain HTTP and learns HTTPS from the header", () =>
{
    var mixed = new List<SiteSpec>
    {
        new("shop.test", "C:\\Sites\\shop", null, "8.4", true, "C:\\c\\shop.pem", "C:\\c\\shop-key.pem"),
        new("blog.test", "C:\\Sites\\blog", null, "8.3", true, "C:\\c\\blog.pem", "C:\\c\\blog-key.pem", 8081),
    };
    var st = new Settings { WebBackPort = 8081 };
    var front = ConfigWriter.Nginx(st, mixed, "C:\\o\\nginx", "C:\\o\\etc\\nginx", "C:\\o\\etc\\nginx\\fastcgi_params");
    True(front.Contains("proxy_pass http://127.0.0.1:8081;") && front.Contains("proxy_set_header X-Forwarded-Proto $scheme;"), "check 1");
    True(front.Contains("upstream php_8_4") && !front.Contains("upstream php_8_3"), "the pinned site's PHP isn't wired into the front");
    True(front.Contains("listen 127.0.0.1:443 ssl;"), "check 2");

    var back = ConfigWriter.Nginx(st, mixed.Where(x => x.BackPort > 0).ToList(), "C:\\o\\nginx", "C:\\o\\etc\\nginx", "C:\\o\\etc\\nginx\\fastcgi_params", true, "C:\\o\\etc\\default-site", false, 8081);
    True(back.Contains("listen 127.0.0.1:8081;") && !back.Contains("ssl") && !back.Contains(":443") && !back.Contains("profile.tsv") && !back.Contains("default_server"), "check 3");
    True(back.Contains("$http_x_forwarded_proto $rs_https") && back.Contains("fastcgi_pass php_8_3;"), "check 4");
    True(ConfigWriter.FastCgiParamsBack.Contains("$rs_https if_not_empty") && !ConfigWriter.FastCgiParamsBack.Contains("$https if_not_empty"), "check 5");

    var afront = ConfigWriter.Apache(st, mixed, "C:\\o\\apache", "C:\\o\\etc\\apache", false, new[] { "rewrite" });
    True(afront.Contains("Listen 127.0.0.1:443") && afront.Contains("ProxyPass \"/\" \"http://127.0.0.1:8081/\""), "check 6");
    True(afront.Contains("RequestHeader set X-Forwarded-Proto \"https\"") && afront.Contains("RequestHeader set X-Forwarded-Proto \"http\""), "check 7");
    True(afront.Contains("mod_headers.so"), "headers module is loaded even though the module list left it out");
    var aback = ConfigWriter.Apache(st, mixed.Where(x => x.BackPort > 0).ToList(), "C:\\o\\apache", "C:\\o\\etc\\apache", true, new[] { "rewrite" }, "C:\\o\\etc\\default-site", false, 8081);
    True(aback.Contains("Listen 127.0.0.1:8081") && !aback.Contains(":443") && !aback.Contains("Listen 127.0.0.1:80\n") && !aback.Contains("CustomLog"), "check 8");
    True(aback.Contains("SetEnvIf X-Forwarded-Proto \"https\" HTTPS=on") && aback.Contains("mod_setenvif.so") && !aback.Contains("SSLEngine on"), "check 9");
    True(aback.Contains("fcgi://127.0.0.1:98"), "check 10");

    var plain = ConfigWriter.Apache(st, sites, "C:\\o\\apache", "C:\\o\\etc\\apache", false, new[] { "rewrite" });
    True(!plain.Contains("RequestHeader") && !plain.Contains("mod_headers.so"), "a single-server setup is unchanged");
});
await Check("pinning a site: validation, same-as-default means follow, the back server is the other one, ports and specs", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "websw")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    foreach (var (id, exe) in new[] { ("apache", "httpd.exe"), ("nginx", "nginx.exe") })   // stand-in installs, so the specs can be built
    {
        var d = Path.Combine(paths.Bin, id, "1.0", Path.GetDirectoryName(Catalog.Shapes[id].Exe) ?? ""); Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(paths.Bin, id, "1.0", Catalog.Shapes[id].Exe), "x");
    }
    var proj = Path.Combine(tmpRoot, "websw-proj"); Directory.CreateDirectory(proj);
    stack.Settings.Sites.Add(new Site { Name = "demo", Root = proj, Php = "8.5" });
    Eq("nginx", stack.WebServerId); Eq(null, stack.BackServerId); Eq("nginx", stack.ServerOf(stack.Settings.Sites[0]));
    try { stack.ValidateSite(new Site { Name = "demo", Root = proj, Php = "8.5", Server = "iis" }); throw new Exception("should throw"); } catch (ArgumentException) { }
    try { await stack.SetSiteServerAsync("demo", "caddy"); throw new Exception("should throw"); } catch (ArgumentException) { }
    try { await stack.SetSiteServerAsync("nope", "apache"); throw new Exception("should throw"); } catch (ArgumentException) { }

    stack.Settings.Sites[0].Server = "apache";
    Eq("apache", stack.ServerOf(stack.Settings.Sites[0])); Eq("apache", stack.BackServerId);
    True(stack.IsBackServer("apache") && !stack.IsBackServer("nginx"));
    Eq(stack.Settings.WebBackPort, stack.SpecFor("apache").ReadyPort); Eq(80, stack.SpecFor("nginx").ReadyPort);
    var spec = stack.BuildSiteSpecs().First(x => x.Domain == "demo.test");
    Eq(stack.Settings.WebBackPort, spec.BackPort);
    True(stack.BuildSiteSpecs().Where(x => x.Domain != "demo.test").All(x => x.BackPort == 0), "phpMyAdmin and mail stay on the front server");

    stack.Settings.WebServer = WebServerKind.Apache;                         // now Apache is the default: the pin is the front, nothing runs behind
    Eq(null, stack.BackServerId); Eq(0, stack.BuildSiteSpecs().First(x => x.Domain == "demo.test").BackPort);
    stack.Settings.Sites[0].Server = "nginx"; Eq("nginx", stack.BackServerId);
});
await Check("a manifest's web server is pinned on the site, and the file records the site's server and Apache modules", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "webman")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    var site = new Site { Name = "demo", Root = tmpRoot, Php = "8.5" };
    var notes = stack.ApplyManifestFields(ProjectManifest.Parse("{\"web\":{\"server\":\"Apache\",\"modules\":[\"rewrite\",\"expires\"]}}"), site);
    Eq("apache", site.Server);
    True(notes.Any(n => n.Contains("apache") && n.Contains("nginx")), string.Join(" | ", notes));
    True(ProjectManifest.Parse("{\"web\":{\"modules\":[\"../x\"]}}").Problems().Count == 1);
    stack.Settings.Sites.Add(site);
    var m = stack.BuildManifest(site);
    Eq("apache", m.Web!.Server);
    True(m.Web.Modules is { Count: > 0 } && m.Web.Modules.Contains("rewrite"));
    site.Server = ""; Eq("nginx", stack.BuildManifest(site).Web!.Server);
});
await Check("a site's web server can be changed over the API", async () =>
{
    var (code, _) = await Call(Req(HttpMethod.Put, "/api/sites/iwf/web", new { server = "apache" }));
    Eq(HttpStatusCode.OK, code);
    for (var i = 0; i < 50; i++) { var (_, st0) = await Call(Req(HttpMethod.Get, "/api/state")); if (!st0.GetProperty("op").GetProperty("running").GetBoolean()) break; await Task.Delay(40); }
    var (_, st) = await Call(Req(HttpMethod.Get, "/api/state"));
    var site = st.GetProperty("state").GetProperty("sites").EnumerateArray().First(x => x.GetProperty("name").GetString() == "iwf");
    Eq("apache", site.GetProperty("server").GetString()); Eq("apache", site.GetProperty("webServer").GetString());
    var (noTok, _) = await Call(Req(HttpMethod.Put, "/api/sites/iwf/web", new { server = "" }, token: false));
    Eq(HttpStatusCode.Unauthorized, noTok);
});
CheckS("worker commands: only php, quotes group words, no shell, sensible limits", () =>
{
    Eq("rhapsody|queue:work|--tries=3", string.Join("|", Stack.ParseWorkerCommand("php rhapsody queue:work --tries=3")));
    Eq("-r|echo 1;", string.Join("|", Stack.ParseWorkerCommand("PHP -r \"echo 1;\"")));
    foreach (var bad in new[] { "", "php", "node app.js", "cmd /c dir", "php a \"b", "php a\nb", "php " + new string('x', 600) })
    { try { Stack.ParseWorkerCommand(bad); throw new Exception("should refuse: " + bad); } catch (ArgumentException) { } }
    Stack.ValidateWorkers(new[] { new SiteWorker { Name = "Queue", Command = "php rhapsody queue:work", EverySeconds = 10 } });
    foreach (var bad in new[] { new SiteWorker { Name = "../x", Command = "php a" }, new SiteWorker { Name = "q", Command = "php a", EverySeconds = 2 }, new SiteWorker { Name = "q", Command = "php a", EverySeconds = 999999 } })
    { try { Stack.ValidateWorkers(new[] { bad }); throw new Exception("should refuse"); } catch (ArgumentException) { } }
    try { Stack.ValidateWorkers(new[] { new SiteWorker { Name = "q", Command = "php a" }, new SiteWorker { Name = "q", Command = "php b" } }); throw new Exception("dup"); } catch (ArgumentException) { }
    True(Stack.IsWorkerId(Stack.WorkerId("shop", "queue")) && !Stack.IsWorkerId("redis"));
});
await Check("workers: spec runs the site's PHP in its folder, repeating ones go through the loop script; saved, imported off, written back", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "wk")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler()), BundleSource.Locate(bundleDir)));
    var proj = Path.Combine(tmpRoot, "wk-proj"); Directory.CreateDirectory(proj);
    var site = new Site { Name = "shop", Root = proj, Php = "8.5" };
    stack.Settings.Sites.Add(site);

    var run = stack.WorkerSpec(site, new SiteWorker { Name = "echo", Command = "php artisan queue:listen", EverySeconds = 0 });
    Eq("worker-shop--echo", run.Id); Eq(proj, run.WorkDir); Eq("artisan|queue:listen", string.Join("|", run.Args)); True(run.Exe.EndsWith("php.exe"));
    var rep = stack.WorkerSpec(site, new SiteWorker { Name = "tick", Command = "php rhapsody schedule:run", EverySeconds = 30 });
    True(rep.Args[0].EndsWith("loop.php") && rep.Args[1] == "30" && rep.Args[2] == "rhapsody", string.Join("|", rep.Args));
    True(File.ReadAllText(rep.Args[0]).Contains("passthru"));

    await stack.SetSiteWorkersAsync("shop", new[] { new SiteWorker { Name = "queue", Command = "php rhapsody queue:work", EverySeconds = 10, Enabled = true } });
    Eq(1, stack.Settings.Sites[0].Workers.Count); True(stack.Settings.Sites[0].Workers[0].Enabled);
    try { await stack.SetSiteWorkersAsync("shop", new[] { new SiteWorker { Name = "x", Command = "node x.js" } }); throw new Exception("refuse"); } catch (ArgumentException) { }
    Eq(1, stack.Settings.Sites[0].Workers.Count);                              // a refused save changes nothing
    try { await stack.SetSiteWorkersAsync("nope", Array.Empty<SiteWorker>()); throw new Exception("refuse"); } catch (ArgumentException) { }

    var m = stack.BuildManifest(site);
    Eq("queue", m.Workers![0].Name); Eq(10, m.Workers[0].Every);
    var other = new Site { Name = "blog", Root = proj, Php = "8.5" };
    var notes = stack.ApplyManifestFields(ProjectManifest.Parse(m.ToJson()), other);
    Eq(1, other.Workers.Count); True(!other.Workers[0].Enabled, "a worker from a project file must start off");
    True(notes.Any(n => n.Contains("queue") && n.Contains("off")), string.Join(" | ", notes));
    other.Workers[0].Enabled = true;                                           // the person turned it on; applying the same file again keeps that
    stack.ApplyManifestFields(ProjectManifest.Parse(m.ToJson()), other);
    True(other.Workers[0].Enabled);
    True(ProjectManifest.Parse("{\"workers\":[{\"name\":\"a\",\"command\":\"bash -c x\"}]}").Problems().Count == 1);
    True(ProjectManifest.Parse("{\"services\":[\"redis\",\"postgres\"]}").Problems().Count == 1);
    True(ProjectManifest.Parse("{\"services\":[\"redis\"],\"workers\":[{\"name\":\"a\",\"command\":\"php x\",\"every\":60}]}").Problems().Count == 0);
});
await Check("a site's workers can be saved over the API", async () =>
{
    var (code, _) = await Call(Req(HttpMethod.Put, "/api/sites/iwf/workers", new { workers = new[] { new { name = "queue", command = "php rhapsody queue:work", everySeconds = 10, enabled = true } } }));
    Eq(HttpStatusCode.OK, code);
    for (var i = 0; i < 50; i++) { var (_, st0) = await Call(Req(HttpMethod.Get, "/api/state")); if (!st0.GetProperty("op").GetProperty("running").GetBoolean()) break; await Task.Delay(40); }
    var (_, st) = await Call(Req(HttpMethod.Get, "/api/state"));
    var site = st.GetProperty("state").GetProperty("sites").EnumerateArray().First(x => x.GetProperty("name").GetString() == "iwf");
    Eq("queue", site.GetProperty("workers")[0].GetProperty("name").GetString());
    var (noTok, _) = await Call(Req(HttpMethod.Put, "/api/sites/iwf/workers", new { workers = Array.Empty<object>() }, token: false));
    Eq(HttpStatusCode.Unauthorized, noTok);
});
await Check("DNS rebinding: a foreign Host header is never served, even with the token", async () =>
{
    // The OS listener may refuse it before our handler (400/404) or our own check may (403). Either is a refusal.
    var r = Req(HttpMethod.Get, "/api/state"); r.Headers.Host = $"evil.example:{server.Port}";
    var (code, body) = await Call(r);
    True((int)code >= 400 && !body.ValueKind.Equals(JsonValueKind.Object) || !body.TryGetProperty("state", out _), $"served a foreign host: {code}");
    True((int)code is 400 or 403 or 404, $"unexpected status {code}");
    var p = new HttpRequestMessage(HttpMethod.Get, "/"); p.Headers.Host = "evil.example";
    True((int)(await Call(p)).Item1 >= 400, "page served to a foreign host");
    var ok = Req(HttpMethod.Get, "/api/state"); ok.Headers.Host = $"localhost:{server.Port}";
    Eq(HttpStatusCode.OK, (await Call(ok)).Item1);   // the friendly name works too
});
await Check("cross-site requests: a foreign Origin is refused even with the token; same origin is fine", async () =>
{
    var bad = Req(HttpMethod.Post, "/api/services/start-all"); bad.Headers.Add("Origin", "https://evil.example");
    Eq(HttpStatusCode.Forbidden, (await Call(bad)).Item1);
    Eq(ServiceStateOf("nginx"), "stopped");
    var good = Req(HttpMethod.Get, "/api/state"); good.Headers.Add("Origin", $"http://127.0.0.1:{server.Port}");
    Eq(HttpStatusCode.OK, (await Call(good)).Item1);
});
string ServiceStateOf(string id)
{
    var s = fake.GetState().Services.First(x => x.Id == id).State; return s;
}
await Check("operations: start-all waits for completion and state reflects it", async () =>
{
    var (code, body) = await Call(Req(HttpMethod.Post, "/api/services/start-all"));
    Eq(HttpStatusCode.OK, code); True(body.GetProperty("ok").GetBoolean());
    Eq("running", ServiceStateOf("nginx")); Eq("running", ServiceStateOf("mariadb"));
    var (_, st) = await Call(Req(HttpMethod.Get, "/api/state"));
    True(st.GetProperty("op").GetProperty("running").GetBoolean() == false);
    await Call(Req(HttpMethod.Post, "/api/services/nginx/stop"));
    Eq("stopped", ServiceStateOf("nginx"));
});
await Check("a second operation while one runs gets 409", async () =>
{
    var slow = Call(Req(HttpMethod.Post, "/api/services/start-all"));
    await Task.Delay(80);
    var (code, body) = await Call(Req(HttpMethod.Post, "/api/services/redis/stop"));
    Eq(HttpStatusCode.Conflict, code); True(body.GetProperty("error").GetString()!.Contains("Busy"));
    Eq(HttpStatusCode.OK, (await slow).Item1);
});
await Check("backend errors come back as 400 with the message; bad JSON is 400", async () =>
{
    var (code, body) = await Call(Req(HttpMethod.Post, "/api/sites/scaffold", new { name = "fail", php = "8.5" }));
    Eq(HttpStatusCode.BadRequest, code); True(body.GetProperty("error").GetString()!.Contains("composer create-project failed"));
    var (c2, b2) = await Call(Req(HttpMethod.Post, "/api/sites", new { name = "Bad_Name", root = "C:\\x", php = "8.5" }));
    Eq(HttpStatusCode.BadRequest, c2); True(b2.GetProperty("error").GetString()!.Contains("lowercase"));
    var raw = Req(HttpMethod.Post, "/api/sites"); raw.Content = new StringContent("{nope", System.Text.Encoding.UTF8, "application/json");
    Eq(HttpStatusCode.BadRequest, (await Call(raw)).Item1);
});
await Check("sites and versions flows", async () =>
{
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/sites/scaffold", new { name = "new-app", php = "8.4" }))).Item1);
    var (_, st) = await Call(Req(HttpMethod.Get, "/api/state"));
    True(st.GetProperty("state").GetProperty("sites").EnumerateArray().Any(s => s.GetProperty("domain").GetString() == "new-app.test"));
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Put, "/api/sites/new-app/php", new { php = "8.3" }))).Item1);
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Delete, "/api/sites/new-app"))).Item1);
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/versions/install", new { id = "php", series = "8.4" }))).Item1);
    var (_, v) = await Call(Req(HttpMethod.Get, "/api/versions"));
    var php = v.EnumerateArray().First(c => c.GetProperty("id").GetString() == "php");
    var v84 = php.GetProperty("versions").EnumerateArray().First(x => x.GetProperty("series").GetString() == "8.4");
    True(v84.GetProperty("installed").GetBoolean() && v84.GetProperty("removable").GetBoolean());
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/versions/activate", new { id = "php", series = "8.4" }))).Item1);
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/versions/activate", new { id = "php", series = "8.5" }))).Item1);
});
await Check("logs: valid ids work, traversal attempts do not", async () =>
{
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Get, "/api/logs/mariadb?lines=50"))).Item1);
    Eq(HttpStatusCode.NotFound, (await Call(Req(HttpMethod.Get, "/api/logs/..%2F..%2Fetc%2Fpasswd"))).Item1);
    Eq(HttpStatusCode.NotFound, (await Call(Req(HttpMethod.Get, "/api/nope"))).Item1);
});
await Check("event stream: needs the token; streams op + changed events live", async () =>
{
    using var denied = await http.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead);
    Eq(HttpStatusCode.Unauthorized, denied.StatusCode);

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var res = await http.GetAsync($"/api/events?t={Tok}", HttpCompletionOption.ResponseHeadersRead, cts.Token);
    Eq("text/event-stream", res.Content.Headers.ContentType!.MediaType);
    using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));
    var seen = new List<string>();
    var pump = Task.Run(async () => { while (await reader.ReadLineAsync(cts.Token) is { } line) lock (seen) seen.Add(line); });
    await Task.Delay(150);
    await Call(Req(HttpMethod.Post, "/api/services/redis/start"));
    await Task.Delay(200);
    cts.Cancel(); try { await pump; } catch (OperationCanceledException) { }
    string all; lock (seen) all = string.Join("\n", seen);
    True(all.Contains(": connected") && all.Contains("event: op") && all.Contains("event: changed"), all);
    True(all.Contains("Starting redis"), "progress message streamed");
});

await Check("profile API: token required; enable/disable run as operations; data and clear work", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Get, "/api/profile", token: false))).Item1);
    var (code, off) = await Call(Req(HttpMethod.Get, "/api/profile"));
    Eq(HttpStatusCode.OK, code); True(!off.GetProperty("enabled").GetBoolean());

    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/profile/enable"))).Item1);
    fake.Store.Add(new RequestRecord { StartedAt = DateTimeOffset.UtcNow, DurationMs = 80, Method = "GET", Host = "iwf.test", Uri = "/rankings", Status = 200 });
    fake.Store.Add(new QueryRecord { StartedAt = DateTimeOffset.UtcNow, Sql = "SELECT * FROM wrestlers", TotalMs = 7, FirstByteMs = 6 });
    var (_, on) = await Call(Req(HttpMethod.Get, "/api/profile"));
    True(on.GetProperty("enabled").GetBoolean());
    Eq("/rankings", on.GetProperty("requests")[0].GetProperty("request").GetProperty("uri").GetString());
    Eq("SELECT * FROM wrestlers", on.GetProperty("queries")[0].GetProperty("sql").GetString());

    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/profile/clear"))).Item1);
    Eq(0, (await Call(Req(HttpMethod.Get, "/api/profile"))).Item2.GetProperty("requests").GetArrayLength());
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/profile/disable"))).Item1);
    True(!(await Call(Req(HttpMethod.Get, "/api/profile"))).Item2.GetProperty("enabled").GetBoolean());
});
await Check("profile API: results come in pages and one request can be deleted", async () =>
{
    fake.Store.Clear();
    for (var i = 0; i < 35; i++)
        fake.Store.Add(new RequestRecord { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-i), DurationMs = 10, Method = "GET", Host = "iwf.test", Uri = "/p" + i, Status = 200 });
    var (_, p1) = await Call(Req(HttpMethod.Get, "/api/profile?page=1&pageSize=30"));
    Eq(30, p1.GetProperty("requests").GetArrayLength()); Eq(2, p1.GetProperty("pageCount").GetInt32()); Eq(35, p1.GetProperty("storedRequests").GetInt32());
    var (_, p2) = await Call(Req(HttpMethod.Get, "/api/profile?page=2&pageSize=30"));
    Eq(5, p2.GetProperty("requests").GetArrayLength());
    var id = p2.GetProperty("requests")[0].GetProperty("request").GetProperty("id").GetInt64();
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Delete, "/api/profile/requests/" + id))).Item1);
    Eq(HttpStatusCode.NotFound, (await Call(Req(HttpMethod.Delete, "/api/profile/requests/" + id))).Item1);
    Eq(34, (await Call(Req(HttpMethod.Get, "/api/profile"))).Item2.GetProperty("storedRequests").GetInt32());
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Delete, "/api/profile/requests/1", token: false))).Item1);
    fake.Store.Clear();
});
await Check("profile API: a foreign Origin can't read recorded SQL or toggle profiling", async () =>
{
    var r = Req(HttpMethod.Get, "/api/profile"); r.Headers.Add("Origin", "https://evil.example");
    Eq(HttpStatusCode.Forbidden, (await Call(r)).Item1);
    var w = Req(HttpMethod.Post, "/api/profile/enable"); w.Headers.Add("Origin", "https://evil.example");
    Eq(HttpStatusCode.Forbidden, (await Call(w)).Item1);
    True(!fake.Profiling);
});
await Check("profile API: new activity is pushed over the event stream, throttled", async () =>
{
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var res = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/api/events?t={Tok}"), HttpCompletionOption.ResponseHeadersRead, cts.Token);
    using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));
    var seen = new List<string>();
    var pump = Task.Run(async () => { while (await reader.ReadLineAsync(cts.Token) is { } line) lock (seen) seen.Add(line); });
    await Task.Delay(150);
    for (var i = 0; i < 50; i++) fake.Store.Add(new QueryRecord { StartedAt = DateTimeOffset.UtcNow, Sql = "SELECT " + i });
    fake.RaiseProfileChanged();
    await Task.Delay(500);
    cts.Cancel(); try { await pump; } catch (OperationCanceledException) { }
    string all; lock (seen) all = string.Join("\n", seen);
    var n = System.Text.RegularExpressions.Regex.Matches(all, "event: profile").Count;
    True(n >= 1 && n <= 3, $"expected a handful of profile events, got {n}");
});


Console.WriteLine("Dashboard: folder picker, modules, branding");
await Check("pick-folder: needs the token; returns the chosen path; cancel gives null; one window at a time", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/pick-folder", new { initial = "C:\\x" }, token: false))).Item1);
    fake.NextPick = @"C:\Users\andrew\Sites\My Blog";
    var (code, body) = await Call(Req(HttpMethod.Post, "/api/pick-folder", new { initial = @"C:\Users\andrew" }));
    Eq(HttpStatusCode.OK, code); Eq(@"C:\Users\andrew\Sites\My Blog", body.GetProperty("path").GetString()); Eq(@"C:\Users\andrew", fake.PickedFrom);
    fake.NextPick = null;
    var (_, none) = await Call(Req(HttpMethod.Post, "/api/pick-folder", new { }));
    Eq(JsonValueKind.Null, none.GetProperty("path").ValueKind);
    fake.PickDelayMs = 300; fake.NextPick = "C:\\a";
    var first = Call(Req(HttpMethod.Post, "/api/pick-folder", new { }));
    await Task.Delay(100);
    Eq(HttpStatusCode.Conflict, (await Call(Req(HttpMethod.Post, "/api/pick-folder", new { }))).Item1);
    Eq(HttpStatusCode.OK, (await first).Item1);
    fake.PickDelayMs = 0;
    var cross = Req(HttpMethod.Post, "/api/pick-folder", new { }); cross.Headers.Add("Origin", "https://evil.example");
    Eq(HttpStatusCode.Forbidden, (await Call(cross)).Item1);
    fake.CanPickFolder = false;
    Eq(HttpStatusCode.NotImplemented, (await Call(Req(HttpMethod.Post, "/api/pick-folder", new { }))).Item1);
    var (_, st) = await Call(Req(HttpMethod.Get, "/api/state"));
    True(!st.GetProperty("state").GetProperty("canPickFolder").GetBoolean(), "UI hides Browse when the host can't show a window");
    fake.CanPickFolder = true;
    var (_, st2) = await Call(Req(HttpMethod.Get, "/api/state"));
    True(st2.GetProperty("state").GetProperty("canPickFolder").GetBoolean());
});
await Check("modules API: list PHP extensions per version, toggle them, errors come back as 400", async () =>
{
    var (code, body) = await Call(Req(HttpMethod.Get, "/api/modules/php"));
    Eq(HttpStatusCode.OK, code); Eq("8.5", body.GetProperty("branch").GetString());
    var branches = body.GetProperty("branches").EnumerateArray().Select(x => x.GetString()).ToArray();
    True(new[] { "8.5", "8.3", "8.1" }.All(branches.Contains), "installed branches: " + string.Join(",", branches));
    var openssl = body.GetProperty("extensions").EnumerateArray().First(e => e.GetProperty("name").GetString() == "openssl");
    True(openssl.GetProperty("locked").GetBoolean() && openssl.GetProperty("enabled").GetBoolean(), "openssl locked+on: " + openssl);
    var (_, other) = await Call(Req(HttpMethod.Get, "/api/modules/php?branch=8.3")); Eq("8.3", other.GetProperty("branch").GetString());
    var (_, fallback) = await Call(Req(HttpMethod.Get, "/api/modules/php?branch=5.6")); Eq("8.5", fallback.GetProperty("branch").GetString());

    var (c2, _) = await Call(Req(HttpMethod.Put, "/api/modules/php/8.5", new { enabled = new[] { "gd", "intl" } }));
    Eq(HttpStatusCode.OK, c2);
    var (_, after) = await Call(Req(HttpMethod.Get, "/api/modules/php?branch=8.5"));
    string[] on = after.GetProperty("extensions").EnumerateArray().Where(e => e.GetProperty("enabled").GetBoolean()).Select(e => e.GetProperty("name").GetString()!).ToArray();
    True(on.Contains("gd") && on.Contains("intl") && on.Contains("openssl") && !on.Contains("zip"), string.Join(",", on));
    var (c3, b3) = await Call(Req(HttpMethod.Put, "/api/modules/php/8.5", new { enabled = new[] { "nope" } }));
    Eq(HttpStatusCode.BadRequest, c3); True(b3.GetProperty("error").GetString()!.Contains("no extension named nope"));
    Eq(HttpStatusCode.NotFound, (await Call(Req(HttpMethod.Put, "/api/modules/php/not-a-version", new { enabled = new string[0] }))).Item1);
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Put, "/api/modules/php/8.5", new { enabled = new string[0] }, token: false))).Item1);

    var (_, ap) = await Call(Req(HttpMethod.Get, "/api/modules/apache"));
    True(ap.GetProperty("installed").GetBoolean() && !ap.GetProperty("serving").GetBoolean());
    var (c4, _) = await Call(Req(HttpMethod.Put, "/api/modules/apache", new { enabled = new[] { "deflate", "cache_disk" } }));
    Eq(HttpStatusCode.OK, c4);
    var (_, ap2) = await Call(Req(HttpMethod.Get, "/api/modules/apache"));
    var mods = ap2.GetProperty("modules").EnumerateArray().ToDictionary(m => m.GetProperty("name").GetString()!, m => m.GetProperty("enabled").GetBoolean());
    True(mods["deflate"] && mods["cache"] && !mods["rewrite"] && mods["ssl"], "bases come along; required stay on");
});
await Check("sites API: blank public folder stays blank (root), a typed folder is kept", async () =>
{
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/sites", new { name = "rootsite", root = @"C:\p", publicDir = "", php = "8.5" }))).Item1);
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/sites", new { name = "pubsite", root = @"C:\q", publicDir = "public", php = "8.5" }))).Item1);
    var sites = fake.GetState().Sites;
    Eq("", sites.First(x => x.Name == "rootsite").PublicDir); Eq("public", sites.First(x => x.Name == "pubsite").PublicDir);
    Eq("", sites.First(x => x.Name == "rhapsody").PublicDir);
});
await Check("branding: logo and icon are served (image/png, no token needed); nothing else under /assets", async () =>
{
    foreach (var f in new[] { "logo.png", "logo-light.png", "icon.png" })
    {
        using var r = await http.GetAsync("/assets/" + f);
        Eq(HttpStatusCode.OK, r.StatusCode); Eq("image/png", r.Content.Headers.ContentType!.MediaType);
        var bytes = await r.Content.ReadAsByteArrayAsync();
        True(bytes.Length > 1000 && bytes[1] == (byte)'P' && bytes[2] == (byte)'N' && bytes[3] == (byte)'G', "a real PNG");
    }
    foreach (var bad in new[] { "/assets/nope.png", "/assets/", "/assets/logo.png/x", "/assets/..%2fWeb%2findex.html" })
        True((int)(await http.GetAsync(bad)).StatusCode is 400 or 404 or 200 && !(await (await http.GetAsync(bad)).Content.ReadAsStringAsync()).Contains("<html"), "only the allow-list: " + bad);
    var html = await (await http.GetAsync("/")).Content.ReadAsStringAsync();
    True(html.Contains("/assets/logo.png") && html.Contains("rel=\"icon\"") && html.Contains("href=\"#/modules\"") && html.Contains("id=\"btnBrowse\""));
});

Console.WriteLine("Web server, Apache builds, scaffold database, phpMyAdmin");
CheckS("apache zip names: version is read from Apache Lounge file names, anything else is refused", () =>
{
    Eq("2.4.66", ApacheResolver.VersionFromArchiveName("httpd-2.4.66-251206-win64-VS17.zip")!);
    Eq("2.4.66", ApacheResolver.VersionFromArchiveName("httpd-2.4.66-260107-Win64-VS18.zip")!);
    Eq("2.4.38", ApacheResolver.VersionFromArchiveName("httpd-2.4.38-win64-VC15.zip")!);
    Eq("2.4.58", ApacheResolver.VersionFromArchiveName(@"C:\Users\me\Downloads\httpd-2.4.58-win64-VS17.zip")!);
    True(ApacheResolver.VersionFromArchiveName("apache.zip") == null);
    True(ApacheResolver.VersionFromArchiveName("httpd-2.4.66-251206-win64-VS17.exe") == null);
    True(ApacheResolver.VersionFromArchiveName("") == null);
});
await Check("importing an Apache zip installs it, replaces the old build, and refuses wrong files", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "import")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler())));
    var zipA = MakeZip(("Apache24/bin/httpd.exe", "x"), ("Apache24/conf/mime.types", "x"), ("ReadMe.txt", "x"));
    await stack.ImportApacheAsync("httpd-2.4.58-231001-win64-VS17.zip", new MemoryStream(zipA));
    Eq("2.4", stack.EffectiveActive("apache")); Eq("2.4.58", stack.Settings.Versions["apache-2.4"]);
    True(File.Exists(Path.Combine(paths.Bin, "apache", "2.4", "bin", "httpd.exe")), "Apache24 wrapper folder removed");
    // a newer build of the same series replaces it
    await stack.ImportApacheAsync("httpd-2.4.66-251206-win64-VS17.zip", new MemoryStream(zipA));
    Eq("2.4.66", stack.Settings.Versions["apache-2.4"]);
    Eq(1, stack.InstalledSeries("apache").Count);
    // wrong things are refused and change nothing
    foreach (var (name, bytes, why) in new (string, byte[], string)[]
    {
        ("httpd-2.4.99-251206-win64-VS17.zip", MakeZip(("readme.txt", "x")), "isn't Apache"),
        ("httpd-2.4.99-251206-win64-VS17.zip", new byte[] { 1, 2, 3, 4 }, "isn't a zip"),
        ("httpd-2.4.99-251206-win32-VS17.zip", zipA, "32-bit"),
        ("notes.zip", zipA, "name"),
    })
    {
        try { await stack.ImportApacheAsync(name, new MemoryStream(bytes)); throw new Exception("accepted: " + why); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException) { }
    }
    Eq("2.4.66", stack.Settings.Versions["apache-2.4"]);
    True(!Directory.GetFiles(paths.Downloads, "*.part").Any(), "no half-written files left");
    True(!File.Exists(Path.Combine(paths.Downloads, "apache-2.4.99.zip")));
    // only apache can be imported / updated in place
    try { await stack.UpdateVersionAsync("php", "8.4"); throw new Exception("php updated"); } catch (ArgumentException) { }
});
await Check("updating Apache: downloads the newer build of the installed series and swaps it in", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "update")); paths.EnsureCreated();
    var page = "<a href=\"/download/VS17/binaries/httpd-2.4.66-251206-win64-VS17.zip\">z</a>";
    var map = new Dictionary<string, byte[]>
    {
        ["https://www.apachelounge.com/download/"] = System.Text.Encoding.UTF8.GetBytes(page),
        ["https://www.apachelounge.com/download/VS17/binaries/httpd-2.4.66-251206-win64-VS17.zip"] = MakeZip(("Apache24/bin/httpd.exe", "new")),
    };
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new MapHandler(map))));
    await stack.ImportApacheAsync("httpd-2.4.58-231001-win64-VS17.zip", new MemoryStream(MakeZip(("Apache24/bin/httpd.exe", "old"))));
    Eq("old", File.ReadAllText(Path.Combine(paths.Bin, "apache", "2.4", "bin", "httpd.exe")));
    await stack.UpdateVersionAsync("apache", "2.4");
    Eq("2.4.66", stack.Settings.Versions["apache-2.4"]); Eq("new", File.ReadAllText(Path.Combine(paths.Bin, "apache", "2.4", "bin", "httpd.exe")));
    var msgs = new List<string>();
    await stack.UpdateVersionAsync("apache", "2.4", new Progress<string>(m => msgs.Add(m)));   // already newest: nothing to do
    Eq("2.4.66", stack.Settings.Versions["apache-2.4"]);
});
CheckS("scaffold database: defaults, validation, and SQL that is safe to re-run", () =>
{
    var d = RhapsodyScaffold.ResolveDb(new ScaffoldRequest("my-app", "8.4"));
    Eq("my_app", d.Db); Eq("root", d.User); Eq("", d.Pass);
    var c = RhapsodyScaffold.ResolveDb(new ScaffoldRequest("my-app", "8.4", DbName: "shop", DbUser: "shop_user", DbPass: "p'a\\ss"));
    Eq("shop", c.Db); Eq("shop_user", c.User);
    foreach (var bad in new[] { new ScaffoldRequest("a", "8.4", DbName: "x;drop"), new ScaffoldRequest("a", "8.4", DbUser: "u'x"),
        new ScaffoldRequest("a", "8.4", DbUser: "root", DbPass: "secret"), new ScaffoldRequest("a", "8.4", DbUser: "u", DbPass: "a\nb") })
    { try { RhapsodyScaffold.ResolveDb(bad); throw new Exception("accepted"); } catch (ArgumentException) { } }

    var root = RhapsodyScaffold.DatabaseSql("my_app", "root", "");
    True(root.Contains("CREATE DATABASE IF NOT EXISTS `my_app`") && !root.Contains("CREATE USER"), root);
    var user = RhapsodyScaffold.DatabaseSql("shop", "shop_user", "p'a\\ss");
    True(user.Contains("CREATE USER IF NOT EXISTS 'shop_user'@'127.0.0.1'") && user.Contains("'shop_user'@'localhost'"), user);
    True(user.Contains("'p''a\\\\ss'"), "quote doubled, backslash doubled: " + user);
    True(user.Contains("GRANT ALL PRIVILEGES ON `shop`.*") && user.EndsWith("FLUSH PRIVILEGES;"));
    var vals = RhapsodyScaffold.EnvValues(new Settings(), "my-app", "my-app.test", "shop", "shop_user", "pw", "KEY");
    Eq("shop", vals["DB_NAME"]); Eq("shop_user", vals["DB_USER"]); Eq("pw", vals["DB_PASS"]); Eq("KEY", vals["APP_KEY"]);
    Eq("root", RhapsodyScaffold.EnvValues(new Settings(), "x", "x.test")["DB_USER"]);   // old call shape still gives the old defaults
});
CheckS("scaffold: database exists and credentials reach composer's install scripts before composer runs", () =>
{
    var src = File.ReadAllText(FindUp("src/RhapsodyServer.Core/RhapsodyScaffold.cs"));
    var iDb = src.IndexOf("DatabaseSql(db, dbUser, dbPass)"); var iComposer = src.IndexOf("\"create-project\"");
    True(iDb > 0 && iComposer > iDb, "database is created before composer create-project");
    True(src.IndexOf("StartServiceAsync(\"mariadb\"") is var iStart && iStart > 0 && iStart < iDb, "MariaDB is started before that");
    True(src.Contains("parent, env,"), "composer gets the DB_* values as its environment");
});
CheckS("scaffold: composer scripts run only after .env holds the real credentials, in Composer's order, and only the ones defined", () =>
{
    var order = RhapsodyScaffold.ScriptsToRun("{\"scripts\":{\"post-create-project-cmd\":[\"@php rhapsody migrate\"],\"post-root-package-install\":\"x\",\"post-install-cmd\":\"y\",\"test\":\"z\"}}");
    Eq("post-root-package-install,post-install-cmd,post-create-project-cmd", string.Join(",", order));
    Eq(0, RhapsodyScaffold.ScriptsToRun("{\"name\":\"a/b\"}").Count);
    Eq(0, RhapsodyScaffold.ScriptsToRun("not json").Count);
    var src = File.ReadAllText(FindUp("src/RhapsodyServer.Core/RhapsodyScaffold.cs"));
    var iNoScripts = src.IndexOf("\"--no-scripts\""); var iEnv = src.IndexOf("WriteEnv();   // before"); var iRun = src.IndexOf("\"run-script\"");
    True(iNoScripts > 0 && iEnv > iNoScripts && iRun > iEnv, "download with scripts off, write .env, then run the scripts");
});
CheckS("phpMyAdmin: bundled version is 5.2.3 and its folder gets a .user.ini that hides deprecation notices only there", () =>
{
    Eq("5.2.3", Catalog.PhpMyAdmin.Version); True(Catalog.PhpMyAdmin.Url.Contains("/5.2.3/phpMyAdmin-5.2.3-"));
    True(ConfigWriter.PhpMyAdminUserIni.Contains("display_errors=Off") && ConfigWriter.PhpMyAdminUserIni.Contains("error_reporting=8191"));
    Eq(8191, 32767 & ~8192 & ~16384);   // E_ALL & ~E_DEPRECATED & ~E_USER_DEPRECATED
    True(ConfigWriter.PhpIni("8.5", @"C:\php", @"C:\t", new Settings()).Contains("display_errors=On"), "other sites keep full errors");
});
await Check("dashboard API: web server switch, update, import and scaffold database fields", async () =>
{
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/webserver", new { kind = "Apache" }))).Item1);
    var (_, st) = await Call(Req(HttpMethod.Get, "/api/state"));
    Eq("Apache", st.GetProperty("state").GetProperty("settings").GetProperty("webServer").GetString());
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/webserver", new { kind = "Nginx" }))).Item1);

    var (_, v) = await Call(Req(HttpMethod.Get, "/api/versions"));
    var ap = v.EnumerateArray().First(c => c.GetProperty("id").GetString() == "apache").GetProperty("versions")[0];
    Eq("2.4.66", ap.GetProperty("updateTo").GetString());
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/versions/update", new { id = "apache", series = "2.4" }))).Item1);
    Eq(HttpStatusCode.BadRequest, (await Call(Req(HttpMethod.Post, "/api/versions/update", new { id = "php", series = "8.4" }))).Item1);

    var zip = MakeZip(("Apache24/bin/httpd.exe", "x"));
    var up = Req(HttpMethod.Post, "/api/versions/import-apache?name=httpd-2.4.66-251206-win64-VS17.zip");
    up.Content = new ByteArrayContent(zip); up.Content.Headers.ContentType = new("application/zip");
    Eq(HttpStatusCode.OK, (await Call(up)).Item1);
    Eq("httpd-2.4.66-251206-win64-VS17.zip", fake.LastImportName); Eq((long)zip.Length, fake.LastImportBytes);
    var bad = Req(HttpMethod.Post, "/api/versions/import-apache?name=whatever.zip"); bad.Content = new ByteArrayContent(zip);
    Eq(HttpStatusCode.BadRequest, (await Call(bad)).Item1);
    var anon = new HttpRequestMessage(HttpMethod.Post, "/api/versions/import-apache?name=httpd-2.4.66-251206-win64-VS17.zip") { Content = new ByteArrayContent(zip) };
    Eq(HttpStatusCode.Unauthorized, (await Call(anon)).Item1);

    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/sites/scaffold", new { name = "db-app", php = "8.4", dbName = "shop", dbUser = "shop_user", dbPass = "pw" }))).Item1);
    Eq("shop", fake.LastScaffold!.DbName); Eq("shop_user", fake.LastScaffold!.DbUser); Eq("pw", fake.LastScaffold!.DbPass);
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/sites/scaffold", new { name = "db-app2", php = "8.4" }))).Item1);
    True(fake.LastScaffold!.DbName == null && fake.LastScaffold!.DbUser == null);
});
await Check("dashboard page: web server switch, activity window, sidebar tools, Apache help and version button states", async () =>
{
    var html = await (await http.GetAsync("/")).Content.ReadAsStringAsync();
    foreach (var must in new[] { "id=\"dlgActivity\"", "id=\"lnkPma\"", "id=\"lnkMail\"", "aria-label': 'Web server'", "https://www.apachelounge.com/download/",
        "is-default", "is-active", "/api/versions/import-apache", "name=\"dbPass\"" })
        True(html.Contains(must), "missing: " + must);
    foreach (var must in new[] { "data-route=\"ai\"", "id=\"dlgAi\"", "id=\"actExplain\"", "Explain this log", "/api/ai/explain", "/api/ai/test", "Backup provider" })
        True(html.Contains(must), "missing: " + must);
    True(!html.Contains("innerHTML"), "model output is rendered from DOM nodes, never as markup");
    foreach (var must in new[] { "data-route=\"help\"", "Where your code is stored", "id=\"whereRh\"", "/api/open", "&go=", "Open folder" })
        True(html.Contains(must), "missing: " + must);
    foreach (var must in new[] { "data-route=\"logs\"", "/api/log-sources", ">Stack<", ">Debug<", "id=\"i-file\"", "log-row" })
        True(html.Contains(must), "missing: " + must);
    True(!html.Contains("dlgLog"), "logs are a page now, not a pop-up");
    True(!html.Contains(" style=\""), "the page's policy forbids inline styles");
    True(!html.Contains("id=\"activity\""), "the bottom status bar is gone");
    True(!html.Contains("Open phpMyAdmin"), "the links moved to the sidebar");
});


// ===================================================================== AI helper (core pieces)
Console.WriteLine("AI helper");
const string TestKey = "gsk_TESTKEY1234567890abcdefABCDEF";
(AiService Svc, AiSettings Cfg, StubAiHandler Net, AiKeyStore Keys) NewAi()
{
    var dir = Path.Combine(tmpRoot, "ai-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(dir);
    var cfg = new AiSettings(); var net = new StubAiHandler();
    var keys = new AiKeyStore(Path.Combine(dir, "ai-keys.json"), new XorProtector());
    return (new AiService(cfg, () => { }, keys, null, new AiClient(new HttpClient(net))), cfg, net, keys);
}
HttpResponseMessage Resp(HttpStatusCode c, string body) => new(c) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
async Task<AiException> Fails(Func<Task> f)
{
    try { await f(); } catch (AiException ex) { return ex; }
    throw new Exception("expected the call to fail");
}
AiEndpointInput In(string provider, string? key = null, string? url = null, string? model = null, bool clear = false) => new(provider, url, model, key, clear);

CheckS("provider presets: the built-in list loads; a file in the data folder replaces it; a broken file is ignored", () =>
{
    var builtIn = AiProviders.Load();
    foreach (var id in new[] { "groq", "gemini", "openrouter", "mistral", "ollama", "custom" }) True(AiProviders.Find(builtIn, id) != null, id);
    True(!AiProviders.Find(builtIn, "ollama")!.NeedsKey && AiProviders.Find(builtIn, "groq")!.NeedsKey);
    True(builtIn.All(p => p.Id == "custom" || AiUrl.Validate(p.BaseUrl).Length > 0), "every preset URL passes validation");
    var f = Path.Combine(tmpRoot, "ai-providers.json");
    File.WriteAllText(f, """{"providers":[{"id":"mine","name":"Mine","baseUrl":"https://llm.example/v1","model":"m1","needsKey":true}]}""");
    Eq(1, AiProviders.Load(f).Count); Eq("mine", AiProviders.Load(f)[0].Id);
    File.WriteAllText(f, "{ not json");
    Eq(builtIn.Count, AiProviders.Load(f).Count);
});

CheckS("settings from before the AI helper existed still load, with AI off", () =>
{
    var f = Path.Combine(tmpRoot, "old-settings.json");
    File.WriteAllText(f, """{"tld":"test","webServer":"Nginx"}""");
    var st = SettingsStore.Load(f);
    True(st.Ai != null && !st.Ai.Enabled && st.Ai.Fallback == null);
});

CheckS("urls: https required except for this computer; comparison ignores case and a trailing slash", () =>
{
    Eq("https://api.groq.com/openai/v1", AiUrl.Validate(" https://API.groq.com/openai/v1/ "));
    Eq("http://127.0.0.1:11434/v1", AiUrl.Validate("http://127.0.0.1:11434/v1"));
    AiUrl.Validate("http://localhost:1234/v1");
    foreach (var bad in new[] { "", "api.groq.com", "http://api.example.com/v1", "ftp://x/y", "https://user:pw@x.com/v1", "https://x.com/v1?key=abc" })
    {
        var threw = false; try { AiUrl.Validate(bad); } catch (ArgumentException) { threw = true; }
        True(threw, "accepted: " + bad);
    }
    True(AiUrl.Same("https://A.com/v1/", "https://a.com/v1"));
    True(!AiUrl.Same("https://a.com/v1", "https://b.com/v1"));
});

CheckS("redactor: labelled secrets, headers, URLs, key formats, passwords on a command line, e-mail and user names", () =>
{
    var r = new AiRedactor(new[] { "pma-secret-value", "tiny" }, "andrew");
    var input = string.Join("\n",
        "DB_PASS=hunter2", "MAIL_PASSWORD=\"p@ss word\"", "REDIS_PASSWORD='abc123'", "APP_KEY=" + new string('f', 128), "APP_ENV=local",
        "{\"password\": \"s3cret\", \"user\": \"root\"}", "Authorization: Bearer abc.def.ghi", "Cookie: sid=zzz; theme=dark",
        "mysql://root:topsecret@127.0.0.1:3306/app", "key sk-or-v1-0123456789abcdef0123456789abcdef used", "gsk_abcdefghijklmnopqrstuvwxyz1234",
        "AIzaSyA-1234567890abcdefghijklmnopqrstuv", "mysql.exe -u root -pSuperSecret -h 127.0.0.1", "tool --password=abc123 --verbose",
        "contact me@example.com", @"C:\Users\Andrew Smith\Sites\blog", "andrew ran it", "token pma-secret-value here", "base64:AbCdEfGhIjKlMnOpQrStUv==");
    var o = r.Apply(input);
    foreach (var leak in new[] { "hunter2", "p@ss word", "abc123", new string('f', 128), "s3cret", "abc.def.ghi", "sid=zzz", "topsecret", "0123456789abcdef0123456789abcdef",
                 "gsk_abcdefghijkl", "AIzaSyA-123", "SuperSecret", "me@example.com", "Andrew", "pma-secret-value", "AbCdEfGhIjKl" })
        True(!o.Contains(leak), "leaked: " + leak);
    True(o.Contains("APP_ENV=local") && o.Contains("127.0.0.1:3306/app") && o.Contains("-h 127.0.0.1") && o.Contains("--verbose"), "ordinary text survives");
    True(o.Contains("DB_PASS=[REDACTED]") && o.Contains("<user>"), "label kept, value gone");
    Eq(o, r.Apply(o));   // applying it twice changes nothing
    Eq("", r.Apply(null));
    var plain = "PHP Fatal error: Failed loading Zend extension 'opcache' (tried: C:/x/bin/php/8.5/ext/php_opcache.dll) in Unknown on line 0";
    Eq(plain, new AiRedactor().Apply(plain));
});

CheckS("log condenser: repeats collapse, distinct lines stay in order, the budget drops the oldest first", () =>
{
    var lines = Enumerable.Range(0, 400).Select(i => $"[2026-11-02 10:00:{i % 60:00}] PHP Deprecated: Return type of Foo::bar() in vendor/a.php on line {i}").ToList();
    lines.Insert(100, "[2026-11-02 10:01:00] PHP Fatal error: Uncaught Error: Class \"Phinx\\Db\" not found");
    var o = LogCondenser.Condense(string.Join("\n", lines), 2000);
    True(o.Contains("(x400)"), "the 400 deprecations are one line");
    True(o.Contains("Fatal error") && o.Split('\n').Length <= 3, "the one error that matters stays");
    var distinct = "OLDEST-LINE-MARKER\n" + string.Join("\n", Enumerable.Range(0, 500).Select(i => $"entry {Guid.NewGuid()} unique text {new string((char)('a' + i % 26), 1 + i % 7)}")) + "\nNEWEST-LINE-MARKER";
    var c = LogCondenser.Condense(distinct, 1500);
    True(c.Length <= 1500, $"over budget: {c.Length}");
    True(c.Contains("older log lines left out") && c.Contains("NEWEST-LINE-MARKER") && !c.Contains("OLDEST-LINE-MARKER"), "newest kept, oldest dropped");
    var recurring = string.Join("\n", new[] { "Fatal: disk full at 10:00:01", "old one-off line" }.Concat(Enumerable.Range(0, 200).Select(i => $"entry {Guid.NewGuid()} filler line number {i}")).Concat(new[] { "Fatal: disk full at 10:09:59" }));
    True(LogCondenser.Condense(recurring, 700).Contains("10:09:59"), "a recurring error is placed by its latest occurrence and shows the latest line");
    Eq("", LogCondenser.Condense("  ", 100));
});

CheckS("key store: round-trips, never writes a key in the clear, and only returns it for the endpoint it was saved for", () =>
{
    var f = Path.Combine(tmpRoot, "ks-" + Guid.NewGuid().ToString("N")[..6], "ai-keys.json");
    var ks = new AiKeyStore(f, new XorProtector());
    True(ks.Get("primary", "https://a.com/v1") == null);
    ks.Set("primary", "https://a.com/v1", TestKey);
    Eq(TestKey, ks.Get("primary", "https://A.com/v1/"));
    True(!File.ReadAllText(f).Contains(TestKey), "ciphertext only");
    True(ks.Get("primary", "https://evil.example/v1") == null, "another endpoint never receives the key");
    True(ks.Get("fallback", "https://a.com/v1") == null);
    True(ks.AllKeys().Contains(TestKey));
    ks.DropIfEndpointDiffers("primary", "https://a.com/v1"); True(ks.Has("primary", "https://a.com/v1"));
    ks.DropIfEndpointDiffers("primary", "https://b.com/v1"); True(!ks.Has("primary", "https://a.com/v1"));
    ks.Set("primary", "https://a.com/v1", "k2"); ks.Remove("primary"); True(!ks.Has("primary", "https://a.com/v1"));
    File.WriteAllText(f, "{ damaged"); True(ks.Get("primary", "https://a.com/v1") == null, "a damaged file means no keys, not a crash");
});

await Check("client: posts to /chat/completions with the key, parses the answer, strips <think>, tolerates content parts", async () =>
{
    var net = new StubAiHandler { Answer = "<think>hmm</think>It is the **opcache** line." };
    var c = new AiClient(new HttpClient(net));
    var r = await c.ChatAsync(new AiCall("Groq", "https://api.groq.com/openai/v1/", "m1", TestKey), "sys", "usr", 123, TimeSpan.FromSeconds(5), default);
    Eq("It is the **opcache** line.", r.Text);
    var (url, auth, body) = net.Requests.Single();
    Eq("https://api.groq.com/openai/v1/chat/completions", url); Eq("Bearer " + TestKey, auth);
    using var d = JsonDocument.Parse(body);
    Eq("m1", d.RootElement.GetProperty("model").GetString()); Eq(123, d.RootElement.GetProperty("max_tokens").GetInt32());
    Eq("sys", d.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    True(!d.RootElement.GetProperty("stream").GetBoolean());

    net.Script = _ => Resp(HttpStatusCode.OK, """{"choices":[{"message":{"content":[{"type":"text","text":"part one "},{"type":"text","text":"part two"}]},"finish_reason":"stop"}]}""");
    Eq("part one part two", (await c.ChatAsync(new AiCall("X", "http://127.0.0.1:11434/v1", "m", null), "s", "u", 50, TimeSpan.FromSeconds(5), default)).Text);
    True(net.Requests.Last().Auth == null, "no key, no Authorization header (Ollama)");
});

await Check("client: wrong key, unknown model, rate limit and outages are told apart; the provider's own words are included", async () =>
{
    var net = new StubAiHandler(); var c = new AiClient(new HttpClient(net));
    AiCall Call1() => new("Groq", "https://api.groq.com/openai/v1", "m1", TestKey);
    async Task<AiException> With(HttpStatusCode code, string body) { net.Script = _ => Resp(code, body); return await Fails(() => c.ChatAsync(Call1(), "s", "u", 50, TimeSpan.FromSeconds(5), default)); }

    var e401 = await With(HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid API Key"}}""");
    True(!e401.Retryable && e401.Message.Contains("API key") && e401.Message.Contains("Invalid API Key"), e401.Message);
    var e404 = await With(HttpStatusCode.NotFound, """{"error":{"message":"model not found"}}""");
    True(!e404.Retryable && e404.Message.Contains("m1"), e404.Message);
    var e429 = await With((HttpStatusCode)429, """[{"error":{"message":"quota exceeded"}}]""");
    True(e429.Retryable && e429.Message.Contains("rate limit") && e429.Message.Contains("quota exceeded"), e429.Message);
    True((await With(HttpStatusCode.BadGateway, "<html>bad gateway</html>")).Retryable);
    True(!(await With(HttpStatusCode.Redirect, "")).Retryable);
    var odd = await With(HttpStatusCode.OK, "<html>not json</html>"); True(odd.Message.Contains("OpenAI-compatible"), odd.Message);
    var empty = await With(HttpStatusCode.OK, """{"choices":[{"message":{"content":null},"finish_reason":"length"}]}""");
    True(empty.Retryable && empty.Message.Contains("ran out of room"), empty.Message);
    net.Script = _ => Resp(HttpStatusCode.OK, """{"choices":[{"message":{"content":"half an ans"},"finish_reason":"length"}]}""");
    True((await c.ChatAsync(Call1(), "s", "u", 50, TimeSpan.FromSeconds(5), default)).Text.Contains("cut off"));

    var down = await Fails(() => new AiClient(new HttpClient(new ThrowingHandler())).ChatAsync(Call1(), "s", "u", 50, TimeSpan.FromSeconds(5), default));
    True(down.Retryable && down.Message.Contains("api.groq.com"), down.Message);
    var local = await Fails(() => new AiClient(new HttpClient(new ThrowingHandler())).ChatAsync(new AiCall("Ollama", "http://127.0.0.1:11434/v1", "m", null), "s", "u", 50, TimeSpan.FromSeconds(5), default));
    True(local.Message.Contains("Ollama") || local.Message.Contains("running"), local.Message);

    net.Script = null; net.DelayMs = 400;
    var slow = await Fails(() => c.ChatAsync(Call1(), "s", "u", 50, TimeSpan.FromMilliseconds(80), default));
    True(slow.Retryable && slow.Message.Contains("didn't answer"), slow.Message);
});

await Check("client: a key is never sent over plain http to a server on the internet", async () =>
{
    var net = new StubAiHandler(); var c = new AiClient(new HttpClient(net));
    var threw = false;
    try { await c.ChatAsync(new AiCall("X", "http://api.example.com/v1", "m", TestKey), "s", "u", 50, TimeSpan.FromSeconds(5), default); }
    catch (ArgumentException) { threw = true; }
    True(threw && net.Requests.Count == 0, "refused before anything was sent");
});

await Check("service: turning it on needs a key; the key lives in the key store, not in settings; a moved endpoint loses it", async () =>
{
    var (svc, cfg, net, keys) = NewAi();
    True(!svc.View().Enabled && !svc.View().Ready, "off by default");
    Eq("openai/gpt-oss-120b", svc.View().Primary.Model);   // blank settings show the preset

    var noKey = Assert(() => svc.Save(new AiSaveInput(true, In("groq"), null)));
    True(noKey.Contains("API key"), noKey);
    True(!svc.View().Enabled, "a refused save changes nothing");
    True(Assert(() => svc.Save(new AiSaveInput(false, In("groq", url: "http://x.example/v1"), null))).Contains("https"));
    True(Assert(() => svc.Save(new AiSaveInput(false, In("groq", key: "has a space"), null))).Contains("API key"));
    True(Assert(() => svc.Save(new AiSaveInput(false, In("nope"), null))).Contains("provider"));
    True(Assert(() => svc.Save(new AiSaveInput(false, In("custom"), null))).Contains("base URL"));

    svc.Save(new AiSaveInput(true, In("groq", key: TestKey), null));
    True(svc.View().Ready && svc.View().Primary.HasKey);
    True(!JsonSerializer.Serialize(cfg).Contains(TestKey), "settings.json never holds the key");

    svc.Save(new AiSaveInput(true, In("groq", model: "other-model"), null));        // key omitted: kept
    True(svc.View().Primary.HasKey && svc.View().Primary.Model == "other-model");
    svc.Save(new AiSaveInput(true, In("groq", key: "second-key-value"), null)); Eq("second-key-value", keys.Get("primary", "https://api.groq.com/openai/v1"));

    var moved = Assert(() => svc.Save(new AiSaveInput(true, In("mistral"), null)));  // another company: the Groq key must not follow
    True(moved.Contains("needs an API key"), moved);
    svc.Save(new AiSaveInput(false, In("mistral"), null));
    True(!svc.View().Primary.HasKey && keys.AllKeys().Count == 0, "the old key was dropped, not carried over");

    svc.Save(new AiSaveInput(true, In("ollama"), null));                             // local: no key needed
    True(svc.View().Ready);
    svc.Save(new AiSaveInput(true, In("ollama", key: "k"), null)); svc.Save(new AiSaveInput(true, In("ollama", clear: true), null));
    True(!svc.View().Primary.HasKey);

    await Task.CompletedTask;
    string Assert(Action a) { try { a(); } catch (ArgumentException ex) { return ex.Message; } throw new Exception("expected a refusal"); }
});

await Check("service: a rate-limited or unreachable main provider falls back; a wrong key does not; the notice says why", async () =>
{
    var (svc, cfg, net, keys) = NewAi();
    svc.Save(new AiSaveInput(true, In("groq", key: TestKey), In("gemini", key: "gem-key-12345")));
    True(svc.View().Fallback!.HasKey && svc.View().Fallback!.Provider == "gemini");

    var a0 = await svc.AskAsync("s", "u", default);
    True(!a0.UsedFallback && a0.Provider == "Groq" && net.Requests.Count == 1);

    net.Requests.Clear();
    net.Script = n => n == 1 ? Resp((HttpStatusCode)429, """{"error":{"message":"slow down"}}""") : Resp(HttpStatusCode.OK, """{"choices":[{"message":{"content":"from backup"},"finish_reason":"stop"}]}""");
    var a1 = await svc.AskAsync("s", "u", default);
    True(a1.UsedFallback && a1.Text == "from backup" && a1.Provider == "Google Gemini" && a1.FallbackNote!.Contains("Groq"), a1.FallbackNote);
    True(net.Requests[0].Url.Contains("groq.com") && net.Requests[1].Url.Contains("generativelanguage.googleapis.com"));
    True(net.Requests[0].Auth!.Contains(TestKey) && net.Requests[1].Auth!.Contains("gem-key-12345") && !net.Requests[1].Auth!.Contains(TestKey), "each provider only ever sees its own key");

    net.Requests.Clear();
    net.Script = _ => Resp(HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}""");
    var e = await Fails(() => svc.AskAsync("s", "u", default));
    True(e.Message.Contains("API key") && net.Requests.Count == 1, "a wrong key is reported, not hidden by the backup");

    net.Requests.Clear();
    net.Script = _ => Resp((HttpStatusCode)429, "{}");
    var both = await Fails(() => svc.AskAsync("s", "u", default));
    True(both.Message.Contains("backup") && net.Requests.Count == 2, both.Message);

    string? same = null;
    try { svc.Save(new AiSaveInput(true, In("groq"), In("groq"))); } catch (ArgumentException ex) { same = ex.Message; }
    True(same != null && same!.Contains("same as the main one"), "a backup identical to the main provider is refused: " + same);
    True(svc.View().Fallback!.Provider == "gemini", "and the refused save changed nothing");
});

await Check("service: off means nothing is sent; the newest question replaces one still waiting", async () =>
{
    var (svc, cfg, net, keys) = NewAi();
    svc.Save(new AiSaveInput(false, In("groq", key: TestKey), null));
    True((await Fails(() => svc.AskAsync("s", "u", default))).Message.Contains("turned off"));
    Eq(0, net.Requests.Count);
    svc.Save(new AiSaveInput(true, In("groq"), null));
    net.DelayMs = 300;
    var first = svc.AskAsync("s", "u", default);
    await Task.Delay(80);
    var second = svc.AskAsync("s", "u", default);                       // the newest question wins...
    var replaced = await Fails(() => first);                            // ...and the one still waiting is cancelled
    True(replaced.Busy && replaced.Message.Contains("newer question"), replaced.Message);
    True((await second).Text.Length > 0);
    net.DelayMs = 0;
    var t = await svc.TestAsync("primary", default); True(t.Reply.Length > 0);
    True((await Fails(() => svc.TestAsync("fallback", default))).Message.Contains("Nothing to test"));
});

CheckS("explainer: secrets are removed, the text is fenced as data, and the whole question stays inside the free-tier budget", () =>
{
    var red = new AiRedactor(new[] { "pma-secret-value" }, "andrew");
    var unique = string.Join("\n", Enumerable.Range(0, 3000).Select(i =>
        $"[2026-11-02 10:00:00] error {Guid.NewGuid()} in C:\\Users\\andrew\\Sites\\x\\vendor\\pkg{new string((char)('a' + i % 26), 1 + i % 9)}\\file.php token=pma-secret-value"));
    var p = AiExplainer.Build(new ExplainInput("log", "Starting nginx", "composer failed: DB_PASS=hunter2 for me@example.com", "php-8.5", unique, "Web server selected: Nginx\nDefault PHP: 8.5"), red);
    foreach (var leak in new[] { "hunter2", "andrew", "example.com", "pma-secret-value" }) True(!p.User.Contains(leak), "leaked: " + leak);
    True(p.User.Contains("<error>") && p.User.Contains("<log>") && p.User.Contains("Default PHP: 8.5") && p.User.Contains("What I was doing: Starting nginx"));
    True(p.System.Contains("untrusted") && p.System.Contains("[REDACTED]") && p.System.Contains("Modules"));
    True(p.User.Length <= AiExplainer.TotalBudget + 900, $"question is {p.User.Length} characters");
    var e = AiExplainer.Build(new ExplainInput("error", null, "boom", null, null, "env"), red);
    True(e.User.Contains("Explain this error") && !e.User.Contains("<log>"));
});

// ===================================================================== AI helper (dashboard API)
Console.WriteLine("AI API");
await Check("ai API: needs the token and the same origin; nothing reaches a provider; the preset list is there", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Get, "/api/ai", token: false))).Item1);
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/ai/explain", new { kind = "error", text = "x" }, token: false))).Item1);
    var bad = Req(HttpMethod.Post, "/api/ai/explain", new { kind = "error", text = "x" }); bad.Headers.Add("Origin", "https://evil.example");
    Eq(HttpStatusCode.Forbidden, (await Call(bad)).Item1);
    var badPut = Req(HttpMethod.Put, "/api/ai", new { enabled = true, primary = new { provider = "groq", apiKey = "stolen" } }); badPut.Headers.Add("Origin", "https://evil.example");
    Eq(HttpStatusCode.Forbidden, (await Call(badPut)).Item1);
    Eq(0, fake.AiNet.Requests.Count);

    var (code, cfg) = await Call(Req(HttpMethod.Get, "/api/ai"));
    Eq(HttpStatusCode.OK, code);
    True(!cfg.GetProperty("enabled").GetBoolean() && !cfg.GetProperty("ready").GetBoolean(), "off until turned on");
    var ids = cfg.GetProperty("providers").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToList();
    foreach (var must in new[] { "groq", "gemini", "openrouter", "mistral", "ollama", "custom" }) True(ids.Contains(must), must);
});

await Check("ai API: save validates; the key is stored but never sent back or written in the clear", async () =>
{
    var (c1, b1) = await Call(Req(HttpMethod.Put, "/api/ai", new { enabled = true, primary = new { provider = "groq", model = "", apiKey = "" } }));
    Eq(HttpStatusCode.BadRequest, c1); True(b1.GetProperty("error").GetString()!.Contains("API key"));
    var (c2, b2) = await Call(Req(HttpMethod.Put, "/api/ai", new { enabled = true, primary = new { provider = "groq", baseUrl = "http://api.example.com/v1", apiKey = "k" } }));
    Eq(HttpStatusCode.BadRequest, c2); True(b2.GetProperty("error").GetString()!.Contains("https"));
    var (c3, b3) = await Call(Req(HttpMethod.Put, "/api/ai", new { enabled = true, primary = new { provider = "groq", apiKey = TestKey } }));
    Eq(HttpStatusCode.OK, c3);
    True(b3.GetProperty("enabled").GetBoolean() && b3.GetProperty("ready").GetBoolean() && b3.GetProperty("primary").GetProperty("hasKey").GetBoolean());
    Eq("openai/gpt-oss-120b", b3.GetProperty("primary").GetProperty("model").GetString());
    True(!b3.ToString().Contains(TestKey), "the key is never sent back to the page");
    var (_, again) = await Call(Req(HttpMethod.Get, "/api/ai")); True(!again.ToString().Contains(TestKey));
    True(!File.ReadAllText(Path.Combine(fake.AiDir, "ai-keys.json")).Contains(TestKey), "and never written in the clear");
});

await Check("ai API: test connection reaches the provider with the saved key", async () =>
{
    fake.AiNet.Requests.Clear();
    var (code, b) = await Call(Req(HttpMethod.Post, "/api/ai/test", new { which = "primary" }));
    Eq(HttpStatusCode.OK, code); True(b.GetProperty("reply").GetString()!.Length > 0);
    var r = fake.AiNet.Requests.Single();
    Eq("https://api.groq.com/openai/v1/chat/completions", r.Url); Eq("Bearer " + TestKey, r.Auth);
    var (c2, b2) = await Call(Req(HttpMethod.Post, "/api/ai/test", new { which = "fallback" }));
    Eq(HttpStatusCode.BadRequest, c2); True(b2.GetProperty("error").GetString()!.Contains("Nothing to test"));
});

await Check("ai API: explain sends a redacted question and returns exactly what was sent", async () =>
{
    fake.AiNet.Requests.Clear();
    var apiKey128 = new string('a', 128);
    var (code, b) = await Call(Req(HttpMethod.Post, "/api/ai/explain", new
    {
        kind = "error", title = "Creating Rhapsody site failed",
        text = "Phinx: Access denied for user ''@'localhost'\nDB_PASS=hunter2hunter2\nAPP_KEY=" + apiKey128 + "\nfake-secret-token-123 opened C:\\Users\\Andrew\\Sites\\x"
    }));
    Eq(HttpStatusCode.OK, code);
    var sent = b.GetProperty("sent").GetString()!;
    foreach (var secret in new[] { "hunter2hunter2", apiKey128, "fake-secret-token-123", "Andrew" }) True(!sent.Contains(secret), "leaked: " + secret);
    True(sent.Contains("Access denied") && sent.Contains("Creating Rhapsody site failed") && sent.Contains("Default PHP"));
    var wire = fake.AiNet.Requests.Single().Body;
    True(!wire.Contains("hunter2hunter2") && !wire.Contains(apiKey128) && !wire.Contains(TestKey), "what went over the wire is clean");
    True(b.GetProperty("answer").GetString()!.Contains("opcache"));
    Eq("Groq", b.GetProperty("provider").GetString()); True(!b.GetProperty("usedFallback").GetBoolean());
});

await Check("ai API: explaining a log reads the log itself; odd ids and unknown kinds are refused; switched off means nothing is sent", async () =>
{
    var (c1, b1) = await Call(Req(HttpMethod.Post, "/api/ai/explain", new { kind = "log", logId = "nginx" }));
    Eq(HttpStatusCode.OK, c1); True(b1.GetProperty("sent").GetString()!.Contains("ready to accept connections"));
    Eq(HttpStatusCode.BadRequest, (await Call(Req(HttpMethod.Post, "/api/ai/explain", new { kind = "log", logId = "../settings" }))).Item1);
    Eq(HttpStatusCode.BadRequest, (await Call(Req(HttpMethod.Post, "/api/ai/explain", new { kind = "poem", text = "x" }))).Item1);
    Eq(HttpStatusCode.BadRequest, (await Call(Req(HttpMethod.Post, "/api/ai/explain", new { kind = "error", text = "  " }))).Item1);
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Put, "/api/ai", new { enabled = false, primary = new { provider = "groq" } }))).Item1);
    fake.AiNet.Requests.Clear();
    var (c2, b2) = await Call(Req(HttpMethod.Post, "/api/ai/explain", new { kind = "error", text = "boom" }));
    Eq(HttpStatusCode.BadRequest, c2); True(b2.GetProperty("error").GetString()!.Contains("turned off")); Eq(0, fake.AiNet.Requests.Count);
});

await Check("ai API: asking again replaces a question still waiting (409 for the old one); provider trouble comes back as a readable 400", async () =>
{
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Put, "/api/ai", new { enabled = true, primary = new { provider = "groq" } }))).Item1);   // key kept
    fake.AiNet.DelayMs = 400;
    try
    {
        var first = Call(Req(HttpMethod.Post, "/api/ai/explain", new { kind = "error", text = "one" }));
        await Task.Delay(100);
        var second = Call(Req(HttpMethod.Post, "/api/ai/explain", new { kind = "error", text = "two" }));
        Eq(HttpStatusCode.Conflict, (await first).Item1);
        Eq(HttpStatusCode.OK, (await second).Item1);
    }
    finally { fake.AiNet.DelayMs = 0; }
    fake.AiNet.Script = _ => Resp(HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid API Key"}}""");
    try
    {
        var (code, b) = await Call(Req(HttpMethod.Post, "/api/ai/explain", new { kind = "error", text = "three" }));
        Eq(HttpStatusCode.BadRequest, code); True(b.GetProperty("error").GetString()!.Contains("rejected the API key"));
    }
    finally { fake.AiNet.Script = null; }
});


// ===================================================================== where the code is stored / open folder
Console.WriteLine("open folder");
await Check("open folder (real backend): names map to server-chosen folders; a missing sites folder is created; gone folders are refused", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "openf")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler())));
    var sitesRoot = Path.Combine(tmpRoot, "openf-sites");
    stack.Settings.SitesRoot = sitesRoot;
    var blog = Path.Combine(tmpRoot, "openf-blog"); Directory.CreateDirectory(blog);
    stack.Settings.Sites.Add(new Site { Name = "blog", Root = blog, PublicDir = "", Php = "8.5", Https = true });
    stack.Settings.Sites.Add(new Site { Name = "ghost", Root = Path.Combine(tmpRoot, "openf-ghost"), PublicDir = "", Php = "8.5", Https = true });
    var opener = new RecordingOpener();
    var be = new StackBackend(stack, null, null, opener);

    var st = be.GetState();
    True(st.CanOpenFolder && st.Settings.SitesRoot == sitesRoot && st.Settings.DataRoot == paths.Root && st.Settings.LogsDir == paths.Logs, "state tells the page where things are");

    True(!Directory.Exists(sitesRoot));
    be.OpenFolder(new OpenFolderRequest("sites", null));
    True(Directory.Exists(sitesRoot), "the sites folder is created so the button works before the first site");
    be.OpenFolder(new OpenFolderRequest("DATA", null));
    be.OpenFolder(new OpenFolderRequest("logs", "ignored"));
    be.OpenFolder(new OpenFolderRequest("site", "BLOG"));
    True(opener.Opened.SequenceEqual(new[] { sitesRoot, paths.Root, paths.Logs, blog }), string.Join(" | ", opener.Opened));

    string Refused(OpenFolderRequest r) { try { be.OpenFolder(r); } catch (ArgumentException ex) { return ex.Message; } throw new Exception("expected a refusal"); }
    True(Refused(new OpenFolderRequest("site", "ghost")).Contains("doesn't exist any more"), "a site folder that was deleted");
    True(Refused(new OpenFolderRequest("site", "nope")).Contains("no site called"));
    True(Refused(new OpenFolderRequest("site", @"..\..\Windows")).Contains("no site called"), "a name is never treated as a path");
    True(Refused(new OpenFolderRequest(@"C:\Windows", null)).Contains("Unknown folder"), "a path is not a target");
    True(Refused(new OpenFolderRequest("", null)).Contains("Unknown folder"));
    Eq(4, opener.Opened.Count);   // none of the refused requests reached the file manager
    await Task.CompletedTask;
});

CheckS("php.ini: the person's own settings under the marker survive every rewrite; the generated part does not", () =>
{
    var fresh = ConfigWriter.PhpIni("8.4", "C:\\php", "C:\\tmp", settings);
    True(fresh.Contains(ConfigWriter.PhpIniUserMarker) && fresh.IndexOf("[Session]") < fresh.IndexOf(ConfigWriter.PhpIniUserMarker), "marker is last");
    Eq("; Example:\r\n; memory_limit=1G\r\n", ConfigWriter.ExtractPhpIniUserBlock(fresh)!);
    Eq(null, ConfigWriter.ExtractPhpIniUserBlock("[PHP]\nmemory_limit=1G\n"));   // an older, fully generated file has nothing to keep
    var mine = "memory_limit=2G\r\nxdebug.mode=debug\r\n";
    var edited = fresh.Replace("memory_limit=512M", "memory_limit=999M") + mine;   // a hand edit above the line is lost on purpose, below it is kept
    var next = ConfigWriter.PhpIni("8.4", "C:\\php", "C:\\tmp", settings, null, ConfigWriter.ExtractPhpIniUserBlock(edited));
    True(next.EndsWith(mine) && next.Contains("memory_limit=512M") && !next.Contains("999M"), next);
    Eq("; Example:\r\n; memory_limit=1G\r\n" + mine, ConfigWriter.ExtractPhpIniUserBlock(next)!);   // the example comments are theirs now too, and it keeps surviving
    Eq("", ConfigWriter.ExtractPhpIniUserBlock(fresh[..(fresh.IndexOf(ConfigWriter.PhpIniUserMarker) + ConfigWriter.PhpIniUserMarker.Length)])!);   // marker with nothing after it
});
CheckS("php.ini (real stack): the file is created on demand, user lines survive extension changes, restart is harmless when PHP isn't running", () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "home-ini"));
    using var stack = new Stack(paths);
    var d = Path.Combine(paths.Bin, "php", "8.4"); Directory.CreateDirectory(Path.Combine(d, "ext"));
    File.WriteAllText(Path.Combine(d, "php-cgi.exe"), "x"); File.WriteAllText(Path.Combine(d, "php.exe"), "x");
    foreach (var f in new[] { "gd", "mbstring", "mysqli", "openssl", "zip" }) File.WriteAllText(Path.Combine(d, "ext", $"php_{f}.dll"), "x");

    var ini = Path.Combine(paths.Etc, "php", "8.4", "php.ini");
    True(!File.Exists(ini));
    Eq(ini, stack.EnsurePhpIni("8.4")); True(File.Exists(ini), "created when missing");
    Eq(ini, stack.PhpIniPath("8.4"));
    try { stack.EnsurePhpIni("8.0"); throw new Exception("should refuse"); } catch (InvalidOperationException ex) { True(ex.Message.Contains("isn't installed")); }

    File.AppendAllText(ini, "memory_limit=2G\r\n");
    stack.SetPhpExtensionsAsync("8.4", new[] { "gd" }).GetAwaiter().GetResult();
    var after = File.ReadAllText(ini);
    True(after.Contains("extension=gd") && !after.Contains("extension=zip"), "generated part follows the new choice");
    True(after.TrimEnd().EndsWith("memory_limit=2G"), after);
    True(after.IndexOf("memory_limit=512M") < after.IndexOf("memory_limit=2G"), "the person's value comes last, so PHP uses it");
    stack.RestartPhpAsync("8.4").GetAwaiter().GetResult();   // nothing running: a no-op, not an error
});
await Check("php.ini (real backend): edit and reveal open the file PHP loads; the page can't pick a path or an unknown action", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "ini-open")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler())));
    foreach (var b in new[] { "8.4", "8.5" }) { var d = Path.Combine(paths.Bin, "php", b); Directory.CreateDirectory(Path.Combine(d, "ext")); File.WriteAllText(Path.Combine(d, "php-cgi.exe"), "x"); }
    stack.Settings.DefaultPhp = "8.5";
    var opener = new RecordingOpener();
    var be = new StackBackend(stack, null, null, opener);
    var ini85 = Path.Combine(paths.Etc, "php", "8.5", "php.ini"); var ini84 = Path.Combine(paths.Etc, "php", "8.4", "php.ini");

    be.OpenPhpIni(new PhpIniRequest(null, "edit"));                 // no version = the default PHP
    be.OpenPhpIni(new PhpIniRequest("8.4", "REVEAL"));
    Eq(1, opener.Edited.Count); Eq(ini85, opener.Edited[0]);
    Eq(1, opener.Revealed.Count); Eq(ini84, opener.Revealed[0]);
    True(File.Exists(ini85) && File.Exists(ini84), "files are written first if they don't exist");
    Eq(ini85, be.GetPhpModules("8.5").IniPath!);                    // the modules page shows the same file

    string Refused(PhpIniRequest r) { try { be.OpenPhpIni(r); } catch (ArgumentException ex) { return ex.Message; } throw new Exception("expected a refusal"); }
    True(Refused(new PhpIniRequest("7.4", "edit")).Contains("isn't installed"));
    True(Refused(new PhpIniRequest(@"..\..\Windows", "edit")).Contains("isn't installed"), "a version is never treated as a path");
    True(Refused(new PhpIniRequest("8.5", "delete")).Contains("Unknown action"));
    True(Refused(new PhpIniRequest("8.5", @"C:\Windows\win.ini")).Contains("Unknown action"), "an action is never a path");
    Eq(2, opener.Edited.Count + opener.Revealed.Count);             // none of the refused requests reached the shell
    await Task.CompletedTask;
});
await Check("php.ini API: needs the token; opens through the backend; bad input is a readable 400; restart runs as an operation", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/php/ini", new { action = "edit" }, token: false))).Item1);
    var (code, _) = await Call(Req(HttpMethod.Post, "/api/php/ini", new { branch = (string?)null, action = "edit" }));
    Eq(HttpStatusCode.OK, code);
    True(fake.IniRequests.Count == 1 && fake.IniRequests[0].EndsWith(":edit"), string.Join(",", fake.IniRequests));
    var (c2, b2) = await Call(Req(HttpMethod.Post, "/api/php/ini", new { branch = "8.5", action = "format c:" }));
    Eq(HttpStatusCode.BadRequest, c2); True(b2.GetProperty("error").GetString()!.Contains("Unknown action"));
    var (c3, b3) = await Call(Req(HttpMethod.Post, "/api/php/ini", new { branch = "1.1", action = "edit" }));
    Eq(HttpStatusCode.BadRequest, c3); True(b3.GetProperty("error").GetString()!.Contains("isn't installed"));
    Eq(1, fake.IniRequests.Count);                                  // refused requests never got through
    var (c4, _) = await Call(Req(HttpMethod.Post, "/api/php/8.5/restart", new { }));
    True(c4 == HttpStatusCode.OK || c4 == HttpStatusCode.Accepted, c4.ToString());
    Eq("8.5", fake.Restarted.Single());
    Eq(HttpStatusCode.NotFound, (await Call(Req(HttpMethod.Post, "/api/php/..%5Cx/restart", new { }))).Item1);
});
await Check("logs page (real backend): lists only files that exist, grouped; reads by id from a fixed list; a path is never accepted", async () =>
{
    var paths = new ServerPaths(Path.Combine(tmpRoot, "logsrc")); paths.EnsureCreated();
    using var stack = new Stack(paths, new Installer(paths, new HttpClient(new ThrowingHandler())));
    stack.Settings.DefaultPhp = "8.5";
    var be = new StackBackend(stack, null, null, new RecordingOpener());
    Eq(0, be.GetLogSources().Length);                                  // nothing has run yet: nothing to list

    Directory.CreateDirectory(Path.Combine(paths.Etc, "nginx", "logs")); Directory.CreateDirectory(Path.Combine(paths.Data, "php-tmp"));
    File.WriteAllText(Path.Combine(paths.Logs, "nginx.log"), "started\n");
    File.WriteAllText(Path.Combine(paths.Etc, "nginx", "logs", "error.log"), "2026/11/05 09:00:01 [error] 1#0: boom\n");
    File.WriteAllText(Path.Combine(paths.Logs, "php-8.5.log"), "worker up\n");
    File.WriteAllText(Path.Combine(paths.Data, "php-tmp", "php_error.log"), "[05-Nov-2026 09:00:01 UTC] PHP Warning:  x\n");
    var list = be.GetLogSources();
    True(list.Select(x => x.Id).OrderBy(x => x).SequenceEqual(new[] { "nginx", "nginx-error", "php-8.5", "php-error" }), string.Join(",", list.Select(x => x.Id)));
    True(list.Where(x => x.Id.StartsWith("nginx")).All(x => x.Group == "Nginx") && list.Where(x => x.Id.StartsWith("php")).All(x => x.Group == "PHP"));
    Eq("nginx", list.Single(x => x.Id == "nginx-error").ExplainId!);   // "Explain" reads the service's own log
    True(list.Single(x => x.Id == "php-error").Size > 0);

    var one = be.ReadLogSource("nginx-error", 50);
    True(one.Text.Contains("[error] 1#0: boom") && !one.Truncated && one.Size == new FileInfo(Path.Combine(paths.Etc, "nginx", "logs", "error.log")).Length);

    File.WriteAllText(Path.Combine(paths.Logs, "nginx.log"), string.Concat(Enumerable.Range(0, 20000).Select(i => $"line {i:D6} padding padding padding\n")));
    var big = be.ReadLogSource("nginx", 2000);
    True(big.Truncated && big.Size > 256 * 1024, "a huge file says so");
    True(big.Text.Contains("line 019999") && !big.Text.Contains("line 000000"), "only the end of it is read");

    string Refused(string id) { try { be.ReadLogSource(id, 10); } catch (ArgumentException ex) { return ex.Message; } throw new Exception("expected a refusal: " + id); }
    foreach (var bad in new[] { "../etc/passwd", @"..\..\Windows\win.ini", "NGINX", "", "nginx.log", "php-9.9.9x" })
        True(Refused(bad).Contains("no such log"), bad);                 // an id is looked up in the list, never used as a path
    var none = be.ReadLogSource("apache", 10);                         // a real program that hasn't logged yet is an empty log, not an error
    True(none.Text == "" && none.Size == 0 && !none.Truncated);
    await Task.CompletedTask;
});
await Check("logs API: needs the token; lists and reads by id; unknown or odd ids are refused", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Get, "/api/log-sources", null, token: false))).Item1);
    var (code, list) = await Call(Req(HttpMethod.Get, "/api/log-sources", null));
    Eq(HttpStatusCode.OK, code);
    var ids = list.EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToArray();
    True(ids.Contains("php-error") && ids.Contains("nginx-error"), string.Join(",", ids));
    var (c2, one) = await Call(Req(HttpMethod.Get, "/api/log-sources/php-error?lines=20", null));
    Eq(HttpStatusCode.OK, c2); True(one.GetProperty("text").GetString()!.Contains("PHP Fatal error") && !one.GetProperty("truncated").GetBoolean());
    var (c3, bad) = await Call(Req(HttpMethod.Get, "/api/log-sources/nope", null));
    Eq(HttpStatusCode.BadRequest, c3); True(bad.GetProperty("error").GetString()!.Contains("no such log"));
    Eq(HttpStatusCode.NotFound, (await Call(Req(HttpMethod.Get, "/api/log-sources/..%5C..%5Cx", null))).Item1);
});
await Check("site test API: needs the token; returns the report; an unknown site is a readable 400", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/sites/shop/check", new { }, token: false))).Item1);
    var (code, body) = await Call(Req(HttpMethod.Post, "/api/sites/shop/check", new { }));
    Eq(HttpStatusCode.OK, code); True(body.GetProperty("report").GetString()!.Contains("200 OK"));
    var (c2, b2) = await Call(Req(HttpMethod.Post, "/api/sites/gone/check", new { }));
    Eq(HttpStatusCode.BadRequest, c2); True(b2.GetProperty("error").GetString()!.Contains("no site"));
});
await Check("rhapsody commands API: needs the token; runs from the list only; unknown site, command or name is a readable 400", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/rhapsody", new { command = "cache:clear" }, token: false))).Item1);
    var (c, b) = await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/rhapsody", new { command = "build:proxies" }));
    Eq(HttpStatusCode.OK, c); True(b.GetProperty("ok").GetBoolean()); Eq("php rhapsody build:proxies", b.GetProperty("command").GetString());
    var (c2, b2) = await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/rhapsody", new { command = "make:controller", name = "Admin/UserController" }));
    Eq(HttpStatusCode.OK, c2); Eq("php rhapsody make:controller Admin/UserController", b2.GetProperty("command").GetString());
    var (c3, b3) = await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/rhapsody", new { command = "queue:install" }));
    Eq("php rhapsody queue:install --migrate", b3.GetProperty("command").GetString());
    var ranBefore = fake.Ran.Count;
    foreach (var bad in new object[] { new { command = "rm -rf /" }, new { command = "" }, new { command = "make:model" }, new { command = "make:model", name = "../x" }, new { command = "make:model", name = "-f" } })
    {
        var (cb, bb) = await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/rhapsody", bad));
        Eq(HttpStatusCode.BadRequest, cb); True(bb.GetProperty("error").GetString()!.Length > 0);
    }
    var (cg, bg) = await Call(Req(HttpMethod.Post, "/api/sites/gone/rhapsody", new { command = "cache:clear" }));
    Eq(HttpStatusCode.BadRequest, cg); True(bg.GetProperty("error").GetString()!.Contains("no site"));
    Eq(ranBefore, fake.Ran.Count);   // nothing refused ever reached the runner
});
await Check("rhapsody updates: versions are read from vendor and Packagist's metadata, only stable releases count, a dev branch is never 'old'", async () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "rs-upd-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(dir, "vendor", "composer"));
    try
    {
        Eq<string?>(null, RhapsodyUpdates.InstalledVersion(dir));
        File.WriteAllText(Path.Combine(dir, "vendor", "composer", "installed.json"), "{\"packages\":[{\"name\":\"other/x\",\"version\":\"9.9.9\"},{\"name\":\"arout/rhapsody-core\",\"version\":\"v1.4.2\"}]}");
        Eq("1.4.2", RhapsodyUpdates.InstalledVersion(dir));
        File.WriteAllText(Path.Combine(dir, "vendor", "composer", "installed.json"), "[{\"name\":\"arout/rhapsody-core\",\"version\":\"dev-main\"}]");   // Composer 1 layout
        Eq("dev-main", RhapsodyUpdates.InstalledVersion(dir));
        File.WriteAllText(Path.Combine(dir, "composer.json"), "{\"require\":{\"arout/rhapsody-core\":\"^1.4\"}}");
        Eq("^1.4", RhapsodyUpdates.Constraint(dir));
    }
    finally { Directory.Delete(dir, true); }
    var meta = "{\"packages\":{\"arout/rhapsody-core\":[{\"version\":\"1.10.0\"},{\"version\":\"1.9.3\"},{\"version\":\"2.0.0-beta1\"},{\"version\":\"dev-main\"},{\"version\":\"v1.2.0\"}]}}";
    Eq("1.10.0", RhapsodyUpdates.PickLatestStable(meta));   // 1.10 is newer than 1.9, and the beta and the branch are ignored
    Eq<string?>(null, RhapsodyUpdates.PickLatestStable("not json"));
    True(RhapsodyUpdates.Evaluate("1.9.3", "1.10.0", null).UpdateAvailable);
    True(!RhapsodyUpdates.Evaluate("1.10.0", "1.10.0", null).UpdateAvailable);
    True(!RhapsodyUpdates.Evaluate("dev-main", "1.10.0", null).UpdateAvailable);
    True(RhapsodyUpdates.Evaluate(null, "1.10.0", null).Error != null);
    True(RhapsodyUpdates.Evaluate("1.0.0", null, null).Error != null);
    // The site's composer.json constraint decides what counts as "latest"; a newer line it blocks is reported separately.
    Eq("1.9.3", RhapsodyUpdates.PickLatestStable("{\"packages\":{\"arout/rhapsody-core\":[{\"version\":\"2.0.0\"},{\"version\":\"1.9.3\"},{\"version\":\"1.10.0\"}]}}", "^1.0 <1.10"));
    Eq("1.10.0", RhapsodyUpdates.PickLatestStable(meta, "^1.0.9"));
    Eq("1.10.0", RhapsodyUpdates.PickLatestStable(meta, "dev-main"));   // a constraint we don't understand hides nothing
    True(RhapsodyUpdates.Allows("^1.0.9", "1.0.9") && !RhapsodyUpdates.Allows("^1.0.9", "1.0.8") && !RhapsodyUpdates.Allows("^1.0.9", "2.0.0"));
    True(RhapsodyUpdates.Allows("~1.2", "1.9.0") && !RhapsodyUpdates.Allows("~1.2.3", "1.3.0") && RhapsodyUpdates.Allows("~1.2.3", "1.2.9"));
    True(RhapsodyUpdates.Allows("1.*", "1.4.0") && !RhapsodyUpdates.Allows("1.*", "2.0.0") && RhapsodyUpdates.Allows("^1.0 || ^2.0", "2.1.0") && RhapsodyUpdates.Allows("^0.3", "0.3.9") && !RhapsodyUpdates.Allows("^0.3", "0.4.0"));
    var held = RhapsodyUpdates.Evaluate("1.0.9", "1.0.9", "^1.0.9", "2.0.0");
    True(!held.UpdateAvailable); Eq("2.0.0", held.Newer);
    True(RhapsodyUpdates.Evaluate("1.0.8", "1.0.9", "^1.0", "2.0.0").UpdateAvailable);
    Eq<string?>(null, RhapsodyUpdates.Evaluate("1.0.9", "1.0.9", "^1.0.9", "1.0.9").Newer);
});
await Check("rhapsody updates API: needs the token; check and update reach the backend for a known site; unknown site is a readable 400", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/updates", null, token: false))).Item1);
    var (c, b) = await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/updates", null));
    Eq(HttpStatusCode.OK, c); True(b.GetProperty("updateAvailable").GetBoolean()); Eq("1.5.0", b.GetProperty("latest").GetString()); Eq("1.4.0", b.GetProperty("installed").GetString());
    await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/updates?force=1", null));
    True(fake.UpdateChecks.Last().Force);
    var (cg, bg) = await Call(Req(HttpMethod.Post, "/api/sites/gone/updates", null));
    Eq(HttpStatusCode.BadRequest, cg); True(bg.GetProperty("error").GetString()!.Contains("no site"));
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/update", null, token: false))).Item1);
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/sites/rhapsody/update", null))).Item1);
    Eq("rhapsody", fake.Updated.Single());
});
await Check("scaffold API: the setup options reach the backend as sent, and none sent means the backend's defaults", async () =>
{
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/sites/scaffold", new { name = "opt-app", php = "8.4", steps = new[] { "auth", "proxies" } }))).Item1);
    Eq("auth,proxies", string.Join(",", fake.LastScaffold!.Steps!));
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/sites/scaffold", new { name = "opt-app2", php = "8.4", steps = Array.Empty<string>() }))).Item1);
    Eq(0, fake.LastScaffold!.Steps!.Length);
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/sites/scaffold", new { name = "opt-app3", php = "8.4" }))).Item1);
    True(fake.LastScaffold!.Steps == null);
});
await Check("profiler tools API: needs the token; defaults are readable; unavailable actions are a readable 400", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Get, "/api/profile/tools", null, token: false))).Item1);
    var (c, b) = await Call(Req(HttpMethod.Get, "/api/profile/tools"));
    Eq(HttpStatusCode.OK, c); True(b.TryGetProperty("lighthouseReady", out _) && b.TryGetProperty("xdebug", out _));
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/profile/lighthouse", new { site = "a.test" }, token: false))).Item1);
    var (c2, b2) = await Call(Req(HttpMethod.Post, "/api/profile/lighthouse", new { site = "a.test" }));
    Eq(HttpStatusCode.BadRequest, c2); True(b2.GetProperty("error").GetString()!.Length > 0);
    var (c3, _) = await Call(Req(HttpMethod.Post, "/api/profile/requests/5/xdebug", new { }));
    Eq(HttpStatusCode.BadRequest, c3);
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/profile/requests/5/xdebug", new { }, token: false))).Item1);
});
CheckS("hosts file: Contains sees real entries only, not comments", () =>
{
    var f = Path.GetTempFileName();
    try
    {
        File.WriteAllText(f, "127.0.0.1 localhost\n# 127.0.0.1 hidden.test\n127.0.0.1 shop.test www.shop.test # mine\n");
        True(HostsFile.Contains("shop.test", f) && HostsFile.Contains("www.shop.test", f) && HostsFile.Contains("SHOP.test", f));
        True(!HostsFile.Contains("hidden.test", f) && !HostsFile.Contains("other.test", f));
    }
    finally { File.Delete(f); }
});
CheckS("supervisor logs: services sharing one log file keep every line", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "rs-log-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
    var log = Path.Combine(dir, "php-8.5.log");
    try
    {
        var sh = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        string[] Args(string tag) => OperatingSystem.IsWindows() ? new[] { "/c", $"for /l %i in (1,1,30) do @echo {tag}%i" } : new[] { "-c", $"i=1; while [ $i -le 30 ]; do echo {tag}$i; i=$((i+1)); done" };
        using var a = new ManagedService(new ServiceSpec("php-8.5-0", "A", sh, Args("a"), dir, log, null, null));
        using var b = new ManagedService(new ServiceSpec("php-8.5-1", "B", sh, Args("b"), dir, log, null, null));
        Task Run(ManagedService m) => Task.Run(async () => { try { await m.StartAsync(); } catch (InvalidOperationException) { /* they exit at once; that is the point */ } });
        Task.WaitAll(Run(a), Run(b));
        Thread.Sleep(1500);
        var lines = File.ReadAllLines(log);
        Eq(30, lines.Count(l => l.StartsWith("a"))); Eq(30, lines.Count(l => l.StartsWith("b")));
    }
    finally { try { Directory.Delete(dir, true); } catch { } }
});
await Check("open folder API: needs the token and the same origin; the page can only name a place, never choose a path", async () =>
{
    Eq(HttpStatusCode.Unauthorized, (await Call(Req(HttpMethod.Post, "/api/open", new { target = "sites" }, token: false))).Item1);
    var evil = Req(HttpMethod.Post, "/api/open", new { target = "sites" }); evil.Headers.Add("Origin", "https://evil.example");
    Eq(HttpStatusCode.Forbidden, (await Call(evil)).Item1);
    Eq(0, fake.Opened.Count);

    var (code, body) = await Call(Req(HttpMethod.Get, "/api/state"));
    Eq(HttpStatusCode.OK, code);
    var st = body.GetProperty("state");
    True(st.GetProperty("canOpenFolder").GetBoolean());
    True(st.GetProperty("settings").GetProperty("sitesRoot").GetString()!.EndsWith("Sites") && st.GetProperty("settings").GetProperty("logsDir").GetString()!.EndsWith("logs"));

    foreach (var t in new[] { "sites", "data", "logs" }) Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/open", new { target = t }))).Item1);
    var firstSite = st.GetProperty("sites")[0];
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/open", new { target = "site", name = firstSite.GetProperty("name").GetString() }))).Item1);
    Eq(firstSite.GetProperty("root").GetString(), fake.Opened.Last());
    Eq(@"C:\Users\andrew\Sites", fake.Opened[0]);

    var before = fake.Opened.Count;
    Eq(HttpStatusCode.OK, (await Call(Req(HttpMethod.Post, "/api/open", new { target = "sites", path = @"C:\Windows\System32", root = "C:\\" }))).Item1);
    Eq(@"C:\Users\andrew\Sites", fake.Opened.Last());   // extra fields in the request are ignored
    Eq(before + 1, fake.Opened.Count);

    foreach (var bad in new object[] { new { target = "windows" }, new { target = "site", name = "no-such-site" }, new { target = @"C:\Windows" }, new { target = "site", name = @"..\x" } })
    {
        var (c, b) = await Call(Req(HttpMethod.Post, "/api/open", bad));
        Eq(HttpStatusCode.BadRequest, c); True(b.GetProperty("error").GetString()!.Length > 0);
    }
    Eq(before + 1, fake.Opened.Count);
});

try { Directory.Delete(tmpRoot, true); } catch { }
Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

sealed class FakeOwners : IConnectionOwners
{
    public (int? Pid, string? Name) Lookup(int clientPort, int serverPort) => (4242, "php-cgi");
}

sealed class ThrowingHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
        throw new HttpRequestException("network disabled in test");
}

sealed class MapHandler(Dictionary<string, byte[]> map) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
        Task.FromResult(map.TryGetValue(r.RequestUri!.ToString(), out var b)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(b) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
}

sealed class RecordingOpener : IFolderOpener
{
    public readonly List<string> Opened = new();
    public bool CanOpen => true;
    public void Open(string folder) => Opened.Add(folder);
    public readonly List<string> Edited = new(), Revealed = new();
    public void OpenFile(string file) => Edited.Add(file);
    public void Reveal(string file) => Revealed.Add(file);
}
