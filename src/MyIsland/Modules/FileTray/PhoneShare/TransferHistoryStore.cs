using System.Text.Json;
using System.Text.Json.Serialization;
using MyIsland.Core;

namespace MyIsland.Modules.FileTray;

public enum TransferDirection
{
    Send,
    Receive,
}

public enum TransferKind
{
    File,
    Text,
}

public sealed class TransferHistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public TransferDirection Direction { get; set; }
    public TransferMode Mode { get; set; }
    public TransferKind Kind { get; set; }
    public string Name { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? FilePath { get; set; }
    public string? TextContent { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public bool Success { get; set; } = true;

    [JsonIgnore] public bool IsReceive => Direction == TransferDirection.Receive;
    [JsonIgnore] public bool IsSend => Direction == TransferDirection.Send;
    [JsonIgnore] public bool IsText => Kind == TransferKind.Text;
    [JsonIgnore] public bool IsFile => Kind == TransferKind.File;
    [JsonIgnore] public string Glyph => Kind == TransferKind.Text ? "\uE8C8" : IsReceive ? "\uE896" : "\uE898";
    [JsonIgnore] public string DirectionText => IsReceive ? "Nhận" : "Gửi";
    [JsonIgnore] public string ModeBadge => Mode == TransferMode.Tunnel ? "4G" : "LAN";
    [JsonIgnore] public string SizeText => Kind == TransferKind.Text ? $"{SizeBytes} ký tự" : FileTrayService.FormatSize(SizeBytes);
    [JsonIgnore] public string TimeText => TimestampUtc.ToLocalTime().ToString("HH:mm · dd/MM");
    [JsonIgnore] public string MetaText => $"{DirectionText} · {ModeBadge} · {SizeText} · {TimeText}";
    [JsonIgnore] public bool CanOpenFile => IsFile && !string.IsNullOrWhiteSpace(FilePath);
    [JsonIgnore] public bool CanRevealFolder => IsFile && !string.IsNullOrWhiteSpace(FilePath);
    [JsonIgnore] public bool CanCopy => IsText ? !string.IsNullOrEmpty(TextContent) : !string.IsNullOrWhiteSpace(FilePath);
}

/// <summary>Atomic persistence for transfer history at %LocalAppData%\MyIsland\transfer_history.json.</summary>
public sealed class TransferHistoryStore
{
    public const int MaxEntries = 200;

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    readonly string _filePath;

    public TransferHistoryStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(Paths.DataDir, "transfer_history.json")
            : Path.GetFullPath(filePath);
    }

    public string FilePath => _filePath;

    public List<TransferHistoryEntry> Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return [];
            var raw = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(raw)) return [];
            var list = JsonSerializer.Deserialize<List<TransferHistoryEntry>>(raw, JsonOptions);
            return list?.Take(MaxEntries).ToList() ?? [];
        }
        catch (Exception ex)
        {
            Log.Warn("PhoneShare: could not read transfer_history.json", ex);
            return [];
        }
    }

    public void Save(IEnumerable<TransferHistoryEntry> entries)
    {
        var bounded = entries.Take(MaxEntries).ToList();
        var json = JsonSerializer.Serialize(bounded, JsonOptions);
        AtomicFile.WriteText(_filePath, json);
    }
}
