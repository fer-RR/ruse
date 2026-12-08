using System.Diagnostics;
using System.Runtime.InteropServices;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Keeps isolated VST3 hosts inside a job object that kills them when Ruse
/// exits. The handle intentionally lives for the process lifetime.
/// </summary>
internal static class Vst3HostJob
{
    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private static readonly object Gate = new();
    private static IntPtr _job;

    public static void Assign(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (Gate)
        {
            try
            {
                if (_job == IntPtr.Zero)
                {
                    _job = CreateJobObject(IntPtr.Zero, null);
                    if (_job == IntPtr.Zero)
                    {
                        throw new InvalidOperationException(
                            $"CreateJobObject failed ({Marshal.GetLastWin32Error()}).");
                    }

                    var info = new JobObjectExtendedLimitInformation
                    {
                        BasicLimitInformation = new JobObjectBasicLimitInformation
                        {
                            LimitFlags = JobObjectLimitKillOnJobClose,
                        },
                    };
                    if (!SetInformationJobObject(
                            _job,
                            JobObjectExtendedLimitInformationClass,
                            ref info,
                            (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
                    {
                        throw new InvalidOperationException(
                            $"SetInformationJobObject failed ({Marshal.GetLastWin32Error()}).");
                    }
                }

                if (!AssignProcessToJobObject(_job, process.Handle))
                {
                    AppLog.Warning(
                        $"Could not place the VST3 host in the kill-on-close job " +
                        $"({Marshal.GetLastWin32Error()}); it may outlive Ruse.");
                }
            }
            catch (Exception ex)
            {
                AppLog.Warning($"VST3 host job setup failed: {ex.Message}");
            }
        }
    }

    private const int JobObjectExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr job,
        int infoClass,
        ref JobObjectExtendedLimitInformation info,
        uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
