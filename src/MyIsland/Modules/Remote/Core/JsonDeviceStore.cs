using System.Text.Json;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Atomic JSON device store persisting ONLY hashed tokens, scopes, and metadata.
/// Zero WPF dependency.
/// </summary>
public sealed class JsonDeviceStore : IRemoteDeviceStore
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    readonly string _filePath;
    readonly object _gate = new();
    List<RemoteDeviceRecord> _records;

    public JsonDeviceStore(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
        _records = LoadFromDisk();
    }

    public string FilePath => _filePath;

    public IReadOnlyList<RemoteDeviceRecord> GetAll()
    {
        lock (_gate) return _records.Select(Clone).ToList();
    }

    public RemoteDeviceRecord? FindById(string deviceId)
    {
        lock (_gate)
        {
            var found = _records.FirstOrDefault(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal));
            return found is null ? null : Clone(found);
        }
    }

    public RemoteDeviceRecord? FindByAccessTokenHash(string tokenHash)
    {
        lock (_gate)
        {
            foreach (var r in _records)
            {
                if (!string.IsNullOrEmpty(r.AccessTokenHash) && TokenService.FixedTimeEquals(r.AccessTokenHash, tokenHash))
                    return Clone(r);
            }
            return null;
        }
    }

    public void Upsert(RemoteDeviceRecord record)
    {
        lock (_gate)
        {
            var idx = _records.FindIndex(r => string.Equals(r.DeviceId, record.DeviceId, StringComparison.Ordinal));
            if (idx >= 0) _records[idx] = Clone(record);
            else _records.Add(Clone(record));
            SaveToDisk();
        }
    }

    public bool Revoke(string deviceId, DateTimeOffset now)
    {
        lock (_gate)
        {
            var found = _records.FirstOrDefault(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal));
            if (found is null || found.IsRevoked) return false;
            found.RevokedAt = now;
            found.AccessTokenHash = "";
            found.RefreshTokenHash = "";
            found.PreviousRefreshTokenHash = null;
            SaveToDisk();
            return true;
        }
    }

    public void RevokeAll(DateTimeOffset now)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var r in _records)
            {
                if (r.IsRevoked) continue;
                r.RevokedAt = now;
                r.AccessTokenHash = "";
                r.RefreshTokenHash = "";
                r.PreviousRefreshTokenHash = null;
                changed = true;
            }
            if (changed) SaveToDisk();
        }
    }

    List<RemoteDeviceRecord> LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_filePath)) return [];
            var raw = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(raw)) return [];
            return JsonSerializer.Deserialize<List<RemoteDeviceRecord>>(raw, JsonOptions) ?? [];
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
        var json = JsonSerializer.Serialize(_records, JsonOptions);
        var tmp = _filePath + ".tmp";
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

    static RemoteDeviceRecord Clone(RemoteDeviceRecord r) => new()
    {
        DeviceId = r.DeviceId,
        DeviceName = r.DeviceName,
        DevicePubKey = r.DevicePubKey,
        Scopes = r.Scopes.ToList(),
        AccessTokenHash = r.AccessTokenHash,
        AccessExpiresAt = r.AccessExpiresAt,
        RefreshTokenHash = r.RefreshTokenHash,
        RefreshExpiresAt = r.RefreshExpiresAt,
        PreviousRefreshTokenHash = r.PreviousRefreshTokenHash,
        CreatedAt = r.CreatedAt,
        LastSeenAt = r.LastSeenAt,
        RevokedAt = r.RevokedAt,
    };
}
