using System.Text;
using System.Text.RegularExpressions;

namespace MyIsland.Modules.Notifications;

public enum NotificationBrand
{
    System,
    Messenger,
    Zalo,
    Discord,
    Telegram,
    WhatsApp,
    Chrome,
}

public sealed record FormattedNotification(
    NotificationBrand Brand,
    string DisplayApp,
    string DisplayTitle,
    string DisplayBody,
    bool HasDisplayBody);

/// <summary>
/// Minimalist display model for the Morph Pill pop-up: sender/title, message body, optional +N burst chip,
/// and brand accent hex. Intentionally excludes app name and timestamp ("Vừa xong" / "Just now" / HH:mm).
/// </summary>
public sealed record MorphNotificationDisplay(
    string SenderTitle,
    string MessageBody,
    bool HasMessageBody,
    string? BurstText,
    string? AccentHex);

/// <summary>
/// Normalizes chat and system notifications for 1-second scannability without mutating raw CLI/HTTP fields.
/// </summary>
public static partial class NotificationFormatter
{
    public static bool IsChatBrand(NotificationBrand brand) =>
        brand is NotificationBrand.Messenger
            or NotificationBrand.Zalo
            or NotificationBrand.Discord
            or NotificationBrand.Telegram
            or NotificationBrand.WhatsApp;

    public static NotificationBrand ResolveBrand(string? appId, string? appName, string? title)
    {
        var id = appId?.Trim() ?? "";
        var app = appName?.Trim() ?? "";
        var t = title?.Trim() ?? "";

        if (ContainsAny(id, "messenger", "facebook.messenger", "meta.messenger", "facebook.317180b0bb486", "facebook.facebook", "messenger.com", "facebook.com/messages", "facebook.com", "fb.com", "fb.me", "m.me")
            || ContainsAny(app, "messenger", "messenger.com", "facebook.com/messages")
            || IsGenericChatTitle(t, "messenger", "facebook messenger", "meta messenger"))
            return NotificationBrand.Messenger;

        if (ContainsAny(id, "zalo", "com.vng.zalo", "chat.zalo.me", "zalo.me")
            || ContainsAny(app, "zalo", "chat.zalo.me", "zalo.me")
            || IsGenericChatTitle(t, "zalo", "zalo pc"))
            return NotificationBrand.Zalo;

        if (ContainsAny(id, "discord", "discord.com", "discordapp.com")
            || ContainsAny(app, "discord")
            || IsGenericChatTitle(t, "discord"))
            return NotificationBrand.Discord;

        if (ContainsAny(id, "telegram", "unigram", "ayugram", "web.telegram.org", "t.me")
            || ContainsAny(app, "telegram", "unigram", "ayugram")
            || IsGenericChatTitle(t, "telegram", "telegram desktop"))
            return NotificationBrand.Telegram;

        if (ContainsAny(id, "whatsapp", "web.whatsapp.com", "whatsapp.com")
            || ContainsAny(app, "whatsapp")
            || IsGenericChatTitle(t, "whatsapp"))
            return NotificationBrand.WhatsApp;

        if (ContainsAny(id, "chrome", "msedge", "microsoft edge", "coccoc", "cốc cốc", "coc coc", "opera", "brave", "firefox", "vivaldi", "chromium", "._crx_")
            || ContainsAny(app, "chrome", "google chrome", "microsoft edge", "msedge", "cốc cốc", "coccoc", "opera", "brave", "firefox", "vivaldi"))
            return NotificationBrand.Chrome;

        return NotificationBrand.System;
    }

    public static string ResolveDisplayApp(NotificationBrand brand, string? appName) => brand switch
    {
        NotificationBrand.Messenger => "Messenger",
        NotificationBrand.Zalo => "Zalo",
        NotificationBrand.Discord => "Discord",
        NotificationBrand.Telegram => "Telegram",
        NotificationBrand.WhatsApp => "WhatsApp",
        NotificationBrand.Chrome => ResolveBrowserName(appName),
        _ => CleanLine(appName) is { Length: > 0 } clean ? clean : "Hệ thống",
    };

