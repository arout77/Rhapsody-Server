using System.Text;

namespace RhapsodyServer.Core;

/// <summary>
/// <c>php</c> and <c>composer</c> for the terminal that follow the project you are standing in.
///
/// The shims are two small .cmd files in a folder that goes at the front of the user's PATH. When run, they walk up from
/// the current directory looking for (1) a <c>.php-version</c> file, then (2) a registered site's folder (listed in
/// <c>sites.map</c>), and run that PHP with that PHP's php.ini. Nothing is found: the default PHP runs.
/// Everything is plain text, so there is no background process, no startup cost and nothing to keep running.
/// </summary>
public sealed class CliShims
{
    public const string PhpVersionFile = ".php-version";

    readonly string _dir;
    public CliShims(string dir) { _dir = dir; }
    public string Dir => _dir;

    public sealed record Site(string Root, string Branch);

    /// <summary>
    /// Writes (or refreshes) the shim folder. <paramref name="binRoot"/> is the "bin" folder that holds php\&lt;branch&gt;\php.exe;
    /// <paramref name="etcRoot"/> holds php\&lt;branch&gt;\php.ini; <paramref name="composerPhar"/> is composer.phar.
    /// </summary>
    public void Write(IEnumerable<Site> sites, string defaultBranch, string composerPhar, string composerHome, string binRoot, string etcRoot, bool? windows = null)
    {
        Directory.CreateDirectory(_dir);
        if (!(windows ?? Platform.IsWindows)) { WriteUnix(sites, defaultBranch, composerPhar, composerHome, binRoot, etcRoot); return; }
        // The map is "folder|branch", one per line. Longest folder wins in the .cmd because it walks up from the deepest directory.
        Atomic(Path.Combine(_dir, "sites.map"),
            string.Join("\r\n", sites.Select(s => Norm(s.Root) + "|" + s.Branch)) + "\r\n");
        Atomic(Path.Combine(_dir, "default.php"), defaultBranch + "\r\n");
        Atomic(Path.Combine(_dir, "paths.cfg"),
            $"bin={binRoot}\r\netc={etcRoot}\r\ncomposer={composerPhar}\r\ncomposerhome={composerHome}\r\n");
        Atomic(Path.Combine(_dir, "php.cmd"), PhpCmd);
        Atomic(Path.Combine(_dir, "composer.cmd"), ComposerCmd);
    }

