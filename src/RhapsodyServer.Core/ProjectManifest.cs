using System.Text.Json;
using System.Text.Json.Serialization;

namespace RhapsodyServer.Core;

/// <summary>
/// <c>rhapsody-server.json</c>: the environment a project needs, kept in the project and committed to Git so every
/// developer who clones it gets the same stack. Rhapsody Server reads it when a folder is added as a site and writes it
/// when a Rhapsody site is created or when the person chooses "Save config".
///
/// Enforced today: php, publicDir, https, extensions. Recorded and checked (a note says when this machine differs):
/// db, web. Unknown fields are kept when the file is rewritten, so hand-added keys survive.
/// </summary>
public sealed class ProjectManifest
{
    public const string FileName = "rhapsody-server.json";
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")] public int Version { get; set; } = CurrentVersion;
    /// <summary>PHP branch, e.g. "8.4".</summary>
    [JsonPropertyName("php")] public string? Php { get; set; }
    /// <summary>Folder served as the web root, relative to the project. "" or absent: the project folder itself.</summary>
    [JsonPropertyName("publicDir")] public string? PublicDir { get; set; }
    [JsonPropertyName("https")] public bool? Https { get; set; }
    /// <summary>PHP extensions the project needs. Added to what is already on for that PHP; never turned off.</summary>
    [JsonPropertyName("extensions")] public List<string>? Extensions { get; set; }
    [JsonPropertyName("db")] public ManifestDb? Db { get; set; }
    [JsonPropertyName("web")] public ManifestWeb? Web { get; set; }
    /// <summary>Other services the project needs running: "redis", "mailpit". Started when the project is added.</summary>
    [JsonPropertyName("services")] public List<string>? Services { get; set; }
    /// <summary>Background processes the project needs. Added to the site switched off: they run commands, so the person turns them on.</summary>
    [JsonPropertyName("workers")] public List<ManifestWorker>? Workers { get; set; }

    public static readonly string[] ServiceNames = { "redis", "mailpit" };

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public sealed class ManifestDb
    {
        /// <summary>"mariadb" (the only engine bundled so far).</summary>
        [JsonPropertyName("engine")] public string? Engine { get; set; }
        /// <summary>Series, e.g. "11.8".</summary>
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    public sealed class ManifestWorker
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        /// <summary>"php rhapsody queue:work". Runs with the site's PHP in the project folder.</summary>
        [JsonPropertyName("command")] public string? Command { get; set; }
        /// <summary>Run again every N seconds (for commands that finish). Absent or 0: keep it running.</summary>
        [JsonPropertyName("every")] public int? Every { get; set; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    public sealed class ManifestWeb
    {
        /// <summary>"nginx" or "apache".</summary>
        [JsonPropertyName("server")] public string? Server { get; set; }
        /// <summary>Apache modules the project needs (only used when the site is served by Apache).</summary>
        [JsonPropertyName("modules")] public List<string>? Modules { get; set; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string PathIn(string projectRoot) => Path.Combine(projectRoot, FileName);

    /// <summary>Parses manifest text. Throws <see cref="ArgumentException"/> with a plain message when it isn't usable.</summary>
    public static ProjectManifest Parse(string json)
    {
        ProjectManifest? m;
        try { m = JsonSerializer.Deserialize<ProjectManifest>(json, ReadOpts); }
        catch (JsonException ex) { throw new ArgumentException($"{FileName} isn't valid JSON: {ex.Message}"); }
        if (m == null) throw new ArgumentException($"{FileName} is empty.");
        if (m.Version > CurrentVersion)
            throw new ArgumentException($"{FileName} is version {m.Version}, but this Rhapsody Server only understands version {CurrentVersion}. Update Rhapsody Server.");
        return m;
    }

    /// <summary>The manifest in a project folder, or null when there isn't one. Throws <see cref="ArgumentException"/> for a broken file.</summary>
    public static ProjectManifest? Load(string projectRoot)
    {
        var path = PathIn(projectRoot);
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
    }

    public string ToJson() => JsonSerializer.Serialize(this, WriteOpts) + Environment.NewLine;

    public void Save(string projectRoot)
    {
        var path = PathIn(projectRoot);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, ToJson());
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Problems that make the manifest unusable (as opposed to differences from this machine, which are only notes).</summary>
    public IReadOnlyList<string> Problems()
    {
        var list = new List<string>();
        if (Php != null && !PhpResolver.SupportedBranches.Contains(Php))
            list.Add($"php \"{Php}\" isn't a version Rhapsody Server offers ({string.Join(", ", PhpResolver.SupportedBranches)}).");
        if (PublicDir != null)
        {
            try { Site.NormalizePublicDir(PublicDir); }
            catch (ArgumentException ex) { list.Add("publicDir: " + ex.Message); }
        }
        if (Db?.Version != null && !Stack.SeriesRx.IsMatch(Db.Version))
            list.Add($"db.version \"{Db.Version}\" must look like 11.4.");
        if (Extensions != null)
            foreach (var e in Extensions.Where(e => !ApacheModuleCatalog.IsValidName(e)))
                list.Add($"extension \"{e}\" isn't a valid extension name.");
        if (Web?.Server != null && !new[] { "nginx", "apache" }.Contains(Web.Server.ToLowerInvariant()))
            list.Add($"web.server \"{Web.Server}\" must be \"nginx\" or \"apache\".");
        if (Web?.Modules != null)
            foreach (var e in Web.Modules.Where(e => !ApacheModuleCatalog.IsValidName(e)))
                list.Add($"web.modules entry \"{e}\" isn't a valid module name.");
        if (Services != null)
            foreach (var s in Services.Where(s => !ServiceNames.Contains((s ?? "").Trim().ToLowerInvariant())))
                list.Add($"services entry \"{s}\" must be one of: {string.Join(", ", ServiceNames)}.");
        if (Workers != null)
        {
            var ws = Workers.Select(w => new SiteWorker { Name = w.Name ?? "", Command = w.Command ?? "", EverySeconds = w.Every ?? 0 }).ToList();
            try { Stack.ValidateWorkers(ws); } catch (ArgumentException ex) { list.Add("workers: " + ex.Message); }
        }
        return list;
    }
}

/// <summary>What applying a manifest to a site did, in plain sentences for the person.</summary>
public sealed record ManifestOutcome(bool Found, IReadOnlyList<string> Notes);
