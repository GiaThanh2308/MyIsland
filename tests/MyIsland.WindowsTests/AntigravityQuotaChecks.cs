using System.IO;
using System.Text.Json;
using MyIsland.Core;
using MyIsland.Modules.Ai;

internal static class AntigravityQuotaChecks
{
    public static void Run()
    {
        CommandLineAndHubParsing();
        GetUserStatusParsingAndProto3Fallback();
        DisplayPairSelectionAndSettingsRoundTrip();
        CacheRoundTrip();
    }

    static void CommandLineAndHubParsing()
    {
        var root = Path.Combine(Path.GetTempPath(), "myisland-agy-quota-" + Guid.NewGuid().ToString("N"));
        var daemonDir = Directory.CreateDirectory(Path.Combine(root, ".gemini", "antigravity", "daemon")).FullName;
        try
        {
            // 1. Legacy language_server command line with --csrf_token and --extension_server_port
            var legacy = AntigravityQuotaProvider.ParseCandidate(
                4242,
                @"C:\Users\dev\AppData\Local\Programs\antigravity\resources\bin\language_server_windows_x64.exe --app_data_dir antigravity --extension_server_port=51234 --csrf_token=tok-abc-123",
                root);
            Require(legacy is { Pid: 4242, ExtensionPort: 51234, CsrfToken: "tok-abc-123", IsHub: false });

            // 2. Unrelated process rejected
            Require(!AntigravityQuotaProvider.IsAntigravityCommandLine(@"C:\Tools\python.exe server.py --csrf_token=xyz"));
            Require(AntigravityQuotaProvider.ParseCandidate(9999, @"C:\Tools\language_server.exe --stdio", root) is null);

            // 3. Hub daemon JSON lookup via --hub-port (agy 2.34+)
            File.WriteAllText(
                Path.Combine(daemonDir, "hub_54300.json"),
                """{"pid":7777,"httpPort":54300,"httpsPort":54299,"csrfToken":"hub-csrf-999"}""");
            var hubCli = AntigravityQuotaProvider.ParseCandidate(7777, @"agy.exe --hub --hub-port 54300", root);
            Require(hubCli is { Pid: 7777, ExtensionPort: 54300, HttpPort: 54300, HttpsPort: 54299, CsrfToken: "hub-csrf-999", IsHub: true });

            // 4. Stale hub JSON with mismatched PID rejected
            Require(AntigravityQuotaProvider.ParseCandidate(8888, @"agy.exe --hub --hub-port 54300", root) is null);

            // 5. Modern language_server.exe --subclient_type hub (2.35+ without --hub-port or --csrf_token on CLI)
            File.WriteAllText(
                Path.Combine(daemonDir, "hub_54332.json"),
                """{"pid":17288,"httpPort":54332,"httpsPort":54331,"lsVersion":"2.35.1","csrfToken":"ls-csrf-235"}""");
            var modern = AntigravityQuotaProvider.ParseCandidate(
                17288,
                @"C:\Users\dev\AppData\Local\Programs\antigravity\resources\bin\language_server.exe --standalone --override_ide_name antigravity --subclient_type hub --app_data_dir antigravity",
                root);
            Require(modern is { Pid: 17288, HttpPort: 54332, HttpsPort: 54331, CsrfToken: "ls-csrf-235", IsHub: true });
        }
        finally { Directory.Delete(root, true); }
    }

    static void GetUserStatusParsingAndProto3Fallback()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        const string json = """
            {
              "userStatus": {
                "planStatus": {
                  "planInfo": {
                    "planName": "Google AI Pro",
                    "monthlyPromptCredits": 500
                  },
                  "availablePromptCredits": 450
                },
                "cascadeModelConfigData": {
                  "clientModelConfigs": [
                    {
                      "label": "Gemini 4 Hydrogen (High)",
                      "modelOrAlias": { "model": "MODEL_PLACEHOLDER_M525" },
                      "quotaInfo": {
                        "remainingFraction": 0.32,
                        "resetTime": "2026-11-29T12:40:00Z"
                      }
                    },
                    {
                      "label": "Claude Sonnet 4.6 (Thinking)",
                      "modelOrAlias": { "model": "MODEL_PLACEHOLDER_M35" },
                      "quotaInfo": {
                        "resetTime": "2026-12-02T14:04:44Z"
                      }
                    },
                    {
                      "label": "Gemini 4 Carbon",
                      "modelOrAlias": { "model": "MODEL_PLACEHOLDER_M670" },
                      "quotaInfo": {}
                    },
                    {
                      "label": "No Quota Model",
                      "modelOrAlias": { "model": "MODEL_NONE" }
                    }
                  ]
                }
              }
            }
            """;

