namespace MyIsland.Modules.Remote.Core;

public sealed record PairingSessionInfo(
    string PairingId,
    string CompactPayload,
    string PairingUrl,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> AllowedScopes,
    bool RequireE2ee);

/// <summary>
/// Manages one-time QR pairing challenges (TTL 120s, max 3 wrong attempts, hashed secret, URL #fragment only)
/// plus device token issuance, refresh rotation, reuse detection, and revocation.
/// </summary>
public sealed class PairingService
{
    public const int MaxAttemptsPerChallenge = 3;
    public static readonly TimeSpan ChallengeTtl = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan LastSeenDebounceInterval = TimeSpan.FromSeconds(60);

    readonly TokenService _tokens;
    readonly IRemoteDeviceStore _devices;
    readonly RateLimiter _pairLimiter;
    readonly Func<DateTimeOffset> _now;
    readonly object _gate = new();
    readonly Dictionary<string, DateTimeOffset> _lastSeenFlushed = new(StringComparer.Ordinal);

    ActiveChallenge? _active;

    sealed class ActiveChallenge
    {
        public required string PairingId { get; init; }
        public required string CodeHash { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public required List<string> AllowedScopes { get; init; }
        public required bool RequireE2ee { get; init; }
        public int FailedAttempts { get; set; }
        public bool Consumed { get; set; }
        public bool Locked { get; set; }
    }

    public PairingService(
        TokenService tokens,
        IRemoteDeviceStore devices,
        RateLimiter? pairLimiter = null,
        Func<DateTimeOffset>? now = null)
    {
        _tokens = tokens;
        _devices = devices;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _pairLimiter = pairLimiter ?? new RateLimiter(
            maxPerKey: 5,
            globalMax: 10,
            window: TimeSpan.FromMinutes(5),
            lockout: TimeSpan.FromSeconds(60),
            now: _now);
    }

    public bool IsPairingOpen
    {
        get
        {
            var t = _now();
            lock (_gate) return _active is { Consumed: false, Locked: false } c && c.ExpiresAt > t;
        }
    }

    public DateTimeOffset? ActiveExpiresAt
    {
        get
        {
            var t = _now();
            lock (_gate) return _active is { Consumed: false, Locked: false } c && c.ExpiresAt > t ? c.ExpiresAt : null;
        }
    }

    /// <summary>Creates a fresh one-time pairing challenge. Replaces any previous challenge.</summary>
    public PairingSessionInfo OpenPairing(
        string baseUrl,
        IEnumerable<string>? allowedScopes = null,
        bool requireE2ee = false)
    {
        var t = _now();
        var pairingId = TokenService.GenerateOpaqueToken(12);
        var code = TokenService.GenerateOpaqueToken(16);
        var codeHash = _tokens.HashToken(code);
        var scopes = (allowedScopes ?? RemoteScopes.DefaultGranted)
            .Where(RemoteScopes.IsValid)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (scopes.Count == 0) scopes.Add(RemoteScopes.FilesRead);

        var e2eeFlag = requireE2ee ? "1" : "0";
        var compact = $"v1.{pairingId}.{code}.{_tokens.ServerPubKeyBase64Url}.{e2eeFlag}";
        var trimmedBase = baseUrl.TrimEnd('/');
        // Secret strictly lives in URL fragment (#...) so browsers never send it in HTTP request lines or proxy logs.
        var pairingUrl = $"{trimmedBase}/pair#{compact}";
        var expiresAt = t + ChallengeTtl;

        lock (_gate)
        {
            _active = new ActiveChallenge
            {
                PairingId = pairingId,
                CodeHash = codeHash,
                ExpiresAt = expiresAt,
                AllowedScopes = scopes,
                RequireE2ee = requireE2ee,
            };
        }

        return new PairingSessionInfo(pairingId, compact, pairingUrl, expiresAt, scopes, requireE2ee);
    }

    public void CancelPairing()
    {
        lock (_gate) _active = null;
    }