    // ------------------------------------------------------------ Linux: the same idea as two small sh scripts
    void WriteUnix(IEnumerable<Site> sites, string defaultBranch, string composerPhar, string composerHome, string binRoot, string etcRoot)
    {
        Atomic(Path.Combine(_dir, "sites.map"), string.Join("\n", sites.Select(s => s.Root.TrimEnd('/') + "|" + s.Branch)) + "\n");
        Atomic(Path.Combine(_dir, "default.php"), defaultBranch + "\n");
        Atomic(Path.Combine(_dir, "paths.sh"),
            $"RS_bin={ShQuote(binRoot)}\nRS_etc={ShQuote(etcRoot)}\nRS_composer={ShQuote(composerPhar)}\nRS_composerhome={ShQuote(composerHome)}\n");
        foreach (var (name, text) in new[] { ("php", PhpSh), ("composer", ComposerSh) })
        {
            var file = Path.Combine(_dir, name);
            Atomic(file, text);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    /// <summary>A value safe inside a POSIX shell script: single quotes, with any single quote inside closed, escaped and reopened.</summary>
    public static string ShQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    const string ShLookup = """
        d=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
        dir=$PWD
        branch=
        while :; do
          if [ -f "$dir/.php-version" ]; then
            branch=$(head -n 1 "$dir/.php-version" | tr -d '\r' | awk '{print $1}')
            [ -n "$branch" ] && break
          fi
          branch=$(awk -F'|' -v d="$dir" '$1 == d { b = $2 } END { print b }' "$d/sites.map")
          [ -n "$branch" ] && break
          [ "$dir" = "/" ] && break
          dir=$(dirname -- "$dir")
        done
        [ -n "$branch" ] || branch=$(head -n 1 "$d/default.php" | tr -d '\r')
        . "$d/paths.sh"
        RS_PHP="$RS_bin/php/$branch/php"
        if [ ! -x "$RS_PHP" ]; then
          echo "Rhapsody Server: PHP $branch is not installed. Install it on the Versions page, or change .php-version." >&2
          exit 127
        fi
        export PHPRC="$RS_etc/php/$branch"
        export PHP_INI_SCAN_DIR=
        """;

    static readonly string PhpSh = "#!/bin/sh\n# Rhapsody Server: runs the PHP that belongs to the folder you are in. Written by Rhapsody Server; edits are overwritten.\n"
        + ShLookup + "\nexec \"$RS_PHP\" \"$@\"\n";

    static readonly string ComposerSh = "#!/bin/sh\n# Rhapsody Server: runs Composer with the PHP that belongs to the folder you are in. Written by Rhapsody Server; edits are overwritten.\n"
        + ShLookup + """

        [ -n "$COMPOSER_HOME" ] || export COMPOSER_HOME="$RS_composerhome"
        if [ ! -f "$RS_composer" ]; then
          echo "Rhapsody Server: Composer is not installed yet. Create or add a site once and it is downloaded." >&2
          exit 127
        fi
        exec "$RS_PHP" "$RS_composer" "$@"

        """;

    /// <summary>Folder as it will be compared in the .cmd: no trailing slash, backslashes (case is ignored by the .cmd).</summary>
    public static string Norm(string path)
    {
        var p = path.Trim().Replace('/', '\\');
        while (p.Length > 3 && p.EndsWith('\\')) p = p[..^1];
        return p;
    }

    /// <summary>What the .cmd would choose for a directory. The real logic is in the .cmd; this mirrors it so it can be tested without Windows.</summary>
    public static string ResolveBranch(string startDir, IReadOnlyList<Site> sites, string defaultBranch, Func<string, string?> readPhpVersionFile)
    {
        var dir = Norm(startDir);
        while (true)
        {
            var v = readPhpVersionFile(dir)?.Trim();
            if (!string.IsNullOrEmpty(v)) return v;
            var hit = sites.FirstOrDefault(s => Norm(s.Root).Equals(dir, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit.Branch;
            var slash = dir.LastIndexOf('\\');
            if (slash < 0) break;
            var parent = slash <= 2 ? dir[..(slash + 1)] : dir[..slash];   // "C:\" stays "C:\"
            if (parent.Equals(dir, StringComparison.OrdinalIgnoreCase) || parent.Length == 0) break;
            dir = parent;
        }
        return defaultBranch;
    }

    static void Atomic(string path, string text)
    {
        // Only rewrite when it changed, so a running terminal isn't disturbed and file times stay quiet.
        if (File.Exists(path) && File.ReadAllText(path) == text) return;
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    // ---------------------------------------------------------------- the scripts
    // Both share the lookup. Written with CRLF endings; no delayed-expansion near %* so arguments containing ! survive.
    const string Lookup = @"
set ""RS_DIR=%CD%""
set ""RS_BRANCH=""
:rs_up
if exist ""%RS_DIR%\.php-version"" (
  set /p RS_BRANCH=<""%RS_DIR%\.php-version""
  if defined RS_BRANCH goto rs_found
)
for /f ""usebackq tokens=1,2 delims=|"" %%A in (""%~dp0sites.map"") do (
  if /i ""%%A""==""%RS_DIR%"" set ""RS_BRANCH=%%B""
)
if defined RS_BRANCH goto rs_found
for %%I in (""%RS_DIR%\.."") do set ""RS_PARENT=%%~fI""
if /i ""%RS_PARENT%""==""%RS_DIR%"" goto rs_default
set ""RS_DIR=%RS_PARENT%""
goto rs_up
:rs_default
set /p RS_BRANCH=<""%~dp0default.php""
:rs_found
for /f ""tokens=1"" %%V in (""%RS_BRANCH%"") do set ""RS_BRANCH=%%V""
for /f ""usebackq tokens=1,* delims=="" %%A in (""%~dp0paths.cfg"") do set ""RS_%%A=%%B""
set ""RS_PHP=%RS_bin%\php\%RS_BRANCH%\php.exe""
if not exist ""%RS_PHP%"" (
  echo Rhapsody Server: PHP %RS_BRANCH% is not installed. Install it on the Versions page, or change .php-version. 1>&2
  exit /b 9009
)
set ""PHPRC=%RS_etc%\php\%RS_BRANCH%""
";

    static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    static readonly string PhpCmd = Crlf(@"@echo off
rem Rhapsody Server: runs the PHP that belongs to the folder you are in. Written by Rhapsody Server; edits are overwritten.
setlocal EnableExtensions DisableDelayedExpansion" + Lookup + @"""%RS_PHP%"" %*
exit /b %ERRORLEVEL%
");

    static readonly string ComposerCmd = Crlf(@"@echo off
rem Rhapsody Server: runs Composer with the PHP that belongs to the folder you are in. Written by Rhapsody Server; edits are overwritten.
setlocal EnableExtensions DisableDelayedExpansion" + Lookup + @"if not defined COMPOSER_HOME set ""COMPOSER_HOME=%RS_composerhome%""
if not exist ""%RS_composer%"" (
  echo Rhapsody Server: Composer is not installed yet. Create or add a site once and it is downloaded. 1>&2
  exit /b 9009
)
""%RS_PHP%"" ""%RS_composer%"" %*
exit /b %ERRORLEVEL%
");
}

/// <summary>Edits a ';'-separated PATH value. Pure, so it is tested without touching the registry.</summary>
public static class PathList
{
    static bool Same(string a, string b) =>
        a.Trim().TrimEnd('\\').Equals(b.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    public static bool Contains(string path, string entry) =>
        path.Split(';', StringSplitOptions.RemoveEmptyEntries).Any(x => Same(x, entry));

    /// <summary>Puts <paramref name="entry"/> first (moving it if it was elsewhere) so it wins over an older PHP further along.</summary>
    public static string Prepend(string path, string entry)
    {
        entry = entry.Trim().TrimEnd('\\');
        var rest = path.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(x => !Same(x, entry));
        return string.Join(';', rest.Prepend(entry));
    }

    public static string Remove(string path, string entry) =>
        string.Join(';', path.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(x => !Same(x, entry)));
}

/// <summary>The current user's PATH: HKCU\Environment on Windows, a marked block in the shell start-up files on Linux. Elsewhere every call is a no-op.</summary>
public static class UserPath
{
    public static bool IsAvailable => OperatingSystem.IsWindows() || Platform.IsLinux;   // the registry only exists on a real Windows

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static IReadOnlyList<string> ProfileFiles => ShellProfile.Files(Home, File.Exists);

    public static bool Contains(string entry)
    {
        if (!IsAvailable) return false;
        if (Platform.IsLinux) return ProfileFiles.Any(f => File.Exists(f) && File.ReadAllText(f) is var t && ShellProfile.Has(t) && t.Contains(entry, StringComparison.Ordinal));
        return PathList.Contains(Read(), entry);
    }

    public static void Add(string entry)
    {
        if (!IsAvailable) return;
        if (Platform.IsLinux)
        {
            foreach (var f in ProfileFiles) File.WriteAllText(f, ShellProfile.Add(File.Exists(f) ? File.ReadAllText(f) : "", entry));
            return;
        }
        Write(PathList.Prepend(Read(), entry));
    }

    public static void Remove(string entry)
    {
        if (!IsAvailable) return;
        if (Platform.IsLinux)
        {
            foreach (var f in ProfileFiles.Where(File.Exists)) File.WriteAllText(f, ShellProfile.Remove(File.ReadAllText(f)));
            return;
        }
        Write(PathList.Remove(Read(), entry));
    }

#pragma warning disable CA1416
    static string Read()
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment");
        return k?.GetValue("Path", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
    }

    static void Write(string value)
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment", writable: true)
                       ?? Microsoft.Win32.Registry.CurrentUser.CreateSubKey("Environment"))
            k.SetValue("Path", value, Microsoft.Win32.RegistryValueKind.ExpandString);   // ExpandString keeps %USERPROFILE%-style entries working
        Broadcast();
    }

    /// <summary>Tells Explorer and new terminals the environment changed, so no log-off is needed.</summary>
    static void Broadcast()
    {
        try { SendMessageTimeout(new IntPtr(0xffff), 0x001A, IntPtr.Zero, "Environment", 0x2, 2000, out _); }
        catch { /* a terminal opened after the next sign-in still gets it */ }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
#pragma warning restore CA1416
}

/// <summary>
/// Linux: the shim folder goes on PATH through a marked block in the shell's start-up files, so removing it later is exact.
/// Pure text edits, tested without touching anyone's home folder.
/// </summary>
public static class ShellProfile
{
    public const string Begin = "# >>> rhapsody-server >>>";
    public const string End = "# <<< rhapsody-server <<<";

    public static bool Has(string text) => text.Contains(Begin, StringComparison.Ordinal);

    /// <summary>The text with exactly one up-to-date block (added, or replaced if it was there).</summary>
    public static string Add(string text, string dir)
    {
        var without = Remove(text);
        var block = $"{Begin}\nexport PATH={CliShims.ShQuote(dir)}\":$PATH\"\n{End}\n";
        // "export PATH='dir'":$PATH" is valid sh: adjacent quoted pieces concatenate.
        return without + (without.Length == 0 || without.EndsWith('\n') ? "" : "\n") + block;
    }

    public static string Remove(string text)
    {
        var a = text.IndexOf(Begin, StringComparison.Ordinal);
        if (a < 0) return text;
        var b = text.IndexOf(End, a, StringComparison.Ordinal);
        if (b < 0) return text;
        var end = b + End.Length;
        if (end < text.Length && text[end] == '\n') end++;
        return text.Remove(a, end - a);
    }

    /// <summary>Files the block goes in: login shells read .profile, the terminals most people open read .bashrc (or .zshrc).</summary>
    public static IReadOnlyList<string> Files(string home, Func<string, bool> exists)
    {
        var l = new List<string> { Path.Combine(home, ".profile"), Path.Combine(home, ".bashrc") };
        if (exists(Path.Combine(home, ".zshrc"))) l.Add(Path.Combine(home, ".zshrc"));
        return l;
    }
}
