using System.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Process lookups shared by per-application capture. Kept free of UI and audio
/// state so the retarget policy can be regression-tested without real processes.
/// </summary>
public static class ApplicationProcessResolver
{
    /// <summary>True when the process still exists and can be queried.</summary>
    public static bool IsAlive(uint processId)
    {
        if (processId == 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Current process name without the .exe extension.</summary>
    public static string? GetProcessName(uint processId)
    {
        if (processId == 0)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.HasExited ? null : process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when a replacement PID should take over an app source: the source
    /// has no live process and the replacement is different and non-zero.
    /// </summary>
    public static bool CanRetarget(
        uint? currentProcessId,
        uint replacementProcessId,
        Func<uint, bool> isAlive)
    {
        if (replacementProcessId == 0 || currentProcessId == replacementProcessId)
        {
            return false;
        }

        return currentProcessId is not uint current ||
               current == 0 ||
               !isAlive(current);
    }
}
