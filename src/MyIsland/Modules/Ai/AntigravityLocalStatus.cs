using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace MyIsland.Modules.Ai;

internal sealed record AntigravityStatusInfo(bool Installed, bool Running, bool HooksConnected, int ActiveSessions);

/// <summary>
/// Safely reads local Google Antigravity installation, hook connection, and running session count without touching any credentials,
/// tokens, or private conversation contents. Antigravity does not store an unauthenticated local quota/usage cache on disk, so
/// <see cref="AiModule"/> shows connection/session state rather than fabricating quota percentages.
/// </summary>
internal static partial class AntigravityLocalStatus
{
    public static AntigravityStatusInfo Read()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        var configDir = Path.Combine(home, ".gemini", "config");
        var agyDir = Path.Combine(home, ".gemini", "antigravity");
        var installed = Directory.Exists(configDir)
            || Directory.Exists(agyDir)
            || File.Exists(Path.Combine(local, "Programs", "antigravity", "Antigravity.exe"))
            || File.Exists(Path.Combine(programFiles, "Antigravity", "Antigravity.exe"));

        var procs = Process.GetProcessesByName("Antigravity");
        var running = procs.Length > 0;
        foreach (var p in procs) p.Dispose();

        var hooksConnected = HasHook(Path.Combine(configDir, "hooks.json"))
            || HasHook(Path.Combine(home, ".gemini", "settings.json"));

        var active = running ? CountRunningSessions(Path.Combine(agyDir, "conversation_summaries.db")) : 0;
        return new AntigravityStatusInfo(installed, running, hooksConnected, active);
    }

    static bool HasHook(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return false;
            var node = JsonNode.Parse(text, documentOptions: new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return ContainsMyIslandHook(node);
        }
        catch { return false; }
    }

    static bool ContainsMyIslandHook(JsonNode? node) => node switch
    {
        JsonObject obj => obj.Any(kv =>
            (kv.Key == "command" && kv.Value is JsonValue v && v.TryGetValue<string>(out var cmd)
                && cmd.Contains("myisland", StringComparison.OrdinalIgnoreCase) && cmd.Contains("agent antigravity", StringComparison.OrdinalIgnoreCase))
            || (!(kv.Key == "enabled" && kv.Value is JsonValue ev && ev.TryGetValue<bool>(out var en) && !en) && ContainsMyIslandHook(kv.Value))),
        JsonArray arr => arr.Any(ContainsMyIslandHook),
        _ => false,
    };

    static int CountRunningSessions(string dbPath)
    {
        if (!File.Exists(dbPath)) return 0;
        nint db = 0, stmt = 0;
        try
        {
            if (sqlite3_open_v2(dbPath, out db, 1, null) != 0) return 0;
            sqlite3_busy_timeout(db, 500);
            const string sql = "SELECT COUNT(*) FROM conversation_summaries WHERE killed = 0 AND status LIKE '%RUNNING%';";
            if (sqlite3_prepare_v2(db, sql, -1, out stmt, 0) != 0) return 0;
            return sqlite3_step(stmt) == 100 ? sqlite3_column_int(stmt, 0) : 0;
        }
        catch { return 0; }
        finally
        {
            if (stmt != 0) sqlite3_finalize(stmt);
            if (db != 0) sqlite3_close_v2(db);
        }
    }

    [LibraryImport("winsqlite3.dll", StringMarshalling = StringMarshalling.Utf8)] private static partial int sqlite3_open_v2(string path, out nint db, int flags, string? vfs);
    [LibraryImport("winsqlite3.dll")] private static partial int sqlite3_busy_timeout(nint db, int ms);
    [LibraryImport("winsqlite3.dll", StringMarshalling = StringMarshalling.Utf8)] private static partial int sqlite3_prepare_v2(nint db, string sql, int bytes, out nint stmt, nint tail);
    [LibraryImport("winsqlite3.dll")] private static partial int sqlite3_step(nint stmt);
    [LibraryImport("winsqlite3.dll")] private static partial int sqlite3_column_int(nint stmt, int col);
    [LibraryImport("winsqlite3.dll")] private static partial int sqlite3_finalize(nint stmt);
    [LibraryImport("winsqlite3.dll")] private static partial int sqlite3_close_v2(nint db);
}