    public static FormattedNotification Format(string? appId, string? appName, string? title, string? body)
    {
        var brand = ResolveBrand(appId, appName, title);
        var displayApp = ResolveDisplayApp(brand, appName);
        var cleanTitle = CleanLine(title);
        var lines = CleanLines(body);

        // Messenger on Chrome/Edge often puts "Messenger" as Title and "<Sender>: <Message>" as Body.
        if (IsGenericTitleForBrand(brand, displayApp, cleanTitle) && lines.Count > 0)
        {
            if (TrySplitSenderPrefix(lines[0], out var sender, out var firstMessage))
            {
                cleanTitle = sender;
                if (firstMessage.Length > 0)
                    lines[0] = firstMessage;
                else
                    lines.RemoveAt(0);
            }
        }

        // Strip duplicate leading app/sender lines or "<Title>: " prefix in Body (common in Zalo PC & web toasts).
        while (lines.Count > 0)
        {
            if (lines.Count > 1 && (lines[0].Equals(displayApp, StringComparison.OrdinalIgnoreCase)
                || (cleanTitle.Length > 0 && lines[0].Equals(cleanTitle, StringComparison.OrdinalIgnoreCase))))
            {
                lines.RemoveAt(0);
                continue;
            }

            if (cleanTitle.Length > 0 && TryStripLeadingPrefix(lines[0], cleanTitle, out var stripped))
            {
                if (stripped.Length > 0)
                    lines[0] = stripped;
                else
                    lines.RemoveAt(0);
            }
            break;
        }

        // Never repeat the app name as both primary title and "App · HH:mm" meta.
        if (IsChatBrand(brand) && IsGenericTitleForBrand(brand, displayApp, cleanTitle))
        {
            var joinedCandidate = JoinMeaningfulLines(cleanTitle, lines);
            if (IsGenericNewMessageLabel(joinedCandidate))
            {
                cleanTitle = joinedCandidate;
                lines.Clear();
            }
            else
            {
                cleanTitle = "Tin nhắn mới";
            }
        }
        else if (cleanTitle.Length == 0)
        {
            cleanTitle = displayApp;
        }

        var displayBody = JoinMeaningfulLines(cleanTitle, lines);
        return new FormattedNotification(brand, displayApp, cleanTitle, displayBody, displayBody.Length > 0);
    }

    public static string FormatTime(DateTime created, bool preferJustNow = false)
    {
        var age = DateTime.Now - created;
        if (preferJustNow && age >= TimeSpan.Zero && age.TotalMinutes < 1)
            return "Vừa xong";
        return created.Date == DateTime.Today
            ? created.ToString("HH:mm", Core.UiCulture.Value)
            : created.ToString("dd/MM HH:mm", Core.UiCulture.Value);
    }

    public static string FormatHeaderMeta(string displayApp, DateTime created, bool preferJustNow = false) =>
        $"{displayApp} · {FormatTime(created, preferJustNow)}";

    public static string? ResolveMorphAccentHex(NotificationBrand brand, string? customHex) => brand switch
    {
        NotificationBrand.Messenger => "#0084FF",
        NotificationBrand.Zalo => "#0068FF",
        NotificationBrand.Discord => "#5865F2",
        NotificationBrand.Telegram => "#26A5E4",
        NotificationBrand.WhatsApp => "#25D366",
        _ => IsChatBrand(brand) && !string.IsNullOrWhiteSpace(customHex) ? customHex : null,
    };

    public static MorphNotificationDisplay FormatMorphPopup(Note note, bool chatPrivacyMode, int burstCount)
    {
        var sender = note.DisplayTitle;
        string body;
        if (note.IsChatMessage && chatPrivacyMode)
        {
            var priv = Core.Loc.T("glance.chat.new_message");
            body = sender.Equals(priv, StringComparison.OrdinalIgnoreCase)
                || sender.Equals("Có tin nhắn mới", StringComparison.OrdinalIgnoreCase)
                ? ""
                : priv;
        }
        else
        {
            body = note.DisplayBody;
        }

        var burst = note.IsChatMessage && burstCount > 0 ? $"+{burstCount}" : null;
        var accent = ResolveMorphAccentHex(note.Brand, note.ChatAccentHex);
        return new MorphNotificationDisplay(sender, body, body.Length > 0, burst, accent);
    }

