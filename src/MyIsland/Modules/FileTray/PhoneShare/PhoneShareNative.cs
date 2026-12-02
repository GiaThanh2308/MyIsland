using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using MyIsland.Core;

namespace MyIsland.Modules.FileTray;

static partial class PhoneShareNative
{
    static readonly Guid FolderDownloads = new("374DE290-123F-4565-9164-39C4925E467B");
    internal const string FirewallRuleName = "MyIsland LAN Transfer";

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    /// <summary>The user's Downloads folder (it may have been moved to another drive), or the default location under the profile.</summary>
    public static string DownloadsFolder()
    {
        try
        {
            var hr = SHGetKnownFolderPath(FolderDownloads, 0, 0, out var p);
            try { if (hr == 0 && Marshal.PtrToStringUni(p) is { Length: > 0 } s) return s; }
            finally { Marshal.FreeCoTaskMem(p); } // freed even on failure, per the documentation
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    // ---------- Windows Job Object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) ----------

    const int JobObjectExtendedLimitInformation = 9;
    const uint JobObjectLimitKillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectExtendedLimitInformationData
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateJobObject(nint security, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobObjectExtendedLimitInformationData info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    /// <summary>Creates a Job Object configured with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so child processes never outlive the handle.</summary>
    public static SafeFileHandle CreateKillOnCloseJob()
    {
        var job = CreateJobObject(0, null);
        if (job.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new System.ComponentModel.Win32Exception(err, "CreateJobObject failed");
        }
        var info = new JobObjectExtendedLimitInformationData
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformationData>()))
        {
            var err = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new System.ComponentModel.Win32Exception(err, "SetInformationJobObject failed");
        }
        return job;
    }

    public static bool TryAssignProcessToJob(SafeFileHandle job, Process process)
    {
        try
        {
            if (job.IsInvalid || job.IsClosed || process.HasExited) return false;
            return AssignProcessToJobObject(job, process.Handle);
        }
        catch
        {
            return false;
        }
    }

    // ---------- Windows Firewall helpers ----------

    public static async Task<(bool HasRule, string Detail)> CheckLanFirewallRuleAsync(CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{FirewallRuleName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, "Không thể chạy netsh.");
            var output = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode == 0 && output.Contains(FirewallRuleName, StringComparison.OrdinalIgnoreCase))
                return (true, "Đã cho phép MyIsland nhận kết nối LAN.");
            return (false, "Chưa có quy tắc Firewall riêng cho MyIsland.");
        }
        catch (Exception ex)
        {
            Log.Warn("PhoneShare: firewall check failed", ex);
            return (false, "Không thể kiểm tra Windows Firewall.");
        }
    }

    public static async Task<(bool Success, string Message)> OpenLanFirewallRuleAsync(CancellationToken ct = default)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return (false, "Không xác định được đường dẫn MyIsland.exe.");

        var script = $"netsh advfirewall firewall delete rule name=\"{FirewallRuleName}\" >nul 2>&1 & netsh advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow program=\"{exe}\" enable=yes profile=private,domain";
        try
        {
            // Try without UAC first in case the process already has elevated rights.
            var direct = new ProcessStartInfo("cmd.exe", $"/c {script}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (var p = Process.Start(direct))
            {
                if (p is not null)
                {
                    await p.WaitForExitAsync(ct);
                    if (p.ExitCode == 0) return (true, "Đã mở cổng Windows Firewall cho LAN (Private/Domain).");
                }
            }

            // Standard user: request UAC elevation cleanly.
            var elevated = new ProcessStartInfo("cmd.exe", $"/c {script}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var ep = Process.Start(elevated);
            if (ep is null) return (false, "Không thể mở hộp thoại cấp quyền Firewall.");
            await ep.WaitForExitAsync(ct);
            return ep.ExitCode == 0
                ? (true, "Đã mở cổng Windows Firewall cho LAN (Private/Domain).")
                : (false, "Không thể thêm quy tắc Firewall (mã lỗi " + ep.ExitCode + ").");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "Người dùng đã hủy cấp quyền UAC.");
        }
        catch (Exception ex)
        {
            Log.Warn("PhoneShare: opening firewall rule failed", ex);
            return (false, "Lỗi mở Firewall: " + ex.Message);
        }
    }
}
