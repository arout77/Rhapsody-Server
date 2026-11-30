using System.Text;

namespace RhapsodyServer.Core;

/// <param name="DocRoot">PHP site document root, or null for a proxied site.</param>
/// <param name="ProxyTo">host:port to reverse-proxy to (Mailpit UI), or null.</param>
/// <param name="BackPort">&gt; 0: this site is served by the other web server, listening on this local port; the front server proxies to it.</param>
public sealed record SiteSpec(string Domain, string? DocRoot, string? ProxyTo, string Php, bool Https, string CertFile, string KeyFile, int BackPort = 0, int SharePort = 0);

public static class PhpPorts
{
    /// <summary>9000 + major*100 + minor*10: PHP 8.4 workers sit on 9840, 9841...  Readable in netstat.</summary>
    public static int BasePort(string branch)
    {
        var p = branch.Split('.');
        return 9000 + int.Parse(p[0]) * 100 + int.Parse(p[1]) * 10;
    }

    public static IEnumerable<int> Ports(string branch, int workers) =>
        Enumerable.Range(BasePort(branch), Math.Clamp(workers, 1, 10));
}

/// <param name="Extensions">Names of the extensions to switch on ("gd", "mbstring"...). May include "opcache".</param>
/// <param name="LoadOpcacheModule">Emit zend_extension for OPcache. False when it is built into PHP (8.5+).</param>
/// <param name="OpcacheEnabled">Whether OPcache should run.</param>
/// <param name="TriggerValue">The secret the Xdebug profiler waits for (cookie XDEBUG_TRIGGER). Without it Xdebug never profiles.</param>
/// <param name="OutputDir">Where Xdebug writes its cachegrind files.</param>
public sealed record XdebugIniOptions(string TriggerValue, string OutputDir);

/// <param name="PrependFile">The profiler's collector script, run before every PHP script (auto_prepend_file). Null = profiler off.</param>
/// <param name="Xdebug">Load Xdebug in profile-on-trigger mode. Null = not loaded.</param>
/// <param name="LoadFirst">Linux: extensions that other extensions need loaded before them. Debian and Ubuntu ship mysqlnd and pdo as separate files, and mysqli / pdo_mysql fail with "undefined symbol" without them.</param>
public sealed record PhpIniOptions(IReadOnlyList<string> Extensions, bool LoadOpcacheModule, bool OpcacheEnabled = true,
    string? PrependFile = null, XdebugIniOptions? Xdebug = null, bool Linux = false, IReadOnlyList<string>? LoadFirst = null)
{
    /// <summary>The defaults for a PHP version, without looking at the disk: OPcache is a DLL up to 8.4, built in from 8.5.</summary>
    public static PhpIniOptions Default(string branch) =>
        new(PhpExtensions.Defaults(branch), !PhpExtensions.OpcacheIsBuiltIn(branch));
}

/// <param name="Mpm">The process model module to load: "event" (what distros default to).</param>
/// <param name="CompiledIn">Modules this Apache has built in, so there is no .so to load.</param>
public sealed record LinuxApacheOptions(string Mpm, IReadOnlySet<string> CompiledIn);

/// <summary>Pure functions: settings in, config text out. Nothing here touches the disk.</summary>
public static class ConfigWriter
{
    static string F(string p) => Util.Fwd(p);
    static string Up(string branch) => "php_" + branch.Replace('.', '_');

    public const string FastCgiParams = """
        fastcgi_param  SCRIPT_FILENAME    $document_root$fastcgi_script_name;
        fastcgi_param  QUERY_STRING       $query_string;
        fastcgi_param  REQUEST_METHOD     $request_method;
        fastcgi_param  CONTENT_TYPE       $content_type;
        fastcgi_param  CONTENT_LENGTH     $content_length;
        fastcgi_param  SCRIPT_NAME        $fastcgi_script_name;
        fastcgi_param  REQUEST_URI        $request_uri;
        fastcgi_param  DOCUMENT_URI       $document_uri;
        fastcgi_param  DOCUMENT_ROOT      $document_root;
        fastcgi_param  SERVER_PROTOCOL    $server_protocol;
        fastcgi_param  REQUEST_SCHEME     $scheme;
        fastcgi_param  HTTPS              $https if_not_empty;
        fastcgi_param  GATEWAY_INTERFACE  CGI/1.1;
        fastcgi_param  SERVER_SOFTWARE    nginx/$nginx_version;
        fastcgi_param  REMOTE_ADDR        $remote_addr;
        fastcgi_param  REMOTE_PORT        $remote_port;
        fastcgi_param  SERVER_ADDR        $server_addr;
        fastcgi_param  SERVER_PORT        $server_port;
        fastcgi_param  SERVER_NAME        $server_name;
        fastcgi_param  REDIRECT_STATUS    200;
        """;

    /// <summary>For the server that sits behind the front one: HTTPS is known from the header the front adds, not from its own socket.</summary>
    public static readonly string FastCgiParamsBack = FastCgiParams.Replace("$https if_not_empty", "$rs_https if_not_empty");

