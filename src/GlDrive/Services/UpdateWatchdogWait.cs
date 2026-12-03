using System.Diagnostics;
using System.IO;

namespace GlDrive.Services;

/// <summary>
/// How long the interactive watchdog waits for the SYSTEM updater's completion signal before
/// relaunching the app itself. Relaunching early starts the app while files are mid-rename.
/// </summary>
internal static class UpdateWatchdogWait
{
    internal static readonly TimeSpan BaseWait = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan HardCap = TimeSpan.FromMinutes(20);

    internal const string SignalPattern = "update-complete-*.signal";

    /// <summary>
    /// The updater writes this beneath the installation's protected recovery directory. The
    /// watchdog evaluates it while installed files are being replaced, so this type must stay
    /// free of anything that loads another assembly.
    /// </summary>
    internal static string CompletionPath(string installDir, int pid) =>
        Path.Combine(installDir, UpdateProbation.MetadataDirectory, $"update-complete-{pid}.signal");

    /// <summary>
    /// The watchdog cannot delete a signal from the protected directory, so one left by an
    /// earlier update whose process ID has since been reused must not count. A signal for this
    /// run can only have been written after the replaced process started.
    /// </summary>
    internal static bool CompletionSignalled(string signalPath, DateTime? replacedProcessStartedUtc)
    {
        try
        {
            if (!File.Exists(signalPath)) return false;
            return replacedProcessStartedUtc is not { } started || File.GetLastWriteTimeUtc(signalPath) >= started;
        }
        catch
        {
            return false;
        }
    }

    internal static bool ShouldKeepWaiting(TimeSpan elapsed, bool completionSignalled, Func<bool> updaterAlive)
    {
        if (completionSignalled) return false;
        if (elapsed < BaseWait) return true;
        return elapsed < HardCap && updaterAlive();
    }

    /// <summary>Any GlDrive process other than this watchdog and the app being replaced: the updater.</summary>
    internal static bool OtherGlDriveProcessAlive(int replacedPid)
    {
        try
        {
            var self = Environment.ProcessId;
            var processes = Process.GetProcessesByName("GlDrive");
            try { return processes.Any(p => p.Id != self && p.Id != replacedPid); }
            finally { foreach (var p in processes) p.Dispose(); }
        }
        catch
        {
            return false;
        }
    }
}
