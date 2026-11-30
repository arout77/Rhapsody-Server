namespace RhapsodyServer.Core.Web;

/// <summary>
/// The desktop's own "choose a folder" window, for the dashboard's Browse button on Linux: zenity (GNOME, Cinnamon/Mint, XFCE) or kdialog (KDE).
/// Whichever is installed is used; with neither, the button stays hidden and the person types the path.
/// </summary>
public sealed class LinuxFolderPicker : IFolderPicker
{
    /// <summary>The command for the first dialog program that exists, or null. Pure: the program check is passed in.</summary>
    public static (string Exe, string[] Args)? Command(Func<string, bool> programExists, string? initialDir)
    {
        var dir = !string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir) ? initialDir.TrimEnd('/') + "/" : null;
        if (programExists("zenity"))
        {
            var a = new List<string> { "--file-selection", "--directory", "--title=Choose a folder" };
            if (dir != null) a.Add("--filename=" + dir);
            return ("zenity", a.ToArray());
        }
        if (programExists("kdialog"))
            return ("kdialog", new[] { "--getexistingdirectory", dir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "--title", "Choose a folder" });
        return null;
    }

    public static bool IsAvailable => Command(n => Platform.ProgramExists(n), null) != null;

    public async Task<string?> PickAsync(string? initialDir, CancellationToken ct)
    {
        if (Command(n => Platform.ProgramExists(n), initialDir) is not { } cmd) return null;
        var r = await ProcessRunner.RunAsync(cmd.Exe, cmd.Args, timeout: TimeSpan.FromMinutes(10), ct: ct);
        var path = r.Output.Trim();
        return r.Ok && path.Length > 0 && Directory.Exists(path) ? path : null;   // cancelled = non-zero exit = nothing chosen
    }
}
