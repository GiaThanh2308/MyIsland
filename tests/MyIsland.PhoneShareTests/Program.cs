using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MyIsland.Modules.FileTray;

// `--dump <text> <mask>` prints the QR matrix, for comparing against a reference encoder.
if (args is ["--dump", var dumpText, var dumpMask])
{
    Console.Write(Rows(QrCode.Encode(dumpText, int.Parse(dumpMask))));
    return 0;
}

// `--serve <inbox> <minutes> [files...]` runs a loopback session for trying the phone page in a browser or with curl.
if (args is ["--serve", var serveInbox, var serveMinutes, .. var serveFiles])
{
    var (session, _, port) = Serve(serveFiles, serveInbox);
    Console.WriteLine($"http://127.0.0.1:{port}/s/{session.Token}/");
    await Task.Delay(TimeSpan.FromMinutes(double.Parse(serveMinutes)));
    session.Stop(waitMs: 1000);
    return 0;
}

Environment.SetEnvironmentVariable("MYISLAND_DATA_DIR", Path.Combine(Path.GetTempPath(), "MyIsland phone share tests " + Guid.NewGuid().ToString("N")));
var failures = 0;
var checks = 0;

// ---------- QR code ----------

await Test("QR matrices match the reference encoder (Nayuki qrcodegen, level M)", () =>
{
    Assert(Hash(QrCode.Encode("http://192.168.1.24:51327/s/AbCdEfGhIjKlMnOpQrStUv/", 2)) == "9c0a6d04c86ee3833f1a89145b47e9dafb5c3aa50ec62c439a72eeed0f18db8e");
    Assert(Hash(QrCode.Encode(new string('x', 200), 5)) == "4d9d35a0f7deae1bd699a42c52c7350938e780be208e22bef9247b2f87dd1a0c");
    Assert(Hash(QrCode.Encode("a", 0)) == "ad65f877bf9411d14b0b2efbc0ca7dfffd44b86e4c5f662689ac17016c5d1b0e");
    return Task.CompletedTask;
});
await Test("QR picks the smallest version and refuses text over version 10", () =>
{
    Assert(QrCode.Encode(new string('a', 14)).GetLength(0) == 21);
    Assert(QrCode.Encode(new string('a', 15)).GetLength(0) == 25);
    Assert(QrCode.Encode(new string('a', 213)).GetLength(0) == 57);
    Assert(QrCode.Encode("https://amber-cloud-river.trycloudflare.com/s/AbCdEfGhIjKlMnOpQrStUv/?k=1234567890abcdef").GetLength(0) <= 57);
    Throws<ArgumentException>(() => QrCode.Encode(new string('a', 214)));
    return Task.CompletedTask;
});

// ---------- names ----------

await Test("upload names are sanitized", () =>
{
    Assert(PhoneShareHttp.SanitizeName("IMG_2041.HEIC") == "IMG_2041.HEIC");
    Assert(PhoneShareHttp.SanitizeName("../../Windows/evil.exe") == "evil.exe");
    Assert(PhoneShareHttp.SanitizeName(@"..\..\evil.txt") == "evil.txt");
    Assert(PhoneShareHttp.SanitizeName("C:evil.txt") == "C_evil.txt");
    Assert(PhoneShareHttp.SanitizeName("a<b>c:d\"e|f?g*h.txt") == "a_b_c_d_e_f_g_h.txt");
    Assert(PhoneShareHttp.SanitizeName("photo\u202Egpj.exe") == "photogpj.exe");
    Assert(PhoneShareHttp.SanitizeName("tab\there.txt") == "tabhere.txt");
    Assert(PhoneShareHttp.SanitizeName("CON") == "_CON");
    Assert(PhoneShareHttp.SanitizeName("nul.txt") == "_nul.txt");
    Assert(PhoneShareHttp.SanitizeName("com1.jpg") == "_com1.jpg");
    Assert(PhoneShareHttp.SanitizeName("LPT9") == "_LPT9");
    Assert(PhoneShareHttp.SanitizeName("console.txt") == "console.txt");
    Assert(PhoneShareHttp.SanitizeName("report. . .") == "report");
    Assert(PhoneShareHttp.SanitizeName("  spaced.txt  ") == "spaced.txt");
    Assert(PhoneShareHttp.SanitizeName("..") == "upload");
    Assert(PhoneShareHttp.SanitizeName("") == "upload");
    Assert(PhoneShareHttp.SanitizeName(null) == "upload");
    Assert(PhoneShareHttp.SanitizeName("dir/") == "upload");
    Assert(PhoneShareHttp.SanitizeName("Fotó árvíztűrő.jpg") == "Fotó árvíztűrő.jpg");
    var longName = PhoneShareHttp.SanitizeName(new string('n', 300) + ".jpeg");
    Assert(longName.Length == PhoneShareHttp.MaxNameLength && longName.EndsWith(".jpeg"));
    var emoji = PhoneShareHttp.SanitizeName(string.Concat(Enumerable.Repeat("😀", 100)));
    Assert(emoji.Length <= PhoneShareHttp.MaxNameLength && !char.IsHighSurrogate(emoji[^1]));
    return Task.CompletedTask;
});
await Test("unique names never replace an existing file", () => InDirectory(dir =>
{
    Assert(FileTrayService.Unique(dir, "a.txt", false) == Path.Combine(dir, "a.txt"));
    File.WriteAllText(Path.Combine(dir, "a.txt"), "");
    Assert(FileTrayService.Unique(dir, "a.txt", false) == Path.Combine(dir, "a (2).txt"));
    File.WriteAllText(Path.Combine(dir, "a (2).txt"), "");
    Assert(FileTrayService.Unique(dir, "a.txt", false) == Path.Combine(dir, "a (3).txt"));
    Directory.CreateDirectory(Path.Combine(dir, "b.txt"));
    Assert(FileTrayService.Unique(dir, "b.txt", false) == Path.Combine(dir, "b (2).txt"));
    return Task.CompletedTask;
}));

