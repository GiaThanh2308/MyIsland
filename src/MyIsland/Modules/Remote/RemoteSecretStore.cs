using System.Buffers.Text;
using Windows.Security.Credentials;
using MyIsland.Modules.Remote.Core;

namespace MyIsland.Modules.Remote;

/// <summary>
/// Manages server secrets via Windows Credential Manager (PasswordVault) with DPAPI CurrentUser fallback.
/// Never instantiated or accessed in ReadOnly / Diagnostic modes (--snapshot, --smoke-test, --measure).
/// </summary>
public sealed class RemoteSecretStore : IRemoteSecretStore
{
    const string VaultResource = "MyIsland.Remote";
    readonly DpapiSecretStore _dpapi;

    public RemoteSecretStore(string dpapiDir)
    {
        _dpapi = new DpapiSecretStore(dpapiDir);
    }

    public bool TryGet(string key, out byte[] value)
    {
        try
        {
            var vault = new PasswordVault();
            var cred = vault.Retrieve(VaultResource, key);
            if (cred is not null && !string.IsNullOrEmpty(cred.Password))
            {
                value = Base64Url.DecodeFromChars(cred.Password);
                if (value.Length > 0) return true;
            }
        }
        catch
        {
            // Element not found or Credential Manager unavailable -> fall back to DPAPI.
        }
        return _dpapi.TryGet(key, out value);
    }

    public void Set(string key, ReadOnlySpan<byte> value)
    {
        var encoded = Base64Url.EncodeToString(value);
        try
        {
            var vault = new PasswordVault();
            try
            {
                var existing = vault.Retrieve(VaultResource, key);
                if (existing is not null) vault.Remove(existing);
            }
            catch { }
            vault.Add(new PasswordCredential(VaultResource, key, encoded));
            return;
        }
        catch
        {
            // Fall back to DPAPI CurrentUser blob outside JSON settings.
        }
        _dpapi.Set(key, value);
    }

    public void Delete(string key)
    {
        try
        {
            var vault = new PasswordVault();
            var existing = vault.Retrieve(VaultResource, key);
            if (existing is not null) vault.Remove(existing);
        }
        catch { }
        _dpapi.Delete(key);
    }
}
