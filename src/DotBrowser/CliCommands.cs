using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotBrowser.Core.Browser;
using DotBrowser.Core.JavaScript;
using DotBrowser.Core.Network;
using DotBrowser.Protocols.Cdp;
using DotBrowser.Protocols.Http;
using DotBrowser.Protocols.Mcp;
using DotBrowser.Protocols.WebDriver;

namespace DotBrowser.Cli;

internal static class CliCommands
{
    public const string Version = "1.0.0";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            PrintHelp();
            return 0;
        }

        if (args[0] is "--version" or "-v" or "version")
        {
            Console.WriteLine($"dotbrowser {Version}");
            return 0;
        }

        var command = args[0].ToLowerInvariant();
        var rest = args.Length > 1 ? args[1..] : [];

        try
        {
            return command switch
            {
                "fetch" => await RunFetchAsync(rest, FetchMode.Auto).ConfigureAwait(false),
                "markdown" or "md" => await RunFetchAsync(rest, FetchMode.Markdown).ConfigureAwait(false),
                "html" => await RunFetchAsync(rest, FetchMode.Html).ConfigureAwait(false),
                "text" => await RunFetchAsync(rest, FetchMode.Text).ConfigureAwait(false),
                "links" => await RunLinksAsync(rest).ConfigureAwait(false),
                "snapshot" => await RunSnapshotAsync(rest).ConfigureAwait(false),
                "extract" => await RunExtractAsync(rest).ConfigureAwait(false),
                "eval" => await RunEvalAsync(rest).ConfigureAwait(false),
                "screenshot" => await RunScreenshotAsync(rest).ConfigureAwait(false),
                "pdf" => await RunPdfAsync(rest).ConfigureAwait(false),
                "serve" => await RunServeAsync(rest).ConfigureAwait(false),
                "mcp" => await RunMcpAsync(rest).ConfigureAwait(false),
                "tls" => await RunTlsAsync(rest).ConfigureAwait(false),
                _ => UnknownCommand(command)
            };
        }
        catch (CliUsageException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine("Run 'dotbrowser --help' for usage.");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private enum FetchMode
    {
        Auto,
        Html,
        Text,
        Markdown,
        Links,
        Snapshot
    }

    private sealed class CommonOptions
    {
        public int ViewportWidth { get; set; } = 1280;
        public int ViewportHeight { get; set; } = 720;
        public bool JavaScriptEnabled { get; set; } = true;
        public int TimeoutMs { get; set; } = 30_000;
        public string? OutputPath { get; set; }
        public string? StorageStatePath { get; set; }
        public string? ProxyUrl { get; set; }
        public bool BlockPrivateIps { get; set; }
        public bool? AllowFileUrls { get; set; }
        public HashSet<string> BlockedResourceTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Positionals { get; } = [];
        public TlsOptions Tls { get; } = new();
    }

    private static async Task<int> RunFetchAsync(string[] args, FetchMode defaultMode)
    {
        var opts = new CommonOptions();
        var mode = defaultMode;
        var json = false;
        var interactive = false;
        var mainOnly = false;
        var diff = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            switch (arg)
            {
                case "--html": mode = FetchMode.Html; break;
                case "--text": mode = FetchMode.Text; break;
                case "--markdown" or "--md": mode = FetchMode.Markdown; break;
                case "--links": mode = FetchMode.Links; break;
                case "--snapshot": mode = FetchMode.Snapshot; break;
                case "--json": json = true; break;
                case "--interactive": interactive = true; break;
                case "--main-only": mainOnly = true; break;
                case "--diff": diff = true; break;
                default:
                    if (arg.StartsWith('-'))
                        throw new CliUsageException($"Unknown option: {arg}");
                    opts.Positionals.Add(arg);
                    break;
            }
        }

        var url = RequireUrl(opts);
        using var ctx = CreateContext(opts, defaultAllowFileUrls: true);
        try
        {
            var page = await LoadPageAsync(ctx, url, opts).ConfigureAwait(false);

            string output = mode switch
            {
                FetchMode.Html => page.GetHtml(),
                FetchMode.Text => page.GetText(),
                FetchMode.Markdown or FetchMode.Auto => page.ToMarkdown(mainOnly),
                FetchMode.Links => FormatLinks(page, json),
                FetchMode.Snapshot => FormatSnapshot(page, json, interactive, diff),
                _ => page.ToMarkdown(mainOnly)
            };

            await WriteOutputAsync(output, opts.OutputPath).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            SaveStorageState(ctx, opts.StorageStatePath);
        }
    }

    private static async Task<int> RunLinksAsync(string[] args)
    {
        var opts = new CommonOptions();
        var json = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            if (arg == "--json") json = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unknown option: {arg}");
            else opts.Positionals.Add(arg);
        }

        var url = RequireUrl(opts);
        using var ctx = CreateContext(opts, defaultAllowFileUrls: true);
        try
        {
            var page = await LoadPageAsync(ctx, url, opts).ConfigureAwait(false);
            await WriteOutputAsync(FormatLinks(page, json), opts.OutputPath).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            SaveStorageState(ctx, opts.StorageStatePath);
        }
    }

    private static async Task<int> RunSnapshotAsync(string[] args)
    {
        var opts = new CommonOptions();
        var json = false;
        var interactive = false;
        var diff = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            if (arg == "--json") json = true;
            else if (arg == "--interactive") interactive = true;
            else if (arg == "--diff") diff = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unknown option: {arg}");
            else opts.Positionals.Add(arg);
        }

        var url = RequireUrl(opts);
        using var ctx = CreateContext(opts, defaultAllowFileUrls: true);
        try
        {
            var page = await LoadPageAsync(ctx, url, opts).ConfigureAwait(false);
            await WriteOutputAsync(FormatSnapshot(page, json, interactive, diff), opts.OutputPath).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            SaveStorageState(ctx, opts.StorageStatePath);
        }
    }

    private static async Task<int> RunExtractAsync(string[] args)
    {
        var opts = new CommonOptions();
        string? specArg = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            if (arg == "--spec")
            {
                specArg = RequireNext(args, ref i, "--spec");
            }
            else if (arg.StartsWith('-'))
            {
                throw new CliUsageException($"Unknown option: {arg}");
            }
            else
            {
                opts.Positionals.Add(arg);
            }
        }

        var url = RequireUrl(opts);
        if (string.IsNullOrWhiteSpace(specArg))
            throw new CliUsageException("extract requires --spec <json-or-@file>");

        var specJson = specArg.StartsWith('@')
            ? await File.ReadAllTextAsync(specArg[1..]).ConfigureAwait(false)
            : specArg;

        using var ctx = CreateContext(opts, defaultAllowFileUrls: true);
        try
        {
            var page = await LoadPageAsync(ctx, url, opts).ConfigureAwait(false);
            var result = page.Extract(specJson);
            await WriteOutputAsync(result, opts.OutputPath).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            SaveStorageState(ctx, opts.StorageStatePath);
        }
    }

    private static async Task<int> RunEvalAsync(string[] args)
    {
        var opts = new CommonOptions();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            if (arg.StartsWith('-')) throw new CliUsageException($"Unknown option: {arg}");
            opts.Positionals.Add(arg);
        }

        if (opts.Positionals.Count < 2)
            throw new CliUsageException("eval requires <url> <script>");

        var url = opts.Positionals[0];
        var script = opts.Positionals[1];

        using var ctx = CreateContext(opts, defaultAllowFileUrls: true);
        try
        {
            var page = await LoadPageAsync(ctx, url, opts).ConfigureAwait(false);
            var value = page.Evaluate(script);
            string output;
            if (value.Kind is JsValueKind.Object or JsValueKind.Array)
            {
                var node = JsValueToJsonNode(value, []);
                output = node is not null ? node.ToJsonString() : value.ToJsString();
            }
            else
            {
                output = value.ToJsString();
            }

            await WriteOutputAsync(output, opts.OutputPath).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            SaveStorageState(ctx, opts.StorageStatePath);
        }
    }

    private static async Task<int> RunScreenshotAsync(string[] args)
    {
        var opts = new CommonOptions();
        var fullPage = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            if (arg == "--full-page") fullPage = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unknown option: {arg}");
            else opts.Positionals.Add(arg);
        }

        var url = RequireUrl(opts);
        var outPath = string.IsNullOrWhiteSpace(opts.OutputPath) ? "screenshot.png" : opts.OutputPath;

        using var ctx = CreateContext(opts, defaultAllowFileUrls: true);
        try
        {
            var page = await LoadPageAsync(ctx, url, opts).ConfigureAwait(false);
            var png = page.ScreenshotPng(fullPage);
            await File.WriteAllBytesAsync(outPath, png).ConfigureAwait(false);
            Console.WriteLine($"Saved screenshot ({png.Length} bytes) to {outPath}");
            return 0;
        }
        finally
        {
            SaveStorageState(ctx, opts.StorageStatePath);
        }
    }

    private static async Task<int> RunPdfAsync(string[] args)
    {
        var opts = new CommonOptions();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            if (arg.StartsWith('-')) throw new CliUsageException($"Unknown option: {arg}");
            opts.Positionals.Add(arg);
        }

        var url = RequireUrl(opts);
        var outPath = string.IsNullOrWhiteSpace(opts.OutputPath) ? "page.pdf" : opts.OutputPath;

        using var ctx = CreateContext(opts, defaultAllowFileUrls: true);
        try
        {
            var page = await LoadPageAsync(ctx, url, opts).ConfigureAwait(false);
            var pdf = page.PrintPdf();
            await File.WriteAllBytesAsync(outPath, pdf).ConfigureAwait(false);
            Console.WriteLine($"Saved PDF ({pdf.Length} bytes) to {outPath}");
            return 0;
        }
        finally
        {
            SaveStorageState(ctx, opts.StorageStatePath);
        }
    }

    private static async Task<int> RunTlsAsync(string[] args)
    {
        var opts = new CommonOptions();
        var json = false;

        for (var i = 0; i < args.Length; i++)
        {
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            var arg = args[i];
            if (arg == "--json") json = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unknown option for tls: {arg}");
            else opts.Positionals.Add(arg);
        }

        var rawUrl = RequireUrl(opts);
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            throw new CliUsageException($"Invalid URL: {rawUrl}");
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new CliUsageException($"tls command requires an https:// URL (got: {uri.Scheme}://)");

        using var ctx = CreateContext(opts, defaultAllowFileUrls: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(opts.TimeoutMs));
        var info = await ctx.Network.InspectTlsAsync(uri, cts.Token).ConfigureAwait(false);

        if (json)
        {
            var sans = new JsonArray();
            foreach (var s in info.SubjectAlternativeNames) sans.Add((JsonNode?)JsonValue.Create(s));
            var obj = new JsonObject
            {
                ["url"] = uri.AbsoluteUri,
                ["protocol"] = info.Protocol,
                ["cipherSuite"] = info.CipherSuite,
                ["subject"] = info.Subject,
                ["issuer"] = info.Issuer,
                ["notBefore"] = info.NotBefore.ToString("O"),
                ["notAfter"] = info.NotAfter.ToString("O"),
                ["sha256Thumbprint"] = info.Sha256Thumbprint,
                ["subjectAlternativeNames"] = sans,
                ["isValid"] = info.IsValid,
                ["validationError"] = info.ValidationError
            };
            await WriteOutputAsync(FormatIndented(obj), opts.OutputPath).ConfigureAwait(false);
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine($"URL:          {uri.AbsoluteUri}");
            sb.AppendLine($"Protocol:     {info.Protocol}");
            sb.AppendLine($"Cipher Suite: {info.CipherSuite}");
            sb.AppendLine($"Valid:        {info.IsValid}{(info.ValidationError is not null ? $" ({info.ValidationError})" : "")}");
            sb.AppendLine($"Subject:      {info.Subject}");
            sb.AppendLine($"Issuer:       {info.Issuer}");
            sb.AppendLine($"Valid From:   {info.NotBefore:O}");
            sb.AppendLine($"Valid To:     {info.NotAfter:O}");
            sb.AppendLine($"SHA-256:      {info.Sha256Thumbprint}");
            if (info.SubjectAlternativeNames.Count > 0)
                sb.AppendLine($"SANs:         {string.Join(", ", info.SubjectAlternativeNames)}");
            await WriteOutputAsync(sb.ToString(), opts.OutputPath).ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> RunServeAsync(string[] args)
    {
        var opts = new CommonOptions();
        var enableCdp = false;
        var enableWd = false;
        var cdpPort = 9222;
        var wdPort = 4444;
        var host = "127.0.0.1";
        var tlsSelfSigned = false;
        string? tlsCertPath = null;
        string? tlsKeyPath = null;
        string? tlsPassword = null;
        string? authToken = null;

        for (var i = 0; i < args.Length; i++)
        {
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            var arg = args[i];
            switch (arg)
            {
                case "--cdp":
                    enableCdp = true;
                    break;
                case "--webdriver":
                    enableWd = true;
                    break;
                case "--port":
                    cdpPort = ParsePort(RequireNext(args, ref i, "--port"));
                    break;
                case "--wd-port":
                    wdPort = ParsePort(RequireNext(args, ref i, "--wd-port"));
                    break;
                case "--host":
                    host = RequireNext(args, ref i, "--host");
                    break;
                case "--tls-self-signed":
                    tlsSelfSigned = true;
                    break;
                case "--tls-cert":
                    tlsCertPath = RequireNext(args, ref i, "--tls-cert");
                    break;
                case "--tls-key":
                    tlsKeyPath = RequireNext(args, ref i, "--tls-key");
                    break;
                case "--tls-password":
                    tlsPassword = RequireNext(args, ref i, "--tls-password");
                    break;
                case "--auth-token":
                    authToken = RequireNext(args, ref i, "--auth-token");
                    break;
                default:
                    throw new CliUsageException($"Unknown option for serve: {arg}");
            }
        }

        if (!enableCdp && !enableWd)
        {
            enableCdp = true;
            enableWd = true;
        }

        var serverSecurity = BuildServerSecurity(host, tlsSelfSigned, tlsCertPath, tlsKeyPath, tlsPassword, authToken);
        var scheme = serverSecurity.TlsCertificate is not null ? "https" : "http";

        using var shutdownCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };

        var browserOptions = BuildBrowserOptions(opts, defaultAllowFileUrls: false);
        using var cdpContext = CreateContext(opts, defaultAllowFileUrls: false);

        CdpServer? cdpServer = null;
        WebDriverServer? wdServer = null;

        try
        {
            if (enableCdp)
            {
                cdpServer = new CdpServer(host, cdpPort, cdpContext, serverSecurity);
                await cdpServer.StartAsync(shutdownCts.Token).ConfigureAwait(false);
                Console.WriteLine($"CDP listening on {scheme}://{host}:{cdpServer.Port} ({cdpServer.WebSocketUrl})");
            }

            if (enableWd)
            {
                wdServer = new WebDriverServer(host, wdPort, browserOptions, serverSecurity);
                await wdServer.StartAsync(shutdownCts.Token).ConfigureAwait(false);
                Console.WriteLine($"WebDriver listening on {scheme}://{host}:{wdServer.Port}");
            }

            Console.Out.Flush();

            try
            {
                await Task.Delay(Timeout.Infinite, shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Graceful shutdown.
            }
        }
        finally
        {
            SaveStorageState(cdpContext, opts.StorageStatePath);
            if (wdServer is not null) await wdServer.DisposeAsync().ConfigureAwait(false);
            if (cdpServer is not null) await cdpServer.DisposeAsync().ConfigureAwait(false);
            serverSecurity.TlsCertificate?.Dispose();
        }

        return 0;
    }

    private static async Task<int> RunMcpAsync(string[] args)
    {
        var opts = new CommonOptions();
        var useHttp = false;
        var host = "127.0.0.1";
        var port = 3000;
        var tlsSelfSigned = false;
        string? tlsCertPath = null;
        string? tlsKeyPath = null;
        string? tlsPassword = null;
        string? authToken = null;

        for (var i = 0; i < args.Length; i++)
        {
            if (TryConsumeCommonFlag(args, ref i, opts)) continue;
            var arg = args[i];
            switch (arg)
            {
                case "--http":
                    useHttp = true;
                    break;
                case "--port":
                    port = ParsePort(RequireNext(args, ref i, "--port"));
                    break;
                case "--host":
                    host = RequireNext(args, ref i, "--host");
                    break;
                case "--tls-self-signed":
                    tlsSelfSigned = true;
                    break;
                case "--tls-cert":
                    tlsCertPath = RequireNext(args, ref i, "--tls-cert");
                    break;
                case "--tls-key":
                    tlsKeyPath = RequireNext(args, ref i, "--tls-key");
                    break;
                case "--tls-password":
                    tlsPassword = RequireNext(args, ref i, "--tls-password");
                    break;
                case "--auth-token":
                    authToken = RequireNext(args, ref i, "--auth-token");
                    break;
                default:
                    throw new CliUsageException($"Unknown option for mcp: {arg}");
            }
        }

        var serverSecurity = useHttp
            ? BuildServerSecurity(host, tlsSelfSigned, tlsCertPath, tlsKeyPath, tlsPassword, authToken)
            : null;
        var scheme = serverSecurity?.TlsCertificate is not null ? "https" : "http";

        using var shutdownCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };

        using var ctx = CreateContext(opts, defaultAllowFileUrls: false);
        using var server = new McpServer(context: ctx);
        try
        {
            if (useHttp)
            {
                server.HttpStarted += boundPort =>
                {
                    Console.WriteLine($"MCP HTTP listening on {scheme}://{host}:{boundPort}/mcp (health: /health)");
                    Console.Out.Flush();
                };
                await server.RunHttpAsync(host, port, shutdownCts.Token, serverSecurity).ConfigureAwait(false);
            }
            else
            {
                await server.RunAsync(Console.In, Console.Out, shutdownCts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            SaveStorageState(ctx, opts.StorageStatePath);
            serverSecurity?.TlsCertificate?.Dispose();
        }

        return 0;
    }

    private static bool TryConsumeCommonFlag(string[] args, ref int i, CommonOptions opts)
    {
        switch (args[i])
        {
            case "--js":
                opts.JavaScriptEnabled = true;
                return true;

            case "--no-js":
                opts.JavaScriptEnabled = false;
                return true;

            case "--viewport":
            {
                var spec = RequireNext(args, ref i, "--viewport");
                ParseViewport(spec, out var w, out var h);
                opts.ViewportWidth = w;
                opts.ViewportHeight = h;
                return true;
            }

            case "--header":
            {
                var header = RequireNext(args, ref i, "--header");
                var colon = header.IndexOf(':');
                if (colon <= 0)
                    throw new CliUsageException($"Invalid header format '{header}'. Expected 'Key: Value'.");
                opts.Headers[header[..colon].Trim()] = header[(colon + 1)..].Trim();
                return true;
            }

            case "--timeout":
            {
                var msStr = RequireNext(args, ref i, "--timeout");
                if (!int.TryParse(msStr, out var ms) || ms <= 0)
                    throw new CliUsageException($"Invalid timeout value: {msStr}");
                opts.TimeoutMs = ms;
                return true;
            }

            case "--storage-state":
                opts.StorageStatePath = RequireNext(args, ref i, "--storage-state");
                return true;

            case "--proxy":
                opts.ProxyUrl = RequireNext(args, ref i, "--proxy");
                return true;

            case "--block-private-ips":
                opts.BlockPrivateIps = true;
                return true;

            case "--allow-file-urls":
                opts.AllowFileUrls = true;
                return true;

            case "--no-file-urls":
                opts.AllowFileUrls = false;
                return true;

            case "--block-resources":
            {
                var csv = RequireNext(args, ref i, "--block-resources");
                foreach (var item in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    opts.BlockedResourceTypes.Add(item);
                }
                return true;
            }

            case "--ignore-https-errors" or "--insecure" or "-k":
                opts.Tls.IgnoreCertificateErrors = true;
                return true;

            case "--https-only":
                opts.Tls.HttpsOnly = true;
                return true;

            case "--check-revocation":
                opts.Tls.CheckCertificateRevocation = true;
                return true;

            case "--allow-mixed-content":
                opts.Tls.BlockMixedContent = false;
                return true;

            case "--ca-cert":
                opts.Tls.CustomCaBundlePath = RequireNext(args, ref i, "--ca-cert");
                return true;

            case "--client-cert":
                opts.Tls.ClientCertPath = RequireNext(args, ref i, "--client-cert");
                return true;

            case "--client-key":
                opts.Tls.ClientKeyPath = RequireNext(args, ref i, "--client-key");
                return true;

            case "--client-cert-password":
                opts.Tls.ClientCertPassword = RequireNext(args, ref i, "--client-cert-password");
                return true;

            case "--pin-cert":
                opts.Tls.PinnedCertSha256.Add(RequireNext(args, ref i, "--pin-cert"));
                return true;

            case "-o" or "--output":
                opts.OutputPath = RequireNext(args, ref i, args[i]);
                return true;

            default:
                return false;
        }
    }

    private static string RequireUrl(CommonOptions opts)
    {
        if (opts.Positionals.Count == 0)
            throw new CliUsageException("Missing required <url> argument.");
        return opts.Positionals[0];
    }

    private static string RequireNext(string[] args, ref int i, string flag)
    {
        if (i + 1 >= args.Length)
            throw new CliUsageException($"Option '{flag}' requires a value.");
        return args[++i];
    }

    private static void ParseViewport(string value, out int width, out int height)
    {
        var parts = value.Split('x', 'X');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], out width) || width <= 0 ||
            !int.TryParse(parts[1], out height) || height <= 0)
        {
            throw new CliUsageException($"Invalid viewport '{value}'. Expected WxH (e.g. 1280x720).");
        }
    }

    private static int ParsePort(string value)
    {
        if (!int.TryParse(value, out var port) || port < 0 || port > 65535)
            throw new CliUsageException($"Invalid port: {value}");
        return port;
    }

    private static ServerSecurityOptions BuildServerSecurity(
        string host,
        bool tlsSelfSigned,
        string? tlsCertPath,
        string? tlsKeyPath,
        string? tlsPassword,
        string? authToken)
    {
        var security = new ServerSecurityOptions
        {
            AuthToken = string.IsNullOrEmpty(authToken) ? null : authToken,
            ValidateHostHeader = true
        };

        if (!string.IsNullOrWhiteSpace(tlsCertPath))
        {
            security.TlsCertificate = TlsCertificateHelper.LoadServerCertificate(tlsCertPath, tlsKeyPath, tlsPassword);
        }
        else if (tlsSelfSigned)
        {
            security.TlsCertificate = TlsCertificateHelper.GenerateSelfSignedCertificate(host);
        }

        return security;
    }

    private static BrowserOptions BuildBrowserOptions(CommonOptions opts, bool defaultAllowFileUrls)
    {
        var browserOptions = new BrowserOptions
        {
            ViewportWidth = opts.ViewportWidth,
            ViewportHeight = opts.ViewportHeight,
            JavaScriptEnabled = opts.JavaScriptEnabled,
            Timeout = TimeSpan.FromMilliseconds(opts.TimeoutMs),
            AllowFileUrls = opts.AllowFileUrls ?? defaultAllowFileUrls,
            BlockPrivateIps = opts.BlockPrivateIps,
            ProxyUrl = opts.ProxyUrl,
            BlockedResourceTypes = new HashSet<string>(opts.BlockedResourceTypes, StringComparer.OrdinalIgnoreCase),
            Tls = opts.Tls.Clone()
        };
        foreach (var kv in opts.Headers)
        {
            browserOptions.ExtraHeaders[kv.Key] = kv.Value;
        }
        return browserOptions;
    }

    private static BrowserContext CreateContext(CommonOptions opts, bool defaultAllowFileUrls)
    {
        var browserOptions = BuildBrowserOptions(opts, defaultAllowFileUrls);
        var ctx = new BrowserContext(browserOptions);
        if (!string.IsNullOrWhiteSpace(opts.StorageStatePath) && File.Exists(opts.StorageStatePath))
        {
            var json = File.ReadAllText(opts.StorageStatePath);
            ctx.ImportStorageStateJson(json);
        }
        return ctx;
    }

    private static void SaveStorageState(BrowserContext ctx, string? storageStatePath)
    {
        if (string.IsNullOrWhiteSpace(storageStatePath)) return;
        try
        {
            var json = ctx.ExportStorageStateJson();
            File.WriteAllText(storageStatePath, json);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: failed to save storage state to {storageStatePath}: {ex.Message}");
        }
    }

    private static async Task<BrowserPage> LoadPageAsync(BrowserContext ctx, string url, CommonOptions opts)
    {
        var page = ctx.NewPage();
        page.SetViewport(opts.ViewportWidth, opts.ViewportHeight);
        if (opts.Headers.Count > 0)
        {
            page.SetExtraHeaders(opts.Headers);
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(opts.TimeoutMs));
        await page.NavigateAsync(url, cts.Token).ConfigureAwait(false);
        return page;
    }

    private static string FormatLinks(BrowserPage page, bool json)
    {
        var links = page.GetLinks();
        if (json)
        {
            var arr = new JsonArray();
            foreach (var l in links)
            {
                arr.Add((JsonNode?)new JsonObject
                {
                    ["text"] = l.Text,
                    ["href"] = l.Href
                });
            }
            return FormatIndented(arr);
        }

        return string.Join(Environment.NewLine, links.Select(l =>
            string.IsNullOrWhiteSpace(l.Text) ? l.Href : $"{l.Text}\t{l.Href}"));
    }

    private static string FormatSnapshot(BrowserPage page, bool json, bool interactive, bool diff)
    {
        if (diff)
        {
            return page.GetAccessibilitySnapshotDiff(interactive);
        }
        var snap = page.GetAccessibilitySnapshot(interactive);
        return json ? snap.Json : snap.TextTree;
    }

    private static async Task WriteOutputAsync(string content, string? outputPath)
    {
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            await File.WriteAllTextAsync(outputPath, content).ConfigureAwait(false);
        }
        else
        {
            Console.WriteLine(content);
        }
    }

    private static string FormatIndented(JsonNode node)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            node.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static JsonNode? JsValueToJsonNode(JsValue val, HashSet<JsObject> visited)
    {
        switch (val.Kind)
        {
            case JsValueKind.Undefined:
            case JsValueKind.Null:
            case JsValueKind.Function:
            case JsValueKind.NativeFunction:
                return null;
            case JsValueKind.Boolean:
                return JsonValue.Create(val.BooleanValue);
            case JsValueKind.Number:
                return double.IsFinite(val.NumberValue) ? JsonValue.Create(val.NumberValue) : null;
            case JsValueKind.String:
                return JsonValue.Create(val.StringValue ?? string.Empty);
            case JsValueKind.Array:
                if (val.ArrayValue is not { } arr || !visited.Add(arr)) return null;
                try
                {
                    var jsonArr = new JsonArray();
                    foreach (var item in arr.Items) jsonArr.Add(JsValueToJsonNode(item, visited));
                    return jsonArr;
                }
                finally { visited.Remove(arr); }
            case JsValueKind.Object:
                if (val.ObjectValue is not { } jsObj || !visited.Add(jsObj)) return null;
                try
                {
                    var jsonObj = new JsonObject();
                    foreach (var key in jsObj.OwnEnumerableKeys())
                    {
                        var prop = jsObj.GetProperty(key);
                        if (prop.Kind is JsValueKind.Undefined or JsValueKind.Function or JsValueKind.NativeFunction) continue;
                        jsonObj[key] = JsValueToJsonNode(prop, visited);
                    }
                    return jsonObj;
                }
                finally { visited.Remove(jsObj); }
            default:
                return null;
        }
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command: {command}");
        Console.Error.WriteLine("Run 'dotbrowser --help' for usage.");
        return 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"""
            dotbrowser {Version} — NativeAOT headless browser for humans & AI agents

            Usage:
              dotbrowser <command> [options]

            Commands:
              fetch <url>       Fetch a page [--html|--text|--markdown|--links|--snapshot]
                                [--main-only] [--diff] [--js|--no-js] [--viewport WxH]
                                [--header "K: V"] [--timeout ms] [-o file]
              markdown <url>    Convert a page to GitHub-Flavored Markdown [--main-only]
              html <url>        Output page HTML
              text <url>        Output visible page text
              links <url>       Extract links [--json]
              snapshot <url>    Capture accessibility tree [--json] [--interactive] [--diff]
              extract <url>     Structured JSON extraction --spec <json-or-@file>
              eval <url> <js>   Evaluate JavaScript expression on page
              screenshot <url>  Render page to PNG [-o out.png] [--full-page] [--viewport WxH]
              pdf <url>         Render page to PDF [-o out.pdf] [--viewport WxH]
              tls <url>         Inspect TLS protocol, cipher suite, and certificate [--json]
              serve             Start protocol servers [--cdp] [--webdriver]
                                [--port 9222] [--wd-port 4444] [--host 127.0.0.1]
                                [--tls-self-signed | --tls-cert <file> [--tls-key <file>]]
                                [--tls-password <pw>] [--auth-token <token>]
                                (default --no-file-urls; pass --allow-file-urls to enable)
              mcp               Run MCP server over stdio or HTTP
                                [--http] [--port 3000] [--host 127.0.0.1] [--viewport WxH] [--no-js]
                                [--tls-self-signed | --tls-cert <file> [--tls-key <file>]]
                                [--tls-password <pw>] [--auth-token <token>]
                                (default --no-file-urls; pass --allow-file-urls to enable)

            Security, TLS & State Options:
              --storage-state <file>    Load cookies/localStorage on start and save on exit
              --proxy <url>             Route HTTP(S) traffic through a proxy server
              --block-private-ips       Block requests to loopback, RFC1918, and link-local IPs
              --allow-file-urls         Allow file:// URL access (default off for serve/mcp)
              --no-file-urls            Disable file:// URL access
              --block-resources <csv>   Block resource types (e.g. image,stylesheet,script,font,media)
              --ignore-https-errors,-k  Ignore TLS certificate validation errors
              --https-only              Upgrade all http:// URLs to https://
              --ca-cert <pem>           Trust custom root CA certificate bundle (PEM)
              --client-cert <file>      Client certificate for mTLS (PEM or PFX)
              --client-key <file>       Client private key for mTLS (PEM)
              --client-cert-password    Password for PFX/encrypted client certificate
              --pin-cert <sha256>       Pin server certificate SHA-256 thumbprint
              --check-revocation        Enable online certificate revocation checks
              --allow-mixed-content     Allow active http:// subresources on https:// pages

            Global options:
              --version, -v     Print version
              --help, -h        Show this help message
            """);
    }

    private sealed class CliUsageException(string message) : Exception(message);
}
