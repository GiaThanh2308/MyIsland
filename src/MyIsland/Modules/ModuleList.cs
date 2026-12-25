using MyIsland.Modules.Ai;
using MyIsland.Modules.FileTray;
using MyIsland.Modules.Media;
using MyIsland.Modules.Notifications;
using MyIsland.Modules.Pomodoro;
using MyIsland.Modules.Remote;
using MyIsland.Modules.Stats;
using MyIsland.Modules.Volume;
using MyIsland.Modules.Weather;
using MyIsland.Theme;

namespace MyIsland.Modules;

/// <summary>The ONE place that names modules. A module the user turned off (general.json, DisabledModules) is never created.</summary>
public static class ModuleList
{
    public static readonly IReadOnlyList<ModuleInfo> All =
    [
        new("stats", "System stats", "CPU, memory, network, battery and clock in the pill, the System card and the game bar.", () => new StatsModule(), Early: true,
            Glyph: ""),
        new("media", "Now playing", "Track, artwork and controls for anything that plays media.", () => new MediaModule(), Early: true,
            Shared: new(typeof(MediaSettings), "ShowTitleInPill", "ShowArtistInPill", "ShowLyricsInPill", "OnlineLyricsEnabled", "AllowYouTubeAutoCaptions", "LyricsBarMode"), Glyph: Glyphs.Music),
        new("ai", "AI apps and usage", "Alt+1 to Alt+6 shortcuts, usage limits for Claude Code and Codex, and local Antigravity status.", () => new AiModule(), Shared: new(typeof(AiSettings), "RefreshMinutes:5..60"),
            Glyph: Glyphs.Robot),
        new("filetray", "File tray & Transfer", "Drop files on the notch and share two-way with your phone over Wi-Fi LAN or 4G Cloudflare Tunnel.", () => new FileTrayModule(), Early: true, Glyph: Glyphs.Folder,
            Tip: _ => "Drag files onto the notch to keep them within reach or send to your phone."),
        new("notifications", "Notifications", "Lets apps and scripts post notifications to the notch: MyIsland.exe notify, a named pipe or local HTTP.", () => new NotificationsModule(), Early: true,
            Shared: new(typeof(NotificationSettings), "ToastSeconds:0..60", "RetentionDays:1..30", "OpenOnError", "Sound", "QuietDuringCalls"), Glyph: NotifyIcons.Bell),
        new("volume", "Volume", "System volume and mute on a Home card.", () => new VolumeModule(), Glyph: Glyphs.Volume),
        new("timer", "Timer", "Countdown with Pomodoro presets on a Home card, in the pill and in the game bar.", () => new PomodoroModule(), Early: true, Shared: new(typeof(TimerSettings), "Minutes:1..180"),
            Glyph: ""),
        new("weather", "Weather", "The yr.no forecast for a place you pick, on a Home card, in the pill and in the game bar.", () => new WeatherModule(), Early: true,
            Shared: new(typeof(WeatherSettings), "Units", "ShowInPill"), Glyph: WeatherModule.Sun, Setup: c => WeatherSetup.Create(c)),
        new("remote", "Remote Companion", "Tailscale-ready REST/WebSocket bridge, QR pairing, and whitelisted file vault for your phone.", () => new RemoteModule(),
            Glyph: "\uE975", DefaultEnabled: false),
    ];

    /// <summary>The welcome tour's Features step: groups in order, each with module ids in order. A module missing here joins the last group.</summary>
    public static readonly IReadOnlyList<(string Title, string[] Ids)> TourGroups =
    [
        ("At a glance", ["stats", "media", "weather", "timer", "volume"]),
        ("Get things done", ["filetray"]),
        ("For developers", ["ai", "notifications", "remote"]),
    ];

    /// <summary>Old module id to the ids it was split into. An old id in DisabledModules turns all of them off.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Renamed = new Dictionary<string, string[]>();

    /// <summary>Command line verbs (<c>MyIsland.exe &lt;verb&gt; ...</c>). They run in Program.Main before WPF starts and return the exit code.</summary>
    public static readonly IReadOnlyDictionary<string, Func<string[], int>> Verbs = new Dictionary<string, Func<string[], int>>
    {
        ["notify"] = NotifyCli.Run,
        ["usage"] = UsageCli.Run,
    };

    public static readonly IReadOnlyDictionary<string, (string Module, Action<Core.Consumers.ConsumerRequest> Validate)> ConsumerModules = new Dictionary<string, (string, Action<Core.Consumers.ConsumerRequest>)>
    {
        ["usage"] = ("ai", UsageCli.Validate),
    };
}
