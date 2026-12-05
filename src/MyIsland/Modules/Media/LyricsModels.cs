using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MyIsland.Modules.Media;

public enum LyricsBarMode
{
    OnlyWhenLyricsFound,
    AlwaysWithFallback,
    Off,
}

public sealed partial class MediaSettings : ObservableObject
{
    [ObservableProperty] bool _showTitleInPill = true;
    [ObservableProperty] bool _showArtistInPill = true;
    [ObservableProperty] bool _showLyricsInPill = true;
    [ObservableProperty] bool _onlineLyricsEnabled = true;
    [ObservableProperty] bool _allowYouTubeAutoCaptions = false;
    [ObservableProperty] LyricsBarMode _lyricsBarMode = LyricsBarMode.OnlyWhenLyricsFound;
}

public enum LyricsStatus
{
    None,
    Skipped,
    Loading,
    Synced,
    Plain,
    NotFound,
}

public sealed record LyricLine(TimeSpan Time, string Text);

public sealed partial class LyricLineItem : ObservableObject
{
    public LyricLineItem(TimeSpan time, string text, int sourceIndex)
    {
        Time = time;
        Text = text;
        SourceIndex = sourceIndex;
    }

    public TimeSpan Time { get; }
    public string Text { get; }
    public int SourceIndex { get; }

    [ObservableProperty] bool _isActive;
    [ObservableProperty] bool _isPast;
}

public sealed record LyricsDocument(IReadOnlyList<LyricLine> Lines, bool IsSynced, string? Source = null);

public static partial class LrcParser
{
    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]")]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"^\[([a-zA-Z]+):(.*)\]$")]
    private static partial Regex TagRegex();

    /// <summary>
    /// Parses standard LRC (multiple timestamps per line, [offset:ms]) or plain unsynced lyrics.
    /// Returns null when the content is an explicit negative cache marker ([myisland:none] / [myisland:instrumental]) or empty.
    /// </summary>
    public static LyricsDocument? Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;

        var timed = new List<LyricLine>();
        var plain = new List<LyricLine>();
        var offsetMs = 0;
        string? source = null;

        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            var matches = TimestampRegex().Matches(line);
            if (matches.Count > 0)
            {
                var lastEnd = matches[^1].Index + matches[^1].Length;
                var text = line[lastEnd..].Trim();
                // Strip inline karaoke word timestamps like <00:12.34> if present.
                if (text.Contains('<')) text = InlineWordRegex().Replace(text, "").Trim();

                foreach (Match m in matches)
                {
                    if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var min)) continue;
                    if (!int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var sec) || sec >= 60) continue;
                    var ms = 0;
                    if (m.Groups[3].Success)
                    {
                        var frac = m.Groups[3].Value;
                        if (int.TryParse(frac, NumberStyles.None, CultureInfo.InvariantCulture, out var f))
                            ms = frac.Length switch { 1 => f * 100, 2 => f * 10, _ => f };
                    }
                    timed.Add(new LyricLine(TimeSpan.FromMilliseconds(min * 60_000L + sec * 1000L + ms), text));
                }
                continue;
            }

            if (TagRegex().Match(line) is { Success: true } tag)
            {
                var key = tag.Groups[1].Value;
                var val = tag.Groups[2].Value.Trim();
                if (key.Equals("myisland", StringComparison.OrdinalIgnoreCase) &&
                    (val.StartsWith("none", StringComparison.OrdinalIgnoreCase) || val.Equals("instrumental", StringComparison.OrdinalIgnoreCase)))
                    return null;
                if (key.Equals("offset", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedOffset))
                    offsetMs = Math.Clamp(parsedOffset, -60_000, 60_000);
                else if (key.Equals("by", StringComparison.OrdinalIgnoreCase) &&
                    val.Equals("YouTube CC", StringComparison.OrdinalIgnoreCase))
                    source = "YouTube CC";
                continue;
            }

            plain.Add(new LyricLine(TimeSpan.Zero, line));
        }

        if (timed.Count > 0)
        {
            if (offsetMs != 0)
            {
                var delta = TimeSpan.FromMilliseconds(offsetMs);
                for (var i = 0; i < timed.Count; i++)
                {
                    var t = timed[i].Time - delta;
                    timed[i] = timed[i] with { Time = t < TimeSpan.Zero ? TimeSpan.Zero : t };
                }
            }
            timed.Sort((a, b) => a.Time.CompareTo(b.Time));
            return new LyricsDocument(timed, IsSynced: true, Source: source);
        }

        return plain.Count > 0 ? new LyricsDocument(plain, IsSynced: false, Source: source) : null;
    }

    [GeneratedRegex(@"<\d{1,3}:\d{2}(?:[.:]\d{1,3})?>")]
    private static partial Regex InlineWordRegex();

    /// <summary>Binary search for the last line whose timestamp is &lt;= <paramref name="position"/>.</summary>
    public static int FindActiveIndex(IReadOnlyList<LyricLine> lines, TimeSpan position)
    {
        if (lines.Count == 0 || position < lines[0].Time) return -1;
        int lo = 0, hi = lines.Count - 1, ans = -1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (lines[mid].Time <= position) { ans = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return ans;
    }
}