// ---------- HTTP parsing ----------

await Test("request heads are parsed and malformed ones refused", () =>
{
    var h = Head("PUT /s/tok/u?name=IMG%20(1).jpg&x HTTP/1.1\r\nHost: 192.168.1.2:5000\r\ncontent-length: 12\r\nX-A: 1\r\nX-A: 2");
    Assert(h is { Method: "PUT", Path: "/s/tok/u" });
    Assert(h!.QueryValue("name") == "IMG (1).jpg" && h.QueryValue("x") == "" && h.QueryValue("y") is null);
    Assert(h.Header("Content-Length") == "12" && h.Header("x-a") == "1, 2");
    Assert(Head("GET /s/tok/?name=%E0%A4%A HTTP/1.1")!.QueryValue("name") == "%E0%A4%A");
    Assert(Head("GET / HTTP/1.0") is { Method: "GET", Path: "/" });
    Assert(Head("GET /") is null);
    Assert(Head("GET http://evil/ HTTP/1.1") is null);
    Assert(Head("GET / SPDY/3") is null);
    Assert(Head("GET  / HTTP/1.1") is null);
    Assert(Head("GET / HTTP/1.1\r\nBad header") is null);
    Assert(Head("GET / HTTP/1.1\r\n folded: x") is null);
    Assert(Head("GET / HTTP/1.1\r\nBad name: x") is null);
    Assert(Head("PUT / HTTP/1.1\r\nContent-Length: 1\r\nContent-Length: 2") is null);
    Assert(Head("PUT / HTTP/1.1\r\nTransfer-Encoding: chunked\r\ntransfer-encoding: identity") is null);
    return Task.CompletedTask;
});
await Test("byte ranges follow RFC 9110 for single ranges", () =>
{
    Assert(Range("bytes=0-99", 1000) == (RangeKind.Satisfiable, 0, 99));
    Assert(Range("bytes=500-", 1000) == (RangeKind.Satisfiable, 500, 999));
    Assert(Range("bytes=900-5000", 1000) == (RangeKind.Satisfiable, 900, 999));
    Assert(Range("bytes=-100", 1000) == (RangeKind.Satisfiable, 900, 999));
    Assert(Range("bytes=-5000", 1000) == (RangeKind.Satisfiable, 0, 999));
    Assert(Range("bytes=0-1", 1000) == (RangeKind.Satisfiable, 0, 1));
    Assert(Range("bytes=1000-", 1000).Kind == RangeKind.Unsatisfiable);
    Assert(Range("bytes=-0", 1000).Kind == RangeKind.Unsatisfiable);
    Assert(Range("bytes=0-", 0).Kind == RangeKind.Unsatisfiable);
    Assert(Range(null, 1000) == (RangeKind.None, 0, 999));
    Assert(Range("bytes=5-1", 1000).Kind == RangeKind.None);
    Assert(Range("bytes=0-1,5-6", 1000).Kind == RangeKind.None);
    Assert(Range("items=0-1", 1000).Kind == RangeKind.None);
    Assert(Range("bytes=a-b", 1000).Kind == RangeKind.None);
    Assert(Range("bytes=+1-2", 1000).Kind == RangeKind.None);
    return Task.CompletedTask;
});
await Test("download headers carry the exact name safely", () =>
{
    Assert(PhoneShareHttp.ContentDisposition("Fotó \"1\".jpg") == "attachment; filename=\"Fot_ _1_.jpg\"; filename*=UTF-8''Fot%C3%B3%20%221%22.jpg");
    Assert(PhoneShareHttp.ContentDisposition("a\r\nb%.txt") == "attachment; filename=\"a__b_.txt\"; filename*=UTF-8''a%0D%0Ab%25.txt");
    Assert(PhoneShareHttp.MimeType("X.JPG") == "image/jpeg" && PhoneShareHttp.MimeType("x.unknown") == "application/octet-stream");
    Assert(PhoneShareHttp.TokenMatches("abc", "abc") && !PhoneShareHttp.TokenMatches("abc", "abd") && !PhoneShareHttp.TokenMatches("abc", "ab"));
    Assert(PhoneShareHttp.IsValidPinFormat("012349") && !PhoneShareHttp.IsValidPinFormat("12345") && !PhoneShareHttp.IsValidPinFormat("12a456"));
    Assert(PhoneShareHttp.CookieValue("foo=1; mi_share_auth=secret123; bar=2", "mi_share_auth") == "secret123");
    return Task.CompletedTask;
});

