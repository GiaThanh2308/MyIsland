using System.Text.Json;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Atomic bounded transfer history for Remote Companion (max 200 entries).
/// Zero WPF or FileTray dependency.
/// </summary>
public sealed class RemoteTransferHistory : IRemoteTransferHistorySink
{
    public const int MaxEntries = 200;

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    readonly string _filePath;
    readonly object _gate = new();
    readonly List<RemoteTransferRecord> _entries;

    public event Action<RemoteTransferRecord>? Recorded;

    public RemoteTransferHistory(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
        _entries = LoadFromDisk();
    }

    public IReadOnlyList<RemoteTransferRecord> GetAll()
    {
        lock (_gate) return _entries.ToList();
    }

    public void Record(RemoteTransferRecord entry)
    {
        lock (_gate)
        {
            _entries.Insert(0, entry);
            if (_entries.Count > MaxEntries)
                _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
            SaveToDisk();
        }
        Recorded?.Invoke(entry);
    }

    List<RemoteTransferRecord> LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_filePath)) return [];
            var raw = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(raw)) return [];
            return JsonSerializer.Deserialize<List<RemoteTransferRecord>>(raw, JsonOptions)?
                .Take(MaxEntries).ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    void SaveToDisk()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _filePath + ".tmp";
        var json = JsonSerializer.Serialize(_entries, JsonOptions);
        try
        {
            File.WriteAllText(tmp, json);
            if (File.Exists(_filePath))
            {
                try { File.Replace(tmp, _filePath, null, ignoreMetadataErrors: true); return; }
                catch (FileNotFoundException) { }
                catch (PlatformNotSupportedException) { }
            }
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
