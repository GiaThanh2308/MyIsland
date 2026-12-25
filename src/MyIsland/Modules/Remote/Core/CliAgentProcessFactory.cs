using System.Diagnostics;
using System.Text;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Launches allowlisted coding agent CLIs (claude / codex) strictly using ProcessStartInfo.ArgumentList
/// (never cmd.exe /c, never UseShellExecute, never bypass-permission flags) attached to a Win32 Job Object.
/// Zero WPF dependency.
/// </summary>
public sealed class CliAgentProcessFactory : IRemoteSessionProcessFactory
{
    static readonly HashSet<string> AllowedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "claude",
        "claude.exe",
        "claude.cmd",
        "codex",
        "codex.exe",
        "codex.cmd",
    };

    readonly Dictionary<string, string?> _resolvedPaths = new(StringComparer.OrdinalIgnoreCase);
    readonly object _gate = new();

    public bool IsProviderAvailable(string provider)
    {
        if (!SessionRunnerService.AllowedProviders.Contains(provider)) return false;
        return ResolveExecutable(provider) is not null;
    }

    public IRemoteSessionProcess Start(RemoteSessionLaunchSpec spec)
    {
        if (!SessionRunnerService.AllowedProviders.Contains(spec.Provider))
            throw new RemoteApiException(RemoteErrorCodes.Unprocessable, $"Provider '{spec.Provider}' is not allowed.");
        if (!SessionRunnerService.AllowedPermissionModes.Contains(spec.PermissionMode))
            throw new RemoteApiException(RemoteErrorCodes.Unprocessable, $"Permission mode '{spec.PermissionMode}' is not allowed.");

        var exe = ResolveExecutable(spec.Provider)
            ?? throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, $"CLI for provider '{spec.Provider}' was not found in PATH.");

        var args = BuildArguments(spec);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        // If resolved to an npm .cmd shim on Windows, never pass prompt via cmd.exe string interpolation.
        // We refuse .cmd shims unless a native executable exists so argument injection is impossible.
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, $"Refusing to launch shell shim '{Path.GetFileName(exe)}'. Install native '{spec.Provider}.exe'.");

        return ManagedAgentProcess.Launch(psi);
    }

    /// <summary>
    /// Builds a strict, shell-free ArgumentList for claude or codex.
    /// Exposed internally for regression testing.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(RemoteSessionLaunchSpec spec)
    {
        if (!SessionRunnerService.AllowedProviders.Contains(spec.Provider))
            throw new ArgumentException($"Unsupported provider: {spec.Provider}", nameof(spec));
        if (!SessionRunnerService.AllowedPermissionModes.Contains(spec.PermissionMode))
            throw new ArgumentException($"Unsupported permission mode: {spec.PermissionMode}", nameof(spec));

        var args = new List<string>(12);
        if (string.Equals(spec.Provider, "claude", StringComparison.Ordinal))
        {
            args.Add("-p");
            args.Add("--output-format");
            args.Add("stream-json");
            args.Add("--verbose");
            if (string.Equals(spec.PermissionMode, "plan", StringComparison.Ordinal))
            {
                args.Add("--permission-mode");
                args.Add("plan");
            }
            if (!string.IsNullOrWhiteSpace(spec.Model))
            {
                args.Add("--model");
                args.Add(spec.Model);
            }
            if (spec.IsResume)
            {
                args.Add("--resume");
                args.Add(spec.SessionId);
            }
            // Terminate option parsing before user prompt so leading '-' cannot inject flags.
            args.Add("--");
            args.Add(spec.Prompt);
            return args;
        }

        // codex
        args.Add("exec");
        args.Add("--json");
        if (string.Equals(spec.PermissionMode, "plan", StringComparison.Ordinal))
        {
            args.Add("--sandbox");
            args.Add("read-only");
        }
        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.Add("--model");
            args.Add(spec.Model);
        }
        if (spec.IsResume)
        {
            args.Add("resume");
            args.Add(spec.SessionId);
        }
        args.Add("--");
        args.Add(spec.Prompt);
        return args;
    }

    string? ResolveExecutable(string provider)
    {
        lock (_gate)
        {
            if (_resolvedPaths.TryGetValue(provider, out var cached))
                return cached;
        }

        string? found = null;
        var names = new[] { provider + ".exe" };
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                if (!AllowedExecutables.Contains(name)) continue;
                try
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate))
                    {
                        found = Path.GetFullPath(candidate);
                        break;
                    }
                }
                catch { }
            }
            if (found is not null) break;
        }

        if (found is null)
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var fallbackCandidates = provider == "claude"
                ? new[]
                {
                    Path.Combine(userProfile, ".local", "bin", "claude.exe"),
                    Path.Combine(localAppData, "Programs", "claude", "claude.exe"),
                }
                : new[]
                {
                    Path.Combine(userProfile, ".local", "bin", "codex.exe"),
                    Path.Combine(localAppData, "Programs", "codex", "codex.exe"),
                };
            foreach (var c in fallbackCandidates)
            {
                try { if (File.Exists(c)) { found = Path.GetFullPath(c); break; } }
                catch { }
            }
        }

        lock (_gate) _resolvedPaths[provider] = found;
        return found;
    }

    sealed class ManagedAgentProcess : IRemoteSessionProcess
    {
        readonly Process _process;
        readonly RemoteJobObject _job;
        readonly object _cancelGate = new();
        int _disposed;
        int _cancelRequested;

        public int ExitCode => _process.HasExited ? _process.ExitCode : -1;
        public bool HasExited
        {
            get
            {
                try { return _process.HasExited; }
                catch { return true; }
            }
        }

        public event Action<string>? OutputReceived;
        public event Action<string>? ErrorReceived;

        ManagedAgentProcess(Process process, RemoteJobObject job)
        {
            _process = process;
            _job = job;
            _process.OutputDataReceived += (_, e) => { if (e.Data is not null) OutputReceived?.Invoke(e.Data); };
            _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) ErrorReceived?.Invoke(e.Data); };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public static ManagedAgentProcess Launch(ProcessStartInfo psi)
        {
            var job = new RemoteJobObject();
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = false };
            try
            {
                if (!proc.Start())
                    throw new InvalidOperationException($"Failed to start process '{psi.FileName}'.");
                job.TryAssign(proc);
                return new ManagedAgentProcess(proc, job);
            }
            catch
            {
                proc.Dispose();
                job.Dispose();
                throw;
            }
        }

        public Task WaitForExitAsync(CancellationToken ct) => _process.WaitForExitAsync(ct);

        public async Task SendLineAsync(string line, CancellationToken ct)
        {
            if (HasExited) throw new InvalidOperationException("Process has already exited.");
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
        }

        public void CloseInput()
        {
            try { _process.StandardInput.Close(); } catch { }
        }

        public void RequestCancel(TimeSpan gracePeriod)
        {
            if (Interlocked.Exchange(ref _cancelRequested, 1) != 0) return;
            CloseInput();
            if (HasExited) return;

            var waitMs = (int)Math.Clamp(gracePeriod.TotalMilliseconds, 50, 15_000);
            _ = Task.Run(() =>
            {
                try
                {
                    if (!_process.WaitForExit(waitMs))
                    {
                        lock (_cancelGate)
                        {
                            if (!HasExited)
                            {
                                _job.Terminate(130);
                                try { _process.Kill(entireProcessTree: true); } catch { }
                            }
                        }
                    }
                }
                catch { }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (!HasExited)
                {
                    _job.Terminate(1);
                    try { _process.Kill(entireProcessTree: true); } catch { }
                    try { _process.WaitForExit(1000); } catch { }
                }
            }
            catch { }
            finally
            {
                _job.Dispose();
                _process.Dispose();
            }
        }
    }
}