// ---------- Phase 5: Cloudflare Tunnel URL extraction ----------

await Test("extracts trycloudflare.com URL from cloudflared logs including split chunks and ignores api.trycloudflare.com", () =>
{
    var ext1 = new CloudflareTunnelUrlExtractor();
    Assert(ext1.AppendChunk("2026-12-02T07:00:00Z INF Requesting new quick Tunnel on https://api.trycloudflare.com...\n") is null);
    var u1 = ext1.AppendChunk("2026-12-02T07:00:01Z INF |  https://Amber-River-Cloud.trycloudflare.com  |\n");
    Assert(u1 == "https://amber-river-cloud.trycloudflare.com");

    // Split across multiple small stream buffer reads
    var ext2 = new CloudflareTunnelUrlExtractor();
    string[] chunks = ["2026-12-02 INF +---+\n|  htt", "ps://bright-ocean-", "42.trycloud", "flare.com  |\n+---+"];
    string? found = null;
    foreach (var c in chunks) found = ext2.AppendChunk(c);
    Assert(found == "https://bright-ocean-42.trycloudflare.com");

    // Non-tunnel logs return null
    var ext3 = new CloudflareTunnelUrlExtractor();
    Assert(ext3.AppendChunk("ERR failed to request quick Tunnel: context deadline exceeded\n") is null);
    Assert(ext3.FoundUrl is null);
    Assert(!ext3.IsRateLimited);

    // 429 / Tunnelstore rate-limit detection (even across split chunks)
    var ext4 = new CloudflareTunnelUrlExtractor();
    Assert(ext4.AppendChunk("2026-12-02T08:00:00Z ERR failed to request quick Tunnel: status ") is null);
    Assert(ext4.AppendChunk("429: [10000] Tunnelstore request failed\n") is null);
    Assert(ext4.IsRateLimited);
    Assert(CloudflareTunnelUrlExtractor.IsRateLimitError("error 429 Too Many Requests"));
    Assert(CloudflareTunnelUrlExtractor.IsRateLimitError("Tunnelstore request failed"));
    return Task.CompletedTask;
});

await Test("extracts lhr.life URL from localhost.run output including split chunks and ANSI escapes", () =>
{
    var lhr1 = new LocalhostRunUrlExtractor();
    Assert(lhr1.AppendChunk("Connect to https://localhost.run/docs for help or https://admin.lhr.life\n") is null);
    var u1 = lhr1.AppendChunk("tunneled with tls termination, \u001b[32mhttps://a9b8c7d6e5f4.lhr.life\u001b[0m\n");
    Assert(u1 == "https://a9b8c7d6e5f4.lhr.life");

    var lhr2 = new LocalhostRunUrlExtractor();
    string[] chunks = ["abc.localhost.run tunneled with tls termination, htt", "ps://fast-mint-99", ".lhr.", "life\r\n"];
    string? found = null;
    foreach (var c in chunks) found = lhr2.AppendChunk(c);
    Assert(found == "https://fast-mint-99.lhr.life");
    return Task.CompletedTask;
});