        using var doc = JsonDocument.Parse(json);
        var snap = AntigravityQuotaProvider.ParseGetUserStatusResponse(doc.RootElement, now)!;
        Require(snap is not null);
        Require(snap!.PlanName == "Google AI Pro");
        Require(snap.PromptCredits is { Available: 450, Monthly: 500 } && Math.Abs(snap.PromptCredits.UsedPercent - 10) < 0.01);
        Require(snap.Models.Count == 4);

        var gemini = snap.Models.Single(m => m.Label == "Gemini 4 Hydrogen (High)");
        Require(Math.Abs(gemini.UsedPercent!.Value - 68.0) < 0.01 && Math.Abs(gemini.RemainingPercent!.Value - 32.0) < 0.01 && !gemini.IsExhausted);
        Require(gemini.ResetTimeUtc == new DateTime(2026, 11, 29, 12, 40, 0, DateTimeKind.Utc));

        // Proto3 omitted remainingFraction + non-zero resetTime => exhausted (0 remaining, 100% used)
        var claude = snap.Models.Single(m => m.Label == "Claude Sonnet 4.6 (Thinking)");
        Require(claude.IsExhausted && claude.RemainingFraction == 0.0 && Math.Abs(claude.UsedPercent!.Value - 100.0) < 0.01);

        // Proto3 omitted remainingFraction + empty resetTime => full (1.0 remaining, 0% used)
        var carbon = snap.Models.Single(m => m.Label == "Gemini 4 Carbon");
        Require(!carbon.IsExhausted && carbon.RemainingFraction == 1.0 && Math.Abs(carbon.UsedPercent!.Value) < 0.01);

        // Missing quotaInfo => null percentages (never fabricated as 0%)
        var none = snap.Models.Single(m => m.Label == "No Quota Model");
        Require(none.RemainingFraction is null && none.UsedPercent is null);

        // Primary model picks the highest used %
        Require(snap.PickPrimaryModel()?.Label == "Claude Sonnet 4.6 (Thinking)");

        // Snake_case response support + missing userStatus safety
        using var snake = JsonDocument.Parse("""{"user_status":{"cascade_model_config_data":{"client_model_configs":[{"label":"Flash","model_or_alias":{"model":"m1"},"quota_info":{"remaining_fraction":0.75,"reset_time":"1970-01-01T00:00:00Z"}}]}}}""");
        var snakeSnap = AntigravityQuotaProvider.ParseGetUserStatusResponse(snake.RootElement, now)!;
        Require(snakeSnap.Models.Single().UsedPercent == 25.0);