    // ------------------------------------------------------------------ nginx
    public static string Nginx(Settings s, IReadOnlyList<SiteSpec> sites, string nginxDir, string prefix, string fastcgiFile, bool profiling = false, string? defaultRoot = null, bool browserProbe = false, int backListen = 0, string? tempDir = null, bool subFilter = true)
    {
        var back = backListen > 0;   // true: this nginx is the one behind the front server; plain HTTP on one local port, no logging
        if (back) { profiling = false; defaultRoot = null; sites = sites.Select(x => x with { BackPort = 0 }).ToList(); }   // the sites here are served, not proxied
        var sb = new StringBuilder();
        sb.AppendLine("# Generated by Rhapsody Server. Manual edits are overwritten.");
        sb.AppendLine("worker_processes 1;");
        if (tempDir != null) sb.AppendLine("daemon off;");   // Linux builds fork into the background by default; the supervisor needs the process to stay
        sb.AppendLine($"error_log \"{F(prefix)}/logs/error.log\" warn;");
        sb.AppendLine($"pid \"{F(prefix)}/logs/nginx.pid\";");
        sb.AppendLine("events { worker_connections 1024; }");
        sb.AppendLine("http {");
        sb.AppendLine($"    include \"{F(nginxDir)}/conf/mime.types\";");
        sb.AppendLine("    default_type application/octet-stream;");
        if (profiling)
        {
            sb.AppendLine("    " + RhapsodyServer.Core.Profiling.AccessLogTailer.LogFormatNginx);
            sb.AppendLine($"    access_log \"{F(prefix)}/logs/profile.tsv\" rs_profile;");
        }
        else sb.AppendLine("    access_log off;");
        // A distro's nginx has its temp folders compiled in (/var/lib/nginx/...), which a normal user can't write. Put them under our own folder.
        if (tempDir != null)
            foreach (var t in new[] { "client_body", "proxy", "fastcgi", "uwsgi", "scgi" })
                sb.AppendLine($"    {t}_temp_path \"{F(tempDir)}/{t}\";");
        sb.AppendLine("    client_max_body_size 128m;");
        sb.AppendLine("    server_names_hash_bucket_size 128;");
        sb.AppendLine("    fastcgi_read_timeout 300s;");
        sb.AppendLine("    fastcgi_buffer_size 32k;");
        sb.AppendLine("    fastcgi_buffers 16 16k;");
        sb.AppendLine("    map $http_upgrade $connection_upgrade { default upgrade; '' close; }");
        if (back) sb.AppendLine("    map $http_x_forwarded_proto $rs_https { default \"\"; https on; }");
        // Shared sites get their own server block on the network port. A redirect the app sends to its .test address is turned into
        // the address the phone actually used (the page content is rewritten the same way, with sub_filter, further down).
        var shared = back ? new List<SiteSpec>() : sites.Where(x => x.SharePort > 0).ToList();
        for (var i = 0; i < shared.Count; i++)
        {
            sb.AppendLine($"    map $upstream_http_location $rs_loc_{i} {{");
            sb.AppendLine("        default $upstream_http_location;");
            sb.AppendLine($"        \"~^https?://{shared[i].Domain.Replace(".", "\\.")}(?::\\d+)?(?<rest>/.*)?$\" \"http://$http_host$rest\";");
            sb.AppendLine("    }");
        }

        foreach (var branch in sites.Where(x => x.DocRoot != null && x.BackPort == 0).Select(x => x.Php).Distinct())
        {
            sb.AppendLine($"    upstream {Up(branch)} {{");
            foreach (var port in PhpPorts.Ports(branch, s.PhpWorkersPerVersion))
                sb.AppendLine($"        server 127.0.0.1:{port};");
            sb.AppendLine("    }");
        }

        // First server block = the one nginx uses for any name that matches no site. Without this, that would be phpMyAdmin
        // (the first block in the list), and a mistyped or not-yet-registered site name would silently show phpMyAdmin.
        if (defaultRoot != null)
        {
            var tls = sites.FirstOrDefault(x => x.Https);
            sb.AppendLine("    server {");
            sb.AppendLine($"        listen 127.0.0.1:{s.HttpPort} default_server;");
            if (tls != null)
            {
                sb.AppendLine($"        listen 127.0.0.1:{s.HttpsPort} ssl default_server;");
                sb.AppendLine($"        ssl_certificate \"{F(tls.CertFile)}\";");
                sb.AppendLine($"        ssl_certificate_key \"{F(tls.KeyFile)}\";");
            }
            sb.AppendLine("        server_name _;");
            sb.AppendLine($"        root \"{F(defaultRoot)}\";");
            sb.AppendLine("        error_page 404 /index.html;");
            sb.AppendLine("        location = /index.html { internal; }");
            sb.AppendLine("        location / { return 404; }");
            sb.AppendLine("    }");
        }

        void Block(SiteSpec site, bool lan)
        {
            sb.AppendLine("    server {");
            if (lan)
            {
                // The one extra door: every network address, plain HTTP, private networks only.
                sb.AppendLine($"        listen 0.0.0.0:{site.SharePort};");
                foreach (var r in LanShare.AllowedRanges) sb.AppendLine($"        allow {r};");
                sb.AppendLine("        deny all;");
                if (s.SharePasswordOn)
                {
                    sb.AppendLine("        auth_basic \"Rhapsody Server\";");
                    sb.AppendLine($"        auth_basic_user_file \"{F(prefix)}/share.htpasswd\";");
                }
                if (subFilter)
                {
                    // The app writes absolute links with its own .test address ({{ base_url }}). A phone can't open that, so every one in a
                    // page, stylesheet or script becomes the address the phone used. The longer forms come first so the scheme goes with it.
                    var d = site.Domain;
                    sb.AppendLine("        sub_filter_once off;");
                    sb.AppendLine("        sub_filter_types text/css text/javascript application/javascript application/json image/svg+xml;");
                    sb.AppendLine($"        sub_filter 'https://{d}' 'http://$http_host';");
                    sb.AppendLine($"        sub_filter 'http://{d}' 'http://$http_host';");
                    sb.AppendLine($"        sub_filter '//{d}' '//$http_host';");
                    sb.AppendLine($"        sub_filter 'https:\\/\\/{d}' 'http:\\/\\/$http_host';");
                    sb.AppendLine($"        sub_filter 'http:\\/\\/{d}' 'http:\\/\\/$http_host';");
                    sb.AppendLine($"        sub_filter '\\/\\/{d}' '\\/\\/$http_host';");
                }
            }
            else
            {
                sb.AppendLine($"        listen 127.0.0.1:{(back ? backListen : s.HttpPort)};");
                if (site.Https && !back)
                {
                    sb.AppendLine($"        listen 127.0.0.1:{s.HttpsPort} ssl;");
                    sb.AppendLine("        http2 on;");
                    sb.AppendLine($"        ssl_certificate \"{F(site.CertFile)}\";");
                    sb.AppendLine($"        ssl_certificate_key \"{F(site.KeyFile)}\";");
                }
            }
            sb.AppendLine($"        server_name {site.Domain};");

            if (site.BackPort > 0)
            {
                if (profiling && browserProbe)
                {
                    sb.AppendLine("        location ^~ /__rs/ {");
                    sb.AppendLine($"            proxy_pass http://127.0.0.1:{s.ProbePort};");
                    sb.AppendLine($"            proxy_set_header Host 127.0.0.1:{s.ProbePort};");
                    sb.AppendLine("        }");
                }
                sb.AppendLine("        client_max_body_size 128m;");
                sb.AppendLine("        location / {");
                sb.AppendLine($"            proxy_pass http://127.0.0.1:{site.BackPort};");
                sb.AppendLine("            proxy_http_version 1.1;");
                sb.AppendLine(lan ? $"            proxy_set_header Host {site.Domain};" : "            proxy_set_header Host $host;");   // the other server picks the site by name
                sb.AppendLine("            proxy_set_header X-Forwarded-Proto $scheme;");
                sb.AppendLine("            proxy_set_header X-Forwarded-For $remote_addr;");
                sb.AppendLine("            proxy_set_header Upgrade $http_upgrade;");
                sb.AppendLine("            proxy_set_header Connection $connection_upgrade;");
                sb.AppendLine("            proxy_read_timeout 300s;");
                if (lan)
                {
                    sb.AppendLine("            proxy_set_header Accept-Encoding \"\";");   // so the page can be rewritten
                    sb.AppendLine($"            proxy_redirect ~^https?://{site.Domain.Replace(".", "\\.")}(?::\\d+)?(.*)$ http://$http_host$1;");
                }
                sb.AppendLine("        }");
            }
            else if (site.ProxyTo != null)
            {
                sb.AppendLine("        location / {");
                sb.AppendLine($"            proxy_pass http://{site.ProxyTo};");
                sb.AppendLine("            proxy_http_version 1.1;");
                sb.AppendLine("            proxy_set_header Host $host;");
                sb.AppendLine("            proxy_set_header Upgrade $http_upgrade;");
                sb.AppendLine("            proxy_set_header Connection $connection_upgrade;");
                sb.AppendLine("        }");
            }
            else
            {
                if (profiling && browserProbe)
                {
                    // The browser probe and its beacon live on a tiny local server; going through the site's own address keeps them same-origin.
                    sb.AppendLine("        location ^~ /__rs/ {");
                    sb.AppendLine($"            proxy_pass http://127.0.0.1:{s.ProbePort};");
                    sb.AppendLine($"            proxy_set_header Host 127.0.0.1:{s.ProbePort};");
                    sb.AppendLine("        }");
                }
                sb.AppendLine($"        root \"{F(site.DocRoot!)}\";");
                sb.AppendLine("        index index.php index.html;");
                sb.AppendLine("        location / { try_files $uri $uri/ /index.php?$query_string; }");
                sb.AppendLine("        location ~ \\.php$ {");
                sb.AppendLine($"            include \"{F(fastcgiFile)}\";");
                sb.AppendLine($"            fastcgi_pass {Up(site.Php)};");
                if (lan)
                {
                    sb.AppendLine("            fastcgi_hide_header Location;");
                    sb.AppendLine($"            add_header Location $rs_loc_{shared.IndexOf(site)} always;");
                }
                sb.AppendLine("        }");
                sb.AppendLine("        location ~ /\\.(?!well-known) { deny all; }");
            }
            sb.AppendLine("    }");
        }
        foreach (var site in sites)
        {
            Block(site, lan: false);
            if (site.SharePort > 0 && !back) Block(site, lan: true);
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    // ----------------------------------------------------------------- php-fpm (Linux)
    /// <summary>
    /// One FPM pool on one port, standing in for one php-cgi worker on Windows: a single child, so a worker serves one request at a time
    /// (the profiler matches queries to requests that way), and the environment passes through to PHP.
    /// </summary>
    public static string PhpFpm(string branch, int port, string pidFile, string errorLog) => string.Join('\n', new[]
    {
        "; Generated by Rhapsody Server. Manual edits are overwritten.",
        "[global]",
        $"pid = {F(pidFile)}",
        $"error_log = {F(errorLog)}",
        "daemonize = no",
        $"[php{branch}-{port}]",
        $"listen = 127.0.0.1:{port}",
        "pm = static",
        "pm.max_children = 1",
        "pm.max_requests = 0",
        "clear_env = no",
        "catch_workers_output = yes",
        "decorate_workers_output = no",
        ""
    });

    // ----------------------------------------------------------------- apache
    /// <param name="optionalModules">Modules to load on top of the ones Rhapsody Server's config needs. Null = the defaults.</param>
    public static string Apache(Settings s, IReadOnlyList<SiteSpec> sites, string apacheDir, string prefix, bool profiling = false,
        IReadOnlyCollection<string>? optionalModules = null, string? defaultRoot = null, bool browserProbe = false, int backListen = 0, LinuxApacheOptions? linux = null)
    {
        var back = backListen > 0;   // true: this Apache is the one behind the front server; plain HTTP on one local port, no logging
        if (back) { profiling = false; defaultRoot = null; sites = sites.Select(x => x with { BackPort = 0 }).ToList(); }   // the sites here are served, not proxied
        var sb = new StringBuilder();
        sb.AppendLine("# Generated by Rhapsody Server. Manual edits are overwritten.");
        sb.AppendLine($"ServerRoot \"{F(apacheDir)}\"");
        sb.AppendLine("ServerName localhost");
        sb.AppendLine($"PidFile \"{F(prefix)}/logs/httpd.pid\"");
        sb.AppendLine($"ErrorLog \"{F(prefix)}/logs/error.log\"");
        sb.AppendLine("LogLevel warn");
        if (profiling)
        {
            sb.AppendLine(RhapsodyServer.Core.Profiling.AccessLogTailer.LogFormatApache);
            sb.AppendLine($"CustomLog \"{F(prefix)}/logs/profile.tsv\" rs_profile");
        }
        if (back) sb.AppendLine($"Listen 127.0.0.1:{backListen}");
        else
        {
            sb.AppendLine($"Listen 127.0.0.1:{s.HttpPort}");
            sb.AppendLine($"Listen 127.0.0.1:{s.HttpsPort}");
            foreach (var x in sites.Where(x => x.SharePort > 0)) sb.AppendLine($"Listen 0.0.0.0:{x.SharePort}");
        }
        // Linux: the distro's Apache has the process model as a module too, and compiles some of the usual modules in
        // (a LoadModule for a file that doesn't exist stops Apache). Windows output is unchanged.
        if (linux != null)
        {
            sb.AppendLine($"LoadModule mpm_{linux.Mpm}_module modules/mod_mpm_{linux.Mpm}.so");
            sb.AppendLine($"Mutex \"file:{F(prefix)}/logs\" default");
        }
        foreach (var m in ApacheModuleCatalog.Required.Where(m => linux == null || !linux.CompiledIn.Contains(m)))
            sb.AppendLine(ApacheModuleCatalog.LoadLine(m));
        var optional = ApacheModuleCatalog.Optional(optionalModules ?? ApacheModuleCatalog.Defaults, null).ToList();
        // Proxying between the two servers needs these two, whatever the module list says: headers adds X-Forwarded-Proto on the front,
        // setenvif turns it into HTTPS=on for PHP behind.
        var glue = new List<string>();
        if (back && !optional.Contains("setenvif")) glue.Add("setenvif");
        if (!back && sites.Any(x => x.BackPort > 0) && !optional.Contains("headers")) glue.Add("headers");
        var lanShared = !back && sites.Any(x => x.SharePort > 0);
        if (lanShared)
            foreach (var m in new[] { "filter", "substitute", "headers" })   // rewrites the site's .test links on the shared port
                if (!optional.Contains(m) && !glue.Contains(m) && !ApacheModuleCatalog.Required.Contains(m)) glue.Add(m);
        if (lanShared && s.SharePasswordOn)
            foreach (var m in new[] { "authn_core", "authn_file", "auth_basic", "authz_user" })   // the password prompt for shared sites
                if (!optional.Contains(m) && !ApacheModuleCatalog.Required.Contains(m)) glue.Add(m);
        foreach (var m in optional.Concat(glue).Where(m => linux == null || !linux.CompiledIn.Contains(m)))
            sb.AppendLine(ApacheModuleCatalog.LoadLine(m));
        if (back) sb.AppendLine("SetEnvIf X-Forwarded-Proto \"https\" HTTPS=on");

        // php-cgi is a plain FastCGI server, not PHP-FPM. Without GENERIC, Apache sends SCRIPT_FILENAME as "proxy:fcgi://host:port/..."
        // (which only FPM understands) and php-cgi answers every request with "No input file specified."
        // PHP-FPM (Linux) is the opposite: it wants the FPM form.
        sb.AppendLine(linux != null ? "ProxyFCGIBackendType FPM" : "ProxyFCGIBackendType GENERIC");
        sb.AppendLine($"TypesConfig \"{F(apacheDir)}/conf/mime.types\"");
        sb.AppendLine("DirectoryIndex index.php index.html");
        sb.AppendLine("<Directory />\n    AllowOverride None\n    Require all denied\n</Directory>");
        // Sites can be served from the project root (Rhapsody does), so .env, .htaccess, .git and friends sit inside the web root.
        // Never serve them. (.well-known stays reachable.)
        sb.AppendLine("<FilesMatch \"^\\.\">\n    Require all denied\n</FilesMatch>");
        sb.AppendLine("<DirectoryMatch \"/\\.(?!well-known)\">\n    Require all denied\n</DirectoryMatch>");
        sb.AppendLine($"SSLSessionCache \"shmcb:{F(prefix)}/logs/ssl_scache(512000)\"");

        // Apache talks to the first PHP worker directly. The balancer:// route (SetHandler "proxy:balancer://...") failed on
        // Apache Lounge 2.4.69 for Windows with "AH01144: No protocol handler was valid for the URL /index.php (scheme 'balancer')"
        // before it ever tried to reach PHP, which is a 500 on every page. One direct FastCGI worker is the well-trodden path.
        // (nginx still spreads requests over all the workers.)
        const bool multi = false;
        if (multi)
            foreach (var branch in sites.Where(x => x.DocRoot != null).Select(x => x.Php).Distinct())
            {
                sb.AppendLine($"<Proxy \"balancer://{Up(branch)}\">");
                foreach (var port in PhpPorts.Ports(branch, s.PhpWorkersPerVersion))
                    sb.AppendLine($"    BalancerMember \"fcgi://127.0.0.1:{port}\"");
                sb.AppendLine("</Proxy>");
            }

        // First VirtualHost for a port = Apache's answer for any name that matches no site (see the nginx note above).
        if (defaultRoot != null)
        {
            var dr = F(defaultRoot);
            void DefaultBody()
            {
                sb.AppendLine("    ServerName default.invalid");
                sb.AppendLine($"    DocumentRoot \"{dr}\"");
                sb.AppendLine($"    <Directory \"{dr}\">\n        AllowOverride None\n        Require all granted\n    </Directory>");
                sb.AppendLine("    ErrorDocument 404 /index.html");
            }
            sb.AppendLine($"<VirtualHost 127.0.0.1:{s.HttpPort}>");
            DefaultBody();
            sb.AppendLine("</VirtualHost>");
            if (sites.FirstOrDefault(x => x.Https) is { } tls)
            {
                sb.AppendLine($"<VirtualHost 127.0.0.1:{s.HttpsPort}>");
                sb.AppendLine("    SSLEngine on");
                sb.AppendLine($"    SSLCertificateFile \"{F(tls.CertFile)}\"");
                sb.AppendLine($"    SSLCertificateKeyFile \"{F(tls.KeyFile)}\"");
                DefaultBody();
                sb.AppendLine("</VirtualHost>");
            }
        }

        foreach (var site in sites)
        {
            // On the shared port only: private networks only, plus the password if asked for. Replaces "Require all granted" there.
            void LanRequire(StringBuilder b, string indent)
            {
                var ranges = LanShare.AllowedRangesList(" ");
                if (s.SharePasswordOn)
                {
                    b.AppendLine($"{indent}AuthType Basic");
                    b.AppendLine($"{indent}AuthName \"Rhapsody Server\"");
                    b.AppendLine($"{indent}AuthBasicProvider file");
                    b.AppendLine($"{indent}AuthUserFile \"{F(prefix)}/share.htpasswd\"");
                    b.AppendLine($"{indent}<RequireAll>");
                    b.AppendLine($"{indent}    Require valid-user");
                    b.AppendLine($"{indent}    Require ip {ranges}");
                    b.AppendLine($"{indent}</RequireAll>");
                }
                else b.AppendLine($"{indent}Require ip {ranges}");
            }

            // The app writes absolute links with its own .test address ({{ base_url }}) and redirects to it. A phone can't open that,
            // so on the shared port those become plain /paths on whatever address the phone used. (Apache can't put the request's host
            // into a replacement, which is fine: a link without a host stays on the host it came from.)
            void LanRewrite(StringBuilder b)
            {
                var d = site.Domain.Replace(".", "\\.");
                const string end = "(?![\\w.\\-])(?::\\d+)?";
                b.AppendLine("    RequestHeader unset Accept-Encoding");   // so the page can be rewritten
                b.AppendLine("    AddOutputFilterByType SUBSTITUTE text/html text/css text/javascript application/javascript application/json image/svg+xml");
                b.AppendLine($"    Substitute \"s|https?://{d}{end}(?=/)||i\"");
                b.AppendLine($"    Substitute \"s|https?://{d}{end}|/|i\"");
                b.AppendLine($"    Substitute \"s|//{d}{end}(?=/)||i\"");
                b.AppendLine($"    Substitute \"s|https?:\\\\\\\\/\\\\\\\\/{d}{end}(?=\\\\\\\\/)||i\"");
                b.AppendLine($"    Substitute \"s|https?:\\\\\\\\/\\\\\\\\/{d}{end}|\\\\\\\\/|i\"");
                // Redirects: the table a header lives in depends on who sent it, so edit both.
                foreach (var always in new[] { "", "always " })
                {
                    b.AppendLine($"    Header {always}edit Location \"^https?://{d}{end}(?=/)\" \"\"");
                    b.AppendLine($"    Header {always}edit Location \"^https?://{d}{end}$\" \"/\"");
                }
            }

            void Body(StringBuilder b, bool https, bool lan = false)
            {
                b.AppendLine($"    ServerName {site.Domain}");
                if (lan) LanRewrite(b);
                if (site.BackPort > 0)
                {
                    b.AppendLine("    ProxyPreserveHost On");
                    if (lan) b.AppendLine($"    RequestHeader set Host \"{site.Domain}\"");   // the other server picks the site by name
                    b.AppendLine($"    RequestHeader set X-Forwarded-Proto \"{(https ? "https" : "http")}\"");
                    if (profiling && browserProbe)
                        b.AppendLine($"    ProxyPass \"/__rs/\" \"http://127.0.0.1:{s.ProbePort}/__rs/\"");
                    b.AppendLine($"    ProxyPass \"/\" \"http://127.0.0.1:{site.BackPort}/\"");
                    b.AppendLine($"    ProxyPassReverse \"/\" \"http://127.0.0.1:{site.BackPort}/\"");
                    if (lan) { b.AppendLine("    <Location \"/\">"); LanRequire(b, "        "); b.AppendLine("    </Location>"); }
                    return;
                }
                if (site.ProxyTo != null)
                {
                    b.AppendLine("    ProxyPreserveHost On");
                    b.AppendLine($"    ProxyPass \"/api/events\" \"ws://{site.ProxyTo}/api/events\"");
                    b.AppendLine($"    ProxyPass \"/\" \"http://{site.ProxyTo}/\"");
                    b.AppendLine($"    ProxyPassReverse \"/\" \"http://{site.ProxyTo}/\"");
                    if (lan) { b.AppendLine("    <Location \"/\">"); LanRequire(b, "        "); b.AppendLine("    </Location>"); }
                    return;
                }
                var doc = F(site.DocRoot!);
                var target = multi
                    ? $"balancer://{Up(site.Php)}"
                    : $"fcgi://127.0.0.1:{PhpPorts.BasePort(site.Php)}";
                if (profiling && browserProbe)
                    b.AppendLine($"    ProxyPass \"/__rs/\" \"http://127.0.0.1:{s.ProbePort}/__rs/\"");   // the browser probe + beacon, same-origin
                b.AppendLine($"    DocumentRoot \"{doc}\"");
                b.AppendLine($"    <Directory \"{doc}\">");
                b.AppendLine("        Options FollowSymLinks");
                b.AppendLine("        AllowOverride All");
                if (lan) LanRequire(b, "        "); else b.AppendLine("        Require all granted");
                b.AppendLine("        FallbackResource /index.php");
                b.AppendLine("    </Directory>");
                b.AppendLine("    <FilesMatch \"\\.php$\">");
                // Trailing slash + an explicit SCRIPT_FILENAME: on Windows the file path is "C:/..." with no leading slash, and Apache
                // otherwise glues it onto the port ("DNS lookup failure for: 127.0.0.1:9850c:"). DOCUMENT_ROOT + SCRIPT_NAME is a clean
                // path on every platform, and the same one in the FallbackResource (pretty URL) case.
                b.AppendLine($"        SetHandler \"proxy:{target}/\"");
                b.AppendLine("        ProxyFCGISetEnvIf \"true\" SCRIPT_FILENAME \"%{DOCUMENT_ROOT}%{reqenv:SCRIPT_NAME}\"");
                b.AppendLine("    </FilesMatch>");
            }

            sb.AppendLine($"<VirtualHost 127.0.0.1:{(back ? backListen : s.HttpPort)}>");
            Body(sb, https: false);
            sb.AppendLine("</VirtualHost>");
            if (site.Https && !back)
            {
                sb.AppendLine($"<VirtualHost 127.0.0.1:{s.HttpsPort}>");
                sb.AppendLine("    SSLEngine on");
                sb.AppendLine($"    SSLCertificateFile \"{F(site.CertFile)}\"");
                sb.AppendLine($"    SSLCertificateKeyFile \"{F(site.KeyFile)}\"");
                Body(sb, https: true);
                sb.AppendLine("</VirtualHost>");
            }
            if (site.SharePort > 0 && !back)
            {
                sb.AppendLine($"<VirtualHost *:{site.SharePort}>");
                Body(sb, https: false, lan: true);
                sb.AppendLine("</VirtualHost>");
            }
        }
        return sb.ToString();
    }

    /// <summary>The page shown for a name that no site answers to. Says plainly what is wrong and lists the names that do work.</summary>
    public static string DefaultPageHtml(IEnumerable<string> domains)
    {
        var li = string.Concat(domains.Select(d => $"<li><a href=\"https://{System.Net.WebUtility.HtmlEncode(d)}/\">{System.Net.WebUtility.HtmlEncode(d)}</a></li>"));
        return "<!doctype html><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\"><title>No site here</title>" +
            "<style>body{font:16px/1.5 system-ui,sans-serif;max-width:40rem;margin:4rem auto;padding:0 1rem;color:#222}code{background:#eee;padding:.1em .3em;border-radius:3px}</style>" +
            "<h1>No site is set up for <code id=h>this address</code></h1>" +
            "<p>Rhapsody Server is running, but none of your sites uses this name. Open the Rhapsody Server dashboard, check the Sites page, and make sure the site is listed there.</p>" +
            "<p>Names this server answers to:</p><ul>" + li + "</ul>" +
            "<script>document.getElementById('h').textContent=location.hostname</script>";
    }

    // -------------------------------------------------------------------- php
    /// <param name="o">Which extensions are on and how OPcache is provided. Null = the defaults for this PHP version.</param>
    /// <summary>Everything below this line in php.ini is the person's own and survives every rewrite of the file.</summary>
    public const string PhpIniUserMarker = "; ===== Your settings: lines below this one are kept when Rhapsody Server rewrites this file =====";
    const string PhpIniUserHint = "; Example:\r\n; memory_limit=1G\r\n";

    /// <summary>What the person wrote under <see cref="PhpIniUserMarker"/> in an existing php.ini, or null if the file has no such line (never generated by this version).</summary>
    public static string? ExtractPhpIniUserBlock(string? existing)
    {
        if (existing == null) return null;
        var i = existing.IndexOf(PhpIniUserMarker, StringComparison.Ordinal);
        if (i < 0) return null;
        var nl = existing.IndexOf('\n', i);
        return nl < 0 ? "" : existing[(nl + 1)..];
    }

    public static string PhpIni(string branch, string phpDir, string tmpDir, Settings s, PhpIniOptions? o = null, string? userBlock = null)
    {
        o ??= PhpIniOptions.Default(branch);
        string Ext(string n)
        {
            if (branch == "7.1" && !o.Linux) return $"extension=php_{(n == "gd" ? "gd2" : n)}.dll"; // 7.1 uses prefixed dll names
            return $"extension={n}";
        }

        var exts = o.Extensions.Where(e => e != "opcache").OrderBy(e => e, StringComparer.Ordinal).ToList();
        if (o.LoadFirst is { Count: > 0 } first) exts = first.Concat(exts.Where(e => !first.Contains(e))).ToList();

        var sb = new StringBuilder();
        sb.AppendLine("; Generated by Rhapsody Server. This part is rewritten when you change extensions or PHP versions.");
        sb.AppendLine("; Put your own settings at the bottom, under the \"Your settings\" line: that part is never touched.");
        sb.AppendLine("[PHP]");
        sb.AppendLine("engine=On");
        sb.AppendLine("short_open_tag=Off");
        sb.AppendLine("memory_limit=512M");
        sb.AppendLine("max_execution_time=120");
        sb.AppendLine("max_input_vars=5000");
        sb.AppendLine("error_reporting=E_ALL");
        sb.AppendLine("display_errors=On");
        sb.AppendLine("log_errors=On");
        sb.AppendLine($"error_log=\"{Util.Fwd(tmpDir)}/php_error.log\"");
        sb.AppendLine("file_uploads=On");
        sb.AppendLine("upload_max_filesize=128M");
        sb.AppendLine("post_max_size=128M");
        sb.AppendLine($"upload_tmp_dir=\"{Util.Fwd(tmpDir)}\"");
        sb.AppendLine("allow_url_fopen=On");
        sb.AppendLine("cgi.fix_pathinfo=1");
        sb.AppendLine("cgi.force_redirect=0");
        sb.AppendLine("realpath_cache_size=4096K");   // big win on Windows: path lookups are slow
        sb.AppendLine("realpath_cache_ttl=600");
        sb.AppendLine($"extension_dir=\"{Util.Fwd(phpDir)}/ext\"");
        foreach (var e in exts) sb.AppendLine(Ext(e));
        // PHP 8.5 compiled OPcache into PHP itself: there is no opcache DLL to load, and asking for one is the
        // "Failed loading Zend extension 'opcache'" warning. Only load the module when the file is really there.
        if (o.LoadOpcacheModule) sb.AppendLine(branch == "7.1" && !o.Linux ? "zend_extension=php_opcache.dll" : "zend_extension=opcache");
        // Xdebug after OPcache (Xdebug's own documentation asks for this order).
        if (o.Xdebug != null) sb.AppendLine("zend_extension=xdebug");
        if (o.PrependFile != null) sb.AppendLine($"auto_prepend_file=\"{Util.Fwd(o.PrependFile)}\"");
        sb.AppendLine("[Date]");
        sb.AppendLine($"date.timezone={s.Timezone}");
        sb.AppendLine("[mail function]");
        sb.AppendLine("SMTP=127.0.0.1");
        sb.AppendLine($"smtp_port={s.SmtpPort}");
        sb.AppendLine("sendmail_from=dev@localhost");
        sb.AppendLine("[opcache]");
        sb.AppendLine(o.OpcacheEnabled ? "opcache.enable=1" : "opcache.enable=0");
        sb.AppendLine("opcache.enable_cli=0");
        sb.AppendLine("opcache.memory_consumption=128");
        sb.AppendLine("opcache.interned_strings_buffer=16");
        sb.AppendLine("opcache.max_accelerated_files=20000");
        sb.AppendLine("opcache.validate_timestamps=1");
        sb.AppendLine("opcache.revalidate_freq=1");
        if (o.Xdebug != null)
        {
            // mode=profile + start_with_request=trigger: Xdebug does nothing until a request carries the secret
            // (the profiler's "Profile with Xdebug" button sends it), so ordinary requests run at normal speed.
            sb.AppendLine("[xdebug]");
            sb.AppendLine("xdebug.mode=profile");
            sb.AppendLine("xdebug.start_with_request=trigger");
            sb.AppendLine($"xdebug.trigger_value=\"{o.Xdebug.TriggerValue}\"");
            sb.AppendLine($"xdebug.output_dir=\"{Util.Fwd(o.Xdebug.OutputDir)}\"");
            sb.AppendLine("xdebug.profiler_output_name=cachegrind.out.%p.%r");
            sb.AppendLine("xdebug.log_level=0");
        }
        sb.AppendLine("[Session]");
        sb.AppendLine($"session.save_path=\"{Util.Fwd(tmpDir)}/sessions\"");
        sb.AppendLine("[PHP]");   // reopen the main section so the person's lines below are ordinary PHP settings, not session ones
        sb.AppendLine(PhpIniUserMarker);
        sb.Append(userBlock ?? PhpIniUserHint);
        return sb.ToString();
    }

    /// <summary>
    /// Per-folder PHP settings for the phpMyAdmin folder only (your own sites keep full error reporting).
    /// 8191 = E_ALL without E_DEPRECATED and E_USER_DEPRECATED. Anything still logged goes to php_error.log.
    /// </summary>
    public const string PhpMyAdminUserIni = "; Generated by Rhapsody Server. Manual edits are overwritten.\r\nerror_reporting=8191\r\ndisplay_errors=Off\r\nlog_errors=On\r\n";

    // ---------------------------------------------------------- db / cache / ui
    public static string MyIni(string baseDir, string dataDir, int port, string? socket = null) => $"""
        [mysqld]
        basedir={F(baseDir)}
        datadir={F(dataDir)}
        port={port}{(socket == null ? "" : $"\n        socket={F(socket)}")}
        bind-address=127.0.0.1
        skip-name-resolve
        character-set-server=utf8mb4
        collation-server=utf8mb4_unicode_ci
        max_allowed_packet=64M
        innodb_buffer_pool_size=128M
        innodb_flush_log_at_trx_commit=2
        [client]
        port={port}
        default-character-set=utf8mb4{(socket == null ? "" : $"\n        socket={F(socket)}")}
        """;

    public static string RedisConf(string dataDir, int port) => $"""
        bind 127.0.0.1
        port {port}
        save ""
        appendonly no
        dir {F(dataDir)}
        """;

    /// <summary>phpMyAdmin's config. The first server is the default MariaDB; <paramref name="more"/> adds the extra per-site servers to its server list.</summary>
    public static string PhpMyAdminConfig(string secret, string tmpDir, int dbPort,
        IReadOnlyList<(string Label, int Port)>? more = null, string? label = null)
    {
        static string Block(int i, int port, string? verbose) =>
            (verbose != null ? $"$cfg['Servers'][{i}]['verbose'] = '{verbose.Replace("'", "")}';\n" : "") +
            $"$cfg['Servers'][{i}]['auth_type'] = 'config';\n" +
            $"$cfg['Servers'][{i}]['host'] = '127.0.0.1';\n" +
            $"$cfg['Servers'][{i}]['port'] = {port};\n" +
            $"$cfg['Servers'][{i}]['user'] = 'root';\n" +
            $"$cfg['Servers'][{i}]['password'] = '';\n" +
            $"$cfg['Servers'][{i}]['AllowNoPassword'] = true;\n";

        var sb = new System.Text.StringBuilder();
        sb.Append("<?php\n");
        sb.Append($"$cfg['blowfish_secret'] = '{secret}';\n");
        sb.Append($"$cfg['TempDir'] = '{F(tmpDir)}';\n");
        var hasMore = more is { Count: > 0 };
        sb.Append(Block(1, dbPort, hasMore ? label : null));
        if (hasMore)
        {
            var i = 2;
            foreach (var (l, port) in more!) sb.Append(Block(i++, port, l));
        }
        return sb.ToString().TrimEnd('\n');
    }
}
