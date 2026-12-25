using System.Runtime.InteropServices;
using System.Text;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// DPAPI encrypted secret store (CRYPTPROTECT_UI_FORBIDDEN) stored as a binary blob file
/// outside JSON settings. Defaults to CurrentUser; headless Windows Service hosts may opt into
/// LocalMachine (requiring tight NTFS ACLs on the secret directory). Zero WPF dependency.
/// </summary>
public sealed class DpapiSecretStore : IRemoteSecretStore
{
    const int CryptProtectUiForbidden = 0x1;
    const int CryptProtectLocalMachine = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    struct DATA_BLOB
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        nint ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    static extern nint LocalFree(nint hMem);

    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MyIsland.Remote.v1");
    readonly string _dir;
    readonly bool _localMachine;

    public DpapiSecretStore(string directory, bool localMachine = false)
    {
        _dir = Path.GetFullPath(directory);
        _localMachine = localMachine;
    }

    int ProtectFlags => _localMachine
        ? CryptProtectUiForbidden | CryptProtectLocalMachine
        : CryptProtectUiForbidden;

    string PathFor(string key)
    {
        var safe = PathGuard.SanitizeUploadName(key);
        return Path.Combine(_dir, safe + ".dpapi");
    }

    public bool TryGet(string key, out byte[] value)
    {
        value = [];
        var path = PathFor(key);
        if (!File.Exists(path)) return false;
        try
        {
            var cipher = File.ReadAllBytes(path);
            if (cipher.Length == 0) return false;
            value = Unprotect(cipher);
            return value.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public void Set(string key, ReadOnlySpan<byte> value)
    {
        Directory.CreateDirectory(_dir);
        var cipher = Protect(value, ProtectFlags);
        var path = PathFor(key);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, cipher);
        if (File.Exists(path))
        {
            try { File.Replace(tmp, path, null, ignoreMetadataErrors: true); return; }
            catch (FileNotFoundException) { }
            catch (PlatformNotSupportedException) { }
        }
        File.Move(tmp, path, overwrite: true);
    }

    public void Delete(string key)
    {
        try
        {
            var path = PathFor(key);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    static byte[] Protect(ReadOnlySpan<byte> plain, int flags)
    {
        var input = plain.ToArray();
        var inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outBlob = new DATA_BLOB();
        try
        {
            var inBlob = new DATA_BLOB { cbData = input.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entBlob = new DATA_BLOB { cbData = Entropy.Length, pbData = entHandle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inBlob, "MyIsland.Remote", ref entBlob, nint.Zero, nint.Zero, flags, out outBlob))
                throw new InvalidOperationException($"DPAPI CryptProtectData failed: {Marshal.GetLastWin32Error()}");
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
            if (entHandle.IsAllocated) entHandle.Free();
            if (inHandle.IsAllocated) inHandle.Free();
            Array.Clear(input);
        }
    }

    static byte[] Unprotect(byte[] cipher)
    {
        var inHandle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outBlob = new DATA_BLOB();
        try
        {
            var inBlob = new DATA_BLOB { cbData = cipher.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entBlob = new DATA_BLOB { cbData = Entropy.Length, pbData = entHandle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref inBlob, nint.Zero, ref entBlob, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob))
                throw new InvalidOperationException($"DPAPI CryptUnprotectData failed: {Marshal.GetLastWin32Error()}");
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
            if (entHandle.IsAllocated) entHandle.Free();
            if (inHandle.IsAllocated) inHandle.Free();
        }
    }
}
