using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using MyIsland.Core;

namespace MyIsland.Modules.FileTray;

public enum TunnelChannelKind
{
    Cloudflare,
    LocalhostRun,
}

public interface ITunnelProcess : IDisposable
{
    string? TunnelUrl { get; }
    TunnelChannelKind Channel { get; }
    event Action<string>? UnexpectedExit;
    Task<string> StartAsync(int localPort, TimeSpan timeout, CancellationToken ct = default);
}

public sealed class TunnelRateLimitedException(string message) : InvalidOperationException(message);

public sealed record TunnelFallbackResult(ITunnelProcess Process, string Url, TunnelChannelKind Channel, bool UsedFallback);

/// <summary>
/// Extracts a <c>https://&lt;id&gt;.trycloudflare.com</c> quick tunnel URL from arbitrary log chunks (including split reads across buffers).
/// Also detects Cloudflare 429 / Tunnelstore rate-limit errors early so callers fail fast instead of waiting for timeout.
/// </summary>
public sealed partial class CloudflareTunnelUrlExtractor
{
    [GeneratedRegex(@"https://([a-z0-9-]+)\.trycloudflare\.com\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TunnelUrlRegex();

    readonly object _gate = new();
    readonly StringBuilder _buffer = new();
    string? _found;
    bool _rateLimited;

    public string? FoundUrl
    {
        get { lock (_gate) return _found; }
    }

    public bool IsRateLimited
    {
        get { lock (_gate) return _rateLimited; }
    }

    /// <summary>Appends a log chunk (stdout or stderr). Returns the extracted URL once discovered, or null if not yet seen.</summary>
    public string? AppendChunk(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return FoundUrl;
        lock (_gate)
        {
            if (_found is not null) return _found;
            _buffer.Append(chunk);
            if (_buffer.Length > 16 * 1024)
            {
                var tail = _buffer.ToString(_buffer.Length - 4096, 4096);
                _buffer.Clear();
                _buffer.Append(tail);
            }
            var text = _buffer.ToString();
            if (IsRateLimitError(text))
                _rateLimited = true;
            if (TryExtractUrl(text, out var url))
            {
                _found = url;
                return url;
            }
            return null;
        }
    }

    public static bool IsRateLimitError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("status 429", StringComparison.OrdinalIgnoreCase)
            || text.Contains("429 Too Many Requests", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Tunnelstore request failed", StringComparison.OrdinalIgnoreCase)
            || (text.Contains("10000", StringComparison.Ordinal) && text.Contains("429", StringComparison.Ordinal));
    }

    public static bool TryExtractUrl(string? text, out string url)
    {
        url = "";
        if (string.IsNullOrEmpty(text)) return false;
        foreach (Match m in TunnelUrlRegex().Matches(text))
        {
            var sub = m.Groups[1].Value;
            if (string.Equals(sub, "api", StringComparison.OrdinalIgnoreCase)) continue;
            url = $"https://{sub.ToLowerInvariant()}.trycloudflare.com";
            return true;
        }
        return false;
    }
}

/// <summary>
/// Extracts a <c>https://&lt;id&gt;.lhr.life</c> URL from <c>ssh nokey@localhost.run</c> output (including split reads and ANSI escapes),
/// ignoring admin/documentation URLs.
/// </summary>
public sealed partial class LocalhostRunUrlExtractor
{
    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"https://([a-z0-9-]+)\.lhr\.life\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LhrUrlRegex();

    readonly object _gate = new();
    readonly StringBuilder _buffer = new();
    string? _found;

    public string? FoundUrl
    {
        get { lock (_gate) return _found; }
    }

    public string? AppendChunk(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return FoundUrl;
        lock (_gate)
        {
            if (_found is not null) return _found;
            var clean = AnsiEscapeRegex().Replace(chunk, "");
            _buffer.Append(clean);
            if (_buffer.Length > 16 * 1024)
            {
                var tail = _buffer.ToString(_buffer.Length - 4096, 4096);
                _buffer.Clear();
                _buffer.Append(tail);
            }
            if (TryExtractUrl(_buffer.ToString(), out var url))
            {
                _found = url;
                return url;
            }
            return null;
        }
    }

    public static bool TryExtractUrl(string? text, out string url)
    {
        url = "";
        if (string.IsNullOrEmpty(text)) return false;
        var clean = AnsiEscapeRegex().Replace(text, "");
        foreach (Match m in LhrUrlRegex().Matches(clean))
        {
            var sub = m.Groups[1].Value;
            if (sub.Equals("admin", StringComparison.OrdinalIgnoreCase)
                || sub.Equals("docs", StringComparison.OrdinalIgnoreCase)
                || sub.Equals("www", StringComparison.OrdinalIgnoreCase))
                continue;
            url = $"https://{sub.ToLowerInvariant()}.lhr.life";
            return true;
        }
        return false;
    }
}

public static class CloudflareToolManager
{
    public const string DownloadUrl = "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";
    const long MinBinaryBytes = 1024 * 1024;

    public static string ToolsDir => Path.Combine(Paths.DataDir, "tools");
    public static string LocalToolPath => Path.Combine(ToolsDir, "cloudflared.exe");

    /// <summary>Finds cloudflared.exe in %LocalAppData%\MyIsland\tools\ or PATH (or standard install folders).</summary>
    public static string? FindExecutable()
    {
        var local = LocalToolPath;
        if (IsValidBinaryFile(local)) return local;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, "cloudflared.exe");
                if (IsValidBinaryFile(candidate)) return candidate;
            }
            catch { }
        }