    /// <summary>Validates a one-time pairing completion request and mints long-lived hashed device tokens.</summary>
    public PairCompleteResponse CompletePairing(
        PairCompleteRequest req,
        string clientIp,
        string pcLabel)
    {
        var t = _now();
        if (!_pairLimiter.TryCheck(clientIp, out var retryAfter))
            throw new RemoteApiException(RemoteErrorCodes.RateLimited, "Too many pairing attempts.", retryAfter);

        if (string.IsNullOrWhiteSpace(req.PairingId) || string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.DeviceName))
        {
            RecordPairFailure(clientIp);
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "pairing_id, code, and device_name are required.");
        }

        List<string> allowedScopes;
        lock (_gate)
        {
            if (_active is null || _active.Consumed || _active.Locked)
            {
                RecordPairFailure(clientIp);
                throw new RemoteApiException(RemoteErrorCodes.Gone, "No active pairing challenge.");
            }
            if (_active.ExpiresAt <= t)
            {
                _active = null;
                RecordPairFailure(clientIp);
                throw new RemoteApiException(RemoteErrorCodes.Gone, "Pairing challenge expired.");
            }
            if (!TokenService.FixedTimeEquals(_active.PairingId, req.PairingId)
                || !_tokens.VerifyTokenHash(_active.CodeHash, req.Code))
            {
                _active.FailedAttempts++;
                if (_active.FailedAttempts >= MaxAttemptsPerChallenge)
                    _active.Locked = true;
                RecordPairFailure(clientIp);
                throw new RemoteApiException(RemoteErrorCodes.Unauthorized, "Invalid pairing code.");
            }

            // Single-use: consume immediately.
            _active.Consumed = true;
            allowedScopes = _active.AllowedScopes;
        }

        _pairLimiter.RecordSuccess(clientIp);

