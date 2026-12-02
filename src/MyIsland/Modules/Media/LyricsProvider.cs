using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MyIsland.Core;

namespace MyIsland.Modules.Media;

internal sealed record TrackLookupKey(string Title, string Artist, string Album, TimeSpan Duration, bool HasRealTitle, string AppName = "")
{
    public string CacheKey => $"{Title.Trim().ToLowerInvariant()}\0{Artist.Trim().ToLowerInvariant()}\0{(int)Math.Round(Duration.TotalSeconds)}\0{AppName.Trim().ToLowerInvariant()}";
}

internal sealed record LyricsLoaded(string CacheKey, LyricsStatus Status, LyricsDocument? Document);

/// <summary>
/// Three-tier lyrics lookup:
/// 0) Local disk cache (%LocalAppData%\MyIsland\lyrics\*.lrc),
/// 1) lrclib.net (/api/get then /api/search?q=...) with YouTube/browser title normalization,
/// 2) YouTube Innertube closed captions fallback for browser/YouTube sources (strict duration match, manual CC preferred).
/// Always skips tracks with empty title or duration &lt;= 0 or &gt; 3600 s.
/// </summary>
internal sealed partial class LyricsProvider
{
    const int MaxCacheEntries = 32;
    const long MaxLrcFileBytes = 512 * 1024;
    const int MaxSearchDurationDiffSec = 15;
    const int StrictYouTubeDurationDiffSec = 5;
    const int RelaxedYouTubeDurationDiffSec = 10;
    const int MaxYouTubePlayerCandidates = 3;
    static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromDays(7);
    static readonly TimeSpan YouTubeLookupTimeout = TimeSpan.FromSeconds(7);

    const string AndroidClientName = "ANDROID";
    const string AndroidClientVersion = "20.10.38";
    const string AndroidUserAgent = "com.google.android.youtube/20.10.38 (Linux; U; Android 11) gzip";
    const string IosClientName = "IOS";
    const string IosClientVersion = "20.10.4";
    const string IosUserAgent = "com.google.ios.youtube/20.10.4 (iPhone16,2; U; CPU iOS 18_3_2 like Mac OS X;)";
    const string WebUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    static readonly string[] BrowserOrYouTubeTokens =
    [
        "chrome", "msedge", "edge", "coccoc", "cốc cốc", "browser", "opera", "firefox",
        "brave", "vivaldi", "arc", "chromium", "youtube", "ytm", "308046B0AF4A39CB"
    ];

