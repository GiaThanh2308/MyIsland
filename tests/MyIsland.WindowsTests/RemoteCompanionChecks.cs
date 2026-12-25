using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Agents;
using MyIsland.Modules.Remote;
using MyIsland.Modules.Remote.Core;
using MyIsland.Shell;

internal static class RemoteCompanionChecks
{
    sealed class MemorySecretStore : IRemoteSecretStore
    {
        readonly Dictionary<string, byte[]> _map = new(StringComparer.Ordinal);
        public bool TryGet(string key, out byte[] value)
        {
            if (_map.TryGetValue(key, out var raw)) { value = raw.ToArray(); return true; }
            value = [];
            return false;
        }
        public void Set(string key, ReadOnlySpan<byte> value) => _map[key] = value.ToArray();
        public void Delete(string key) => _map.Remove(key);
    }

    sealed class TestFileCatalog(string dataDir, List<RemotePinnedFile> pinned, List<RemoteWhitelistFolder> whitelist, string inbox) : IRemoteFileCatalog
    {
        public string DataDir { get; } = dataDir;
        public IReadOnlyList<RemotePinnedFile> GetPinnedFiles() => pinned;
        public IReadOnlyList<RemoteWhitelistFolder> GetWhitelistFolders() => whitelist;
        public string? GetInboxFolder() => inbox;
    }

    public static void Run()
    {
        VerifyCoreIsWpfFree();
        VerifyNetworkGuard();
        VerifyPathGuard();
        VerifyDpapiSecretStoreRoundtrip();
        VerifyPairingTokensRevokeAndReuseDetection();
        VerifyRateLimiterAndMemoryCap();
        VerifyRemoteWebAssetsAndSecurity().GetAwaiter().GetResult();
        VerifyEndToEndHttpRangeUploadRevokeAndWebSocket().GetAwaiter().GetResult();
        VerifyAgentApprovalsTranscriptAndMergedSessions().GetAwaiter().GetResult();
        VerifyStabilityFixes().GetAwaiter().GetResult();
        VerifyReadOnlyDiagnosticOpensNoPortOrSecrets();
    }

    static void VerifyCoreIsWpfFree()
    {
        var coreDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MyIsland", "Modules", "Remote", "Core"));
        if (!Directory.Exists(coreDir)) return;
        foreach (var file in Directory.EnumerateFiles(coreDir, "*.cs"))
        {
            var text = File.ReadAllText(file);
            Require(!text.Contains("System.Windows", StringComparison.Ordinal), $"{Path.GetFileName(file)} must not reference System.Windows");
            Require(!text.Contains("PresentationFramework", StringComparison.Ordinal), $"{Path.GetFileName(file)} must not reference WPF");
        }
    }

