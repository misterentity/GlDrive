using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Serilog;

namespace GlDrive.Services;

/// <summary>
/// Hand-off record between the non-elevated app and the SYSTEM scheduled task that applies an
/// update, replacing the interactive UAC prompt.
///
/// WHY THIS EXISTS. The auto-updater waits for the app to be idle before installing. On this box
/// that reliably landed at ~03:35, raised a UAC prompt with nobody at the keyboard, and the
/// Windows secure desktop timed the prompt out after 120s. <c>ShellExecute</c> returns
/// <c>ERROR_CANCELLED</c> for a timeout and for a real "No", so the app recorded a user decision
/// that never happened and suppressed the release for 24h — which re-offered it at the same bad
/// hour. Every daytime auto-install succeeded (v3.10.79 09:31, v3.10.81 09:36); both ~03:35
/// attempts "declined" after an invariant 131s/132s. The idle gate selects for exactly the hours
/// no human is present, then demands a human approve elevation.
///
/// SECURITY MODEL. The scheduled task runs as SYSTEM, so this file is attacker-writable input to
/// an elevated process and is treated as untrusted. It is deliberately NOT the security boundary:
///   * It carries no install destination. <see cref="UpdateInstaller.ApplyUpdate"/> already requires
///     the install directory to equal the elevated process's OWN directory, so the destination is
///     pinned by where the task's action lives (Program Files) and cannot be redirected from here.
///   * It carries no code. The package is re-verified inside the elevated process against an RSA
///     public key compiled into the binary, and rejected unless the version is strictly newer than
///     the running one.
/// The worst a forged hand-off achieves is pointing the updater at a different *validly signed,
/// strictly newer* GlDrive package — which is what the updater does anyway.
///
/// It still validates aggressively, because cheap checks that shrink an elevated process's input
/// space are worth having even when they are not load-bearing.
/// </summary>
internal sealed record UpdateTaskHandoff(
    int Pid,
    string PackageDir,
    string Tag,
    DateTime CreatedUtc)
{
    /// <summary>Name of the SYSTEM scheduled task registered by the installer.</summary>
    public const string TaskName = "GlDrive Update Installer";

    /// <summary>
    /// Fixed-action SYSTEM task used to remove updater rollback files from Program Files after
    /// the updated app has started. Keeping this separate from the installer task ensures the
    /// backups remain available until every install/rollback operation has finished.
    /// </summary>
    public const string CleanupTaskName = "GlDrive Update Cleanup";

    /// <summary>
    /// A hand-off older than this is refused. The app writes one immediately before triggering the
    /// task, so a stale record means the trigger failed or the file was planted — either way,
    /// re-running an old install is not what the user is waiting for.
    /// </summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    /// <summary>
    /// %ProgramData%\GlDrive\handoff\pending-update.json. SYSTEM cannot resolve the interactive
    /// user's %AppData%, so the record lives at a fixed machine-wide path. The handoff folder is
    /// the only location an unprivileged user writes for the elevated side, and the elevated side
    /// writes nothing there.
    /// </summary>
    public static string DefaultPath => UpdateSecurePaths.HandoffPath(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

    internal const string PackageDirPrefix = "gldrive-update-";
    private const int MaximumBytes = 64 * 1024;

    internal static string NewPackageDirName() => PackageDirPrefix + Guid.NewGuid().ToString("N");

    public static void Write(string path, UpdateTaskHandoff handoff)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(handoff, JsonOpts));
    }

    /// <summary>Unprivileged side only. The elevated task consumes through <see cref="TryRead"/>.</summary>
    public static void Clear(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { Log.Debug(ex, "Could not clear update hand-off"); }
    }

    /// <summary>
    /// Why the app must use the interactive elevation prompt instead of the SYSTEM task, or null.
    /// The task refuses an unprotected installation, and a refusal there is silent to the app that
    /// has already exited — so the app decides up front rather than discovering it afterwards.
    /// </summary>
    internal static string? TaskRouteUnavailableReason(bool installProtected, bool taskRegistered) =>
        !installProtected ? "the installation directory is not protected from unprivileged writes"
        : !taskRegistered ? "the update task is not registered"
        : null;

    /// <summary>
    /// Reads and validates a hand-off. Returns null — never a partially-trusted record — when
    /// anything is off. <paramref name="nowUtc"/> is injected so staleness is testable.
    ///
    /// The folder is user-writable, so the file is opened without following a link and the open
    /// handle — not the name — is what gets checked, read and (with <paramref name="consume"/>)
    /// deleted. A junction swapped in at any point can therefore not make SYSTEM read or delete a
    /// file somewhere else. The app runs the same read without consuming before it commits to the
    /// task route, so whatever this rejects falls back to the elevation prompt.
    /// </summary>
    public static UpdateTaskHandoff? TryRead(string path, DateTime nowUtc,
        Action<string>? rejectionDiagnostic = null, bool consume = false)
    {
        UpdateTaskHandoff? Reject(string reason)
        {
            rejectionDiagnostic?.Invoke(reason);
            return null;
        }

        try
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) return Reject("handoff file does not exist");

            var folder = Path.GetDirectoryName(full)!;
            var parent = Path.GetDirectoryName(folder);
            if (UpdateSecurePaths.IsReparsePoint(folder) ||
                parent != null && UpdateSecurePaths.IsReparsePoint(parent))
                return Reject("handoff folder is a link");

            using var handle = OpenWithoutFollowingLinks(full, consume);
            if ((File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return Reject("handoff file is a link or a directory");
            if (!FinalPath(handle).Equals(LongPath(full), StringComparison.OrdinalIgnoreCase))
                return Reject("handoff path resolves to a different location");

            var length = RandomAccess.GetLength(handle);
            if (length is <= 0 or > MaximumBytes) return Reject("handoff size was invalid");
            var content = new byte[length];
            var read = 0;
            while (read < content.Length)
            {
                var count = RandomAccess.Read(handle, content.AsSpan(read), read);
                if (count == 0) break;
                read += count;
            }

            var handoff = JsonSerializer.Deserialize<UpdateTaskHandoff>(content.AsSpan(0, read), JsonOpts);
            if (handoff is null) return Reject("handoff JSON was empty");

            if (handoff.Pid <= 0) return Reject("handoff PID was invalid");
            if (string.IsNullOrWhiteSpace(handoff.PackageDir))
                return Reject("handoff package directory was empty");

            // Future-dated stamps mean clock skew or tampering; don't trust either.
            if (handoff.CreatedUtc > nowUtc) return Reject("handoff timestamp was in the future");
            if (nowUtc - handoff.CreatedUtc > MaxAge) return Reject("handoff had expired");

            if (!IsPlausiblePackageDir(handoff.PackageDir))
                return Reject("package directory failed staging validation");

            // ApplyUpdate terminates its process, so the request must be gone before dispatch or
            // it stays replayable.
            if (consume && !MarkForDeletion(handle)) return Reject("handoff could not be consumed");

            return handoff;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Update hand-off could not be read — ignoring");
            return Reject($"handoff read failed: {ex.GetType().Name}");
        }
    }

    internal static bool IsPackageDirName(string name) =>
        name.Length == PackageDirPrefix.Length + 32 &&
        name.StartsWith(PackageDirPrefix, StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(name[PackageDirPrefix.Length..], "N", out _);

    /// <summary>
    /// Path-only half of <see cref="IsPlausiblePackageDir"/>: a drive-letter path (no UNC, device
    /// or stream syntax) whose final segment is exactly the name LaunchUpdater generates, beneath
    /// a directory called Temp. Session-numbered temp folders (Temp\2\...) qualify.
    /// </summary>
    internal static bool HasPackageDirShape(string fullPath)
    {
        if (fullPath.Length < 4 || !char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':' || fullPath[2] != '\\')
            return false;
        if (fullPath.IndexOf(':', 2) >= 0) return false;

        var segments = fullPath[3..].Split('\\');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or "..")) return false;
        return IsPackageDirName(segments[^1]) &&
               segments[..^1].Any(segment => segment.Equals("Temp", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The package must be a staging directory of the shape LaunchUpdater creates, on a local
    /// fixed drive, holding the files the elevated verifier reads.
    ///
    /// The elevated task runs as SYSTEM, whose <c>Path.GetTempPath()</c> is C:\Windows\Temp — NOT
    /// the interactive user's temp — so this cannot reuse the caller-side prefix check in
    /// ApplyUpdate. It matches on the path shape instead, and refuses a link anywhere between the
    /// package directory and its Temp ancestor. Links above that are not the user's to create and
    /// are left alone, so a profile relocated by an administrator keeps working.
    /// </summary>
    internal static bool IsPlausiblePackageDir(string packageDir)
    {
        try
        {
            if (!Path.IsPathFullyQualified(packageDir)) return false;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packageDir));
            if (!HasPackageDirShape(full)) return false;
            if (new DriveInfo(full[..3]).DriveType != DriveType.Fixed) return false;
            if (!Directory.Exists(full)) return false;

            for (var cursor = full; ; cursor = Path.GetDirectoryName(cursor)!)
            {
                if (UpdateSecurePaths.IsReparsePoint(cursor)) return false;
                if (cursor.Length != full.Length &&
                    Path.GetFileName(cursor).Equals("Temp", StringComparison.OrdinalIgnoreCase)) break;
            }

            return File.Exists(Path.Combine(full, "update.zip"))
                && File.Exists(Path.Combine(full, "checksums.sha256"))
                && File.Exists(Path.Combine(full, "checksums.sha256.sig"))
                && File.Exists(Path.Combine(full, "asset-name.txt"));
        }
        catch
        {
            return false;
        }
    }

    private static SafeFileHandle OpenWithoutFollowingLinks(string path, bool forDelete)
    {
        const uint genericRead = 0x80000000, delete = 0x00010000;
        const uint openExisting = 3, openReparsePoint = 0x00200000;
        var handle = CreateFileW(path, genericRead | (forDelete ? delete : 0), (uint)FileShare.Read,
            IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"Could not open the update hand-off (Win32 error {error})");
        }
        return handle;
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length) throw new IOException("Could not resolve the update hand-off path");
        var resolved = new string(buffer, 0, (int)length);
        return resolved.StartsWith(@"\\?\", StringComparison.Ordinal) ? resolved[4..] : resolved;
    }

    /// <summary>Expands 8.3 names (a temp path such as C:\Users\LONGNA~1) without resolving links.</summary>
    private static string LongPath(string path)
    {
        var buffer = new char[1024];
        var length = GetLongPathNameW(path, buffer, (uint)buffer.Length);
        return length == 0 || length >= buffer.Length ? path : new string(buffer, 0, (int)length);
    }

    private static bool MarkForDeletion(SafeFileHandle handle)
    {
        const int fileDispositionInfo = 4;
        byte deleteFile = 1;
        return SetFileInformationByHandle(handle, fileDispositionInfo, ref deleteFile, 1);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, [Out] char[] longPath, uint length);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
        ref byte information, uint size);
}