await Test("tunnel fallback switches automatically from Cloudflare 429 to localhost.run and honors preferences", async () =>
{
    // 1. Auto: Cloudflare returns 429 -> immediately falls back to localhost.run
    var cf1 = new FakeTunnelProcess(TunnelChannelKind.Cloudflare, () => throw new TunnelRateLimitedException("429"));
    var lhr1 = new FakeTunnelProcess(TunnelChannelKind.LocalhostRun, () => "https://fallback-42.lhr.life");
    var res1 = await TunnelFallbackCoordinator.StartWithFallbackAsync(
        TunnelProviderPreference.Auto, () => cf1, () => lhr1, 5000, TimeSpan.FromSeconds(5));
    Assert(res1.Channel == TunnelChannelKind.LocalhostRun && res1.UsedFallback && res1.Url == "https://fallback-42.lhr.life");
    Assert(cf1.Disposed && !lhr1.Disposed);
    res1.Process.Dispose();
    Assert(lhr1.Disposed);

    // 2. Auto: Cloudflare succeeds -> localhost.run never started
    var lhrCalled = false;
    var cf2 = new FakeTunnelProcess(TunnelChannelKind.Cloudflare, () => "https://ok-cf.trycloudflare.com");
    var res2 = await TunnelFallbackCoordinator.StartWithFallbackAsync(
        TunnelProviderPreference.Auto, () => cf2, () => { lhrCalled = true; return null; }, 5000, TimeSpan.FromSeconds(5));
    Assert(res2.Channel == TunnelChannelKind.Cloudflare && !res2.UsedFallback && !lhrCalled);
    res2.Process.Dispose();

    // 3. CloudflareOnly: 429 throws friendly Vietnamese error without invoking fallback
    var cf3 = new FakeTunnelProcess(TunnelChannelKind.Cloudflare, () => throw new TunnelRateLimitedException("429"));
    var fallbackHit = false;
    string? err3 = null;
    try
    {
        await TunnelFallbackCoordinator.StartWithFallbackAsync(
            TunnelProviderPreference.CloudflareOnly, () => cf3, () => { fallbackHit = true; return null; }, 5000, TimeSpan.FromSeconds(5));
    }
    catch (InvalidOperationException ex) { err3 = ex.Message; }
    Assert(!fallbackHit && cf3.Disposed && err3 is not null && err3.Contains("429"));

    // 4. LocalhostRunOnly: starts lhr.life directly without touching Cloudflare
    var cfHit = false;
    var lhr4 = new FakeTunnelProcess(TunnelChannelKind.LocalhostRun, () => "https://direct-ssh.lhr.life");
    var res4 = await TunnelFallbackCoordinator.StartWithFallbackAsync(
        TunnelProviderPreference.LocalhostRunOnly, () => { cfHit = true; return null; }, () => lhr4, 5000, TimeSpan.FromSeconds(5));
    Assert(!cfHit && res4.Channel == TunnelChannelKind.LocalhostRun && !res4.UsedFallback);
    res4.Process.Dispose();
});

// ---------- Phase 5: PIN rate limiter & Idle timeout ----------

await Test("PIN rate limiter locks out after 5 wrong attempts and recovers after cooldown", () =>
{
    var now = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
    var limiter = new PinRateLimiter(() => now, maxAttempts: 5, globalMaxAttempts: 20, lockout: TimeSpan.FromSeconds(60));
    Assert(limiter.TryAllow("1.2.3.4", out _));

    for (var i = 1; i <= 4; i++)
    {
        var rem = limiter.RecordFailure("1.2.3.4", out var wait);
        Assert(rem == 5 - i && wait == 0);
        Assert(limiter.TryAllow("1.2.3.4", out _));
    }
    var rem5 = limiter.RecordFailure("1.2.3.4", out var lockSec);
    Assert(rem5 == 0 && lockSec == 60);
    Assert(!limiter.TryAllow("1.2.3.4", out var retryAfter) && retryAfter == 60);
    // Different client is unaffected
    Assert(limiter.TryAllow("5.6.7.8", out _));

    // Advance clock past 60s lockout
    now = now.AddSeconds(61);
    Assert(limiter.TryAllow("1.2.3.4", out _));
    limiter.RecordSuccess("1.2.3.4");
    Assert(limiter.RecordFailure("1.2.3.4", out _) == 4);
    return Task.CompletedTask;
});

await Test("idle timeout tracker respects active transfers and expires after inactivity", () =>
{
    var now = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
    var idle = new IdleTimeoutTracker(TimeSpan.FromMinutes(30), () => now);
    Assert(!idle.IsExpired());

    now = now.AddMinutes(20);
    Assert(!idle.IsExpired());

    // Active transfer pauses expiry even beyond 30 minutes
    idle.BeginTransfer();
    now = now.AddMinutes(45);
    Assert(!idle.IsExpired());

    // Ending transfer restarts idle timer from that moment
    idle.EndTransfer();
    Assert(!idle.IsExpired());
    now = now.AddMinutes(29);
    Assert(!idle.IsExpired());
    now = now.AddMinutes(2);
    Assert(idle.IsExpired());
    return Task.CompletedTask;
});

// ---------- Phase 5: Atomic transfer_history.json ----------