    static void VerifyNetworkGuard()
    {
        Require(RemoteNetworkGuard.TryValidateBind("127.0.0.1", 47831, out var loop, out _) && loop.Equals(IPAddress.Loopback));
        Require(RemoteNetworkGuard.TryValidateBind("100.84.12.34", 47831, out var ts, out _) && RemoteNetworkGuard.IsTailscaleAddress(ts));
        Require(RemoteNetworkGuard.TryValidateBind("fd7a:115c:a1e0::1", 47831, out var ts6, out _) && RemoteNetworkGuard.IsTailscaleAddress(ts6));
        Require(RemoteNetworkGuard.TryValidateBind("127.0.0.1", 0, out _, out _));

        // Forbidden wildcard, public IPs, and reserved Notifications port 47821
        Require(!RemoteNetworkGuard.TryValidateBind("0.0.0.0", 47831, out _, out _));
        Require(!RemoteNetworkGuard.TryValidateBind("::", 47831, out _, out _));
        Require(!RemoteNetworkGuard.TryValidateBind("192.168.1.25", 47831, out _, out _));
        Require(!RemoteNetworkGuard.TryValidateBind("8.8.8.8", 47831, out _, out _));
        Require(!RemoteNetworkGuard.TryValidateBind("127.0.0.1", 47821, out _, out _));
        Require(!RemoteNetworkGuard.TryValidateBind("127.0.0.1", 80, out _, out _));

        // Host & Origin DNS-rebinding protection
        var allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "127.0.0.1", "localhost" };
        Require(RemoteNetworkGuard.IsAllowedHostHeader("127.0.0.1:47831", allow));
        Require(!RemoteNetworkGuard.IsAllowedHostHeader("evil.example:47831", allow));
        Require(RemoteNetworkGuard.IsAllowedOriginHeader(null, allow));
        Require(RemoteNetworkGuard.IsAllowedOriginHeader("http://127.0.0.1:47831", allow));
        Require(!RemoteNetworkGuard.IsAllowedOriginHeader("https://attacker.example", allow));
    }

    static void VerifyPathGuard()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "MyIslandData");
            var wlDir = Path.Combine(temp, "Shared");
            var otherDir = Path.Combine(temp, "Outside");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(wlDir);
            Directory.CreateDirectory(otherDir);

            // Drive roots rejected
            Require(!PathGuard.TryValidateWhitelistRoot(@"C:\", dataDir, out _, out _));
            Require(!PathGuard.TryValidateWhitelistRoot(@"D:\", dataDir, out _, out _));

            // App data dir and its parent rejected
            Require(!PathGuard.TryValidateWhitelistRoot(dataDir, dataDir, out _, out _));
            Require(!PathGuard.TryValidateWhitelistRoot(Path.Combine(dataDir, "remote"), dataDir, out _, out _));
            Require(!PathGuard.TryValidateWhitelistRoot(temp, dataDir, out _, out _));
            Require(!PathGuard.TryValidateWhitelistRoot(PathGuard.DefaultMyIslandDataDir(), dataDir, out _, out _));

            // Credential directories rejected
            var sshDir = Path.Combine(temp, ".ssh");
            Directory.CreateDirectory(sshDir);
            Require(!PathGuard.TryValidateWhitelistRoot(sshDir, dataDir, out _, out _));

            // Valid whitelist folder accepted
            Require(PathGuard.TryValidateWhitelistRoot(wlDir, dataDir, out var canonicalWl, out _));

            // Traversal, ADS, backslash, double encoding, control/bidi, reserved device names blocked
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "../Outside/secret.txt", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "sub/../../Outside/secret.txt", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "%252e%252e/Outside/secret.txt", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, @"..\Outside\secret.txt", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "report.pdf:stream", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "bad\0name.txt", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "bad\u202Etxt", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "CON.txt", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "COM1", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "id_rsa", dataDir, out _, out _, out _));
            Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "cert.pfx", dataDir, out _, out _, out _));

            // Valid relative file inside whitelist succeeds
            var okFile = Path.Combine(wlDir, "hello.txt");
            File.WriteAllText(okFile, "world");
            Require(PathGuard.TryResolveInsideRoot(canonicalWl, "hello.txt", dataDir, out var resolved, out var rel, out _));
            Require(string.Equals(resolved, okFile, StringComparison.OrdinalIgnoreCase) && rel == "hello.txt");

            // Pinned file in MyIsland data dir or credential file blocked
            var secretFile = Path.Combine(dataDir, "remote", "devices.json");
            Require(!PathGuard.IsPinnedFileAllowed(secretFile, dataDir, out _, out _));
            Require(!PathGuard.IsPinnedFileAllowed(Path.Combine(wlDir, "private.key"), dataDir, out _, out _));
            Require(PathGuard.IsPinnedFileAllowed(okFile, dataDir, out _, out _));

            // Upload name sanitization
            Require(PathGuard.SanitizeUploadName("../../CON.txt") == "_CON.txt");
            Require(PathGuard.SanitizeUploadName("a\u202Eb.pdf") == "ab.pdf");
            Require(PathGuard.SanitizeUploadName("...") == "upload");

            // Reparse point (NTFS directory junction) escape blocked
            var junctionPath = Path.Combine(wlDir, "junc_escape");
            if (TryCreateJunction(junctionPath, otherDir))
            {
                File.WriteAllText(Path.Combine(otherDir, "secret.txt"), "nope");
                Require(!PathGuard.TryResolveInsideRoot(canonicalWl, "junc_escape/secret.txt", dataDir, out _, out _, out _));
            }
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static void VerifyDpapiSecretStoreRoundtrip()
    {
        var temp = CreateTempDir();
        try
        {
            var store = new DpapiSecretStore(temp);
            var secret = RandomNumberGenerator.GetBytes(32);
            store.Set("test_pepper", secret);
            Require(store.TryGet("test_pepper", out var loaded));
            Require(loaded.SequenceEqual(secret));
            // Raw file on disk must not contain plaintext bytes.
            var raw = File.ReadAllBytes(Directory.GetFiles(temp, "*.dpapi")[0]);
            Require(!raw.AsSpan().SequenceEqual(secret));
            store.Delete("test_pepper");
            Require(!store.TryGet("test_pepper", out _));
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static void VerifyPairingTokensRevokeAndReuseDetection()
    {
        var temp = CreateTempDir();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var secrets = new MemorySecretStore();
            var tokens = new TokenService(secrets);
            var store = new JsonDeviceStore(Path.Combine(temp, "devices.json"));
            var pairing = new PairingService(tokens, store, now: () => now);

            var info = pairing.OpenPairing("http://127.0.0.1:47831", [RemoteScopes.FilesRead, RemoteScopes.FilesWrite]);
            // Secret must live in #fragment, never query string.
            Require(info.PairingUrl.Contains("/pair#v1.", StringComparison.Ordinal));
            Require(!info.PairingUrl.Contains('?'));

            var parts = info.CompactPayload.Split('.');
            Require(parts.Length == 5 && parts[0] == "v1");
            var pid = parts[1];
            var code = parts[2];

            // Scope ceiling: requesting sessions:start when PC did not allow it must NOT be granted.
            var paired = pairing.CompletePairing(
                new PairCompleteRequest(pid, code, "iPhone Test", null, [RemoteScopes.FilesRead, RemoteScopes.SessionsStart]),
                "127.0.0.1",
                "TEST-PC");
            Require(paired.GrantedScopes.SequenceEqual([RemoteScopes.FilesRead]));

            // Plaintext tokens MUST NOT appear in devices.json!
            var diskJson = File.ReadAllText(store.FilePath);
            Require(!diskJson.Contains(paired.AccessToken, StringComparison.Ordinal));
            Require(!diskJson.Contains(paired.RefreshToken, StringComparison.Ordinal));

            // One-time challenge cannot be reused.
            ExpectApiError(() => pairing.CompletePairing(
                new PairCompleteRequest(pid, code, "Replay", null, null),
                "127.0.0.1",
                "TEST-PC"), RemoteErrorCodes.Gone);

            // Authenticate works with valid scope, fails with missing scope.
            var auth = pairing.Authenticate(paired.AccessToken, RemoteScopes.FilesRead);
            Require(auth.DeviceId == paired.DeviceId);
            ExpectApiError(() => pairing.Authenticate(paired.AccessToken, RemoteScopes.FilesWrite), RemoteErrorCodes.Forbidden);

            // Refresh rotates tokens.
            var rotated = pairing.Refresh(new RefreshRequest(paired.DeviceId, paired.RefreshToken), "127.0.0.1");
            Require(rotated.AccessToken != paired.AccessToken && rotated.RefreshToken != paired.RefreshToken);
            Require(pairing.Authenticate(rotated.AccessToken, RemoteScopes.FilesRead).DeviceId == paired.DeviceId);

            // Reuse of old refresh token revokes the entire device!
            ExpectApiError(() => pairing.Refresh(new RefreshRequest(paired.DeviceId, paired.RefreshToken), "127.0.0.1"), RemoteErrorCodes.Unauthorized);
            ExpectApiError(() => pairing.Authenticate(rotated.AccessToken), RemoteErrorCodes.Unauthorized);

            // Challenge expiry & 3-strike lockout.
            var expInfo = pairing.OpenPairing("http://127.0.0.1:47831");
            var expParts = expInfo.CompactPayload.Split('.');
            now = now.AddSeconds(121);
            ExpectApiError(() => pairing.CompletePairing(
                new PairCompleteRequest(expParts[1], expParts[2], "Late", null, null),
                "127.0.0.1",
                "TEST-PC"), RemoteErrorCodes.Gone);

            var lockInfo = pairing.OpenPairing("http://127.0.0.1:47831");
            var lockParts = lockInfo.CompactPayload.Split('.');
            for (var i = 0; i < 3; i++)
                ExpectApiError(() => pairing.CompletePairing(new PairCompleteRequest(lockParts[1], "wrong", "Brute", null, null), "10.0.0." + i, "TEST-PC"), RemoteErrorCodes.Unauthorized);
            ExpectApiError(() => pairing.CompletePairing(new PairCompleteRequest(lockParts[1], lockParts[2], "AfterLock", null, null), "10.0.0.9", "TEST-PC"), RemoteErrorCodes.Gone);

            // Revoke all rotates pepper and invalidates existing device tokens.
            var info2 = pairing.OpenPairing("http://127.0.0.1:47831");
            var p2 = info2.CompactPayload.Split('.');
            var paired2 = pairing.CompletePairing(new PairCompleteRequest(p2[1], p2[2], "iPad", null, null), "127.0.0.2", "TEST-PC");
            Require(pairing.Authenticate(paired2.AccessToken).DeviceId == paired2.DeviceId);
            pairing.RevokeAll();
            ExpectApiError(() => pairing.Authenticate(paired2.AccessToken), RemoteErrorCodes.Unauthorized);
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static void VerifyRateLimiterAndMemoryCap()
    {
        var now = DateTimeOffset.UtcNow;
        var limiter = new RateLimiter(
            maxPerKey: 3,
            globalMax: 20,
            window: TimeSpan.FromMinutes(1),
            lockout: TimeSpan.FromSeconds(30),
            now: () => now,
            maxBuckets: 16);

        Require(limiter.TryConsume("1.2.3.4", out _));
        Require(limiter.TryConsume("1.2.3.4", out _));
        Require(limiter.TryConsume("1.2.3.4", out _));
        Require(!limiter.TryConsume("1.2.3.4", out var retry) && retry > 0);

        // Spray many unique IPs: bucket count must remain strictly bounded.
        for (var i = 0; i < 100; i++)
            limiter.TryConsume($"10.0.0.{i}", out _);
        Require(limiter.BucketCount <= 16);

        // After window + lockout elapse, sweep removes expired buckets.
        now = now.AddMinutes(2);
        limiter.ForceSweep();
        Require(limiter.BucketCount == 0);
    }

    static async Task VerifyRemoteWebAssetsAndSecurity()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "MyIslandData");
            var devWebDir = Path.Combine(temp, "DevWeb");
            var outsideDir = Path.Combine(temp, "Outside");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(devWebDir);
            Directory.CreateDirectory(outsideDir);
            await File.WriteAllTextAsync(Path.Combine(outsideDir, "secret.txt"), "TOP-SECRET");
            await File.WriteAllTextAsync(Path.Combine(devWebDir, "index.html"), "<!doctype html><title>DEV-OVERRIDE</title>");
            await File.WriteAllTextAsync(Path.Combine(devWebDir, "app.js"), "console.log('dev-ok');");

            // 1. Embedded resources are present and contain no unsafe-inline / unsafe-eval.
            var embeddedAssets = new RemoteWebAssets(devDirProvider: () => null, dataDir: dataDir);
            Require(embeddedAssets.EmbeddedCount >= 6, $"Expected >= 6 embedded RemoteWeb assets, got {embeddedAssets.EmbeddedCount}");
            Require(!RemoteWebAssets.ContentSecurityPolicy.Contains("unsafe-inline", StringComparison.OrdinalIgnoreCase));
            Require(!RemoteWebAssets.ContentSecurityPolicy.Contains("unsafe-eval", StringComparison.OrdinalIgnoreCase));
            Require(RemoteWebAssets.ContentSecurityPolicy.Contains("default-src 'none'", StringComparison.Ordinal));

            var secrets = new MemorySecretStore();
            var tokens = new TokenService(secrets);
            var devices = new JsonDeviceStore(Path.Combine(dataDir, "devices.json"));
            var pairing = new PairingService(tokens, devices);
            var catalog = new TestFileCatalog(dataDir, [], [], Path.Combine(temp, "Inbox"));
            using var files = new FileAccessService(catalog);
            var events = new RemoteEventHub();

            // 2. Embedded HTTP server serves /pair, /, static assets, gzip, CSP, and blocks path traversal.
            using (var server = new RemoteBridgeServer(pairing, devices, files, events, webAssets: embeddedAssets))
            {
                server.Start("127.0.0.1", 0);
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };

                // GET /pair (plain)
                var pairResp = await http.GetAsync("/pair");
                Require(pairResp.StatusCode == HttpStatusCode.OK);
                Require(pairResp.Content.Headers.ContentType?.MediaType == "text/html");
                var csp = string.Join(" ", pairResp.Headers.GetValues("Content-Security-Policy"));
                Require(csp.Contains("script-src 'self'") && !csp.Contains("unsafe-inline"));
                Require(pairResp.Headers.GetValues("X-Frame-Options").Single() == "DENY");
                Require(pairResp.Headers.GetValues("Vary").Contains("Accept-Encoding"));
                var pairHtml = await pairResp.Content.ReadAsStringAsync();
                Require(pairHtml.Contains("MyIsland Remote") && pairHtml.Contains("/app.js") && pairHtml.Contains("/styles.css"));
                Require(!pairHtml.Contains("<script>", StringComparison.OrdinalIgnoreCase));
                Require(!pairHtml.Contains("<style>", StringComparison.OrdinalIgnoreCase));

                // HEAD /pair
                using (var headReq = new HttpRequestMessage(HttpMethod.Head, "/pair"))
                {
                    var headResp = await http.SendAsync(headReq);
                    Require(headResp.StatusCode == HttpStatusCode.OK);
                    Require(headResp.Content.Headers.ContentLength > 0);
                    Require((await headResp.Content.ReadAsByteArrayAsync()).Length == 0);
                }

                // GET /pair with Accept-Encoding: gzip returns valid gzipped payload.
                using (var gzReq = new HttpRequestMessage(HttpMethod.Get, "/pair"))
                {
                    gzReq.Headers.AcceptEncoding.ParseAdd("gzip");
                    var gzResp = await http.SendAsync(gzReq);
                    Require(gzResp.StatusCode == HttpStatusCode.OK);
                    Require(gzResp.Content.Headers.ContentEncoding.Contains("gzip"));
                    var gzBytes = await gzResp.Content.ReadAsByteArrayAsync();
                    using var gzStream = new System.IO.Compression.GZipStream(new MemoryStream(gzBytes), System.IO.Compression.CompressionMode.Decompress);
                    using var sr = new StreamReader(gzStream, Encoding.UTF8);
                    var inflated = await sr.ReadToEndAsync();
                    Require(inflated == pairHtml);
                }

                // Static assets: styles.css, app.js, manifest.json, icon.svg, sw.js
                var cssResp = await http.GetAsync("/styles.css");
                Require(cssResp.StatusCode == HttpStatusCode.OK && cssResp.Content.Headers.ContentType?.MediaType == "text/css");

                var jsResp = await http.GetAsync("/app.js");
                Require(jsResp.StatusCode == HttpStatusCode.OK && jsResp.Content.Headers.ContentType?.MediaType == "application/javascript");

                var manResp = await http.GetAsync("/manifest.json");
                Require(manResp.StatusCode == HttpStatusCode.OK && manResp.Content.Headers.ContentType?.MediaType == "application/json");
                Require((await manResp.Content.ReadAsStringAsync()).Contains("\"start_url\": \"/pair\""));

                var iconResp = await http.GetAsync("/icon.svg");
                Require(iconResp.StatusCode == HttpStatusCode.OK && iconResp.Content.Headers.ContentType?.MediaType == "image/svg+xml");

                var swResp = await http.GetAsync("/sw.js");
                Require(swResp.StatusCode == HttpStatusCode.OK && swResp.Headers.GetValues("Service-Worker-Allowed").Single() == "/");
                var swText = await swResp.Content.ReadAsStringAsync();
                Require(swText.Contains("authorization") && swText.Contains("token") && swText.Contains("transcript"));

                // Path traversal & encoded traversal & ADS must be rejected with 403.
                foreach (var bad in new[] { "/../Outside/secret.txt", "/%2e%2e/Outside/secret.txt", "/%252e%252e/Outside/secret.txt", "/app.js:ads", "/sub\\app.js" })
                {
                    var badStatus = await SendRawGetStatusAsync(server.BoundPort, bad);
                    Require(badStatus == 403, $"Expected 403 for {bad}, got {badStatus}");
                }

                // Disallowed extension & missing asset return 404.
                Require((await http.GetAsync("/secret.txt")).StatusCode == HttpStatusCode.NotFound);
                Require((await http.GetAsync("/missing.js")).StatusCode == HttpStatusCode.NotFound);
            }

            // 3. MYISLAND_REMOTEWEB_DIR dev override serves updated files and still blocks traversal.
            var prevEnv = Environment.GetEnvironmentVariable(RemoteWebAssets.DevDirEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(RemoteWebAssets.DevDirEnvVar, devWebDir);
                var devAssets = new RemoteWebAssets(dataDir: dataDir);
                using var devServer = new RemoteBridgeServer(pairing, devices, files, events, webAssets: devAssets);
                devServer.Start("127.0.0.1", 0);
                using var devHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{devServer.BoundPort}") };

                var devPair = await devHttp.GetAsync("/pair");
                Require(devPair.StatusCode == HttpStatusCode.OK);
                Require(devPair.Headers.GetValues("X-Remote-Web-Source").Single() == "dev");
                Require((await devPair.Content.ReadAsStringAsync()).Contains("DEV-OVERRIDE"));

                var devJs = await devHttp.GetAsync("/app.js");
                Require(devJs.StatusCode == HttpStatusCode.OK && (await devJs.Content.ReadAsStringAsync()).Contains("dev-ok"));

                Require(await SendRawGetStatusAsync(devServer.BoundPort, "/../Outside/secret.txt") == 403);
                Require((await devHttp.GetAsync("/styles.css")).StatusCode == HttpStatusCode.NotFound);

                // Forbidden dev dir (%LocalAppData%\MyIsland) fails closed with 403.
                Environment.SetEnvironmentVariable(RemoteWebAssets.DevDirEnvVar, PathGuard.DefaultMyIslandDataDir());
                Require((await devHttp.GetAsync("/pair")).StatusCode == HttpStatusCode.Forbidden);
            }
            finally
            {
                Environment.SetEnvironmentVariable(RemoteWebAssets.DevDirEnvVar, prevEnv);
            }
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static async Task<int> SendRawGetStatusAsync(int port, string rawTarget)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        await using var s = client.GetStream();
        var req = Encoding.ASCII.GetBytes($"GET {rawTarget} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
        await s.WriteAsync(req);
        var buf = new byte[256];
        var n = await s.ReadAsync(buf);
        var line = Encoding.ASCII.GetString(buf, 0, n);
        var parts = line.Split(' ');
        return parts.Length >= 2 && int.TryParse(parts[1], out var code) ? code : 0;
    }

    static async Task VerifyEndToEndHttpRangeUploadRevokeAndWebSocket()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "MyIslandData");
            var wlDir = Path.Combine(temp, "Vault");
            var inboxDir = Path.Combine(temp, "Inbox");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(wlDir);
            Directory.CreateDirectory(inboxDir);

            // Create a pinned file & a whitelist file (plus a hidden denied .key file that must never be listed).
            var sampleBytes = Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-range-test-payload!");
            var pinnedPath = Path.Combine(temp, "pinned_doc.txt");
            await File.WriteAllBytesAsync(pinnedPath, sampleBytes);
            var vaultPath = Path.Combine(wlDir, "vault_file.bin");
            await File.WriteAllBytesAsync(vaultPath, sampleBytes);
            await File.WriteAllTextAsync(Path.Combine(wlDir, "secret.key"), "should-be-hidden");

            var wlRootId = FileAccessService.ComputeWhitelistRootId(wlDir);
            var catalog = new TestFileCatalog(
                dataDir,
                [new RemotePinnedFile(pinnedPath)],
                [new RemoteWhitelistFolder(wlRootId, "Vault", wlDir)],
                inboxDir);

            var secrets = new MemorySecretStore();
            var tokens = new TokenService(secrets);
            var deviceStore = new JsonDeviceStore(Path.Combine(dataDir, "remote", "devices.json"));
            var pairing = new PairingService(tokens, deviceStore);
            var history = new RemoteTransferHistory(Path.Combine(dataDir, "remote", "transfers.json"));
            using var files = new FileAccessService(catalog, history);
            var events = new RemoteEventHub();
            using var server = new RemoteBridgeServer(pairing, deviceStore, files, events, () => "TEST-PC");
            server.Start("127.0.0.1", 0);

            var baseUrl = server.ActiveBaseUrl!;
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // 1. Health endpoint (public, minimal)
            var healthResp = await http.GetAsync("/api/v1/health");
            Require(healthResp.StatusCode == HttpStatusCode.OK);
            var healthJson = await healthResp.Content.ReadAsStringAsync();
            Require(healthJson.Contains("\"status\":\"ok\"") && !healthJson.Contains(temp, StringComparison.OrdinalIgnoreCase));

            // 2. Unauthorized without token
            var unauth = await http.GetAsync("/api/v1/files/roots");
            Require(unauth.StatusCode == HttpStatusCode.Unauthorized);

            // 3. Pair device via REST
            var pairInfo = pairing.OpenPairing(baseUrl, RemoteScopes.All);
            var parts = pairInfo.CompactPayload.Split('.');
            var pairBody = new StringContent(
                RemoteJson.Serialize(new PairCompleteRequest(parts[1], parts[2], "iPhone E2E", null, RemoteScopes.All.ToList())),
                Encoding.UTF8,
                "application/json");
            var pairResp = await http.PostAsync("/api/v1/pair/complete", pairBody);
            Require(pairResp.StatusCode == HttpStatusCode.Created);
            var pairResult = JsonSerializer.Deserialize<PairCompleteResponse>(await pairResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pairResult.AccessToken);

            // 4. List roots & entries (opaque handles, no OS paths leaked, .key hidden)
            var roots = JsonSerializer.Deserialize<FileRootsResponse>(await http.GetStringAsync("/api/v1/files/roots"), RemoteJson.Relaxed)!;
            Require(roots.InboxEnabled && roots.Roots.Count == 2);

            var trayEntries = JsonSerializer.Deserialize<FileEntriesResponse>(await http.GetStringAsync("/api/v1/files/roots/tray/entries"), RemoteJson.Relaxed)!;
            Require(trayEntries.Entries.Count == 1 && trayEntries.Entries[0].Handle.StartsWith("fh_"));
            var handle = trayEntries.Entries[0].Handle;
            var etag = trayEntries.Entries[0].Etag;

            var wlEntriesJson = await http.GetStringAsync($"/api/v1/files/roots/{wlRootId}/entries");
            Require(!wlEntriesJson.Contains("secret.key", StringComparison.OrdinalIgnoreCase));
            Require(!wlEntriesJson.Contains(wlDir, StringComparison.OrdinalIgnoreCase));

            // Traversal via HTTP rejected
            var travResp = await http.GetAsync($"/api/v1/files/roots/{wlRootId}/entries?path=../MyIslandData");
            Require(travResp.StatusCode == HttpStatusCode.Forbidden);

            // 5. HTTP Range + ETag + If-Range + If-Match + 416
            using (var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/pull/{handle}"))
            {
                rangeReq.Headers.TryAddWithoutValidation("Range", "bytes=10-19");
                rangeReq.Headers.TryAddWithoutValidation("If-Range", etag);
                using var r = await http.SendAsync(rangeReq);
                Require(r.StatusCode == HttpStatusCode.PartialContent);
                Require(r.Content.Headers.ContentRange?.ToString() == $"bytes 10-19/{sampleBytes.Length}");
                var slice = await r.Content.ReadAsByteArrayAsync();
                Require(slice.SequenceEqual(sampleBytes[10..20]));
            }

            // If-Range mismatch -> 200 full file
            using (var staleRangeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/pull/{handle}"))
            {
                staleRangeReq.Headers.TryAddWithoutValidation("Range", "bytes=0-4");
                staleRangeReq.Headers.TryAddWithoutValidation("If-Range", "\"stale-etag\"");
                using var r = await http.SendAsync(staleRangeReq);
                Require(r.StatusCode == HttpStatusCode.OK);
                Require((await r.Content.ReadAsByteArrayAsync()).SequenceEqual(sampleBytes));
            }

            // If-Match mismatch -> 412 Precondition Failed
            using (var matchReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/pull/{handle}"))
            {
                matchReq.Headers.TryAddWithoutValidation("If-Match", "\"wrong-etag\"");
                using var r = await http.SendAsync(matchReq);
                Require(r.StatusCode == HttpStatusCode.PreconditionFailed);
            }

            // Out-of-bounds range -> 416 Range Not Satisfiable
            using (var badRangeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/pull/{handle}"))
            {
                badRangeReq.Headers.TryAddWithoutValidation("Range", "bytes=9999-");
                using var r = await http.SendAsync(badRangeReq);
                Require(r.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable);
            }

            // 6. Resumable bitmap upload (out-of-order + idempotent retry + 409 missing chunk + SHA-256 verify)
            var uploadPayload = RandomNumberGenerator.GetBytes(150_000); // > 2 x 64KB chunks
            var uploadSha = Convert.ToHexStringLower(SHA256.HashData(uploadPayload));
            const int chunkSize = 64 * 1024;

            var createResp = await http.PostAsync("/api/v1/inbox/uploads", new StringContent(
                RemoteJson.Serialize(new CreateUploadRequest("resume_test.bin", uploadPayload.Length, chunkSize, uploadSha, "cu_1")),
                Encoding.UTF8,
                "application/json"));
            Require(createResp.StatusCode == HttpStatusCode.Created);
            var created = JsonSerializer.Deserialize<CreateUploadResponse>(await createResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;

            // Upload chunk 2 FIRST (out of order)
            var c2 = uploadPayload[(chunkSize * 2)..];
            using (var r = await http.PutAsync($"/api/v1/inbox/uploads/{created.UploadId}/parts?offset={chunkSize * 2}&index=2", new ByteArrayContent(c2)))
                Require(r.StatusCode == HttpStatusCode.OK);

            // Commit before chunks 0 and 1 must return 409 Conflict with missing_chunks
            var premature = await http.PostAsync($"/api/v1/inbox/uploads/{created.UploadId}/commit", null);
            Require(premature.StatusCode == HttpStatusCode.Conflict);
            Require((await premature.Content.ReadAsStringAsync()).Contains("missing_chunks"));

            // Upload chunk 0 and retry chunk 0 idempotently
            var c0 = uploadPayload[..chunkSize];
            using (var r = await http.PutAsync($"/api/v1/inbox/uploads/{created.UploadId}/parts?offset=0&index=0", new ByteArrayContent(c0)))
                Require(r.StatusCode == HttpStatusCode.OK);
            using (var r = await http.PutAsync($"/api/v1/inbox/uploads/{created.UploadId}/parts?offset=0&index=0", new ByteArrayContent(c0)))
                Require(r.StatusCode == HttpStatusCode.OK);

            var status = JsonSerializer.Deserialize<UploadStatusResponse>(
                await http.GetStringAsync($"/api/v1/inbox/uploads/{created.UploadId}"),
                RemoteJson.Relaxed)!;
            Require(status.ReceivedChunks.SequenceEqual([0, 2]));
            Require(status.BytesReceivedContiguous == chunkSize);
            Require(!status.Complete);

            // Upload chunk 1 and commit -> 201 Created + file matches byte-for-byte
            var c1 = uploadPayload[chunkSize..(chunkSize * 2)];
            using (var r = await http.PutAsync($"/api/v1/inbox/uploads/{created.UploadId}/parts?offset={chunkSize}&index=1", new ByteArrayContent(c1)))
                Require(r.StatusCode == HttpStatusCode.OK);

            var commitResp = await http.PostAsync($"/api/v1/inbox/uploads/{created.UploadId}/commit", null);
            Require(commitResp.StatusCode == HttpStatusCode.Created);
            var committed = JsonSerializer.Deserialize<CommitUploadResponse>(await commitResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;
            Require(committed.Sha256 == uploadSha && committed.Size == uploadPayload.Length);
            Require((await File.ReadAllBytesAsync(Path.Combine(inboxDir, committed.SavedName))).SequenceEqual(uploadPayload));

            // 7. Transfer history recorded both pull and upload
            Require(history.GetAll().Count >= 2);

            // 8. Phase 3 placeholder returns 503 desktop_offline
            var approvals = await http.GetAsync("/api/v1/approvals");
            Require(approvals.StatusCode == HttpStatusCode.ServiceUnavailable);
            Require((await approvals.Content.ReadAsStringAsync()).Contains(RemoteErrorCodes.DesktopOffline));

            // 9. WebSocket v1 rejects query string token, authenticates via first frame, answers ping
            await VerifyWebSocketV1Async(server.BoundPort, pairResult.AccessToken);

            // 10. Revoking device immediately invalidates its Bearer token
            var revokeResp = await http.DeleteAsync($"/api/v1/devices/{pairResult.DeviceId}");
            Require(revokeResp.StatusCode == HttpStatusCode.NoContent);
            var afterRevoke = await http.GetAsync("/api/v1/files/roots");
            Require(afterRevoke.StatusCode == HttpStatusCode.Unauthorized);
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static async Task VerifyWebSocketV1Async(int port, string accessToken)
    {
        // Token in query string must be refused with 400
        using (var rawBad = new TcpClient())
        {
            await rawBad.ConnectAsync("127.0.0.1", port);
            await using var s = rawBad.GetStream();
            var req = Encoding.ASCII.GetBytes(
                $"GET /ws/v1?access_token={accessToken} HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\n" +
                $"Upgrade: websocket\r\n" +
                $"Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
                $"Sec-WebSocket-Version: 13\r\n\r\n");
            await s.WriteAsync(req);
            var buf = new byte[512];
            var n = await s.ReadAsync(buf);
            Require(Encoding.ASCII.GetString(buf, 0, n).StartsWith("HTTP/1.1 400 "));
        }

        // Valid upgrade + auth first frame -> auth.ok + ping -> pong
        using (var raw = new TcpClient())
        {
            await raw.ConnectAsync("127.0.0.1", port);
            await using var s = raw.GetStream();
            var req = Encoding.ASCII.GetBytes(
                $"GET /ws/v1 HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\n" +
                $"Upgrade: websocket\r\n" +
                $"Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
                $"Sec-WebSocket-Version: 13\r\n\r\n");
            await s.WriteAsync(req);
            var hs = new byte[512];
            var hsLen = await s.ReadAsync(hs);
            Require(Encoding.ASCII.GetString(hs, 0, hsLen).StartsWith("HTTP/1.1 101 "));

            await SendMaskedTextAsync(s, RemoteJson.Serialize(new
            {
                v = 1,
                type = "auth",
                id = "c1",
                payload = new { access_token = accessToken, last_seq = 0, subscriptions = new[] { "files" } },
            }));
            var authOk = await ReadServerTextAsync(s);
            Require(authOk.Contains("\"type\":\"auth.ok\""), $"Expected auth.ok, got: {authOk}");

            // Because last_seq=0, server replays the file.transfer event from step 6.
            var replayed = await ReadServerTextAsync(s);
            Require(replayed.Contains("\"type\":\"file.transfer\""), $"Expected replayed file.transfer, got: {replayed}");

            await SendMaskedTextAsync(s, RemoteJson.Serialize(new { v = 1, type = "ping", payload = new { client_ts = "t0" } }));
            var pong = await ReadServerTextAsync(s);
            Require(pong.Contains("\"type\":\"pong\""), $"Expected pong, got: {pong}");

            // RFC 6455 control frame Ping (0x09) must receive Pong (0x0A) with identical payload.
            var pingPayload = Encoding.UTF8.GetBytes("ios-keepalive-42");
            await SendMaskedFrameAsync(s, 0x89, pingPayload);
            var (ctrlOpcode, ctrlPayload) = await ReadServerFrameAsync(s);
            Require(ctrlOpcode == 0x0A, $"Expected WS Pong opcode 0x0A, got 0x{ctrlOpcode:X2}");
            Require(ctrlPayload.SequenceEqual(pingPayload), "WS Pong payload must echo Ping payload.");
        }
    }

    sealed class TestAgentBridge(
        AgentApprovalCoordinator coordinator,
        Dictionary<string, (string Provider, string Path)> transcripts,
        List<SessionSummaryDto> agentSessions,
        string allowedRoot,
        Func<bool> isOnline) : IRemoteAgentBridge
    {
        public bool IsDesktopOnline => isOnline();

        public ApprovalsListResponse GetPendingApprovals() =>
            new(RemoteJson.SchemaVersion, IsDesktopOnline, coordinator.GetPending().Select(RemoteAgentBridgeAdapter.ToApprovalDto).ToList());

        public ApprovalRespondResponse RespondApproval(string requestId, ApprovalRespondRequest request, string deviceId)
        {
            var bridge = new CoordinatorBridge(coordinator);
            var adapter = new RemoteAgentBridgeAdapter(bridge, isDesktopOnline: isOnline);
            return adapter.RespondApproval(requestId, request, deviceId);
        }

        public IReadOnlyList<SessionSummaryDto> GetSessions() => agentSessions;

        public SessionSummaryDto? GetSession(string sessionId) =>
            agentSessions.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));

        public bool HasTranscript(string sessionId) => transcripts.ContainsKey(sessionId);

        public async Task<TranscriptPageResponse> ReadTranscriptAsync(string sessionId, string? cursor = null, int limit = 30, string direction = "backward", CancellationToken ct = default)
        {
            if (!transcripts.TryGetValue(sessionId, out var entry))
                return RemoteAgentBridgeAdapter.ToTranscriptResponse(new TranscriptPage(sessionId, "claude", direction, "missing", [], null, null, false, Error: "No transcript recorded."));
            var page = await AgentTranscriptReader.ReadPageAsync(sessionId, entry.Provider, entry.Path, cursor, limit, direction, allowedRoots: [allowedRoot], ct: ct);
            return RemoteAgentBridgeAdapter.ToTranscriptResponse(page);
        }

        sealed class CoordinatorBridge(AgentApprovalCoordinator c) : IAgentApprovalBridge
        {
            public IReadOnlyList<AgentApprovalSnapshot> GetPendingApprovals() => c.GetPending();
            public AgentApprovalResolveResult TryResolveApproval(AgentApprovalResponseRequest request) => c.TryResolve(request);
        }
    }

    sealed class CountingDeviceStore(IRemoteDeviceStore inner) : IRemoteDeviceStore
    {
        public int UpsertCount;
        public IReadOnlyList<RemoteDeviceRecord> GetAll() => inner.GetAll();
        public RemoteDeviceRecord? FindById(string deviceId) => inner.FindById(deviceId);
        public RemoteDeviceRecord? FindByAccessTokenHash(string tokenHash) => inner.FindByAccessTokenHash(tokenHash);
        public void Upsert(RemoteDeviceRecord record) { Interlocked.Increment(ref UpsertCount); inner.Upsert(record); }
        public bool Revoke(string deviceId, DateTimeOffset now) => inner.Revoke(deviceId, now);
        public void RevokeAll(DateTimeOffset now) => inner.RevokeAll(now);
    }

    sealed class FailingStdinProcess : IRemoteSessionProcess
    {
        readonly TaskCompletionSource _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ExitCode => 0;
        public bool HasExited => false;
#pragma warning disable CS0067
        public event Action<string>? OutputReceived;
        public event Action<string>? ErrorReceived;
#pragma warning restore CS0067
        public Task WaitForExitAsync(CancellationToken ct) => _exitTcs.Task.WaitAsync(ct);
        public Task SendLineAsync(string line, CancellationToken ct) => Task.FromException(new IOException("Broken pipe sk-1234567890abcdef1234"));
        public void CloseInput() { }
        public void RequestCancel(TimeSpan gracePeriod) => _exitTcs.TrySetResult();
        public void Dispose() => _exitTcs.TrySetResult();
    }

    sealed class FailingStdinFactory : IRemoteSessionProcessFactory
    {
        public bool IsProviderAvailable(string provider) => provider == "claude";
        public IRemoteSessionProcess Start(RemoteSessionLaunchSpec spec) => new FailingStdinProcess();
    }

    sealed class StaticProjectCatalog(string dataDir, List<RemoteProjectWhitelistEntry> entries) : IRemoteProjectCatalog
    {
        public string DataDir { get; } = dataDir;
        public IReadOnlyList<RemoteProjectWhitelistEntry> GetProjects() => entries;
    }

    static async Task VerifyAgentApprovalsTranscriptAndMergedSessions()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "MyIslandData");
            var projectDir = Path.Combine(temp, "Repo");
            var trDir = Path.Combine(temp, "Transcripts");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(trDir);

            // Create a JSONL transcript with 4 messages including a secret that must be redacted.
            var trPath = Path.Combine(trDir, "ses_agent_1.jsonl");
            var lines = new[]
            {
                """{"type":"user","uuid":"u1","timestamp":"2026-12-25T10:00:00Z","message":{"role":"user","content":"Check token sk-ant-secretvalue1234567890"}}""",
                """{"type":"assistant","uuid":"a1","timestamp":"2026-12-25T10:00:01Z","message":{"role":"assistant","content":[{"type":"text","text":"Checking Authorization: Bearer mySecretTokenValue123"}]}}""",
                """{"type":"user","uuid":"u2","timestamp":"2026-12-25T10:00:02Z","message":{"role":"user","content":"Run tests please"}}""",
                """{"type":"assistant","uuid":"a2","timestamp":"2026-12-25T10:00:03Z","message":{"role":"assistant","content":[{"type":"text","text":"All green."}]}}""",
            };
            await File.WriteAllTextAsync(trPath, string.Join('\n', lines) + "\n", Encoding.UTF8);

            var now = DateTimeOffset.UtcNow;
            using var coordinator = new AgentApprovalCoordinator(() => now);
            var online = true;
            var agentSessions = new List<SessionSummaryDto>
            {
                new("ses_agent_1", "claude", SessionRunnerService.ComputeProjectId(projectDir), "Repo", "Fix auth", "needs_you", "hook", now.AddMinutes(-1).UtcDateTime.ToString("O"), true, false, 0, null),
                new("ses_agent_2", "codex", SessionRunnerService.ComputeProjectId(projectDir), "Repo", "Refactor API", "done", "t3", now.AddMinutes(-3).UtcDateTime.ToString("O"), false, false, 0, null),
            };
            var transcripts = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
            {
                ["ses_agent_1"] = ("claude", trPath),
            };

            var agentBridge = new TestAgentBridge(coordinator, transcripts, agentSessions, trDir, () => online);
            var secrets = new MemorySecretStore();
            var tokens = new TokenService(secrets);
            var devices = new JsonDeviceStore(Path.Combine(dataDir, "remote", "devices.json"));
            var pairing = new PairingService(tokens, devices);
            var files = new FileAccessService(new TestFileCatalog(dataDir, [], [], Path.Combine(temp, "Inbox")));
            var events = new RemoteEventHub();
            var projects = new StaticProjectCatalog(dataDir, [new RemoteProjectWhitelistEntry(SessionRunnerService.ComputeProjectId(projectDir), "Repo", projectDir, ["claude"])]);
            using var runner = new SessionRunnerService(projects, events, new FailingStdinFactory());
            using var server = new RemoteBridgeServer(pairing, devices, files, events, () => "TEST-PC", agents: agentBridge, sessions: runner, isDesktopOnline: () => online);
            server.Start("127.0.0.1", 0);

            using var http = new HttpClient { BaseAddress = new Uri(server.ActiveBaseUrl!) };
            var pInfo = pairing.OpenPairing(server.ActiveBaseUrl!, RemoteScopes.All);
            var pp = pInfo.CompactPayload.Split('.');
            var pairResp = await http.PostAsync("/api/v1/pair/complete", new StringContent(
                RemoteJson.Serialize(new PairCompleteRequest(pp[1], pp[2], "iPhone QA", null, RemoteScopes.All.ToList())),
                Encoding.UTF8, "application/json"));
            Require(pairResp.StatusCode == HttpStatusCode.Created);
            var paired = JsonSerializer.Deserialize<PairCompleteResponse>(await pairResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", paired.AccessToken);

            // 1. Register a high-risk Bash approval + an AskUserQuestion approval + a non-2-way fallback.
            var tcs1 = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tcs2 = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tcs3 = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tcs4 = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tcs5 = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);

            coordinator.Register("req_high", "ses_agent_1", "claude", "Repo", "Bash", "Bash: rm -rf tmp", "details", true, tcs1, replaceSameSession: false, armTimer: false);
            coordinator.Register("req_pc_wins", "ses_agent_1", "claude", "Repo", "edit_file", "edit_file: foo.cs", null, true, tcs2, replaceSameSession: false, armTimer: false);
            coordinator.Register("req_expired", "ses_agent_1", "claude", "Repo", "edit_file", "edit_file: old.cs", null, true, tcs3, timeout: TimeSpan.FromSeconds(5), replaceSameSession: false, armTimer: false);
            coordinator.Register("req_fallback", "ses_agent_1", "antigravity", "Repo", "Bash", "Toast fallback", null, false, tcs4, replaceSameSession: false, armTimer: false);
            coordinator.Register("req_ask", "ses_agent_1", "claude", "Repo", "AskUserQuestion", "Choose mode", null, true, tcs5,
                questions: [new AgentQuestionItem("q1", "Mode", "Which mode?", false, true, [new AgentQuestionOption("Fast", "Skip checks"), new AgentQuestionOption("Safe", "Full checks")])],
                replaceSameSession: false, armTimer: false);

            // GET /api/v1/approvals returns structured question.items matching app.js contract
            var listResp = await http.GetAsync("/api/v1/approvals");
            Require(listResp.StatusCode == HttpStatusCode.OK);
            var listJson = await listResp.Content.ReadAsStringAsync();
            Require(listJson.Contains("\"req_high\"") && listJson.Contains("\"question\"") && listJson.Contains("\"items\""));
            var listDto = JsonSerializer.Deserialize<ApprovalsListResponse>(listJson, RemoteJson.Relaxed)!;
            Require(listDto.Approvals.Count == 5 && listDto.DesktopOnline);
            var askDto = listDto.Approvals.Single(a => a.RequestId == "req_ask");
            Require(askDto.Question?.Items.Count == 1 && askDto.Question.Items[0].Options.Count == 2);

            // 422 when high-risk allow omits confirm_high_risk
            var unconfirmed = await http.PostAsync("/api/v1/approvals/req_high/respond", new StringContent(
                RemoteJson.Serialize(new ApprovalRespondRequest("allow", ExpectedVersion: 1, ConfirmHighRisk: false)),
                Encoding.UTF8, "application/json"));
            Require(unconfirmed.StatusCode == HttpStatusCode.UnprocessableEntity);

            // 422 when non-2-way fallback receives allow
            var non2way = await http.PostAsync("/api/v1/approvals/req_fallback/respond", new StringContent(
                RemoteJson.Serialize(new ApprovalRespondRequest("allow", ConfirmHighRisk: true)),
                Encoding.UTF8, "application/json"));
            Require(non2way.StatusCode == HttpStatusCode.UnprocessableEntity);

            // 2-way sync (PC wins -> Remote gets 409 Conflict with resolved_by & resolution)
            var pcRes = coordinator.TryResolve(new AgentApprovalResponseRequest("req_pc_wins", "deny", "Denied on PC", Source: "pc_glance"));
            Require(pcRes.Status == AgentApprovalResolveStatus.Applied);
            var remoteLose = await http.PostAsync("/api/v1/approvals/req_pc_wins/respond", new StringContent(
                RemoteJson.Serialize(new ApprovalRespondRequest("allow", ExpectedVersion: 1)),
                Encoding.UTF8, "application/json"));
            Require(remoteLose.StatusCode == HttpStatusCode.Conflict);
            var loseBody = await remoteLose.Content.ReadAsStringAsync();
            Require(loseBody.Contains("\"resolved_by\":\"pc_glance\"") && loseBody.Contains("\"resolution\":\"deny\""));

            // 2-way sync (Remote wins -> PC loses CAS)
            var remoteWin = await http.PostAsync("/api/v1/approvals/req_high/respond", new StringContent(
                RemoteJson.Serialize(new ApprovalRespondRequest("allow", ExpectedVersion: 1, ConfirmHighRisk: true)),
                Encoding.UTF8, "application/json"));
            Require(remoteWin.StatusCode == HttpStatusCode.OK);
            Require((await tcs1.Task).Decision == "allow");
            var pcLose = coordinator.TryResolve(new AgentApprovalResponseRequest("req_high", "deny", Source: "pc_glance"));
            Require(pcLose.Status == AgentApprovalResolveStatus.Conflict && pcLose.ResolvedBy == $"remote:{paired.DeviceId}");

            // AskUserQuestion structured answer round-trip
            var askWin = await http.PostAsync("/api/v1/approvals/req_ask/respond", new StringContent(
                RemoteJson.Serialize(new ApprovalRespondRequest("allow", Answers: [new ApprovalQuestionAnswerDto("q1", ["Safe"])], ExpectedVersion: 1)),
                Encoding.UTF8, "application/json"));
            Require(askWin.StatusCode == HttpStatusCode.OK);
            var askReply = await tcs5.Task;
            Require(askReply.Answers is { Count: 1 } && askReply.Answers[0].SelectedLabels.SequenceEqual(["Safe"]));

            // 410 Gone when expired
            now = now.AddSeconds(10);
            var goneResp = await http.PostAsync("/api/v1/approvals/req_expired/respond", new StringContent(
                RemoteJson.Serialize(new ApprovalRespondRequest("allow", ExpectedVersion: 1)),
                Encoding.UTF8, "application/json"));
            Require(goneResp.StatusCode == HttpStatusCode.Gone);

            // GET /api/v1/sessions merges Modules/Agents/ and remote runs with cursor pagination
            var started = runner.StartSession(new StartSessionRequest(projects.GetProjects()[0].ProjectId, "claude", "remote task", null, "ask", "cr_merge"), paired.DeviceId);
            var page1 = JsonSerializer.Deserialize<SessionsListResponse>(await http.GetStringAsync("/api/v1/sessions?limit=2"), RemoteJson.Relaxed)!;
            Require(page1.Sessions.Count == 2 && page1.NextCursor is not null);
            Require(page1.Sessions[0].SessionId == started.SessionId);
            var page2 = JsonSerializer.Deserialize<SessionsListResponse>(await http.GetStringAsync($"/api/v1/sessions?limit=2&cursor={page1.NextCursor}"), RemoteJson.Relaxed)!;
            Require(page2.Sessions.Count == 1 && page2.Sessions[0].SessionId == "ses_agent_2" && page2.NextCursor is null);

            // GET /api/v1/sessions/{session_id}/transcript paginates and redacts secrets
            var trPage1 = JsonSerializer.Deserialize<TranscriptPageResponse>(
                await http.GetStringAsync("/api/v1/sessions/ses_agent_1/transcript?limit=2&direction=backward"), RemoteJson.Relaxed)!;
            Require(trPage1.Status == "ok" && trPage1.Items.Count == 2 && trPage1.HasMore && trPage1.PrevCursor is not null);
            Require(trPage1.Items[1].Text == "All green.");

            var trPage2Raw = await http.GetStringAsync($"/api/v1/sessions/ses_agent_1/transcript?limit=2&direction=backward&cursor={trPage1.PrevCursor}");
            Require(!trPage2Raw.Contains("sk-ant-secretvalue1234567890", StringComparison.Ordinal));
            Require(!trPage2Raw.Contains("mySecretTokenValue123", StringComparison.Ordinal));
            Require(trPage2Raw.Contains("[REDACTED]", StringComparison.Ordinal));

            // 503 desktop_offline when desktop goes offline
            online = false;
            var offlineApprovals = await http.GetAsync("/api/v1/approvals");
            Require(offlineApprovals.StatusCode == HttpStatusCode.ServiceUnavailable);
            var offlineTr = await http.GetAsync("/api/v1/sessions/ses_agent_1/transcript");
            Require(offlineTr.StatusCode == HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static async Task VerifyStabilityFixes()
    {
        var temp = CreateTempDir();
        try
        {
            // 1. PairingService.Authenticate debounce (>= 60s between disk writes)
            var now = DateTimeOffset.UtcNow;
            var secrets = new MemorySecretStore();
            var tokens = new TokenService(secrets);
            var rawStore = new JsonDeviceStore(Path.Combine(temp, "devices.json"));
            var counting = new CountingDeviceStore(rawStore);
            var pairing = new PairingService(tokens, counting, now: () => now);
            var pi = pairing.OpenPairing("http://127.0.0.1:47831");
            var pp = pi.CompactPayload.Split('.');
            var paired = pairing.CompletePairing(new PairCompleteRequest(pp[1], pp[2], "iPhone", null, null), "127.0.0.1", "PC");
            var writesAfterPair = counting.UpsertCount;

            now = now.AddSeconds(10);
            pairing.Authenticate(paired.AccessToken);
            now = now.AddSeconds(49); // total 59s since pair
            pairing.Authenticate(paired.AccessToken);
            Require(counting.UpsertCount == writesAfterPair, "Authenticate must debounce devices.json writes within 60s.");

            now = now.AddSeconds(2); // total 61s since pair
            pairing.Authenticate(paired.AccessToken);
            Require(counting.UpsertCount == writesAfterPair + 1, "Authenticate must persist last_seen_at after >= 60s.");

            // 2. FileAccessService.CommitUploadAsync deletes .part on SHA-256 mismatch
            var dataDir = Path.Combine(temp, "Data");
            var inboxDir = Path.Combine(temp, "Inbox");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(inboxDir);
            using var files = new FileAccessService(new TestFileCatalog(dataDir, [], [], inboxDir));
            var badSha = new string('0', 64);
            var up = files.CreateUpload(new CreateUploadRequest("bad.bin", 16, 64 * 1024, badSha, "cu_bad"), paired.DeviceId);
            var partPath = Path.Combine(inboxDir, ".remote-uploads", up.UploadId + ".part");
            Require(File.Exists(partPath));
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("0123456789abcdef")))
                await files.WriteUploadPartAsync(up.UploadId, paired.DeviceId, 0, 0, ms, 16, CancellationToken.None);

            var gotMismatch = false;
            try { await files.CommitUploadAsync(up.UploadId, paired.DeviceId, "iPhone", CancellationToken.None); }
            catch (RemoteApiException ex) when (ex.Code == RemoteErrorCodes.Unprocessable) { gotMismatch = true; }
            Require(gotMismatch, "Expected 422 unprocessable on SHA-256 mismatch.");
            Require(!File.Exists(partPath), ".part file must be deleted on SHA-256 mismatch.");

            // 3. SessionRunnerService.SendMessage catches, logs, emits chat.error, and returns error instead of fire-and-forget
            var projDir = Path.Combine(temp, "Proj");
            Directory.CreateDirectory(projDir);
            var projId = SessionRunnerService.ComputeProjectId(projDir);
            var events = new RemoteEventHub();
            var warnings = new List<string>();
            using var runner = new SessionRunnerService(
                new StaticProjectCatalog(dataDir, [new RemoteProjectWhitelistEntry(projId, "Proj", projDir, ["claude"])]),
                events,
                new FailingStdinFactory());
            runner.LogWarning += w => warnings.Add(w);
            var ses = runner.StartSession(new StartSessionRequest(projId, "claude", "hi", null, "ask", null), paired.DeviceId);
            ExpectApiError(() => runner.SendMessage(ses.SessionId, new SendMessageRequest("next", "cm_fail"), paired.DeviceId), RemoteErrorCodes.Conflict);
            Require(warnings.Count == 1 && !warnings[0].Contains("sk-1234567890abcdef1234", StringComparison.Ordinal));
            Require(events.TryGetEventsSince(0, out var evs) && evs.Any(e => e.Type == "chat.error" && e.Json.Contains("stdin_write_failed")));
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static void VerifyReadOnlyDiagnosticOpensNoPortOrSecrets()
    {
        WpfTestApp.Run(app =>
        {
            var store = new SettingsStore { ReadOnly = true };
            store.Get<RemoteSettings>("remote").Enabled = true;
            var w = new NotchWindow { Offscreen = true };
            w.InitHandle();
            var hotkeys = new HotkeyService(w.Source);
            var fg = new ForegroundWatcher();
            try
            {
                var gs = store.Get<GeneralSettings>("general");
                var bus = new EventBus(app.Dispatcher);
                var cards = new Registry<CardDescriptor>();
                var tabs = new Registry<TabDescriptor>();
                var sections = new Registry<SettingsSectionDescriptor>();
                var segments = new Registry<SegmentDescriptor>();
                var shortcuts = new Shortcuts(hotkeys, store);
                var sounds = new Sounds(store);
                var layout = new CardLayout(cards, gs);
                var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);
                var ctx = new ModuleContext
                {
                    Bus = bus,
                    Settings = store,
                    Hotkeys = hotkeys,
                    Shortcuts = shortcuts,
                    Sounds = sounds,
                    Shell = shell,
                    Dispatcher = app.Dispatcher,
                    Cards = cards,
                    Tabs = tabs,
                    SettingsSections = sections,
                    Segments = segments,
                    Search = new Registry<SearchSource>(),
                    Diagnostic = true,
                };
                var state = new RemoteState();
                using var svc = new RemoteService(ctx, state);
                Require(svc.IsReadOnly);
                Require(!svc.IsRunning);
                Require(svc.ActiveBindUrl is null);
                Require(state.HasDevices && state.HasWhitelist && state.HasTransfers);
            }
            finally
            {
                fg.Dispose();
                w.Close();
            }
        });
    }

    static Task SendMaskedTextAsync(NetworkStream s, string json) =>
        SendMaskedFrameAsync(s, 0x81, Encoding.UTF8.GetBytes(json));

    static async Task SendMaskedFrameAsync(NetworkStream s, byte firstByte, byte[] payload)
    {
        var mask = new byte[] { 0x12, 0x34, 0x56, 0x78 };
        var frame = new List<byte> { firstByte };
        if (payload.Length <= 125) frame.Add((byte)(0x80 | payload.Length));
        else { frame.Add(0xFE); frame.Add((byte)(payload.Length >> 8)); frame.Add((byte)(payload.Length & 0xFF)); }
        frame.AddRange(mask);
        for (var i = 0; i < payload.Length; i++) frame.Add((byte)(payload[i] ^ mask[i & 3]));
        await s.WriteAsync(frame.ToArray());
        await s.FlushAsync();
    }

    static async Task<(int Opcode, byte[] Payload)> ReadServerFrameAsync(NetworkStream s)
    {
        var hdr = new byte[2];
        await s.ReadExactlyAsync(hdr);
        var opcode = hdr[0] & 0x0F;
        var len = hdr[1] & 0x7F;
        if (len == 126)
        {
            var ext = new byte[2];
            await s.ReadExactlyAsync(ext);
            len = (ext[0] << 8) | ext[1];
        }
        var payload = new byte[len];
        if (len > 0) await s.ReadExactlyAsync(payload);
        return (opcode, payload);
    }

    static async Task<string> ReadServerTextAsync(NetworkStream s)
    {
        var (_, payload) = await ReadServerFrameAsync(s);
        return Encoding.UTF8.GetString(payload);
    }

    static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
            return p?.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch { return false; }
    }

    static void ExpectApiError(Action action, string expectedCode)
    {
        try
        {
            action();
            throw new InvalidOperationException($"Expected RemoteApiException({expectedCode}), but succeeded.");
        }
        catch (RemoteApiException ex) when (ex.Code == expectedCode) { }
    }

    static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"myisland-remote-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    static void Require(bool cond, string? msg = null)
    {
        if (!cond) throw new InvalidOperationException(msg ?? "assertion failed");
    }
}
