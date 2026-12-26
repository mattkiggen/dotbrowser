using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotBrowser.Core.Browser;
using DotBrowser.Core.Network;
using DotBrowser.Protocols.Cdp;
using DotBrowser.Protocols.Http;
using DotBrowser.Protocols.Mcp;
using Xunit;

namespace DotBrowser.Tests;

public class TlsAndHttpsTests
{
    [Fact]
    public async Task TlsClient_RejectsSelfSignedByDefault_TrustsCustomCa_SupportsIgnoreAndPinning()
    {
        using var cert = TlsCertificateHelper.GenerateSelfSignedCertificate("127.0.0.1");
        var thumbprint = TlsCertificateHelper.ComputeSha256Thumbprint(cert);

        var pemFile = Path.Combine(Path.GetTempPath(), $"dotbrowser-ca-{Guid.NewGuid():N}.pem");
        await File.WriteAllTextAsync(pemFile, cert.ExportCertificatePem());

        await using var httpsServer = new RawHttpServer(
            "127.0.0.1",
            0,
            async (ctx, ct) =>
            {
                await ctx.SendBytesAsync(
                    200,
                    Encoding.UTF8.GetBytes("<html><head><title>TLS OK</title></head><body><h1>Secure</h1></body></html>"),
                    "text/html; charset=utf-8",
                    ct,
                    new Dictionary<string, string> { ["Strict-Transport-Security"] = "max-age=3600; includeSubDomains" });
            },
            new ServerSecurityOptions { TlsCertificate = cert });
        httpsServer.Start();
        var url = $"https://127.0.0.1:{httpsServer.Port}/";

        try
        {
            // 1. Default strict mode rejects untrusted self-signed cert
            using (var strictCtx = new BrowserContext())
            {
                var page = strictCtx.NewPage();
                await Assert.ThrowsAnyAsync<Exception>(() => page.NavigateAsync(url));
            }

            // 2. IgnoreCertificateErrors allows connection and records IsValid == false
            using (var insecureCtx = new BrowserContext(new BrowserOptions
            {
                Tls = new TlsOptions { IgnoreCertificateErrors = true }
            }))
            {
                var page = insecureCtx.NewPage();
                await page.NavigateAsync(url);
                Assert.Equal(200, page.StatusCode);
                Assert.Equal("TLS OK", page.Title);
                Assert.NotNull(page.TlsInfo);
                Assert.False(page.TlsInfo!.IsValid);
                Assert.Equal(thumbprint, page.TlsInfo.Sha256Thumbprint);
                Assert.Contains("127.0.0.1", page.TlsInfo.SubjectAlternativeNames);
            }

            // 3. Custom CA bundle trusts the exact cert cleanly
            using (var caCtx = new BrowserContext(new BrowserOptions
            {
                Tls = new TlsOptions { CustomCaBundlePath = pemFile }
            }))
            {
                var page = caCtx.NewPage();
                await page.NavigateAsync(url);
                Assert.Equal(200, page.StatusCode);
                Assert.NotNull(page.TlsInfo);
                Assert.True(page.TlsInfo!.IsValid);

                var probed = await caCtx.Network.InspectTlsAsync(new Uri(url));
                Assert.True(probed.IsValid);
                Assert.True(probed.Protocol is "Tls12" or "Tls13", $"Unexpected protocol: {probed.Protocol}");
                Assert.False(string.IsNullOrWhiteSpace(probed.CipherSuite));
            }

            // 4. Certificate pinning: matching pin succeeds, wrong pin fails
            var pinMatchOpts = new TlsOptions { CustomCaBundlePath = pemFile };
            pinMatchOpts.PinnedCertSha256.Add(thumbprint);
            using (var pinnedOk = new BrowserContext(new BrowserOptions { Tls = pinMatchOpts }))
            {
                var resp = await pinnedOk.Network.FetchAsync(url);
                Assert.Equal(200, resp.StatusCode);
            }

            var pinBadOpts = new TlsOptions { CustomCaBundlePath = pemFile };
            pinBadOpts.PinnedCertSha256.Add("0000000000000000000000000000000000000000000000000000000000000000");
            using (var pinnedBad = new BrowserContext(new BrowserOptions { Tls = pinBadOpts }))
            {
                await Assert.ThrowsAnyAsync<Exception>(() => pinnedBad.Network.FetchAsync(url));
            }
        }
        finally
        {
            if (File.Exists(pemFile)) File.Delete(pemFile);
        }
    }

