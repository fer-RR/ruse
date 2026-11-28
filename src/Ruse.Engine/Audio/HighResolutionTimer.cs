using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ruse.App.Audio;

internal sealed class HighResolutionTimer : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;

    private readonly SafeWaitHandle? _handle;

    private HighResolutionTimer(SafeWaitHandle? handle) => _handle = handle;

    public static HighResolutionTimer? TryCreate()
    {
        try
        {
            IntPtr handle = CreateWaitableTimerExW(
                IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
            return handle == IntPtr.Zero ? null : new HighResolutionTimer(new SafeWaitHandle(handle, true));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Waits until <paramref name="remainingTicks"/> Stopwatch ticks have elapsed.</summary>
    public bool Wait(long remainingTicks)
    {
        if (_handle is null || _handle.IsInvalid || remainingTicks <= 0)
        {
            return false;
        }

        // SetWaitableTimer uses 100 ns units; negative values are relative.
        long due = -(remainingTicks * 10_000_000L / System.Diagnostics.Stopwatch.Frequency);
        if (due >= 0)
        {
            due = -1;
        }

        if (!SetWaitableTimer(_handle.DangerousGetHandle(), ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
        {
            return false;
        }

        // A finite timeout keeps the thread from hanging if the timer is
        // cancelled or the handle becomes invalid during shutdown.
        double milliseconds = remainingTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        uint timeout = (uint)Math.Clamp(Math.Ceiling(milliseconds) + 5, 1, 1000);
        return WaitForSingleObject(_handle.DangerousGetHandle(), timeout) == WaitObject0;
    }

    public void Dispose() => _handle?.Dispose();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(
        IntPtr hTimer, ref long lpDueTime, int lPeriod,
        IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    private const uint WaitObject0 = 0;
}