        foreach (var pf in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            if (string.IsNullOrWhiteSpace(pf)) continue;
            var candidate = Path.Combine(pf, "cloudflared", "cloudflared.exe");
            if (IsValidBinaryFile(candidate)) return candidate;
        }

        return null;
    }

    /// <summary>Finds Windows built-in OpenSSH client (ssh.exe) in System32\OpenSSH or PATH.</summary>
    public static string? FindSshExecutable()
    {
        var sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!string.IsNullOrWhiteSpace(sysRoot))
        {
            var builtIn = Path.Combine(sysRoot, "OpenSSH", "ssh.exe");
            if (File.Exists(builtIn)) return builtIn;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, "ssh.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        return null;
    }

    static bool IsValidBinaryFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length >= MinBinaryBytes && HasPeHeader(path);
        }
        catch
        {
            return false;
        }
    }

    static bool HasPeHeader(string path)
    {
        Span<byte> hdr = stackalloc byte[2];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return fs.Read(hdr) == 2 && hdr[0] == (byte)'M' && hdr[1] == (byte)'Z';
    }

    public static async Task<bool> VerifyExecutableAsync(string path, CancellationToken ct = default)
    {
        if (!IsValidBinaryFile(path)) return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(path, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return false;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            await p.WaitForExitAsync(timeoutCts.Token);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Downloads cloudflared-windows-amd64.exe from GitHub Releases in streaming buffers and verifies it runs.</summary>
    public static async Task<string> DownloadAsync(IProgress<int>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(ToolsDir);
        var dest = LocalToolPath;
        var part = dest + ".part";
        TryDelete(part);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MyIsland/1.0");
        using var resp = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? -1L;

        try
        {
            await using (var net = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buf = new byte[81920];
                long got = 0;
                int lastPct = -1;
                while (true)
                {
                    var n = await net.ReadAsync(buf, ct);
                    if (n == 0) break;
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                    got += n;
                    if (total > 0)
                    {
                        var pct = Math.Clamp((int)(got * 100 / total), 0, 99);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            progress?.Report(pct);
                        }
                    }
                }
                await fs.FlushAsync(ct);
            }

            if (!await VerifyExecutableAsync(part, ct))
                throw new InvalidOperationException("Tệp cloudflared.exe tải về không hợp lệ hoặc không chạy được.");

            if (File.Exists(dest))
            {
                try { File.Replace(part, dest, null, true); }
                catch { File.Move(part, dest, overwrite: true); }
            }
            else
            {
                File.Move(part, dest, overwrite: true);
            }
            progress?.Report(100);
            return dest;
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

/// <summary>
/// Owns a running <c>cloudflared tunnel --url http://127.0.0.1:&lt;port&gt; --no-autoupdate</c> process inside a Windows Job Object
/// with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>. Fails fast on HTTP 429 / Tunnelstore allocation errors.
/// </summary>
public sealed class CloudflareTunnelProcess(string executablePath) : ITunnelProcess
{
    readonly object _gate = new();
    SafeFileHandle? _job;
    Process? _process;
    bool _disposed;

    public string? TunnelUrl { get; private set; }
    public TunnelChannelKind Channel => TunnelChannelKind.Cloudflare;
    public event Action<string>? UnexpectedExit;

    public async Task<string> StartAsync(int localPort, TimeSpan timeout, CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(CloudflareTunnelProcess));

        var job = PhoneShareNative.CreateKillOnCloseJob();
        Process? proc = null;
        var extractor = new CloudflareTunnelUrlExtractor();
        var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastErrorLine = "";

        try
        {
            var psi = new ProcessStartInfo(executablePath, $"tunnel --url http://127.0.0.1:{localPort} --no-autoupdate")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            proc = Process.Start(psi) ?? throw new InvalidOperationException("Không thể khởi chạy cloudflared.exe.");
            if (!PhoneShareNative.TryAssignProcessToJob(job, proc) && !proc.HasExited)
                Log.Warn("PhoneShare: AssignProcessToJobObject returned false for cloudflared.exe");

            lock (_gate)
            {
                if (_disposed)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    proc.Dispose();
                    job.Dispose();
                    throw new OperationCanceledException();
                }
                _job = job;
                _process = proc;
            }

            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) =>
            {
                var exitCode = 0;
                try { exitCode = proc.ExitCode; } catch { }
                if (CloudflareTunnelUrlExtractor.IsRateLimitError(lastErrorLine))
                {
                    urlTcs.TrySetException(new TunnelRateLimitedException(
                        "Cloudflare Quick Tunnel đang giới hạn lưu lượng (HTTP 429)."));
                }
                else
                {
                    urlTcs.TrySetException(new InvalidOperationException(
                        string.IsNullOrWhiteSpace(lastErrorLine)
                            ? $"Cloudflare Tunnel đã thoát bất ngờ (mã {exitCode})."
                            : "Không thể khởi tạo Cloudflare Tunnel."));
                }
                if (TunnelUrl is not null && !_disposed)
                    UnexpectedExit?.Invoke("Đường hầm Cloudflare 4G đã ngắt kết nối.");
            };

            async Task PumpReader(StreamReader reader)
            {
                var buf = new char[1024];
                while (true)
                {
                    int n;
                    try { n = await reader.ReadAsync(buf, 0, buf.Length); }
                    catch { break; }
                    if (n == 0) break;
                    var chunk = new string(buf, 0, n);
                    foreach (var line in chunk.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (line.Contains("ERR", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
                            || CloudflareTunnelUrlExtractor.IsRateLimitError(line))
                        {
                            lastErrorLine = line;
                        }
                    }
                    if (extractor.AppendChunk(chunk) is { } url)
                    {
                        urlTcs.TrySetResult(url);
                    }
                    else if (extractor.IsRateLimited)
                    {
                        // Fail fast immediately on 429 / Tunnelstore rate-limit instead of waiting 25s or spamming retries.
                        urlTcs.TrySetException(new TunnelRateLimitedException(
                            "Cloudflare Quick Tunnel đang giới hạn lưu lượng (HTTP 429)."));
                        break;
                    }
                }
            }

            _ = Task.Run(() => PumpReader(proc.StandardOutput));
            _ = Task.Run(() => PumpReader(proc.StandardError));

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using (timeoutCts.Token.Register(() =>
                urlTcs.TrySetException(ct.IsCancellationRequested
                    ? new OperationCanceledException(ct)
                    : new TimeoutException("Hết thời gian chờ Cloudflare Quick Tunnel. Vui lòng kiểm tra kết nối Internet."))))
            {
                var url = await urlTcs.Task.ConfigureAwait(false);
                TunnelUrl = url;
                return url;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Process? proc;
        SafeFileHandle? job;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            proc = _process;
            job = _job;
            _process = null;
            _job = null;
        }

        try { if (proc is not null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        try { proc?.Dispose(); } catch { }
        try { job?.Dispose(); } catch { }
    }
}

/// <summary>
/// Free fallback 4G tunnel using built-in Windows OpenSSH (<c>ssh.exe</c>) against <c>nokey@localhost.run</c> (<c>https://*.lhr.life</c>).
/// Bound to a Windows Job Object (<c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>) so no orphan <c>ssh.exe</c> ever remains.
/// </summary>
public sealed class LocalhostRunTunnelProcess(string sshExecutablePath) : ITunnelProcess
{
    readonly object _gate = new();
    SafeFileHandle? _job;
    Process? _process;
    bool _disposed;

    public string? TunnelUrl { get; private set; }
    public TunnelChannelKind Channel => TunnelChannelKind.LocalhostRun;
    public event Action<string>? UnexpectedExit;

    public async Task<string> StartAsync(int localPort, TimeSpan timeout, CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LocalhostRunTunnelProcess));

        var job = PhoneShareNative.CreateKillOnCloseJob();
        Process? proc = null;
        var extractor = new LocalhostRunUrlExtractor();
        var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastErrorLine = "";

        try
        {
            var args = $"-T -R 80:127.0.0.1:{localPort} -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o BatchMode=yes -o ServerAliveInterval=30 -o ExitOnForwardFailure=yes nokey@localhost.run";
            var psi = new ProcessStartInfo(sshExecutablePath, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            proc = Process.Start(psi) ?? throw new InvalidOperationException("Không thể khởi chạy OpenSSH (ssh.exe).");
            if (!PhoneShareNative.TryAssignProcessToJob(job, proc) && !proc.HasExited)
                Log.Warn("PhoneShare: AssignProcessToJobObject returned false for ssh.exe");

            lock (_gate)
            {
                if (_disposed)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    proc.Dispose();
                    job.Dispose();
                    throw new OperationCanceledException();
                }
                _job = job;
                _process = proc;
            }

            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) =>
            {
                var exitCode = 0;
                try { exitCode = proc.ExitCode; } catch { }
                urlTcs.TrySetException(new InvalidOperationException(
                    string.IsNullOrWhiteSpace(lastErrorLine)
                        ? $"Kênh dự phòng lhr.life đã ngắt kết nối (mã {exitCode})."
                        : "Không thể kết nối tới kênh dự phòng lhr.life."));
                if (TunnelUrl is not null && !_disposed)
                    UnexpectedExit?.Invoke("Đường hầm dự phòng 4G (lhr.life) đã ngắt kết nối.");
            };

            async Task PumpReader(StreamReader reader)
            {
                var buf = new char[1024];
                while (true)
                {
                    int n;
                    try { n = await reader.ReadAsync(buf, 0, buf.Length); }
                    catch { break; }
                    if (n == 0) break;
                    var chunk = new string(buf, 0, n);
                    foreach (var line in chunk.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (line.Contains("error", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("denied", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("timed out", StringComparison.OrdinalIgnoreCase))
                        {
                            lastErrorLine = line;
                        }
                    }
                    if (extractor.AppendChunk(chunk) is { } url)
                        urlTcs.TrySetResult(url);
                }
            }

            _ = Task.Run(() => PumpReader(proc.StandardOutput));
            _ = Task.Run(() => PumpReader(proc.StandardError));

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using (timeoutCts.Token.Register(() =>
                urlTcs.TrySetException(ct.IsCancellationRequested
                    ? new OperationCanceledException(ct)
                    : new TimeoutException("Hết thời gian chờ kênh dự phòng lhr.life. Vui lòng kiểm tra kết nối Internet."))))
            {
                var url = await urlTcs.Task.ConfigureAwait(false);
                TunnelUrl = url;
                return url;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Process? proc;
        SafeFileHandle? job;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            proc = _process;
            job = _job;
            _process = null;
            _job = null;
        }

        try { if (proc is not null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        try { proc?.Dispose(); } catch { }
        try { job?.Dispose(); } catch { }
    }
}

/// <summary>
/// Coordinates 4G tunnel startup according to <see cref="TunnelProviderPreference"/>, automatically falling back from
/// Cloudflare Quick Tunnel to <c>localhost.run</c> on 429 or allocation failures, with clear Vietnamese error messages.
/// </summary>
public static class TunnelFallbackCoordinator
{
    public static async Task<TunnelFallbackResult> StartWithFallbackAsync(
        TunnelProviderPreference preference,
        Func<ITunnelProcess?> createCloudflare,
        Func<ITunnelProcess?> createLocalhostRun,
        int localPort,
        TimeSpan timeout,
        Action<string>? onProgressStatus = null,
        CancellationToken ct = default)
    {
        if (preference == TunnelProviderPreference.LocalhostRunOnly)
        {
            var lhr = createLocalhostRun()
                ?? throw new InvalidOperationException("Không tìm thấy OpenSSH (ssh.exe) trên Windows để mở kênh dự phòng lhr.life.");
            try
            {
                onProgressStatus?.Invoke("Đang kết nối kênh dự phòng 4G (lhr.life)...");
                var url = await lhr.StartAsync(localPort, timeout, ct).ConfigureAwait(false);
                return new TunnelFallbackResult(lhr, url, TunnelChannelKind.LocalhostRun, UsedFallback: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                lhr.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                lhr.Dispose();
                throw new InvalidOperationException(BuildFriendlyFailureMessage(null, ex, preference), ex);
            }
        }

        if (preference == TunnelProviderPreference.CloudflareOnly)
        {
            var cf = createCloudflare()
                ?? throw new InvalidOperationException("Chưa có cloudflared.exe. Vui lòng tải công cụ hoặc chuyển sang chế độ Tự động.");
            try
            {
                onProgressStatus?.Invoke("Đang mở đường hầm Cloudflare 4G...");
                var url = await cf.StartAsync(localPort, timeout, ct).ConfigureAwait(false);
                return new TunnelFallbackResult(cf, url, TunnelChannelKind.Cloudflare, UsedFallback: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cf.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                cf.Dispose();
                throw new InvalidOperationException(BuildFriendlyFailureMessage(ex, null, preference), ex);
            }
        }

        // Auto: Try Cloudflare first if available, and fall back to localhost.run immediately on 429 or allocation error.
        Exception? cfError = null;
        var cfProc = createCloudflare();
        if (cfProc is not null)
        {
            try
            {
                onProgressStatus?.Invoke("Đang mở đường hầm Cloudflare 4G...");
                var url = await cfProc.StartAsync(localPort, timeout, ct).ConfigureAwait(false);
                return new TunnelFallbackResult(cfProc, url, TunnelChannelKind.Cloudflare, UsedFallback: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cfProc.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                cfProc.Dispose();
                cfError = ex;
                onProgressStatus?.Invoke(ex is TunnelRateLimitedException
                    ? "Cloudflare bị giới hạn (429), đang tự chuyển sang kênh dự phòng lhr.life..."
                    : "Cloudflare không phản hồi, đang tự chuyển sang kênh dự phòng lhr.life...");
            }
        }
        else
        {
            onProgressStatus?.Invoke("Chưa có cloudflared, đang dùng kênh dự phòng 4G (lhr.life)...");
        }

        ct.ThrowIfCancellationRequested();
        var fallbackProc = createLocalhostRun();
        if (fallbackProc is null)
            throw new InvalidOperationException(BuildFriendlyFailureMessage(cfError, new FileNotFoundException("Không tìm thấy ssh.exe"), preference));

        try
        {
            var url = await fallbackProc.StartAsync(localPort, timeout, ct).ConfigureAwait(false);
            return new TunnelFallbackResult(fallbackProc, url, TunnelChannelKind.LocalhostRun, UsedFallback: cfError is not null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            fallbackProc.Dispose();
            throw;
        }
        catch (Exception lhrError)
        {
            fallbackProc.Dispose();
            throw new InvalidOperationException(BuildFriendlyFailureMessage(cfError, lhrError, preference), lhrError);
        }
    }

    internal static string BuildFriendlyFailureMessage(Exception? cfError, Exception? lhrError, TunnelProviderPreference preference)
    {
        if (preference == TunnelProviderPreference.CloudflareOnly)
        {
            return cfError is TunnelRateLimitedException
                ? "Cloudflare đang giới hạn lưu lượng từ IP mạng này (429). Hãy bật chế độ Tự động trong Cài đặt hoặc thử lại sau."
                : "Không thể kết nối Cloudflare Quick Tunnel. Vui lòng kiểm tra kết nối Internet và thử lại.";
        }
        if (preference == TunnelProviderPreference.LocalhostRunOnly)
        {
            return "Không thể kết nối kênh dự phòng lhr.life (SSH). Vui lòng kiểm tra kết nối Internet hoặc OpenSSH Windows và thử lại.";
        }
        if (lhrError is FileNotFoundException)
        {
            return cfError is TunnelRateLimitedException
                ? "Cloudflare bị giới hạn (429) và máy chưa cài OpenSSH (ssh.exe) cho kênh dự phòng."
                : "Không tìm thấy OpenSSH (ssh.exe) trên Windows và chưa có đường hầm Cloudflare khả dụng.";
        }
        if (cfError is TunnelRateLimitedException)
        {
            return "Cloudflare đang giới hạn lưu lượng (429) và kênh dự phòng lhr.life cũng không kết nối được. Vui lòng kiểm tra mạng và thử lại.";
        }
        return "Không thể mở đường hầm 4G trên cả Cloudflare và kênh dự phòng lhr.life. Vui lòng kiểm tra kết nối Internet và thử lại.";
    }
}