await Test("transfer history saves atomically, caps at MaxEntries and handles corrupt JSON", () => InDirectory(dir =>
{
    var path = Path.Combine(dir, "transfer_history.json");
    var store = new TransferHistoryStore(path);
    Assert(store.Load().Count == 0);

    var entries = Enumerable.Range(1, TransferHistoryStore.MaxEntries + 15)
        .Select(i => new TransferHistoryEntry
        {
            Id = $"id-{i}",
            Direction = i % 2 == 0 ? TransferDirection.Receive : TransferDirection.Send,
            Mode = i % 3 == 0 ? TransferMode.Tunnel : TransferMode.Lan,
            Kind = i % 5 == 0 ? TransferKind.Text : TransferKind.File,
            Name = $"item-{i}.bin",
            SizeBytes = i * 1024L,
            FilePath = Path.Combine(dir, $"item-{i}.bin"),
            TextContent = i % 5 == 0 ? $"text-{i}" : null,
            TimestampUtc = DateTime.UtcNow.AddMinutes(-i),
        })
        .ToList();

    store.Save(entries);
    Assert(File.Exists(path) && !File.Exists(path + ".tmp"));
    var loaded = store.Load();
    Assert(loaded.Count == TransferHistoryStore.MaxEntries);
    Assert(loaded[0].Id == "id-1" && loaded[0].Mode == TransferMode.Lan);
    Assert(loaded[2].Mode == TransferMode.Tunnel);

    File.WriteAllText(path, "{ broken json !!!");
    Assert(store.Load().Count == 0);
    return Task.CompletedTask;
}));

// ---------- the server, end to end over loopback ----------

await Test("serves the page, the list and downloads only for the right token", () => InDirectory(async dir =>
{
    var data = RandomNumberGenerator.GetBytes(300_000);
    var path = Path.Combine(dir, "Fotó 1.jpg");
    File.WriteAllBytes(path, data);
    var (session, ev, port) = Serve([path, Path.Combine(dir, "gone.txt")], Path.Combine(dir, "in"));
    try
    {
        using var http = Client(port);
        var root = $"/s/{session.Token}/";

        using (var r = await http.GetAsync(root))
        {
            Assert(r.StatusCode == HttpStatusCode.OK && (await r.Content.ReadAsStringAsync()).Contains("<title>MyIsland</title>"));
            Assert(r.Headers.CacheControl!.NoStore && r.Headers.GetValues("Referrer-Policy").Single() == "no-referrer");
            Assert(r.Content.Headers.ContentType!.MediaType == "text/html" && r.Headers.GetValues("Content-Security-Policy").Single().StartsWith("default-src 'none'"));
        }
        using (var r = await http.GetAsync($"/s/{session.Token}")) Assert(r.StatusCode == HttpStatusCode.MovedPermanently && r.Headers.Location!.OriginalString == root);
        foreach (var bad in new[] { "/", "/s/", "/s/x/", $"/s/{session.Token[..^1]}/", $"/s/{session.Token}x/", $"/s/{session.Token}/d/3", $"/s/{session.Token}/d/..%2F..%2Fwin.ini", $"/s/{session.Token}/nope" })
            using (var r = await http.GetAsync(bad)) Assert(r.StatusCode == HttpStatusCode.NotFound);
        Assert(ev.Devices.Count == 1 && IPAddress.IsLoopback(ev.Devices.Single()));

        using (var j = JsonDocument.Parse(await http.GetStringAsync(root + "api/files")))
        {
            var files = j.RootElement.GetProperty("files").EnumerateArray().ToList();
            Assert(files.Count == 2 && files[0].GetProperty("name").GetString() == "Fotó 1.jpg" && files[0].GetProperty("size").GetInt64() == data.Length);
            Assert(files[1].GetProperty("size").GetInt64() == -1 && j.RootElement.GetProperty("expiresIn").GetInt32() > 800);
        }

        using (var r = await http.GetAsync(root + "d/1"))
        {
            Assert(r.StatusCode == HttpStatusCode.OK && (await r.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(data));
            Assert(r.Content.Headers.ContentDisposition!.FileNameStar == "Fotó 1.jpg" && r.Content.Headers.ContentType!.MediaType == "image/jpeg");
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, root + "d/1"))
        {
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100_000, 199_999);
            using var r = await http.SendAsync(req);
            Assert(r.StatusCode == HttpStatusCode.PartialContent && r.Content.Headers.ContentRange!.ToString() == $"bytes 100000-199999/{data.Length}");
            Assert((await r.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(data.AsSpan(100_000, 100_000)));
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, root + "d/1"))
        {
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1);
            using var r = await http.SendAsync(req);
            Assert(r.StatusCode == HttpStatusCode.PartialContent && (await r.Content.ReadAsByteArrayAsync()).Length == 2);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, root + "d/1"))
        {
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(data.Length, null);
            using var r = await http.SendAsync(req);
            Assert(r.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable);
        }
        using (var r = await http.GetAsync(root + "d/2")) Assert(r.StatusCode == HttpStatusCode.NotFound);
        await ev.Settled();
        Assert(ev.Rows.Count == 2 && ev.Rows.Values.All(t => t is { Upload: false, Result: "done", Percent: 100 }));

        session.Deadline = DateTime.UtcNow.AddSeconds(-1);
        using (var r = await http.GetAsync(root + "api/files")) Assert(r.StatusCode == HttpStatusCode.Gone);
    }
    finally { session.Stop(); }
}));

