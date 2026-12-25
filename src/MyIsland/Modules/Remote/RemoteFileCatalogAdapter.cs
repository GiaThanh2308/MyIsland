using MyIsland.Core;
using MyIsland.Modules.FileTray;
using MyIsland.Modules.Remote.Core;

namespace MyIsland.Modules.Remote;

/// <summary>
/// Read-only adapter exposing pinned FileTray items and user-whitelisted folders to FileAccessService.
/// Zero modifications to FileTray/. Reads FileTraySettings.Paths snapshot safely.
/// </summary>
public sealed class RemoteFileCatalogAdapter(SettingsStore settings, RemoteSettings remoteSettings, string dataDir) : IRemoteFileCatalog
{
    public string DataDir { get; } = dataDir;

    public IReadOnlyList<RemotePinnedFile> GetPinnedFiles()
    {
        try
        {
            var tray = settings.Get<FileTraySettings>("filetray");
            var snapshot = tray.Paths; // reference read; FileTrayService assigns a new List on Commit()
            if (snapshot is null || snapshot.Count == 0) return [];
            var result = new List<RemotePinnedFile>(snapshot.Count);
            foreach (var p in snapshot)
            {
                if (!string.IsNullOrWhiteSpace(p))
                    result.Add(new RemotePinnedFile(p));
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    public IReadOnlyList<RemoteWhitelistFolder> GetWhitelistFolders()
    {
        var list = remoteSettings.WhitelistFolders;
        if (list.Count == 0) return [];
        var result = new List<RemoteWhitelistFolder>(list.Count);
        foreach (var raw in list)
        {
            if (!PathGuard.TryValidateWhitelistRoot(raw, DataDir, out var canonical, out _))
                continue;
            var rootId = FileAccessService.ComputeWhitelistRootId(canonical);
            var label = Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(label)) label = "Shared Folder";
            result.Add(new RemoteWhitelistFolder(rootId, label, canonical));
        }
        return result;
    }

    public string? GetInboxFolder() => remoteSettings.ResolveInboxFolder();
}