    [GeneratedRegex(@"\s*[\(\[]\s*(?:(?:official\s+)?(?:music\s+video|lyric(?:s)?\s+video|video(?:\s+lyrics?)?|audio|mv|m/v|visualizer)|lyric(?:s)?\s+video|lyrics?|mv|m/v|audio|visualizer|hd|4k|hq|full\s*hd)\s*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex JunkTagRegex();

    [GeneratedRegex(@"\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring)\b[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex FeatTagRegex();

    [GeneratedRegex(@"\s*-\s*Topic$", RegexOptions.IgnoreCase)]
    private static partial Regex TopicSuffixRegex();

    [GeneratedRegex(@"\s+[-–—]\s+")]
    private static partial Regex ArtistTitleSeparatorRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"[\[\(]\s*(?:âm\s*nhạc|nhạc(?:\s*nền)?|vỗ\s*tay|cười|hát|tiếng\s+[^\]\)]+|music|applause|laughter|cheering|singing|instrumental|background\s+music|sound(?:\s+effects?)?)\s*[\]\)]", RegexOptions.IgnoreCase)]
    private static partial Regex CaptionNoiseTagRegex();

    [GeneratedRegex(@"[♪♫♬♩]+")]
    private static partial Regex MusicNoteRegex();

    static readonly HttpClient Http = CreateClient();
    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    readonly EventBus _bus;
    readonly string _cacheDir;
    readonly object _gate = new();
    readonly Dictionary<string, (LyricsStatus Status, LyricsDocument? Doc)> _memory = new(StringComparer.Ordinal);
    readonly Queue<string> _lru = new();

    public LyricsProvider(EventBus bus, string? cacheDir = null)
    {
        _bus = bus;
        _cacheDir = cacheDir ?? Path.Combine(Paths.DataDir, "lyrics");
    }

    static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyIsland/0.4.0 (Windows Desktop)");
        return client;
    }

    public static bool IsEligible(TrackLookupKey track) =>
        track.HasRealTitle
        && !string.IsNullOrWhiteSpace(track.Title)
        && track.Duration > TimeSpan.Zero
        && track.Duration.TotalSeconds <= 3600;

    internal static bool IsBrowserOrYouTubeSource(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return false;
        foreach (var token in BrowserOrYouTubeTokens)
        {
            if (appName.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public async Task LookupAsync(TrackLookupKey track, bool onlineEnabled, CancellationToken ct, bool allowAutoCaptions = false)
    {
        if (!IsEligible(track))
        {
            _bus.Post(new LyricsLoaded(track.CacheKey, LyricsStatus.Skipped, null));
            return;
        }

        var memKey = MemoryKey(track.CacheKey, allowAutoCaptions);
        lock (_gate)
        {
            if (_memory.TryGetValue(memKey, out var cached))
            {
                _bus.Post(new LyricsLoaded(track.CacheKey, cached.Status, cached.Doc));
                return;
            }
        }

        try
        {
            var path = CachePath(track.Title, track.Artist);
            if (TryReadDiskCache(path, allowAutoCaptions, out var diskStatus, out var diskDoc))
            {
                Remember(memKey, diskStatus, diskDoc);
                _bus.Post(new LyricsLoaded(track.CacheKey, diskStatus, diskDoc));
                return;
            }

            if (!onlineEnabled)
            {
                _bus.Post(new LyricsLoaded(track.CacheKey, LyricsStatus.NotFound, null));
                return;
            }

            var (status, doc, rawToSave) = await FetchOnlineLyricsAsync(track, allowAutoCaptions, ct);
            if (ct.IsCancellationRequested) return;

            if (rawToSave is not null && path is not null) TryWriteDiskCache(path, rawToSave);
            if (status != LyricsStatus.None) Remember(memKey, status, doc);
            _bus.Post(new LyricsLoaded(track.CacheKey, status == LyricsStatus.None ? LyricsStatus.NotFound : status, doc));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn($"Lyrics lookup failed for '{track.Title}'", ex);
            if (!ct.IsCancellationRequested) _bus.Post(new LyricsLoaded(track.CacheKey, LyricsStatus.NotFound, null));
        }
    }

    static string MemoryKey(string cacheKey, bool allowAutoCaptions) => $"{cacheKey}\0{(allowAutoCaptions ? '1' : '0')}";

    string? CachePath(string title, string artist)
    {
        var safeTitle = SanitizeFilePart(title);
        if (safeTitle.Length == 0) return null;
        var safeArtist = SanitizeFilePart(artist);
        var file = safeArtist.Length > 0 ? $"{safeArtist} - {safeTitle}.lrc" : $"{safeTitle}.lrc";
        return Path.Combine(_cacheDir, file);
    }

    internal static string SanitizeFilePart(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = new char[Math.Min(text.Length, 80)];
        var len = 0;
        var lastSpace = false;
        foreach (var ch in text.Trim())
        {
            if (len >= chars.Length) break;
            var c = Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch) ? ' ' : ch;
            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace && len > 0) { chars[len++] = ' '; lastSpace = true; }
            }
            else { chars[len++] = c; lastSpace = false; }
        }
        return new string(chars, 0, len).Trim(' ', '.');
    }

    static bool TryReadDiskCache(string? path, bool allowAutoCaptions, out LyricsStatus status, out LyricsDocument? doc)
    {
        status = LyricsStatus.None;
        doc = null;
        if (path is null || !File.Exists(path)) return false;
        try
        {
            var info = new FileInfo(path);
            if (info.Length == 0 || info.Length > MaxLrcFileBytes) return false;
            var text = File.ReadAllText(path);
            if (text.StartsWith("[myisland:none:noasr]", StringComparison.OrdinalIgnoreCase))
            {
                if (allowAutoCaptions || DateTime.UtcNow - info.LastWriteTimeUtc > NegativeCacheTtl) return false;
                status = LyricsStatus.NotFound;
                return true;
            }
            if (text.StartsWith("[myisland:none]", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("[myisland:instrumental]", StringComparison.OrdinalIgnoreCase))
            {
                if (DateTime.UtcNow - info.LastWriteTimeUtc > NegativeCacheTtl) return false;
                status = LyricsStatus.NotFound;
                return true;
            }
            doc = LrcParser.Parse(text);
            if (doc is null) return false;
            status = doc.IsSynced ? LyricsStatus.Synced : LyricsStatus.Plain;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Reading lyrics cache '{path}' failed", ex);
            return false;
        }
    }

    void TryWriteDiskCache(string path, string content)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, true);
        }
        catch (Exception ex) { Log.Warn($"Writing lyrics cache '{path}' failed", ex); }
    }

    void Remember(string key, LyricsStatus status, LyricsDocument? doc)
    {
        lock (_gate)
        {
            if (_memory.ContainsKey(key)) { _memory[key] = (status, doc); return; }
            while (_lru.Count >= MaxCacheEntries)
            {
                var oldest = _lru.Dequeue();
                _memory.Remove(oldest);
            }
            _lru.Enqueue(key);
            _memory[key] = (status, doc);
        }
    }

    internal static (string Title, string Artist) NormalizeTrackQuery(string rawTitle, string rawArtist)
    {
        var cleanedTitle = StripNoise(rawTitle);
        var cleanedArtist = CleanArtist(rawArtist);

        if (cleanedTitle.Length > 0)
        {
            var parts = ArtistTitleSeparatorRegex().Split(cleanedTitle, 2);
            if (parts.Length == 2)
            {
                var parsedArtist = CleanArtist(parts[0]);
                var parsedTitle = StripNoise(parts[1]);
                if (parsedArtist.Length > 0 && parsedTitle.Length > 0)
                    return (parsedTitle, parsedArtist);
            }
        }

        return (cleanedTitle.Length > 0 ? cleanedTitle : rawTitle.Trim(), cleanedArtist);
    }

    static string CleanArtist(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return StripNoise(TopicSuffixRegex().Replace(text.Trim(), ""));
    }

    static string StripNoise(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var pipeIdx = text.IndexOf('|');
        if (pipeIdx > 0) text = text[..pipeIdx];
        text = JunkTagRegex().Replace(text, " ");
        text = FeatTagRegex().Replace(text, " ");
        return MultiSpaceRegex().Replace(text, " ").Trim(' ', '-', '–', '—');
    }

    static async Task<(LyricsStatus Status, LyricsDocument? Doc, string? RawToSave)> FetchOnlineLyricsAsync(
        TrackLookupKey track, bool allowAutoCaptions, CancellationToken ct)
    {
        var (cleanTitle, cleanArtist) = NormalizeTrackQuery(track.Title, track.Artist);
        var durationSec = Math.Max(1, (int)Math.Round(track.Duration.TotalSeconds));
        var networkFailed = false;

        // Tier 1: lrclib.net (/api/get exact, then /api/search?q=...)
        LrcLibRecord? hit = null;
        var instrumental = false;
        if (!string.IsNullOrWhiteSpace(cleanArtist))
        {
            var getUrl = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(cleanTitle)}&artist_name={Uri.EscapeDataString(cleanArtist)}&duration={durationSec}"
                + (string.IsNullOrWhiteSpace(track.Album) ? "" : $"&album_name={Uri.EscapeDataString(track.Album)}");
            var (item, ok) = await GetSingleAsync(getUrl, ct);
            networkFailed |= !ok;
            if (item is not null && HasLyrics(item)) hit = item;
            else if (item is { Instrumental: true }) instrumental = true;
        }

        if (hit is null && !instrumental)
        {
            var query = string.IsNullOrWhiteSpace(cleanArtist) ? cleanTitle : $"{cleanTitle} {cleanArtist}";
            var searchUrl = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
            var (items, ok) = await SearchAsync(searchUrl, ct);
            networkFailed |= !ok;
            hit = PickBest(items, durationSec);
            if (hit is { Instrumental: true } && !HasLyrics(hit))
            {
                hit = null;
                instrumental = true;
            }
        }

        if (hit is not null)
        {
            if (!string.IsNullOrWhiteSpace(hit.SyncedLyrics) && LrcParser.Parse(hit.SyncedLyrics) is { } synced)
                return (synced.IsSynced ? LyricsStatus.Synced : LyricsStatus.Plain, synced, hit.SyncedLyrics);
            if (!string.IsNullOrWhiteSpace(hit.PlainLyrics) && LrcParser.Parse(hit.PlainLyrics) is { } plain)
                return (plain.IsSynced ? LyricsStatus.Synced : LyricsStatus.Plain, plain, hit.PlainLyrics);
        }

        if (instrumental) return (LyricsStatus.NotFound, null, "[myisland:instrumental]");

        // Tier 2: YouTube CC fallback for browser / YouTube playback sessions
        var checkYouTube = IsBrowserOrYouTubeSource(track.AppName);
        if (checkYouTube)
        {
            var (ytLrc, ytDoc, ytOk) = await FetchFromYouTubeCaptionsAsync(track, durationSec, allowAutoCaptions, ct);
            networkFailed |= !ytOk;
            if (ytDoc is not null && ytLrc is not null)
                return (ytDoc.IsSynced ? LyricsStatus.Synced : LyricsStatus.Plain, ytDoc, ytLrc);
        }

        if (networkFailed) return (LyricsStatus.NotFound, null, null);
        var negativeMarker = checkYouTube && !allowAutoCaptions ? "[myisland:none:noasr]" : "[myisland:none]";
        return (LyricsStatus.NotFound, null, negativeMarker);
    }

    static bool HasLyrics(LrcLibRecord r) => !string.IsNullOrWhiteSpace(r.SyncedLyrics) || !string.IsNullOrWhiteSpace(r.PlainLyrics);

    internal static LrcLibRecord? PickBest(IReadOnlyList<LrcLibRecord> items, int targetDurationSec)
    {
        if (items.Count == 0) return null;
        static bool WithinDuration(LrcLibRecord r, int target) =>
            r.Duration is null || Math.Abs(r.Duration.Value - target) <= MaxSearchDurationDiffSec;

        return items
            .Where(r => HasLyrics(r) && WithinDuration(r, targetDurationSec))
            .OrderByDescending(r => !string.IsNullOrWhiteSpace(r.SyncedLyrics))
            .ThenBy(r => Math.Abs((r.Duration ?? targetDurationSec) - targetDurationSec))
            .FirstOrDefault()
            ?? items.FirstOrDefault(r => r.Instrumental && WithinDuration(r, targetDurationSec));
    }

    static async Task<(LrcLibRecord? Record, bool Ok)> GetSingleAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(url, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) return (null, true);
            if (!resp.IsSuccessStatusCode) return (null, false);
            var json = await resp.Content.ReadAsStringAsync(ct);
            return (JsonSerializer.Deserialize<LrcLibRecord>(json, JsonOptions), true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Warn("lrclib /api/get failed", ex); return (null, false); }
    }

    static async Task<(IReadOnlyList<LrcLibRecord> Items, bool Ok)> SearchAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(url, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) return ([], true);
            if (!resp.IsSuccessStatusCode) return ([], false);
            var json = await resp.Content.ReadAsStringAsync(ct);
            return (JsonSerializer.Deserialize<List<LrcLibRecord>>(json, JsonOptions) ?? [], true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Warn("lrclib /api/search failed", ex); return ([], false); }
    }

    // ---------- Tier 2: YouTube Innertube CC fallback ----------

    internal sealed record YouTubeVideoCandidate(string VideoId, string Title, int DurationSec);
    internal sealed record YouTubeCaptionTrack(string LanguageCode, string BaseUrl, bool IsAutoGenerated);
    internal sealed record CaptionCue(TimeSpan Start, TimeSpan End, string Text);

    static async Task<(string? RawLrc, LyricsDocument? Doc, bool Ok)> FetchFromYouTubeCaptionsAsync(
        TrackLookupKey track, int targetDurationSec, bool allowAutoCaptions, CancellationToken ct)
    {
        using var ytCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ytCts.CancelAfter(YouTubeLookupTimeout);
        var yct = ytCts.Token;

        try
        {
            var query = BuildYouTubeSearchQuery(track.Title, track.Artist);
            var (candidates, searchOk) = await SearchYouTubeVideosAsync(query, yct);
            if (!searchOk) return (null, null, false);

            var ordered = SelectYouTubeCandidates(candidates, targetDurationSec);
            if (ordered.Count == 0) return (null, null, true);

            var allOk = true;
            foreach (var (candidate, maxAllowedDiff) in ordered)
            {
                var (tracks, actualDurationSec, playerOk) = await FetchYouTubePlayerCaptionsAsync(candidate.VideoId, yct);
                allOk &= playerOk;
                if (!playerOk || tracks.Count == 0) continue;
                if (actualDurationSec > 0 && Math.Abs(actualDurationSec - targetDurationSec) > maxAllowedDiff) continue;

                var chosen = SelectBestCaptionTrack(tracks, allowAutoCaptions);
                if (chosen is null) continue;

                var (rawCaption, capOk) = await DownloadYouTubeCaptionAsync(chosen.BaseUrl, yct);
                allOk &= capOk;
                if (!capOk || string.IsNullOrWhiteSpace(rawCaption)) continue;

                var lrc = ConvertYouTubeCaptionsToLrc(rawCaption);
                if (lrc is null) continue;

                if (LrcParser.Parse(lrc) is { Lines.Count: > 0 } doc)
                    return (lrc, doc, true);
            }

            return (null, null, allOk);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            Log.Warn("YouTube CC lookup timed out", ex);
            return (null, null, false);
        }
        catch (Exception ex)
        {
            Log.Warn("YouTube CC lookup failed", ex);
            return (null, null, false);
        }
    }

    internal static string BuildYouTubeSearchQuery(string rawTitle, string rawArtist)
    {
        var title = rawTitle.Trim();
        var artist = rawArtist.Trim();
        if (artist.Length == 0 || title.Contains(artist, StringComparison.OrdinalIgnoreCase))
            return title;
        return $"{title} {artist}";
    }

    internal static IReadOnlyList<(YouTubeVideoCandidate Candidate, int MaxAllowedDiffSec)> SelectYouTubeCandidates(
        IReadOnlyList<YouTubeVideoCandidate> candidates, int targetDurationSec)
    {
        if (candidates.Count == 0) return [];
        var result = new List<(YouTubeVideoCandidate, int)>();

        foreach (var c in candidates
            .Where(c => Math.Abs(c.DurationSec - targetDurationSec) <= StrictYouTubeDurationDiffSec)
            .OrderBy(c => Math.Abs(c.DurationSec - targetDurationSec)))
        {
            result.Add((c, StrictYouTubeDurationDiffSec));
            if (result.Count >= MaxYouTubePlayerCandidates) return result;
        }

        foreach (var c in candidates
            .Where(c => Math.Abs(c.DurationSec - targetDurationSec) is > StrictYouTubeDurationDiffSec and <= RelaxedYouTubeDurationDiffSec)
            .OrderBy(c => Math.Abs(c.DurationSec - targetDurationSec)))
        {
            result.Add((c, RelaxedYouTubeDurationDiffSec));
            if (result.Count >= MaxYouTubePlayerCandidates) return result;
        }

        return result;
    }

    internal static YouTubeCaptionTrack? SelectBestCaptionTrack(IReadOnlyList<YouTubeCaptionTrack> tracks, bool allowAutoCaptions)
    {
        if (tracks.Count == 0) return null;

        static bool IsLang(YouTubeCaptionTrack t, string code) =>
            t.LanguageCode.Equals(code, StringComparison.OrdinalIgnoreCase)
            || t.LanguageCode.StartsWith(code + "-", StringComparison.OrdinalIgnoreCase);

        var manual = tracks.Where(t => !t.IsAutoGenerated && !string.IsNullOrWhiteSpace(t.BaseUrl)).ToList();
        if (manual.Count > 0)
        {
            return manual.FirstOrDefault(t => IsLang(t, "vi"))
                ?? manual.FirstOrDefault(t => IsLang(t, "en"))
                ?? manual[0];
        }

        if (!allowAutoCaptions) return null;

        var auto = tracks.Where(t => t.IsAutoGenerated && !string.IsNullOrWhiteSpace(t.BaseUrl)).ToList();
        if (auto.Count == 0) return null;
        return auto.FirstOrDefault(t => IsLang(t, "vi"))
            ?? auto.FirstOrDefault(t => IsLang(t, "en"))
            ?? auto[0];
    }

    internal static bool TryParseYouTubeDuration(string? text, out int seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length is < 2 or > 3) return false;

        long total = 0;
        foreach (var p in parts)
        {
            if (!int.TryParse(p.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var part) || part < 0)
                return false;
            total = total * 60 + part;
        }
        if (total <= 0 || total > 36000) return false;
        seconds = (int)total;
        return true;
    }

    static async Task<(IReadOnlyList<YouTubeVideoCandidate> Candidates, bool Ok)> SearchYouTubeVideosAsync(string query, CancellationToken ct)
    {
        var payload = new
        {
            context = new
            {
                client = new
                {
                    clientName = "WEB",
                    clientVersion = "2.20241126.01.00",
                    hl = "vi",
                    gl = "VN"
                }
            },
            query
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/search?prettyPrint=false")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.UserAgent.ParseAdd(WebUserAgent);

        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return ([], false);

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var list = new List<YouTubeVideoCandidate>();

        if (!TryGetProperty(doc.RootElement, out var sectionContents,
            "contents", "twoColumnSearchResultsRenderer", "primaryContents", "sectionListRenderer", "contents")
            || sectionContents.ValueKind != JsonValueKind.Array)
            return (list, true);

        foreach (var section in sectionContents.EnumerateArray())
        {
            if (!TryGetProperty(section, out var items, "itemSectionRenderer", "contents")
                || items.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("videoRenderer", out var vr)) continue;
                var videoId = vr.TryGetProperty("videoId", out var vidEl) ? vidEl.GetString() : null;
                var lenText = TryGetProperty(vr, out var lenEl, "lengthText", "simpleText") ? lenEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(videoId) || !TryParseYouTubeDuration(lenText, out var durSec)) continue;

                var title = ExtractRunsText(vr, "title") ?? "";
                list.Add(new YouTubeVideoCandidate(videoId, title, durSec));
                if (list.Count >= 12) return (list, true);
            }
        }

        return (list, true);
    }

    static async Task<(IReadOnlyList<YouTubeCaptionTrack> Tracks, int DurationSec, bool Ok)> FetchYouTubePlayerCaptionsAsync(string videoId, CancellationToken ct)
    {
        var (tracks, dur, statusOk, networkOk) = await FetchPlayerWithClientAsync(
            videoId, AndroidClientName, AndroidClientVersion, "3", AndroidUserAgent, isAndroid: true, ct);
        if (statusOk && tracks.Count > 0) return (tracks, dur, true);

        var (iosTracks, iosDur, iosStatusOk, iosNetworkOk) = await FetchPlayerWithClientAsync(
            videoId, IosClientName, IosClientVersion, "5", IosUserAgent, isAndroid: false, ct);
        if (iosStatusOk) return (iosTracks, iosDur, true);

        return (tracks, dur, networkOk || iosNetworkOk);
    }

    static async Task<(IReadOnlyList<YouTubeCaptionTrack> Tracks, int DurationSec, bool StatusOk, bool NetworkOk)> FetchPlayerWithClientAsync(
        string videoId, string clientName, string clientVersion, string clientId, string userAgent, bool isAndroid, CancellationToken ct)
    {
        object clientObj = isAndroid
            ? new { clientName, clientVersion, androidSdkVersion = 30, hl = "vi", gl = "VN" }
            : new { clientName, clientVersion, deviceMake = "Apple", deviceModel = "iPhone16,2", hl = "vi", gl = "VN" };

        var payload = new { context = new { client = clientObj }, videoId };
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.UserAgent.ParseAdd(userAgent);
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", clientId);
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", clientVersion);

        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return ([], 0, false, false);

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var status = TryGetProperty(root, out var stEl, "playabilityStatus", "status") ? stEl.GetString() : null;
        if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
            return ([], 0, false, true);

        var durationSec = 0;
        if (TryGetProperty(root, out var lenEl, "videoDetails", "lengthSeconds")
            && int.TryParse(lenEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDur))
            durationSec = parsedDur;

        var tracks = new List<YouTubeCaptionTrack>();
        if (TryGetProperty(root, out var capArr, "captions", "playerCaptionsTracklistRenderer", "captionTracks")
            && capArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in capArr.EnumerateArray())
            {
                var lang = t.TryGetProperty("languageCode", out var langEl) ? langEl.GetString() ?? "" : "";
                var baseUrl = t.TryGetProperty("baseUrl", out var urlEl) ? urlEl.GetString() ?? "" : "";
                var kind = t.TryGetProperty("kind", out var kindEl) ? kindEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(baseUrl)) continue;
                tracks.Add(new YouTubeCaptionTrack(lang, baseUrl, string.Equals(kind, "asr", StringComparison.OrdinalIgnoreCase)));
            }
        }

        return (tracks, durationSec, true, true);
    }

    static async Task<(string? Content, bool Ok)> DownloadYouTubeCaptionAsync(string baseUrl, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl);
        req.Headers.UserAgent.ParseAdd(AndroidUserAgent);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return (null, false);
        var content = await resp.Content.ReadAsStringAsync(ct);
        return (content, true);
    }

    internal static string? ConvertYouTubeCaptionsToLrc(string rawCaptions)
    {
        if (string.IsNullOrWhiteSpace(rawCaptions)) return null;

        var cues = ParseCaptionCues(rawCaptions);
        if (cues.Count == 0) return null;

        var merged = MergeShortBrokenCues(cues);
        if (merged.Count == 0) return null;

        var sb = new StringBuilder();
        sb.AppendLine("[by:YouTube CC]");
        foreach (var cue in merged)
        {
            var t = cue.Start < TimeSpan.Zero ? TimeSpan.Zero : cue.Start;
            var totalMin = (int)t.TotalMinutes;
            var sec = t.Seconds;
            var cs = t.Milliseconds / 10;
            sb.Append('[')
              .Append(totalMin.ToString("00", CultureInfo.InvariantCulture))
              .Append(':')
              .Append(sec.ToString("00", CultureInfo.InvariantCulture))
              .Append('.')
              .Append(cs.ToString("00", CultureInfo.InvariantCulture))
              .Append(']')
              .AppendLine(cue.Text);
        }
        return sb.ToString();
    }

    static List<CaptionCue> ParseCaptionCues(string raw)
    {
        var trimmed = raw.TrimStart();
        if (trimmed.StartsWith('{'))
            return ParseJson3Captions(trimmed);
        if (trimmed.StartsWith('<'))
            return ParseXmlCaptions(trimmed);
        return [];
    }

    static List<CaptionCue> ParseJson3Captions(string json)
    {
        var cues = new List<CaptionCue>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
                return cues;

            foreach (var ev in events.EnumerateArray())
            {
                if (!ev.TryGetProperty("tStartMs", out var tEl) || !tEl.TryGetInt64(out var startMs)) continue;
                var durMs = ev.TryGetProperty("dDurationMs", out var dEl) && dEl.TryGetInt64(out var d) ? d : 0;
                if (!ev.TryGetProperty("segs", out var segs) || segs.ValueKind != JsonValueKind.Array) continue;

                var sb = new StringBuilder();
                foreach (var seg in segs.EnumerateArray())
                {
                    if (seg.TryGetProperty("utf8", out var uEl) && uEl.GetString() is { } part)
                        sb.Append(part);
                }

                var cleaned = CleanCaptionCueText(sb.ToString());
                if (cleaned.Length == 0) continue;

                var start = TimeSpan.FromMilliseconds(Math.Max(0, startMs));
                var end = durMs > 0 ? start + TimeSpan.FromMilliseconds(durMs) : start;
                cues.Add(new CaptionCue(start, end, cleaned));
            }
        }
        catch (Exception ex) { Log.Warn("Failed parsing YouTube json3 captions", ex); }
        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        return cues;
    }

    static List<CaptionCue> ParseXmlCaptions(string xml)
    {
        var cues = new List<CaptionCue>();
        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null) return cues;

            if (root.Name.LocalName.Equals("timedtext", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var p in root.Descendants("p"))
                {
                    if (!double.TryParse(p.Attribute("t")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var tMs))
                        continue;
                    double.TryParse(p.Attribute("d")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dMs);
                    var cleaned = CleanCaptionCueText(p.Value);
                    if (cleaned.Length == 0) continue;

                    var start = TimeSpan.FromMilliseconds(Math.Max(0, tMs));
                    var end = dMs > 0 ? start + TimeSpan.FromMilliseconds(dMs) : start;
                    cues.Add(new CaptionCue(start, end, cleaned));
                }
            }
            else if (root.Name.LocalName.Equals("transcript", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var el in root.Descendants("text"))
                {
                    if (!double.TryParse(el.Attribute("start")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var startSec))
                        continue;
                    double.TryParse(el.Attribute("dur")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var durSec);
                    var cleaned = CleanCaptionCueText(el.Value);
                    if (cleaned.Length == 0) continue;

                    var start = TimeSpan.FromSeconds(Math.Max(0, startSec));
                    var end = durSec > 0 ? start + TimeSpan.FromSeconds(durSec) : start;
                    cues.Add(new CaptionCue(start, end, cleaned));
                }
            }
        }
        catch (Exception ex) { Log.Warn("Failed parsing YouTube XML captions", ex); }
        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        return cues;
    }

    internal static string CleanCaptionCueText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var text = WebUtility.HtmlDecode(raw);
        text = HtmlBreakRegex().Replace(text, " ");
        text = HtmlTagRegex().Replace(text, "");
        text = WebUtility.HtmlDecode(text);
        text = CaptionNoiseTagRegex().Replace(text, " ");
        text = MusicNoteRegex().Replace(text, " ");
        text = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        text = MultiSpaceRegex().Replace(text, " ").Trim();
        return IsOnlyPunctuationOrDash(text) ? "" : text;
    }

    static bool IsOnlyPunctuationOrDash(string text)
    {
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch)) return false;
        }
        return true;
    }

    internal static List<CaptionCue> MergeShortBrokenCues(IReadOnlyList<CaptionCue> cues)
    {
        var merged = new List<CaptionCue>();
        foreach (var cue in cues)
        {
            if (string.IsNullOrWhiteSpace(cue.Text)) continue;
            if (merged.Count == 0)
            {
                merged.Add(cue);
                continue;
            }

            var prev = merged[^1];
            if (string.Equals(prev.Text, cue.Text, StringComparison.OrdinalIgnoreCase)
                && (cue.Start - prev.Start) <= TimeSpan.FromMilliseconds(500))
                continue;

            if (ShouldMergeWithPrevious(prev, cue))
            {
                merged[^1] = prev with
                {
                    End = cue.End > prev.End ? cue.End : prev.End,
                    Text = $"{prev.Text} {cue.Text}"
                };
            }
            else
            {
                merged.Add(cue);
            }
        }
        return merged;
    }

    static bool ShouldMergeWithPrevious(CaptionCue prev, CaptionCue next)
    {
        var combinedLen = prev.Text.Length + 1 + next.Text.Length;
        if (combinedLen > 64) return false;
        if ((next.Start - prev.Start) > TimeSpan.FromSeconds(4.0)) return false;
        if (next.Text.StartsWith('-')) return false;

        var last = prev.Text[^1];
        if (last is '.' or '!' or '?' or '…') return false;

        if (prev.Text.Length < 24) return true;
        return combinedLen <= 55
            && (next.Start - prev.Start) <= TimeSpan.FromSeconds(2.5)
            && CountWords(prev.Text) <= 4;
    }

    static int CountWords(string text)
    {
        var count = 0;
        var inWord = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) inWord = false;
            else if (!inWord) { inWord = true; count++; }
        }
        return count;
    }

    static bool TryGetProperty(JsonElement root, out JsonElement value, params string[] path)
    {
        value = root;
        foreach (var key in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value))
                return false;
        }
        return true;
    }

    static string? ExtractRunsText(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var obj)) return null;
        if (obj.TryGetProperty("simpleText", out var simple) && simple.GetString() is { } s) return s;
        if (obj.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var run in runs.EnumerateArray())
            {
                if (run.TryGetProperty("text", out var tEl)) sb.Append(tEl.GetString());
            }
            return sb.ToString();
        }
        return null;
    }

    internal sealed class LrcLibRecord
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("trackName")] public string? TrackName { get; set; }
        [JsonPropertyName("artistName")] public string? ArtistName { get; set; }
        [JsonPropertyName("albumName")] public string? AlbumName { get; set; }
        [JsonPropertyName("duration")] public double? Duration { get; set; }
        [JsonPropertyName("instrumental")] public bool Instrumental { get; set; }
        [JsonPropertyName("plainLyrics")] public string? PlainLyrics { get; set; }
        [JsonPropertyName("syncedLyrics")] public string? SyncedLyrics { get; set; }
    }
}