await Test("PIN gate, 1-tap QR token, rate limiting, two-way text and chunked upload work end to end", () => InDirectory(async dir =>
{
    var inbox = Path.Combine(dir, "in");
    var session = new PhoneShareSession([], inbox, DateTime.UtcNow.AddMinutes(15), requirePin: true, mode: TransferMode.Tunnel, idleTimeout: TimeSpan.FromMinutes(30));
    session.AddText("https://cloudflare.com");
    var ev = new Recorder();
    var server = new PhoneShareServer(session, ev);
    server.Start(IPAddress.Loopback);
    try
    {
        var cookies = new CookieContainer();
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, CookieContainer = cookies })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{server.Port}"),
            Timeout = TimeSpan.FromSeconds(20),
        };

        // 1. Manual root URL shows PIN gate; /s/<token>/ without auth redirects to /; /api/files returns 401.
        using (var r = await http.GetAsync("/"))
            Assert(r.StatusCode == HttpStatusCode.OK && (await r.Content.ReadAsStringAsync()).Contains("Xác thực PIN"));
        using (var r = await http.GetAsync($"/s/{session.Token}/"))
            Assert(r.StatusCode == HttpStatusCode.Found && r.Headers.Location!.OriginalString == "/");
        using (var r = await http.GetAsync($"/s/{session.Token}/api/files"))
            Assert(r.StatusCode == HttpStatusCode.Unauthorized);

        // 2. Wrong PIN 5 times triggers 429 rate limiting (using CF-Connecting-IP header behind loopback)
        var wrongPin = session.Pin == "000000" ? "111111" : "000000";
        for (var i = 0; i < 4; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { pin = wrongPin }), Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("CF-Connecting-IP", "203.0.113.10");
            using var r = await http.SendAsync(req);
            Assert(r.StatusCode == HttpStatusCode.Unauthorized);
        }
        using (var req5 = new HttpRequestMessage(HttpMethod.Post, "/api/auth")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { pin = wrongPin }), Encoding.UTF8, "application/json"),
        })
        {
            req5.Headers.Add("CF-Connecting-IP", "203.0.113.10");
            using var r = await http.SendAsync(req5);
            Assert(r.StatusCode == HttpStatusCode.TooManyRequests);
        }

        // 3. Valid 6-digit PIN from another client authenticates and sets cookie
        using (var reqOk = new HttpRequestMessage(HttpMethod.Post, "/api/auth")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { pin = session.Pin }), Encoding.UTF8, "application/json"),
        })
        {
            reqOk.Headers.Add("CF-Connecting-IP", "203.0.113.20");
            using var r = await http.SendAsync(reqOk);
            Assert(r.StatusCode == HttpStatusCode.OK);
        }
        using (var r = await http.GetAsync($"/s/{session.Token}/api/files"))
        {
            Assert(r.StatusCode == HttpStatusCode.OK);
            var json = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            Assert(json.RootElement.GetProperty("mode").GetString() == "Tunnel");
            Assert(json.RootElement.GetProperty("texts").EnumerateArray().Single().GetProperty("text").GetString() == "https://cloudflare.com");
        }

        // 4. Separate client using QR link (?k=QrSecret) enters in 1 tap without typing PIN
        using var qrClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, CookieContainer = new CookieContainer() })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{server.Port}"),
        };
        using (var r = await qrClient.GetAsync($"/s/{session.Token}/?k={session.QrSecret}"))
            Assert(r.StatusCode == HttpStatusCode.OK && (await r.Content.ReadAsStringAsync()).Contains("<title>MyIsland</title>"));
        using (var r = await qrClient.GetAsync($"/s/{session.Token}/api/files"))
            Assert(r.StatusCode == HttpStatusCode.OK);

        // 5. Two-way text send from phone to PC
        using (var r = await qrClient.PostAsync($"/s/{session.Token}/api/text",
            new StringContent("{\"text\":\"Xin chào từ 4G!\"}", Encoding.UTF8, "application/json")))
        {
            Assert(r.StatusCode == HttpStatusCode.OK);
        }
        Assert(ev.Texts.Contains("Xin chào từ 4G!"));

        // 6. Chunked streaming upload (multi-part) writes atomically to disk
        var bigData = RandomNumberGenerator.GetBytes(520_000);
        using var beginRes = await qrClient.PostAsync($"/s/{session.Token}/u/begin?name={Uri.EscapeDataString("../chunked_video.mp4")}&size={bigData.Length}", null);
        Assert(beginRes.StatusCode == HttpStatusCode.OK);
        var uploadId = JsonDocument.Parse(await beginRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        Assert(File.Exists(Path.Combine(inbox, "chunked_video.mp4.part")));

        const int step = 200_000;
        for (var off = 0; off < bigData.Length; off += step)
        {
            var len = Math.Min(step, bigData.Length - off);
            using var putRes = await qrClient.PutAsync($"/s/{session.Token}/u/part?id={uploadId}&offset={off}",
                new ByteArrayContent(bigData, off, len));
            Assert(putRes.StatusCode == HttpStatusCode.OK);
        }
        using var commitRes = await qrClient.PostAsync($"/s/{session.Token}/u/commit?id={uploadId}", null);
        Assert(commitRes.StatusCode == HttpStatusCode.Created);
        Assert(File.ReadAllBytes(Path.Combine(inbox, "chunked_video.mp4")).AsSpan().SequenceEqual(bigData));
        Assert(!File.Exists(Path.Combine(inbox, "chunked_video.mp4.part")));
    }
    finally { session.Stop(); }
}));

