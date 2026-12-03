using System.IO;

namespace GlDrive.Services;

/// <summary>
/// Where the updater keeps its files, split by who is allowed to write them.
///
/// The elevated updater (SYSTEM task or UAC) writes ONLY beneath the installation's
/// <c>.update-recovery</c> directory, which unprivileged users can read but not change. The single
/// place an unprivileged process writes for the elevated side to read is the hand-off folder, and
/// everything read from there is treated as hostile (see <see cref="UpdateTaskHandoff"/>).
/// Elevated code that appends, creates or deletes inside a user-writable directory can be
/// redirected with a junction to any file on the machine.
///
/// SUPPORTED UPGRADE SEQUENCE. The hand-off writer (the running app) and its reader (the SYSTEM
/// task, which runs the installed executable) are always the same version, as are the completion
/// signal's writer (the updater) and reader (the watchdog started by that same app). So each
/// version only has to agree with itself:
///   1. Old app -> new release: the OLD executable applies it using the old ProgramData paths. Its
///      last elevated step runs the NEW register-update-task.ps1, which locks
///      %ProgramData%\GlDrive and creates the user-writable handoff\ folder.
///   2. New app, folder already prepared: writes handoff\pending-update.json and starts the task.
///   3. New app, folder NOT prepared (step 1's script failed): the old ACL still lets it create
///      handoff\ itself. The task does not trust that folder either way.
///   4. Hand-off cannot be written or would not be accepted (locked parent without handoff\,
///      redirected ProgramData, unprotected install): the app sees that before exiting and uses
///      the interactive elevation prompt instead.
/// </summary>
internal static class UpdateSecurePaths
{
    internal const string StagingPrefix = "staging-";
    internal const string InstallLog = "update-install.log";
    internal const string TaskLog = "update-task.log";
    internal const string CleanupLog = "update-cleanup.log";

    /// <summary>Longer than the update task's 30-minute execution limit, so nothing live is pruned.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(2);

    private static readonly object EnsureGate = new();
    private static string? _ensuredInstallDir;
    private static bool _ensuredProtected;

    internal static string OwnDirectory =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));

    internal static string PrivilegedDirectory(string installDir) =>
        Path.Combine(installDir, UpdateProbation.MetadataDirectory);

    internal static string HandoffPath(string programData) =>
        Path.Combine(programData, "GlDrive", "handoff", "pending-update.json");

    /// <summary>
    /// A protected install logs beside its recovery receipts. Anything else (a portable or
    /// development copy, the pre-3.10.24 bridge running from its staging folder) has no privilege
    /// boundary to defend and keeps logging to the elevated account's own temp directory.
    /// </summary>
    internal static string LogPath(string ownDir, bool ownDirProtected, string fileName, string tempDir) =>
        ownDirProtected
            ? Path.Combine(PrivilegedDirectory(ownDir), fileName)
            : Path.Combine(tempDir, "gldrive-" + fileName);

    /// <summary>
    /// The verified archive is unpacked here before it is copied over the installation. For a
    /// protected install that must not be the caller's package directory: a process running as
    /// the same user could swap a file between extraction and copy.
    /// </summary>
    internal static string StagingDirectory(string installDir, string packageDir, bool installProtected, Guid id) =>
        installProtected
            ? Path.Combine(PrivilegedDirectory(installDir), StagingPrefix + id.ToString("N"))
            : Path.Combine(packageDir, "staged");

    internal static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static string EnsurePrivilegedDirectory(string installDir, bool installProtected)
    {
        var directory = PrivilegedDirectory(installDir);
        if (installProtected) UpdateProbation.CreateTrustedDirectory(directory);
        else Directory.CreateDirectory(directory);
        if (IsReparsePoint(directory)) throw new IOException("Update state directory is a link");
        return directory;
    }

    internal static string CreateStagingDirectory(string installDir, string packageDir, bool installProtected)
    {
        var staging = StagingDirectory(installDir, packageDir, installProtected, Guid.NewGuid());
        if (!installProtected) return staging;

        PruneStale(EnsurePrivilegedDirectory(installDir, true), DateTime.UtcNow);
        if (Directory.Exists(staging) || File.Exists(staging))
            throw new IOException("Update staging directory already exists");
        UpdateProbation.CreateTrustedDirectory(staging);
        if (!UpdateInstallationTrust.IsProtected(staging))
            throw new IOException("Update staging directory is not protected from unprivileged writes");
        return staging;
    }

    /// <summary>Refuses a staged tree containing any link before a single file is copied from it.</summary>
    internal static void RequireNoLinks(string stagingDir)
    {
        if (IsReparsePoint(stagingDir)) throw new IOException("Update staging directory is a link");
        var pending = new Stack<string>();
        pending.Push(stagingDir);
        while (pending.TryPop(out var directory))
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Update staging contains a link: " + entry);
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
    }

    internal static void TryDeleteStaging(string stagingDir)
    {
        try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true); }
        catch { /* A locked leftover is pruned by a later update or cleanup pass. */ }
    }

    /// <summary>
    /// Removes staging folders a crashed updater left behind and completion signals nobody
    /// collected (the watchdog cannot delete from a protected directory). Only ever called on a
    /// directory unprivileged users cannot write.
    /// </summary>
    internal static void PruneStale(string privilegedDir, DateTime nowUtc)
    {
        try
        {
            if (!Directory.Exists(privilegedDir) || IsReparsePoint(privilegedDir)) return;
            foreach (var staging in Directory.EnumerateDirectories(privilegedDir, StagingPrefix + "*"))
                if (!IsReparsePoint(staging) && nowUtc - Directory.GetCreationTimeUtc(staging) >= StaleAfter)
                    TryDeleteStaging(staging);
            foreach (var signal in Directory.EnumerateFiles(privilegedDir, UpdateWatchdogWait.SignalPattern))
                if (nowUtc - File.GetLastWriteTimeUtc(signal) >= StaleAfter)
                    try { File.Delete(signal); } catch { }
        }
        catch { /* Housekeeping only. */ }
    }

    /// <summary>Appends to an updater log. Diagnostics must never fail or delay an update.</summary>
    internal static void AppendLog(string ownDir, string fileName, string message)
    {
        try
        {
            lock (EnsureGate)
            {
                // The ACL walk runs once: later lines, including those written while installed
                // files are renamed mid-update, only append.
                if (_ensuredInstallDir != ownDir)
                {
                    _ensuredProtected = UpdateInstallationTrust.IsProtected(ownDir);
                    if (_ensuredProtected) EnsurePrivilegedDirectory(ownDir, true);
                    _ensuredInstallDir = ownDir;
                }
                AppendLine(LogPath(ownDir, _ensuredProtected, fileName, Path.GetTempPath()), message);
            }
        }
        catch { }
    }

    internal static void AppendLine(string path, string message)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, $"[{DateTime.UtcNow:O}] {message}{Environment.NewLine}");
    }
}
