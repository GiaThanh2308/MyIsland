using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Manages server token hashing (HMAC-SHA256 with a 256-bit pepper), opaque CSPRNG tokens,
/// fixed-time comparisons, and pepper rotation ("Revoke All"). Zero WPF dependency.
/// </summary>
public sealed class TokenService
{
    public const string PepperSecretKey = "token_pepper_v1";
    public const string ServerKeySecretKey = "server_identity_key_v1";
    public static readonly TimeSpan AccessTokenTtl = TimeSpan.FromHours(12);
    public static readonly TimeSpan RefreshTokenTtl = TimeSpan.FromDays(30);

    readonly IRemoteSecretStore _secrets;
    readonly object _gate = new();
    byte[] _pepper;
    byte[] _serverPubKeyBytes;
    string _serverPubKeyB64Url;
    string _serverPubKeyFingerprint;

    public TokenService(IRemoteSecretStore secrets)
    {
        _secrets = secrets;
        _pepper = LoadOrCreateSecret(PepperSecretKey, 32);
        var identitySeed = LoadOrCreateSecret(ServerKeySecretKey, 32);
        _serverPubKeyBytes = SHA256.HashData(identitySeed); // placeholder pubkey material for v1 pairing frame until E2EE X25519/ECDH phase
        _serverPubKeyB64Url = Base64Url.EncodeToString(_serverPubKeyBytes);
        _serverPubKeyFingerprint = "SHA256:" + Convert.ToHexStringLower(SHA256.HashData(_serverPubKeyBytes))[..16];
    }

    public string ServerPubKeyBase64Url { get { lock (_gate) return _serverPubKeyB64Url; } }
    public string ServerPubKeyFingerprint { get { lock (_gate) return _serverPubKeyFingerprint; } }

    /// <summary>Generates an opaque 256-bit base64url token.</summary>
    public static string GenerateOpaqueToken(int byteLength = 32)
    {
        Span<byte> buf = stackalloc byte[byteLength <= 64 ? byteLength : 64];
        if (byteLength <= 64)
        {
            RandomNumberGenerator.Fill(buf[..byteLength]);
            return Base64Url.EncodeToString(buf[..byteLength]);
        }
        var heap = new byte[byteLength];
        RandomNumberGenerator.Fill(heap);
        return Base64Url.EncodeToString(heap);
    }

    /// <summary>Computes HMAC-SHA256(pepper, token) as lowercase hex.</summary>
    public string HashToken(string token)
    {
        byte[] pepper;
        lock (_gate) pepper = _pepper;
        var data = Encoding.UTF8.GetBytes(token);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(pepper, data, mac);
        return Convert.ToHexStringLower(mac);
    }

    public static bool FixedTimeEquals(string expected, string given)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(given);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public bool VerifyTokenHash(string storedHash, string candidateToken)
    {
        if (string.IsNullOrEmpty(storedHash) || string.IsNullOrEmpty(candidateToken)) return false;
        var computed = HashToken(candidateToken);
        return FixedTimeEquals(storedHash, computed);
    }

    /// <summary>Rotates the server pepper, immediately invalidating every existing access/refresh token.</summary>
    public void RotatePepper()
    {
        var next = new byte[32];
        RandomNumberGenerator.Fill(next);
        _secrets.Set(PepperSecretKey, next);
        lock (_gate) _pepper = next;
    }

    byte[] LoadOrCreateSecret(string key, int length)
    {
        if (_secrets.TryGet(key, out var existing) && existing.Length >= length)
            return existing;
        var created = new byte[length];
        RandomNumberGenerator.Fill(created);
        _secrets.Set(key, created);
        return created;
    }
}