    [Fact]
    public void HstsStore_UpgradesSubdomainsAndEvictsOnMaxAgeZero()
    {
        var store = new HstsStore();
        store.RecordHeader(new Uri("https://example.com/"), "max-age=3600; includeSubDomains", isValidHttps: true);

        Assert.True(store.ShouldUpgrade(new Uri("http://example.com/page")));
        Assert.True(store.ShouldUpgrade(new Uri("http://api.example.com/v1")));
        Assert.Equal("https://api.example.com/v1", store.UpgradeIfRequired(new Uri("http://api.example.com/v1")).AbsoluteUri);
        Assert.False(store.ShouldUpgrade(new Uri("http://other.org/")));

        // Raw IP addresses ignored per RFC 6797
        store.RecordHeader(new Uri("https://127.0.0.1/"), "max-age=3600", isValidHttps: true);
        Assert.False(store.ShouldUpgrade(new Uri("http://127.0.0.1/")));

        // Invalid HTTPS ignored
        store.RecordHeader(new Uri("https://bad.example.org/"), "max-age=3600", isValidHttps: false);
        Assert.False(store.ShouldUpgrade(new Uri("http://bad.example.org/")));

        // max-age=0 evicts
        store.RecordHeader(new Uri("https://example.com/"), "max-age=0", isValidHttps: true);
        Assert.False(store.ShouldUpgrade(new Uri("http://example.com/page")));
    }

    [Fact]
    public async Task Network_BlocksMixedContentAndUpgradesWithHttpsOnlyOrCsp()
    {
        await using var httpSub = new RawHttpServer(
            "127.0.0.1",
            0,
            async (ctx, ct) =>
            {
                await ctx.SendTextAsync(200, "window.mixedRan = true;", "application/javascript", ct);
            });
        httpSub.Start();
        var httpScriptUrl = $"http://127.0.0.1:{httpSub.Port}/app.js";

        using var blockCtx = new BrowserContext(new BrowserOptions
        {
            Tls = new TlsOptions { BlockMixedContent = true }
        });
        var blocked = await blockCtx.Network.FetchAsync(
            httpScriptUrl,
            resourceType: "script",
            initiatorUrl: "https://secure.example/");
        Assert.Equal(0, blocked.StatusCode);
        Assert.Contains("mixed content", blocked.StatusText, StringComparison.OrdinalIgnoreCase);

        using var allowCtx = new BrowserContext(new BrowserOptions
        {
            Tls = new TlsOptions { BlockMixedContent = false }
        });
        var allowed = await allowCtx.Network.FetchAsync(
            httpScriptUrl,
            resourceType: "script",
            initiatorUrl: "https://secure.example/");
        Assert.Equal(200, allowed.StatusCode);

        // HttpsOnly upgrades http:// -> https:// (fails against HTTP-only server)
        using var httpsOnlyCtx = new BrowserContext(new BrowserOptions
        {
            Tls = new TlsOptions { HttpsOnly = true }
        });
        await Assert.ThrowsAnyAsync<Exception>(() => httpsOnlyCtx.Network.FetchAsync(httpScriptUrl));
    }

    [Fact]
    public void CookieStore_HidesHttpOnlyAndSecureFromScript()
    {
        var store = new CookieStore();
        var httpsUri = new Uri("https://secure.example/app");
        var httpUri = new Uri("http://secure.example/app");

        store.SetFromHeader(httpsUri, "sid=secret; HttpOnly; SameSite=Strict");
        store.SetFromHeader(httpsUri, "tok=tls-only; Secure");
        store.SetFromHeader(httpsUri, "theme=dark");

        var httpHeader = store.GetCookieHeader(httpsUri);
        Assert.Contains("sid=secret", httpHeader);
        Assert.Contains("tok=tls-only", httpHeader);
        Assert.Contains("theme=dark", httpHeader);

        var scriptHttps = store.GetScriptCookieHeader(httpsUri);
        Assert.DoesNotContain("sid=", scriptHttps);
        Assert.Contains("tok=tls-only", scriptHttps);
        Assert.Contains("theme=dark", scriptHttps);

        var scriptHttp = store.GetScriptCookieHeader(httpUri);
        Assert.DoesNotContain("sid=", scriptHttp);
        Assert.DoesNotContain("tok=", scriptHttp);
        Assert.Contains("theme=dark", scriptHttp);

        // Script on plain HTTP cannot set a Secure cookie
        store.SetFromHeader(httpUri, "evil=1; Secure", fromScript: true);
        Assert.DoesNotContain(store.GetAllCookies(), c => c.Name == "evil");
    }