        var granted = req.RequestedScopes is { Count: > 0 }
            ? req.RequestedScopes.Where(s => allowedScopes.Contains(s, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList()
            : allowedScopes.ToList();
        if (granted.Count == 0) granted = allowedScopes.ToList();

        var deviceId = "dev_" + TokenService.GenerateOpaqueToken(9);
        var accessToken = TokenService.GenerateOpaqueToken(32);
        var refreshToken = TokenService.GenerateOpaqueToken(32);
        var accessExp = t + TokenService.AccessTokenTtl;
        var refreshExp = t + TokenService.RefreshTokenTtl;

        var record = new RemoteDeviceRecord
        {
            DeviceId = deviceId,
            DeviceName = SanitizeDeviceName(req.DeviceName),
            DevicePubKey = string.IsNullOrWhiteSpace(req.DevicePubkey) ? null : req.DevicePubkey.Trim(),
            Scopes = granted,
            AccessTokenHash = _tokens.HashToken(accessToken),
            AccessExpiresAt = accessExp,
            RefreshTokenHash = _tokens.HashToken(refreshToken),
            RefreshExpiresAt = refreshExp,
            CreatedAt = t,
            LastSeenAt = t,
        };
        _devices.Upsert(record);
        lock (_gate) _lastSeenFlushed[deviceId] = t;

        return new PairCompleteResponse(
            RemoteJson.SchemaVersion,
            deviceId,
            pcLabel,
            granted,
            accessToken,
            accessExp.UtcDateTime.ToString("O"),
            refreshToken,
            refreshExp.UtcDateTime.ToString("O"),
            _tokens.ServerPubKeyFingerprint);
    }

    /// <summary>Authenticates a Bearer access token and optionally enforces a required scope.</summary>
    public RemoteDeviceRecord Authenticate(string? bearerToken, string? requiredScope = null)
    {
        if (string.IsNullOrWhiteSpace(bearerToken))
            throw new RemoteApiException(RemoteErrorCodes.Unauthorized, "Missing Bearer token.");

        var hash = _tokens.HashToken(bearerToken.Trim());
        var dev = _devices.FindByAccessTokenHash(hash);
        if (dev is null || dev.IsRevoked)
            throw new RemoteApiException(RemoteErrorCodes.Unauthorized, "Invalid or revoked token.");

        var t = _now();
        if (dev.AccessExpiresAt <= t)
            throw new RemoteApiException(RemoteErrorCodes.Unauthorized, "Access token expired.");

        if (requiredScope is not null && !dev.Scopes.Contains(requiredScope, StringComparer.Ordinal))
            throw new RemoteApiException(RemoteErrorCodes.Forbidden, $"Missing required scope: {requiredScope}");

        // Debounce devices.json writes: only persist last_seen_at when >= 60s since last disk write.
        var shouldFlush = false;
        lock (_gate)
        {
            var prev = _lastSeenFlushed.TryGetValue(dev.DeviceId, out var cached) ? cached : dev.LastSeenAt;
            if (t - prev >= LastSeenDebounceInterval)
            {
                _lastSeenFlushed[dev.DeviceId] = t;
                shouldFlush = true;
            }
            else
            {
                _lastSeenFlushed.TryAdd(dev.DeviceId, prev);
            }
        }
        dev.LastSeenAt = t;
        if (shouldFlush)
            _devices.Upsert(dev);
        return dev;
    }

    /// <summary>
    /// Rotates access and refresh tokens. Reuse of an already-rotated refresh token triggers
    /// full device revocation per spec v1 section 4.2.
    /// </summary>
    public RefreshResponse Refresh(RefreshRequest req, string clientIp)
    {
        if (!_pairLimiter.TryCheck(clientIp, out var retryAfter))
            throw new RemoteApiException(RemoteErrorCodes.RateLimited, "Too many auth attempts.", retryAfter);

        if (string.IsNullOrWhiteSpace(req.DeviceId) || string.IsNullOrWhiteSpace(req.RefreshToken))
        {
            RecordPairFailure(clientIp);
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "device_id and refresh_token are required.");
        }

        var dev = _devices.FindById(req.DeviceId);
        var t = _now();
        if (dev is null || dev.IsRevoked)
        {
            RecordPairFailure(clientIp);
            throw new RemoteApiException(RemoteErrorCodes.Unauthorized, "Invalid or revoked device.");
        }

        // Reuse detection: if caller presents the previous rotated refresh token, revoke the device immediately.
        if (dev.PreviousRefreshTokenHash is not null && _tokens.VerifyTokenHash(dev.PreviousRefreshTokenHash, req.RefreshToken))
        {
            _devices.Revoke(dev.DeviceId, t);
            throw new RemoteApiException(RemoteErrorCodes.Unauthorized, "Refresh token reuse detected. Device revoked.");
        }

        if (!_tokens.VerifyTokenHash(dev.RefreshTokenHash, req.RefreshToken))
        {
            RecordPairFailure(clientIp);
            throw new RemoteApiException(RemoteErrorCodes.Unauthorized, "Invalid refresh token.");
        }
        if (dev.RefreshExpiresAt <= t)
            throw new RemoteApiException(RemoteErrorCodes.Unauthorized, "Refresh token expired.");

        _pairLimiter.RecordSuccess(clientIp);

        var newAccess = TokenService.GenerateOpaqueToken(32);
        var newRefresh = TokenService.GenerateOpaqueToken(32);
        var accessExp = t + TokenService.AccessTokenTtl;
        var refreshExp = t + TokenService.RefreshTokenTtl;

        dev.PreviousRefreshTokenHash = dev.RefreshTokenHash;
        dev.AccessTokenHash = _tokens.HashToken(newAccess);
        dev.AccessExpiresAt = accessExp;
        dev.RefreshTokenHash = _tokens.HashToken(newRefresh);
        dev.RefreshExpiresAt = refreshExp;
        dev.LastSeenAt = t;
        _devices.Upsert(dev);
        lock (_gate) _lastSeenFlushed[dev.DeviceId] = t;

        return new RefreshResponse(
            newAccess,
            accessExp.UtcDateTime.ToString("O"),
            newRefresh,
            refreshExp.UtcDateTime.ToString("O"));
    }

    public bool RevokeDevice(string deviceId)
    {
        lock (_gate) _lastSeenFlushed.Remove(deviceId);
        return _devices.Revoke(deviceId, _now());
    }

    public void RevokeAll()
    {
        lock (_gate) _lastSeenFlushed.Clear();
        _devices.RevokeAll(_now());
        _tokens.RotatePepper();
    }

    void RecordPairFailure(string clientIp) => _pairLimiter.RecordFailure(clientIp, out _);

    static string SanitizeDeviceName(string raw)
    {
        var sb = new System.Text.StringBuilder(Math.Min(raw.Length, 64));
        foreach (var c in raw.Trim())
        {
            if (sb.Length >= 64) break;
            if (char.IsControl(c)) continue;
            sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "Remote Device";
    }
}
