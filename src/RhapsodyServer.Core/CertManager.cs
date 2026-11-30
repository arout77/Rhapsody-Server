namespace RhapsodyServer.Core;

/// <summary>Thin wrapper around mkcert. One small cert per site: no wildcard-under-TLD browser surprises.</summary>
public sealed class CertManager
{
    readonly ServerPaths _paths;
    readonly string _mkcertExe;

    public CertManager(ServerPaths paths, string mkcertExe) { _paths = paths; _mkcertExe = mkcertExe; }

    public string CertFile(string domain) => Path.Combine(_paths.Certs, domain + ".pem");
    public string KeyFile(string domain) => Path.Combine(_paths.Certs, domain + "-key.pem");

    /// <summary>
    /// Linux: TRUST_STORES=nss puts the CA in the browsers' own certificate database (Chrome, Chromium, Firefox) and needs no root.
    /// mkcert would otherwise call sudo to edit the system store, which can't ask for a password from a background app.
    /// </summary>
    IReadOnlyDictionary<string, string> Env
    {
        get
        {
            var env = new Dictionary<string, string> { ["CAROOT"] = Path.Combine(_paths.Certs, "ca") };
            if (!Platform.IsWindows) env["TRUST_STORES"] = "nss";
            return env;
        }
    }

    public string CaFile => Path.Combine(_paths.Certs, "ca", "rootCA.pem");

    /// <summary>Adds the CA to the system store too (curl, PHP, Node, Java trust it then). pkexec shows the normal graphical password prompt.</summary>
    public static (string Exe, string[] Args, bool Elevate)? SystemTrustCommand(LinuxFamily family, string caPem) => family switch
    {
        LinuxFamily.Debian => ("pkexec", new[] { "sh", "-c", "cp \"$1\" /usr/local/share/ca-certificates/rhapsody-server.crt && update-ca-certificates", "sh", caPem }, false),
        LinuxFamily.Fedora => ("pkexec", new[] { "sh", "-c", "cp \"$1\" /etc/pki/ca-trust/source/anchors/rhapsody-server.pem && update-ca-trust", "sh", caPem }, false),
        _ => null,
    };

    public static string[] IssueArgs(string cert, string key, params string[] names) =>
        new[] { "-cert-file", cert, "-key-file", key }.Concat(names).ToArray();

    public async Task InstallCaAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.Combine(_paths.Certs, "ca"));
        if (!Platform.IsWindows && !Platform.ProgramExists("certutil"))
        {
            // mkcert can still make the CA and certificates; it just can't tell the browsers. Say exactly what to install.
            await ProcessRunner.RunAsync(_mkcertExe, new[] { "-install" }, env: Env, ct: ct);   // creates the CA files; its NSS step is what fails
            var tools = LinuxComponents.InstallCommand(Stack.HostFamily(), LinuxComponents.PackagesFor(Stack.HostFamily(), "tools"));
            throw new InvalidOperationException("Browsers can't be told to trust the local certificates yet: certutil is missing." +
                (tools is { } t ? $"\nPress \"Set up this computer\" on the Services tab, or install it with:\n  sudo {string.Join(' ', t.Args)}\nthen start again." : ""));
        }
        var r = await ProcessRunner.RunAsync(_mkcertExe, new[] { "-install" }, env: Env, ct: ct);
        if (!r.Ok) throw new InvalidOperationException("mkcert -install failed:\n" + r.Output);
        if (!Platform.IsWindows && SystemTrustCommand(Stack.HostFamily(), CaFile) is { } sys)
        {
            try { await Platform.RunElevatedAsync(sys); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* browsers still trust it; curl and PHP just won't until this is allowed */ }
        }
    }

    public async Task EnsureAsync(string domain, CancellationToken ct = default)
    {
        if (File.Exists(CertFile(domain)) && File.Exists(KeyFile(domain))) return;
        var r = await ProcessRunner.RunAsync(_mkcertExe, IssueArgs(CertFile(domain), KeyFile(domain), domain), env: Env, ct: ct);
        if (!r.Ok) throw new InvalidOperationException($"mkcert failed for {domain}:\n{r.Output}");
    }
}