await Test("receives uploads under safe, unique names and nothing partial", () => InDirectory(async dir =>
{
    var inbox = Path.Combine(dir, "in");
    var (session, ev, port) = Serve([], inbox);
    try
    {
        using var http = Client(port);
        var data = RandomNumberGenerator.GetBytes(700_000);
        for (var i = 0; i < 2; i++)
        {
            using var r = await http.PutAsync($"/s/{session.Token}/u?name={Uri.EscapeDataString("../../evil.txt")}", new ByteArrayContent(data));
            Assert(r.StatusCode == HttpStatusCode.Created);
            Assert(JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("name").GetString() == (i == 0 ? "evil.txt" : "evil (2).txt"));
        }
        Assert(File.ReadAllBytes(Path.Combine(inbox, "evil.txt")).AsSpan().SequenceEqual(data));
        Assert(File.ReadAllBytes(Path.Combine(inbox, "evil (2).txt")).AsSpan().SequenceEqual(data));
        Assert(!File.Exists(Path.Combine(dir, "evil.txt")));
        using (var r = await http.PutAsync($"/s/{session.Token}/u", new ByteArrayContent([])))
            Assert(r.StatusCode == HttpStatusCode.Created && File.Exists(Path.Combine(inbox, "upload")));
        using (var r = await http.PutAsync($"/s/wrong/u?name=x.txt", new ByteArrayContent([1, 2, 3]))) Assert(r.StatusCode == HttpStatusCode.NotFound);
        using (var r = await http.PostAsync($"/s/{session.Token}/u?name=x.txt", new ByteArrayContent([1, 2, 3]))) Assert(r.StatusCode == HttpStatusCode.NotFound);

        // Chunked bodies (no Content-Length) are refused.
        using (var c = new StreamContent(new MemoryStream([1, 2, 3])))
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, $"/s/{session.Token}/u?name=chunked.txt") { Content = c };
            req.Headers.TransferEncodingChunked = true;
            using var r = await http.SendAsync(req);
            Assert(r.StatusCode == HttpStatusCode.LengthRequired);
        }

        // The phone gives up halfway: the part file goes away and the transfer fails.
        using (var raw = new TcpClient())
        {
            await raw.ConnectAsync(IPAddress.Loopback, port);
            var s = raw.GetStream();
            await s.WriteAsync(Encoding.ASCII.GetBytes($"PUT /s/{session.Token}/u?name=half.jpg HTTP/1.1\r\nHost: x\r\nContent-Length: 1000000\r\n\r\n"));
            await s.WriteAsync(new byte[300_000]);
            await WaitFor(() => File.Exists(Path.Combine(inbox, "half.jpg.part")));
        }
        await WaitFor(() => ev.Rows.Values.Any(t => t is { Name: "half.jpg", Result: not null }));
        Assert(ev.Rows.Values.Single(t => t.Name == "half.jpg").Result == "failed: Cancelled on the phone");
        Assert(!File.Exists(Path.Combine(inbox, "half.jpg")) && !File.Exists(Path.Combine(inbox, "half.jpg.part")));

        var done = ev.Rows.Values.Where(t => t.Result == "done").ToList();
        Assert(done.Count == 3 && done.All(t => t.Upload && t.Saved is not null && File.Exists(t.Saved)));
        Assert(Directory.GetFiles(inbox).Length == 3);
    }
    finally { session.Stop(); }
}));

await Test("stop cancels transfers, deletes partial uploads and closes the port", () => InDirectory(async dir =>
{
    var inbox = Path.Combine(dir, "in");
    var big = Path.Combine(dir, "big.bin");
    File.WriteAllBytes(big, RandomNumberGenerator.GetBytes(8_000_000));
    var (session, ev, port) = Serve([big], inbox);

    using var upload = new TcpClient();
    await upload.ConnectAsync(IPAddress.Loopback, port);
    var us = upload.GetStream();
    await us.WriteAsync(Encoding.ASCII.GetBytes($"PUT /s/{session.Token}/u?name=photo.jpg HTTP/1.1\r\nHost: x\r\nContent-Length: 5000000\r\n\r\n"));
    await us.WriteAsync(new byte[200_000]);
    await WaitFor(() => File.Exists(Path.Combine(inbox, "photo.jpg.part")));

    using var download = new TcpClient { ReceiveBufferSize = 4096 };
    await download.ConnectAsync(IPAddress.Loopback, port);
    var ds = download.GetStream();
    await ds.WriteAsync(Encoding.ASCII.GetBytes($"GET /s/{session.Token}/d/1 HTTP/1.1\r\nHost: x\r\n\r\n"));
    _ = await ds.ReadAsync(new byte[4096]);
    await WaitFor(() => ev.Rows.Values.Any(t => !t.Upload));

    session.Stop(waitMs: 2000);
    await ev.Settled();
    Assert(!File.Exists(Path.Combine(inbox, "photo.jpg.part")) && !File.Exists(Path.Combine(inbox, "photo.jpg")));
    Assert(ev.Rows.Values.All(t => t.Result == "failed: Stopped"));
    Assert(ev.Rows.Count == 2);
    using var after = new TcpClient();
    Assert(await Refused(() => after.ConnectAsync(IPAddress.Loopback, port)));
}));

