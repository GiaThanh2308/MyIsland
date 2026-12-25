using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Minimal Win32 Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so child agent processes
/// and their descendants never outlive cancellation, timeout, or host shutdown. Zero WPF dependency.
/// </summary>
public sealed class RemoteJobObject : IDisposable
{
    const int JobObjectExtendedLimitInformation = 9;
    const uint JobObjectLimitKillOnJobClose = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(nint hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateJobObject(nint hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint hObject);

    nint _handle;
    readonly object _gate = new();

    public RemoteJobObject()
    {
        if (!OperatingSystem.IsWindows()) return;
        var handle = CreateJobObjectW(nint.Zero, null);
        if (handle == nint.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW failed.");

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, size))
        {
            var err = Marshal.GetLastWin32Error();
            CloseHandle(handle);
            throw new Win32Exception(err, "SetInformationJobObject failed.");
        }
        _handle = handle;
    }

    public bool TryAssign(Process process)
    {
        lock (_gate)
        {
            if (_handle == nint.Zero) return false;
            try
            {
                if (process.HasExited) return false;
                return AssignProcessToJobObject(_handle, process.Handle);
            }
            catch
            {
                return false;
            }
        }
    }

    public bool Terminate(uint exitCode = 1)
    {
        lock (_gate)
        {
            if (_handle == nint.Zero) return false;
            return TerminateJobObject(_handle, exitCode);
        }
    }

    public void Dispose()
    {
        nint h;
        lock (_gate)
        {
            h = _handle;
            _handle = nint.Zero;
        }
        if (h != nint.Zero)
            CloseHandle(h);
    }
}
