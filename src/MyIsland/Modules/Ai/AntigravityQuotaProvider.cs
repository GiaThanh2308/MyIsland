using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyIsland.Core;

namespace MyIsland.Modules.Ai;

internal sealed record AntigravityPromptCredits(double Available, double Monthly, double UsedPercent, double RemainingPercent);

internal sealed record AntigravityModelQuota(
    string Label,
    string ModelId,
    double? RemainingFraction,
    double? UsedPercent,
    double? RemainingPercent,
    DateTime? ResetTimeUtc,
    bool IsExhausted,
    bool IsDisabled = false);

internal sealed record AntigravityQuotaSnapshot(
    DateTime TimestampUtc,
    string? PlanName,
    AntigravityPromptCredits? PromptCredits,
    IReadOnlyList<AntigravityModelQuota> Models,
    bool IsFromCache = false)
{
    public AntigravityModelQuota? PickPrimaryModel()
    {
        if (Models.Count == 0) return null;
        var withQuota = Models.Where(m => m.UsedPercent.HasValue).ToList();
        if (withQuota.Count == 0) return Models[0];
        var active = withQuota.Where(m => !m.IsDisabled).ToList();
        var pool = active.Count > 0 ? active : withQuota;
        return pool
            .OrderByDescending(m => m.UsedPercent!.Value)
            .ThenByDescending(m => m.Label.Contains("Gemini", StringComparison.OrdinalIgnoreCase) && !m.Label.Contains("Flash", StringComparison.OrdinalIgnoreCase))
            .ThenBy(m => m.Label, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    /// <summary>
    /// Selects up to 2 distinct quota lines for the Google Antigravity card.
    /// Defaults to Hydrogen 4 (Weekly if distinct windows exist) for Line 1 and Hydrogen 4 (5h) or the next distinct active quota pool for Line 2.
    /// Never duplicates or fabricates a missing window.
    /// </summary>
    public (AntigravityModelQuota? Line1, AntigravityModelQuota? Line2) PickDisplayPair(
        string? line1Setting = null,
        string? line2Setting = null,
        DateTime? nowUtc = null)
    {
        var withQuota = Models.Where(m => m.UsedPercent.HasValue).ToList();
        if (withQuota.Count == 0) return (null, null);

        var active = withQuota.Where(m => !m.IsDisabled).ToList();
        var pool = active.Count > 0 ? active : withQuota;
        var refUtc = nowUtc ?? TimestampUtc;

        AntigravityModelQuota? FindExplicit(string? setting)
        {
            if (string.IsNullOrWhiteSpace(setting)) return null;
            var key = setting.Trim();
            return withQuota.FirstOrDefault(m =>
                m.Label.Equals(key, StringComparison.OrdinalIgnoreCase)
                || m.ModelId.Equals(key, StringComparison.OrdinalIgnoreCase));
        }

        static bool IsHydrogen4(AntigravityModelQuota m) =>
            m.Label.Contains("Hydrogen", StringComparison.OrdinalIgnoreCase);

        static bool LooksLike5h(AntigravityModelQuota m, DateTime now) =>
            m.Label.Contains("5h", StringComparison.OrdinalIgnoreCase)
            || m.Label.Contains("5-hour", StringComparison.OrdinalIgnoreCase)
            || m.Label.Contains("5 hour", StringComparison.OrdinalIgnoreCase)
            || (m.ResetTimeUtc is { } rt && rt > now && (rt - now) <= TimeSpan.FromHours(12));

        static bool LooksLikeWeekly(AntigravityModelQuota m, DateTime now) =>
            m.Label.Contains("Weekly", StringComparison.OrdinalIgnoreCase)
            || m.Label.Contains("7d", StringComparison.OrdinalIgnoreCase)
            || m.Label.Contains("7-day", StringComparison.OrdinalIgnoreCase)
            || m.Label.Contains("Tuần", StringComparison.OrdinalIgnoreCase)
            || (m.ResetTimeUtc is { } rt && (rt - now) > TimeSpan.FromHours(12));

        static int VariantRank(AntigravityModelQuota m)
        {
            if (m.Label.Contains("(High)", StringComparison.OrdinalIgnoreCase)) return 4;
            if (m.Label.Contains("(Medium)", StringComparison.OrdinalIgnoreCase)) return 3;
            if (m.Label.Contains("(Low)", StringComparison.OrdinalIgnoreCase)) return 2;
            if (m.Label.Contains("(XHigh)", StringComparison.OrdinalIgnoreCase)) return 1;
            return 0;
        }

        static bool IsDistinctPool(AntigravityModelQuota a, AntigravityModelQuota b)
        {
            if (ReferenceEquals(a, b)) return false;
            if (a.Label.Equals(b.Label, StringComparison.OrdinalIgnoreCase) && a.ModelId.Equals(b.ModelId, StringComparison.OrdinalIgnoreCase))
                return false;
            if (a.ResetTimeUtc != b.ResetTimeUtc) return true;
            if (a.UsedPercent.HasValue && b.UsedPercent.HasValue && Math.Abs(a.UsedPercent.Value - b.UsedPercent.Value) > 0.01) return true;
            return false;
        }

        var line1 = FindExplicit(line1Setting);
        if (line1 is null)
        {
            var hydro = pool.Where(IsHydrogen4).ToList();
            if (hydro.Count > 0)
            {
                line1 = hydro
                    .OrderByDescending(m => LooksLikeWeekly(m, refUtc))
                    .ThenBy(m => LooksLike5h(m, refUtc))
                    .ThenByDescending(VariantRank)
                    .ThenByDescending(m => m.UsedPercent!.Value)
                    .ThenBy(m => m.Label, StringComparer.OrdinalIgnoreCase)
                    .First();
            }
            else
            {
                line1 = PickPrimaryModel();
            }
        }

        if (line1 is null) return (null, null);

        var line2 = FindExplicit(line2Setting);
        if (line2 is null)
        {
            // 1. Prefer a genuine second Hydrogen 4 window (e.g. 5-hour bucket distinct from Line 1).
            var hydro2 = pool
                .Where(m => IsHydrogen4(m) && IsDistinctPool(line1, m))
                .OrderByDescending(m => LooksLike5h(m, refUtc))
                .ThenByDescending(VariantRank)
                .ThenByDescending(m => m.UsedPercent!.Value)
                .FirstOrDefault();

            // 2. Otherwise fall back to the next distinct active quota pool (never fabricate or duplicate Line 1).
            line2 = hydro2 ?? pool
                .Where(m => IsDistinctPool(line1, m))
                .OrderByDescending(m => m.Label.Contains("Claude", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(m => m.UsedPercent!.Value)
                .ThenByDescending(VariantRank)
                .ThenBy(m => m.Label, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        return (line1, line2);
    }

    public static string FormatShortLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        var s = label.Trim();
        if (s.StartsWith("Gemini 4 Hydrogen", StringComparison.OrdinalIgnoreCase))
        {
            var rest = s["Gemini 4 Hydrogen".Length..].Trim();
            if (rest.Contains("5h", StringComparison.OrdinalIgnoreCase) || rest.Contains("5-hour", StringComparison.OrdinalIgnoreCase))
                return "Hydrogen 4 (5h)";
            if (rest.Contains("Weekly", StringComparison.OrdinalIgnoreCase) || rest.Contains("7d", StringComparison.OrdinalIgnoreCase) || rest.Contains("Tuần", StringComparison.OrdinalIgnoreCase))
                return "Hydrogen 4 (Tuần)";
            if (rest.Contains("XHigh", StringComparison.OrdinalIgnoreCase))
                return "Hydrogen 4 (XHigh)";
            if (rest.Contains("Medium", StringComparison.OrdinalIgnoreCase))
                return "Hydrogen 4 (Med)";
            if (rest.Contains("Low", StringComparison.OrdinalIgnoreCase))
                return "Hydrogen 4 (Low)";
            return "Hydrogen 4";
        }
        foreach (var suffix in new[] { " (Thinking)", " (High)", " (Medium)", " (Low)" })
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return s[..^suffix.Length];
        }
        return s;
    }
}

/// <summary>
/// Queries the local Google Antigravity language server over loopback HTTP/HTTPS using its CSRF token (no wmic.exe, no external shell),
/// parses <c>GetUserStatus</c> quota &amp; prompt credits, and persists the last valid snapshot to <c>%LocalAppData%\MyIsland</c>.
/// </summary>
internal sealed partial class AntigravityQuotaProvider
{
    internal sealed record ProcessCandidate(int Pid, int ExtensionPort, int HttpPort, int HttpsPort, string CsrfToken, bool IsHub);
    internal sealed record WorkingEndpoint(int Port, bool UseTls, string CsrfToken, string? PrefetchedStatusJson);

    const string GetUnleashPath = "/exa.language_server_pb.LanguageServerService/GetUnleashData";
    const string GetUserStatusPath = "/exa.language_server_pb.LanguageServerService/GetUserStatus";
    const string CacheFileName = "antigravity-quota-cache.json";
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);

    static readonly string[] TargetProcessNames = ["language_server", "language_server_windows_x64", "language_server_windows_arm", "agy"];

    static readonly JsonSerializerOptions CacheJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    static readonly Lazy<HttpClient> PlainHttp = new(() => new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
        ConnectTimeout = RequestTimeout,
    }) { Timeout = RequestTimeout });

    static readonly Lazy<HttpClient> LoopbackHttps = new(() => new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
        ConnectTimeout = RequestTimeout,
        SslOptions = new SslClientAuthenticationOptions
        {
            // Antigravity's local language server uses a self-signed certificate on 127.0.0.1 only.
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        },
    }) { Timeout = RequestTimeout });

    public static string CachePath => Path.Combine(Paths.DataDir, CacheFileName);

    public async Task<AntigravityQuotaSnapshot?> FetchAsync(CancellationToken ct)
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var candidates = FindCandidates(home);
            if (candidates.Count == 0) return null;

            var endpoint = await FindWorkingEndpointAsync(candidates, ct).ConfigureAwait(false);
            if (endpoint is null) return null;

            string? json = endpoint.PrefetchedStatusJson;
            if (string.IsNullOrWhiteSpace(json))
            {
                const string payload = """{"metadata":{"ideName":"antigravity","extensionName":"antigravity","locale":"en"}}""";
                var (ok, status, body) = await PostJsonAsync(endpoint.Port, endpoint.UseTls, endpoint.CsrfToken, GetUserStatusPath, payload, ct).ConfigureAwait(false);
                if (!ok || status is < 200 or >= 300 || string.IsNullOrWhiteSpace(body)) return null;
                json = body;
            }

            using var doc = JsonDocument.Parse(json);
            var snapshot = ParseGetUserStatusResponse(doc.RootElement, DateTime.UtcNow);
            if (snapshot is not null) SaveCache(snapshot);
            return snapshot;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            Log.Warn("Antigravity quota fetch failed", ex);
            return null;
        }
    }

    public static AntigravityQuotaSnapshot? LoadCache()
    {
        try
        {
            var path = CachePath;
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return null;
            var cached = JsonSerializer.Deserialize<AntigravityQuotaSnapshot>(text, CacheJson);
            return cached is { Models.Count: > 0 } or { PromptCredits: not null } ? cached with { IsFromCache = true } : null;
        }
        catch (Exception ex)
        {
            Log.Warn("Reading Antigravity quota cache failed", ex);
            return null;
        }
    }

    public static void SaveCache(AntigravityQuotaSnapshot snapshot, string? pathOverride = null)
    {
        try
        {
            var path = pathOverride ?? CachePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var toStore = snapshot with { IsFromCache = false };
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(toStore, CacheJson));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn("Saving Antigravity quota cache failed", ex);
        }
    }

    // ---------- Process & CommandLine Parsing (pure / unit-testable) ----------

    internal static bool IsAntigravityCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return false;
        if (AppDataDirRegex().IsMatch(commandLine)) return true;
        if (commandLine.Contains("antigravity", StringComparison.OrdinalIgnoreCase)) return true;
        if (commandLine.Contains("agy", StringComparison.OrdinalIgnoreCase) && commandLine.Contains("--hub", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static ProcessCandidate? ParseCandidate(int pid, string? commandLine, string userHome)
    {
        if (pid <= 0) return null;
        var cmd = commandLine ?? "";
        var hasCmdMatch = IsAntigravityCommandLine(cmd);

        string? csrf = null;
        var csrfMatch = CsrfTokenRegex().Match(cmd);
        if (csrfMatch.Success) csrf = csrfMatch.Groups[1].Value;

        var portMatch = ExtensionPortRegex().Match(cmd);
        var extPort = portMatch.Success && int.TryParse(portMatch.Groups[1].Value, out var ep) ? ep : 0;
        var isHub = HubFlagRegex().IsMatch(cmd);

        int httpPort = 0, httpsPort = 0;
        if (string.IsNullOrEmpty(csrf))
        {
            var hubPortMatch = HubPortRegex().Match(cmd);
            if (hubPortMatch.Success && int.TryParse(hubPortMatch.Groups[1].Value, out var hp))
            {
                (csrf, httpPort, httpsPort) = ReadHubDaemonFile(Path.Combine(userHome, ".gemini", "antigravity", "daemon", $"hub_{hp}.json"), pid);
            }
            if (string.IsNullOrEmpty(csrf))
            {
                (csrf, httpPort, httpsPort) = FindHubDaemonByPid(userHome, pid);
            }
        }
        else if (!hasCmdMatch)
        {
            return null;
        }

        if (string.IsNullOrEmpty(csrf)) return null;
        if (!hasCmdMatch && httpPort == 0 && httpsPort == 0) return null;

        return new ProcessCandidate(pid, extPort, httpPort, httpsPort, csrf, isHub);
    }

    internal static (string? CsrfToken, int HttpPort, int HttpsPort) ReadHubDaemonFile(string filePath, int expectedPid)
    {
        try
        {
            if (!File.Exists(filePath)) return (null, 0, 0);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(filePath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, 0, 0);
            if (!root.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out var filePid) || filePid != expectedPid)
                return (null, 0, 0);
            var token = root.GetStringOrNull("csrfToken");
            if (string.IsNullOrEmpty(token) || !ValidTokenRegex().IsMatch(token)) return (null, 0, 0);
            var httpPort = root.TryGetProperty("httpPort", out var hp) && hp.TryGetInt32(out var h) ? h : 0;
            var httpsPort = root.TryGetProperty("httpsPort", out var hsp) && hsp.TryGetInt32(out var hs) ? hs : 0;
            return (token, httpPort, httpsPort);
        }
        catch { return (null, 0, 0); }
    }

    static (string? CsrfToken, int HttpPort, int HttpsPort) FindHubDaemonByPid(string userHome, int pid)
    {
        try
        {
            var dir = Path.Combine(userHome, ".gemini", "antigravity", "daemon");
            if (!Directory.Exists(dir)) return (null, 0, 0);
            foreach (var file in Directory.EnumerateFiles(dir, "hub_*.json").OrderByDescending(File.GetLastWriteTimeUtc))
            {
                var res = ReadHubDaemonFile(file, pid);
                if (res.CsrfToken is not null) return res;
            }
        }
        catch { /* ignore unreadable daemon folder */ }
        return (null, 0, 0);
    }

    static List<ProcessCandidate> FindCandidates(string userHome)
    {
        var list = new List<ProcessCandidate>();
        var seenPids = new HashSet<int>();
        foreach (var procName in TargetProcessNames)
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(procName); }
            catch { continue; }
            foreach (var p in procs)
            {
                using (p)
                {
                    if (!seenPids.Add(p.Id)) continue;
                    var cmd = TryReadCommandLine(p.Id);
                    var candidate = ParseCandidate(p.Id, cmd, userHome);
                    if (candidate is not null) list.Add(candidate);
                }
            }
        }
        return list;
    }

    async Task<WorkingEndpoint?> FindWorkingEndpointAsync(List<ProcessCandidate> candidates, CancellationToken ct)
    {
        foreach (var c in candidates)
        {
            var targets = new List<(int Port, bool UseTls)>();
            var seen = new HashSet<(int, bool)>();
            void Add(int port, bool tls) { if (port > 0 && seen.Add((port, tls))) targets.Add((port, tls)); }

            if (c.HttpPort > 0) Add(c.HttpPort, false);
            if (c.HttpsPort > 0) Add(c.HttpsPort, true);
            if (c.ExtensionPort > 0)
            {
                Add(c.ExtensionPort, !c.IsHub);
                Add(c.ExtensionPort, c.IsHub);
            }

            foreach (var port in GetListeningPortsForPid(c.Pid))
            {
                Add(port, !c.IsHub);
                Add(port, c.IsHub);
            }

            foreach (var (port, useTls) in targets)
            {
                ct.ThrowIfCancellationRequested();
                const string unleashBody = """{"metadata":{"ideName":"antigravity","extensionName":"antigravity","ideVersion":"unknown","locale":"en"}}""";
                var unleash = await PostJsonAsync(port, useTls, c.CsrfToken, GetUnleashPath, unleashBody, ct).ConfigureAwait(false);
                if (unleash.Ok && IsJsonObject(unleash.Body))
                    return new WorkingEndpoint(port, useTls, c.CsrfToken, null);

                if (unleash.StatusCode == 404)
                {
                    const string statusBody = """{"metadata":{"ideName":"antigravity","extensionName":"antigravity","locale":"en"}}""";
                    var status = await PostJsonAsync(port, useTls, c.CsrfToken, GetUserStatusPath, statusBody, ct).ConfigureAwait(false);
                    if (status.Ok && HasUserStatusObject(status.Body))
                        return new WorkingEndpoint(port, useTls, c.CsrfToken, status.Body);
                }
            }
        }
        return null;
    }

    static async Task<(bool Ok, int StatusCode, string? Body)> PostJsonAsync(int port, bool useTls, string csrfToken, string path, string jsonBody, CancellationToken ct)
    {
        try
        {
            var scheme = useTls ? "https" : "http";
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{scheme}://127.0.0.1:{port}{path}");
            req.Headers.Add("Connect-Protocol-Version", "1");
            req.Headers.Add("X-Codeium-Csrf-Token", csrfToken);
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

            var client = useTls ? LoopbackHttps.Value : PlainHttp.Value;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RequestTimeout);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return (resp.IsSuccessStatusCode, (int)resp.StatusCode, body);
        }
        catch { return (false, 0, null); }
    }

    static bool IsJsonObject(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        try { using var d = JsonDocument.Parse(body); return d.RootElement.ValueKind == JsonValueKind.Object; }
        catch { return false; }
    }

    static bool HasUserStatusObject(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            using var d = JsonDocument.Parse(body);
            return d.RootElement.ValueKind == JsonValueKind.Object
                && TryProp(d.RootElement, "userStatus", "user_status", out var us)
                && us.ValueKind == JsonValueKind.Object;
        }
        catch { return false; }
    }

    // ---------- JSON Response Parsing (pure / unit-testable) ----------

    internal static AntigravityQuotaSnapshot? ParseGetUserStatusResponse(JsonElement root, DateTime nowUtc)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!TryProp(root, "userStatus", "user_status", out var userStatus) || userStatus.ValueKind != JsonValueKind.Object)
            return null;

        string? planName = null;
        AntigravityPromptCredits? promptCredits = null;

        if (TryProp(userStatus, "planStatus", "plan_status", out var planStatus) && planStatus.ValueKind == JsonValueKind.Object)
        {
            if (TryProp(planStatus, "planInfo", "plan_info", out var planInfo) && planInfo.ValueKind == JsonValueKind.Object)
            {
                planName = StrProp(planInfo, "planName", "plan_name");
                if (TryDoubleProp(planInfo, "monthlyPromptCredits", "monthly_prompt_credits", out var monthly)
                    && monthly > 0
                    && TryDoubleProp(planStatus, "availablePromptCredits", "available_prompt_credits", out var available))
                {
                    var remPct = Math.Clamp(available / monthly * 100.0, 0, 100);
                    var usedPct = Math.Clamp((monthly - available) / monthly * 100.0, 0, 100);
                    promptCredits = new AntigravityPromptCredits(available, monthly, usedPct, remPct);
                }
            }
        }
        if (string.IsNullOrWhiteSpace(planName) && TryProp(userStatus, "userTier", "user_tier", out var tier) && tier.ValueKind == JsonValueKind.Object)
            planName = StrProp(tier, "name");

        var models = new List<AntigravityModelQuota>();
        if (TryProp(userStatus, "cascadeModelConfigData", "cascade_model_config_data", out var cascade)
            && cascade.ValueKind == JsonValueKind.Object
            && TryProp(cascade, "clientModelConfigs", "client_model_configs", out var configs)
            && configs.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in configs.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var label = StrProp(m, "label");
                if (string.IsNullOrWhiteSpace(label)) continue;

                var modelId = "unknown";
                if (TryProp(m, "modelOrAlias", "model_or_alias", out var moa) && moa.ValueKind == JsonValueKind.Object)
                    modelId = StrProp(moa, "model") ?? "unknown";

                double? remFrac = null;
                DateTime? resetUtc = null;
                if (TryProp(m, "quotaInfo", "quota_info", out var qi) && qi.ValueKind == JsonValueKind.Object)
                {
                    var resetRaw = StrProp(qi, "resetTime", "reset_time");
                    if (!string.IsNullOrWhiteSpace(resetRaw)
                        && DateTimeOffset.TryParse(resetRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                    {
                        resetUtc = dto.UtcDateTime;
                    }
                    remFrac = ResolveRemainingFraction(qi, resetRaw);
                }

                double? remPct = remFrac.HasValue ? Math.Clamp(remFrac.Value * 100.0, 0, 100) : null;
                double? usedPct = remFrac.HasValue ? Math.Clamp((1.0 - remFrac.Value) * 100.0, 0, 100) : null;
                var isDisabled = BoolProp(m, "disabled");
                models.Add(new AntigravityModelQuota(label, modelId, remFrac, usedPct, remPct, resetUtc, remFrac == 0, isDisabled));
            }
        }

        models.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
        return new AntigravityQuotaSnapshot(nowUtc, string.IsNullOrWhiteSpace(planName) ? null : planName, promptCredits, models);
    }

    /// <summary>
    /// Proto3 omission fallback (from AntigravityQuota): when quotaInfo exists and remainingFraction is omitted,
    /// a valid non-epoch resetTime means exhausted (0.0), while an empty or epoch resetTime means full (1.0).
    /// </summary>
    internal static double? ResolveRemainingFraction(JsonElement quotaInfo, string? resetTimeRaw)
    {
        if (TryDoubleProp(quotaInfo, "remainingFraction", "remaining_fraction", out var val))
            return Math.Clamp(val, 0, 1);

        var rt = resetTimeRaw?.Trim() ?? "";
        if (rt.Length == 0) return 1.0;
        if (!DateTimeOffset.TryParse(rt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return null;
        var unixMs = dto.ToUnixTimeMilliseconds();
        return unixMs == 0 ? 1.0 : unixMs > 0 ? 0.0 : null;
    }

    static bool TryProp(JsonElement obj, string camel, string snake, out JsonElement value) =>
        obj.TryGetProperty(camel, out value) || obj.TryGetProperty(snake, out value);

    static string? StrProp(JsonElement obj, string camel, string? snake = null)
    {
        if (obj.TryGetProperty(camel, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString();
        if (snake is not null && obj.TryGetProperty(snake, out v) && v.ValueKind == JsonValueKind.String) return v.GetString();
        return null;
    }

    static bool BoolProp(JsonElement obj, string camel, string? snake = null)
    {
        if (obj.TryGetProperty(camel, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False) return v.GetBoolean();
        if (snake is not null && obj.TryGetProperty(snake, out v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False) return v.GetBoolean();
        return false;
    }

    static bool TryDoubleProp(JsonElement obj, string camel, string snake, out double value)
    {
        value = 0;
        if (!TryProp(obj, camel, snake, out var v)) return false;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d)) { value = d; return true; }
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    // ---------- Win32 Process CommandLine & TCP Table (no wmic.exe, no PowerShell) ----------

    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const int ProcessCommandLineInformation = 60;
    const int AF_INET = 2;
    const int TCP_TABLE_OWNER_PID_ALL = 5;
    const uint MIB_TCP_STATE_LISTEN = 2;
    const uint LoopbackAddrNetOrder = 0x0100007F; // 127.0.0.1 in network byte order

    [StructLayout(LayoutKind.Sequential)]
    struct UNICODE_STRING { public ushort Length, MaximumLength; public nint Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    struct MIB_TCPROW_OWNER_PID { public uint state, localAddr, localPort, remoteAddr, remotePort, owningPid; }

    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint process, int infoClass, nint info, int infoLength, out int returnLength);
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(nint tcpTable, ref int size, bool sort, int ipVersion, int tableClass, uint reserved);

    static string? TryReadCommandLine(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == 0) return null;
        try
        {
            var size = 4096;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    var status = NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, size, out var needed);
                    if (status == 0)
                    {
                        var us = Marshal.PtrToStructure<UNICODE_STRING>(buf);
                        return us.Buffer != 0 && us.Length > 0 ? Marshal.PtrToStringUni(us.Buffer, us.Length / 2) : null;
                    }
                    if (needed > size && needed <= 1024 * 1024) size = needed;
                    else return null;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        catch { /* inaccessible process */ }
        finally { CloseHandle(h); }
        return null;
    }

    static List<int> GetListeningPortsForPid(int pid)
    {
        var ports = new SortedSet<int>();
        try
        {
            var size = 0;
            GetExtendedTcpTable(0, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (size <= 0) return [];
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
                    return [];
                var count = Marshal.ReadInt32(buf);
                var rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                var ptr = buf + 4;
                for (var i = 0; i < count; i++, ptr += rowSize)
                {
                    var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(ptr);
                    if (row.owningPid != (uint)pid) continue;
                    // agy.exe loopback sockets may report State=0 instead of Listen when RemotePort == 0.
                    var isListenOrLoopbackBound = row.state == MIB_TCP_STATE_LISTEN
                        || ((row.localAddr == LoopbackAddrNetOrder || row.localAddr == 0) && row.remotePort == 0);
                    if (!isListenOrLoopbackBound) continue;
                    var rawPort = (ushort)row.localPort;
                    var port = ((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF);
                    if (port > 0) ports.Add(port);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { /* ignore TCP table failure */ }
        return [.. ports];
    }

    [GeneratedRegex(@"--app_data_dir[=\s]+[^\s]*antigravity", RegexOptions.IgnoreCase)]
    private static partial Regex AppDataDirRegex();

    [GeneratedRegex(@"--csrf_token[=\s]+([a-zA-Z0-9-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CsrfTokenRegex();

    [GeneratedRegex(@"--(?:extension_server_port|hub-port)[=\s]+(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ExtensionPortRegex();

    [GeneratedRegex(@"--hub-port[=\s]+(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex HubPortRegex();

    [GeneratedRegex(@"(?:^|\s)--hub(?:\s|=|$)|--subclient_type[=\s]+hub", RegexOptions.IgnoreCase)]
    private static partial Regex HubFlagRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9-]+$")]
    private static partial Regex ValidTokenRegex();
}
