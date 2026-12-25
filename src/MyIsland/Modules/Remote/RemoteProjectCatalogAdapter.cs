using MyIsland.Modules.Remote.Core;

namespace MyIsland.Modules.Remote;

/// <summary>
/// Read-only adapter exposing user-whitelisted project directories to <see cref="SessionRunnerService"/>.
/// Re-validates every entry with <see cref="PathGuard"/> so invalid or denied roots are never exposed.
/// </summary>
public sealed class RemoteProjectCatalogAdapter(RemoteSettings remoteSettings, string dataDir) : IRemoteProjectCatalog
{
    public string DataDir { get; } = dataDir;

    public IReadOnlyList<RemoteProjectWhitelistEntry> GetProjects()
    {
        var list = remoteSettings.ProjectWhitelist;
        if (list is null || list.Count == 0) return [];
        var result = new List<RemoteProjectWhitelistEntry>(list.Count);
        foreach (var item in list)
        {
            if (string.IsNullOrWhiteSpace(item.Path)) continue;
            if (!PathGuard.TryValidateWhitelistRoot(item.Path, DataDir, out var canonical, out _))
                continue;
            var id = SessionRunnerService.ComputeProjectId(canonical);
            var alias = string.IsNullOrWhiteSpace(item.Alias)
                ? Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar))
                : item.Alias.Trim();
            if (string.IsNullOrWhiteSpace(alias)) alias = "Project";
            var providers = item.AllowedProviders is { Count: > 0 }
                ? item.AllowedProviders.Where(SessionRunnerService.AllowedProviders.Contains).Distinct(StringComparer.Ordinal).ToList()
                : ["claude", "codex"];
            result.Add(new RemoteProjectWhitelistEntry(id, alias, canonical, providers));
        }
        return result;
    }
}