Console.WriteLine($"{checks - failures}/{checks} phone sharing checks passed.");
return failures == 0 ? 0 : 1;

// ---------- helpers ----------

async Task Test(string name, Func<Task> test)
{
    checks++;
    try { await test(); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex); }
}

static void Assert(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
{
    if (!condition) throw new Exception("Assertion failed: " + what);
}

static void Throws<T>(Action a) where T : Exception
{
    try { a(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static async Task<bool> Refused(Func<Task> a)
{
    try { await a(); return false; }
    catch (SocketException) { return true; }
}

static string Rows(bool[,] m)
{
    var sb = new StringBuilder();
    for (var y = 0; y < m.GetLength(0); y++)
    {
        if (y > 0) sb.Append('\n');
        for (var x = 0; x < m.GetLength(1); x++) sb.Append(m[y, x] ? '1' : '0');
    }
    return sb.ToString();
}

static string Hash(bool[,] m) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(Rows(m))));

static HttpHead? Head(string s) => PhoneShareHttp.ParseHead(Encoding.Latin1.GetBytes(s));

static (RangeKind Kind, long Start, long End) Range(string? h, long length)
{
    var k = PhoneShareHttp.ParseRange(h, length, out var s, out var e);
    return (k, s, e);
}

static (PhoneShareSession, Recorder, int) Serve(string[] paths, string inbox)
{
    var session = new PhoneShareSession(paths, inbox, DateTime.UtcNow.AddMinutes(15));
    var ev = new Recorder();
    var server = new PhoneShareServer(session, ev);
    server.Start(IPAddress.Loopback);
    return (session, ev, server.Port);
}

static HttpClient Client(int port) => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
{
    BaseAddress = new Uri($"http://127.0.0.1:{port}"),
    Timeout = TimeSpan.FromSeconds(20),
};

static async Task WaitFor(Func<bool> condition)
{
    for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
    if (!condition()) throw new TimeoutException("Condition not reached");
}

static async Task InDirectory(Func<string, Task> test)
{
    var dir = Path.Combine(Path.GetTempPath(), "MyIsland phone share " + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try { await test(dir); }
    finally { Directory.Delete(dir, true); }
}

sealed class Row(string name, bool upload)
{
    public string Name { get; } = name;
    public bool Upload { get; } = upload;
    public int Percent;
    public string? Result;
    public string? Saved;
}

sealed class Recorder : IPhoneShareEvents
{
    int _id;
    public ConcurrentBag<IPAddress> Devices { get; } = new();
    public ConcurrentDictionary<int, Row> Rows { get; } = new();
    public ConcurrentBag<string> Texts { get; } = new();

    public void Seen(IPAddress device) => Devices.Add(device);
    public int Begin(string name, bool upload, long total) { var id = Interlocked.Increment(ref _id); Rows[id] = new Row(name, upload); return id; }
    public void Progress(int id, int percent) => Rows[id].Percent = percent;
    public void Done(int id, string? savedPath) { Rows[id].Saved = savedPath; Rows[id].Result = "done"; }
    public void Failed(int id, string reason) => Rows[id].Result = "failed: " + reason;
    public void TextReceived(string text) => Texts.Add(text);
    public Task Settled() => WaitForAll(() => Rows.Values.All(r => r.Result is not null));

    static async Task WaitForAll(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        if (!condition()) throw new TimeoutException("Transfers did not settle");
    }
}

sealed class FakeTunnelProcess(TunnelChannelKind channel, Func<string> start) : ITunnelProcess
{
    public string? TunnelUrl { get; private set; }
    public TunnelChannelKind Channel { get; } = channel;
    public bool Disposed { get; private set; }
#pragma warning disable CS0067
    public event Action<string>? UnexpectedExit;
#pragma warning restore CS0067

    public Task<string> StartAsync(int localPort, TimeSpan timeout, CancellationToken ct = default)
    {
        TunnelUrl = start();
        return Task.FromResult(TunnelUrl);
    }

    public void Dispose() => Disposed = true;
}