    static string ResolveBrowserName(string? appName)
    {
        var app = CleanLine(appName);
        if (app.Length == 0) return "Chrome";
        if (app.Contains("edge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (app.Contains("cốc cốc", StringComparison.OrdinalIgnoreCase) || app.Contains("coccoc", StringComparison.OrdinalIgnoreCase)) return "Cốc Cốc";
        if (app.Contains("firefox", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        if (app.Contains("opera", StringComparison.OrdinalIgnoreCase)) return "Opera";
        if (app.Contains("brave", StringComparison.OrdinalIgnoreCase)) return "Brave";
        if (app.Contains("vivaldi", StringComparison.OrdinalIgnoreCase)) return "Vivaldi";
        return "Chrome";
    }

    static bool IsGenericTitleForBrand(NotificationBrand brand, string displayApp, string title)
    {
        if (title.Length == 0) return true;
        if (title.Equals(displayApp, StringComparison.OrdinalIgnoreCase)) return true;
        return brand switch
        {
            NotificationBrand.Messenger => IsGenericChatTitle(title, "messenger", "facebook messenger", "meta messenger", "messenger web", "facebook", "meta", "google chrome", "microsoft edge", "chrome", "cốc cốc", "coccoc", "firefox", "opera", "brave", "vivaldi"),
            NotificationBrand.Zalo => IsGenericChatTitle(title, "zalo", "zalo pc", "google chrome", "microsoft edge", "chrome", "cốc cốc", "coccoc", "firefox", "opera", "brave", "vivaldi"),
            NotificationBrand.Discord => IsGenericChatTitle(title, "discord", "google chrome", "microsoft edge", "chrome", "cốc cốc", "coccoc", "firefox", "opera", "brave", "vivaldi"),
            NotificationBrand.Telegram => IsGenericChatTitle(title, "telegram", "telegram desktop", "google chrome", "microsoft edge", "chrome", "cốc cốc", "coccoc", "firefox", "opera", "brave", "vivaldi"),
            NotificationBrand.WhatsApp => IsGenericChatTitle(title, "whatsapp", "google chrome", "microsoft edge", "chrome", "cốc cốc", "coccoc", "firefox", "opera", "brave", "vivaldi"),
            _ => false,
        };
    }

    static bool TrySplitSenderPrefix(string line, out string sender, out string message)
    {
        sender = "";
        message = "";
        var colon = line.IndexOf(':');
        if (colon <= 0 || colon > 80) return false;

        var prefix = line[..colon].Trim();
        var rest = line[(colon + 1)..].Trim();
        if (prefix.Length == 0 || rest.Length == 0) return false;

        // Do not split URLs (https://...) or clock values (17:23).
        if (prefix.Equals("http", StringComparison.OrdinalIgnoreCase) || prefix.Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;
        if (line.AsSpan(colon).StartsWith("://", StringComparison.Ordinal))
            return false;
        if (prefix.All(char.IsDigit) && char.IsDigit(rest[0]))
            return false;

        sender = prefix;
        message = rest;
        return true;
    }

    static bool TryStripLeadingPrefix(string line, string title, out string remainder)
    {
        remainder = line;
        if (!line.StartsWith(title, StringComparison.OrdinalIgnoreCase)) return false;
        var afterTitle = line.AsSpan(title.Length).TrimStart();
        if (afterTitle.IsEmpty || afterTitle[0] != ':') return false;
        remainder = afterTitle[1..].TrimStart().ToString();
        return true;
    }

    static bool ContainsAny(string source, params string[] terms)
    {
        if (source.Length == 0) return false;
        foreach (var term in terms)
        {
            if (source.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool IsGenericChatTitle(string title, params string[] candidates)
    {
        if (title.Length == 0) return false;
        foreach (var c in candidates)
        {
            if (title.Equals(c, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool IsGenericNewMessageLabel(string text) =>
        text.Equals("Có tin nhắn mới", StringComparison.OrdinalIgnoreCase)
        || text.Equals("Bạn có tin nhắn mới", StringComparison.OrdinalIgnoreCase)
        || text.Equals("Tin nhắn mới", StringComparison.OrdinalIgnoreCase)
        || text.Equals("You have a new message", StringComparison.OrdinalIgnoreCase)
        || text.Equals("New message", StringComparison.OrdinalIgnoreCase);

    static bool IsInvisibleOrGlyphOnly(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) continue;
            if (ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF') continue;
            if (ch is >= '\uE000' and <= '\uF8FF') continue; // Private Use Area icon-font glyphs
            return false;
        }
        return true;
    }

    static string JoinMeaningfulLines(string title, List<string> lines)
    {
        if (lines.Count == 0) return "";
        var meaningful = new List<string>(lines.Count);
        foreach (var raw in lines)
        {
            if (raw.Length == 0 || IsInvisibleOrGlyphOnly(raw)) continue;
            // Skip meta/extra lines that duplicate the title or previous segment verbatim.
            if (meaningful.Count > 0 && raw.Equals(meaningful[^1], StringComparison.OrdinalIgnoreCase)) continue;
            if (meaningful.Count > 0 && title.Length > 0 && raw.Equals(title, StringComparison.OrdinalIgnoreCase)) continue;
            meaningful.Add(raw);
        }
        return meaningful.Count == 0 ? "" : string.Join(" · ", meaningful);
    }

    static string CleanLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return MultiWhitespace().Replace(value.Replace('\r', ' ').Replace('\n', ' ').Trim(), " ");
    }

    static List<string> CleanLines(string? value)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(value)) return result;
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (var rawLine in normalized.Split('\n'))
        {
            var cleaned = MultiWhitespace().Replace(rawLine.Trim(), " ");
            if (cleaned.Length > 0)
                result.Add(cleaned);
        }
        return result;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespace();
}