    [Fact]
    public async Task CdpServer_SupportsHttpsWssAuthAndHostValidation()
    {
        using var cert = TlsCertificateHelper.GenerateSelfSignedCertificate("127.0.0.1");
        const string token = "dotbrowser-secret-token";

        await using var cdp = new CdpServer(
            "127.0.0.1",
            0,
            security: new ServerSecurityOptions
            {
                TlsCertificate = cert,
                AuthToken = token,
                ValidateHostHeader = true
            });
        await cdp.StartAsync();

        Assert.True(cdp.IsTls);
        Assert.StartsWith("wss://", cdp.WebSocketUrl);

        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        using var http = new HttpClient(handler);
        var baseUrl = $"https://127.0.0.1:{cdp.Port}";

        // 1. Unauthenticated request returns 401
        using var unauth = await http.GetAsync($"{baseUrl}/json/version");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // 2. Foreign Host header (DNS rebinding) returns 403
        using var rebindReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/json/version");
        rebindReq.Headers.Host = "evil.attacker.com";
        rebindReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var rebindResp = await http.SendAsync(rebindReq);
        Assert.Equal(HttpStatusCode.Forbidden, rebindResp.StatusCode);

        // 3. Authenticated request succeeds and returns wss://
        using var authReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/json/version");
        authReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var authResp = await http.SendAsync(authReq);
        Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
        var versionJson = await authResp.Content.ReadAsStringAsync();
        using var versionDoc = JsonDocument.Parse(versionJson);
        var wsUrl = versionDoc.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!;
        Assert.StartsWith("wss://", wsUrl);

        // 4. Authenticated WSS WebSocket works including Security.setIgnoreCertificateErrors
        using var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None);

        var cmd = new JsonObject
        {
            ["id"] = 1,
            ["method"] = "Security.setIgnoreCertificateErrors",
            ["params"] = new JsonObject { ["ignore"] = true }
        };
        var cmdBytes = Encoding.UTF8.GetBytes(cmd.ToJsonString());
        await ws.SendAsync(cmdBytes, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);

        var buf = new byte[4096];
        var recv = await ws.ReceiveAsync(buf, CancellationToken.None);
        var reply = Encoding.UTF8.GetString(buf, 0, recv.Count);
        Assert.Contains("\"id\":1", reply);
        Assert.True(cdp.Context.Network.Tls.IgnoreCertificateErrors);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
    }

    [Fact]
    public async Task McpHttp_SupportsHttpsAuthAndBrowserTlsTool()
    {
        using var cert = TlsCertificateHelper.GenerateSelfSignedCertificate("127.0.0.1");
        const string token = "mcp-secret";

        var portTcs = new TaskCompletionSource<int>();
        using var cts = new CancellationTokenSource();
        using var mcp = new McpServer();
        mcp.HttpStarted += p => portTcs.TrySetResult(p);

        var serverTask = mcp.RunHttpAsync(
            "127.0.0.1",
            0,
            cts.Token,
            new ServerSecurityOptions
            {
                TlsCertificate = cert,
                AuthToken = token
            });

        var port = await portTcs.Task;
        try
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, _, _, _) => true
                }
            };
            using var http = new HttpClient(handler);
            var baseUrl = $"https://127.0.0.1:{port}";

            using var noAuth = await http.GetAsync($"{baseUrl}/health");
            Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);

            using var healthReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/health");
            healthReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var healthResp = await http.SendAsync(healthReq);
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
            var healthJson = await healthResp.Content.ReadAsStringAsync();
            Assert.Contains("\"tools\":26", healthJson);

            var callBody = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"browser_tls","arguments":{}}}""";
            using var callReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/mcp")
            {
                Content = new StringContent(callBody, Encoding.UTF8, "application/json")
            };
            callReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var callResp = await http.SendAsync(callReq);
            Assert.Equal(HttpStatusCode.OK, callResp.StatusCode);
            var callJson = await callResp.Content.ReadAsStringAsync();
            Assert.Contains("isHttps", callJson);
            Assert.Contains("upgradeInsecureRequests", callJson);
        }
        finally
        {
            cts.Cancel();
            try { await serverTask; } catch { }
        }
    }
}