        using var bad = JsonDocument.Parse("""{"error":"unknown"}""");
        Require(AntigravityQuotaProvider.ParseGetUserStatusResponse(bad.RootElement, now) is null);
    }

    static void DisplayPairSelectionAndSettingsRoundTrip()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

        // 1. Real GetUserStatus layout: Hydrogen 4 has a single shared pool across variants, Carbon is disabled, Claude has a second pool.
        const string realLikeJson = """
            {
              "userStatus": {
                "planStatus": { "planInfo": { "planName": "Pro", "monthlyPromptCredits": 50000 }, "availablePromptCredits": 500 },
                "cascadeModelConfigData": {
                  "clientModelConfigs": [
                    { "label": "Gemini 4 Hydrogen (High)", "modelOrAlias": { "model": "MODEL_PLACEHOLDER_M525" }, "quotaInfo": { "remainingFraction": 0.14, "resetTime": "2026-12-03T15:18:55Z" } },
                    { "label": "Gemini 4 Hydrogen (Medium)", "modelOrAlias": { "model": "MODEL_PLACEHOLDER_M526" }, "quotaInfo": { "remainingFraction": 0.14, "resetTime": "2026-12-03T15:18:55Z" } },
                    { "label": "Gemini 3.8 Flash (High)", "modelOrAlias": { "model": "MODEL_PLACEHOLDER_M318" }, "quotaInfo": { "remainingFraction": 0.14, "resetTime": "2026-12-03T15:18:55Z" } },
                    { "label": "Claude Sonnet 4.6 (Thinking)", "modelOrAlias": { "model": "MODEL_PLACEHOLDER_M35" }, "quotaInfo": { "resetTime": "2026-12-02T14:04:44Z" } },
                    { "label": "Gemini 4 Carbon", "modelOrAlias": { "model": "MODEL_PLACEHOLDER_M670" }, "disabled": true, "quotaInfo": {} }
                  ]
                }
              }
            }
            """;
        using var realDoc = JsonDocument.Parse(realLikeJson);
        var realSnap = AntigravityQuotaProvider.ParseGetUserStatusResponse(realDoc.RootElement, now)!;
        Require(realSnap.Models.Single(m => m.Label == "Gemini 4 Carbon").IsDisabled);

        // Auto mode picks Hydrogen 4 (High) for Line 1 and the second distinct active pool (Claude Sonnet 4.6) for Line 2; never duplicates Hydrogen 4 or picks disabled Carbon.
        var (l1, l2) = realSnap.PickDisplayPair(nowUtc: now);
        Require(l1?.Label == "Gemini 4 Hydrogen (High)");
        Require(l2?.Label == "Claude Sonnet 4.6 (Thinking)");

        // 2. Dual-window Hydrogen 4 payload (when Weekly and 5h buckets are both present): picks Hydrogen 4 Weekly on Line 1, Hydrogen 4 5h on Line 2.
        var dualSnap = new AntigravityQuotaSnapshot(
            now,
            "Pro",
            null,
            [
                new("Gemini 4 Hydrogen (5h)", "m_h4_5h", 0.72, 28, 72, now.AddHours(3), false),
                new("Gemini 4 Hydrogen (Weekly)", "m_h4_w", 0.35, 65, 35, now.AddDays(5), false),
                new("Claude Sonnet 4.6 (Thinking)", "m_c", 0.0, 100, 0, now.AddDays(2), true),
            ]);
        var (d1, d2) = dualSnap.PickDisplayPair(nowUtc: now);
        Require(d1?.Label == "Gemini 4 Hydrogen (Weekly)");
        Require(d2?.Label == "Gemini 4 Hydrogen (5h)");
        Require(AntigravityQuotaSnapshot.FormatShortLabel(d1!.Label) == "Hydrogen 4 (Tuần)");
        Require(AntigravityQuotaSnapshot.FormatShortLabel(d2!.Label) == "Hydrogen 4 (5h)");
        Require(AntigravityQuotaSnapshot.FormatShortLabel("Gemini 4 Hydrogen (High)") == "Hydrogen 4");

        // 3. Single-model snapshot never fabricates or duplicates Line 2.
        var singleSnap = new AntigravityQuotaSnapshot(now, "Pro", null, [new("Gemini 4 Hydrogen (High)", "m_h4", 0.5, 50, 50, now.AddDays(4), false)]);
        var (s1, s2) = singleSnap.PickDisplayPair(nowUtc: now);
        Require(s1?.Label == "Gemini 4 Hydrogen (High)" && s2 is null);

        // 4. Explicit Settings selection + AiSettings persistence round-trip.
        var (e1, e2) = realSnap.PickDisplayPair("Gemini 3.8 Flash (High)", "Gemini 4 Hydrogen (Medium)", now);
        Require(e1?.Label == "Gemini 3.8 Flash (High)" && e2?.Label == "Gemini 4 Hydrogen (Medium)");

        var settings = new AiSettings { AntigravityLine1 = "Gemini 4 Hydrogen (High)", AntigravityLine2 = "Claude Sonnet 4.6 (Thinking)" };
        settings.Normalize();
        var roundTrip = JsonSerializer.Deserialize<AiSettings>(JsonSerializer.Serialize(settings, SettingsStore.Json), SettingsStore.Json)!;
        roundTrip.Normalize();
        Require(roundTrip.AntigravityLine1 == "Gemini 4 Hydrogen (High)" && roundTrip.AntigravityLine2 == "Claude Sonnet 4.6 (Thinking)");

        var defaultSettings = new AiSettings();
        defaultSettings.Normalize();
        Require(defaultSettings.AntigravityLine1 == "" && defaultSettings.AntigravityLine2 == "");
    }

    static void CacheRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "myisland-agy-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "antigravity-quota-cache.json");
        try
        {
            var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
            var snap = new AntigravityQuotaSnapshot(
                now,
                "Pro",
                new AntigravityPromptCredits(400, 500, 20, 80),
                [new AntigravityModelQuota("Gemini 4 Hydrogen (High)", "m1", 0.4, 60, 40, now.AddMinutes(30), false)]);
            AntigravityQuotaProvider.SaveCache(snap, path);
            Require(File.Exists(path));
            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<AntigravityQuotaSnapshot>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Require(loaded.PlanName == "Pro" && loaded.PromptCredits?.Available == 400 && loaded.Models.Count == 1);
            Require(Math.Abs(loaded.Models[0].UsedPercent!.Value - 60) < 0.01);
        }
        finally { Directory.Delete(dir, true); }
    }

    static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }
}
