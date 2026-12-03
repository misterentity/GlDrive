using System.Diagnostics;
using System.IO;
using GlDrive.Services;
using Xunit;

namespace GlDrive.Tests;

internal static class UpdateTestLinks
{
    /// <summary>Junctions need no privilege, unlike symbolic links.</summary>
    internal static void CreateJunction(string link, string target)
    {
        using var create = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        Assert.True(create.WaitForExit(10000));
        Assert.Equal(0, create.ExitCode);
    }

    internal static string RepositoryFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src", "GlDrive", "GlDrive.csproj")))
                return File.ReadAllText(Path.Combine([directory.FullName, .. parts]));
        throw new InvalidOperationException("Could not locate repository root");
    }
}

/// <summary>
/// The update tasks run as SYSTEM and any authenticated user can start them. These pin the
/// decisions that keep a user-writable path from becoming a SYSTEM write, delete or execution.
/// </summary>
public sealed class UpdateHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"gldrive-harden-{Guid.NewGuid():N}");
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    public UpdateHardeningTests() => Directory.CreateDirectory(_root);

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    // ---- where the verified archive is unpacked ---------------------------------

    [Fact]
    public void A_protected_install_stages_inside_its_own_recovery_directory()
    {
        var id = Guid.NewGuid();
        var staging = UpdateSecurePaths.StagingDirectory(@"C:\Program Files\GlDrive",
            @"C:\Users\user0\AppData\Local\Temp\gldrive-update-0123456789abcdef0123456789abcdef", true, id);

        Assert.Equal($@"C:\Program Files\GlDrive\.update-recovery\staging-{id:N}", staging);
    }

    [Fact]
    public void An_unprotected_install_keeps_staging_in_the_package_directory()
    {
        var staging = UpdateSecurePaths.StagingDirectory(@"D:\portable\GlDrive", @"D:\Temp\gldrive-update-x", false, Guid.NewGuid());
        Assert.Equal(@"D:\Temp\gldrive-update-x\staged", staging);
    }

    [Fact]
    public void Staging_names_are_never_reused()
    {
        var first = UpdateSecurePaths.CreateStagingDirectory(_root, Path.Combine(_root, "pkg"), false);
        Assert.Equal(Path.Combine(_root, "pkg", "staged"), first);
        Assert.NotEqual(
            UpdateSecurePaths.StagingDirectory(_root, "p", true, Guid.NewGuid()),
            UpdateSecurePaths.StagingDirectory(_root, "p", true, Guid.NewGuid()));
    }

    [Fact]
    public void A_link_inside_staging_is_refused_before_anything_is_copied()
    {
        var staging = Directory.CreateDirectory(Path.Combine(_root, "staging")).FullName;
        Directory.CreateDirectory(Path.Combine(staging, "runtimes", "win"));
        File.WriteAllText(Path.Combine(staging, "GlDrive.exe"), "exe");
        UpdateSecurePaths.RequireNoLinks(staging);

        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "planted.dll"), "not from the signed archive");
        var link = Path.Combine(staging, "runtimes", "win", "native");
        UpdateTestLinks.CreateJunction(link, outside);
        try { Assert.Throws<IOException>(() => UpdateSecurePaths.RequireNoLinks(staging)); }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void A_staging_directory_that_is_itself_a_link_is_refused()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        var link = Path.Combine(_root, "staging-link");
        UpdateTestLinks.CreateJunction(link, outside);
        try { Assert.Throws<IOException>(() => UpdateSecurePaths.RequireNoLinks(link)); }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Abandoned_staging_and_uncollected_signals_are_pruned_but_live_ones_are_kept()
    {
        var recovery = Directory.CreateDirectory(UpdateSecurePaths.PrivilegedDirectory(_root)).FullName;
        var stale = Directory.CreateDirectory(Path.Combine(recovery, "staging-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(stale, "GlDrive.dll"), "x");
        Directory.SetCreationTimeUtc(stale, Now - UpdateSecurePaths.StaleAfter - TimeSpan.FromMinutes(1));
        var live = Directory.CreateDirectory(Path.Combine(recovery, "staging-" + Guid.NewGuid().ToString("N"))).FullName;
        Directory.SetCreationTimeUtc(live, Now.AddMinutes(-5));
        var rollback = Directory.CreateDirectory(Path.Combine(recovery, "rollback-" + Guid.NewGuid().ToString("N"))).FullName;
        Directory.SetCreationTimeUtc(rollback, Now.AddDays(-30));
        var receipt = Path.Combine(recovery, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(receipt, "{}");
        File.SetLastWriteTimeUtc(receipt, Now.AddDays(-30));
        var oldSignal = UpdateWatchdogWait.CompletionPath(_root, 111);
        File.WriteAllText(oldSignal, "x");
        File.SetLastWriteTimeUtc(oldSignal, Now.AddDays(-1));
        var newSignal = UpdateWatchdogWait.CompletionPath(_root, 222);
        File.WriteAllText(newSignal, "x");
        File.SetLastWriteTimeUtc(newSignal, Now.AddMinutes(-1));

        UpdateSecurePaths.PruneStale(recovery, Now);

        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(rollback), "rollback stages belong to UpdateProbation");
        Assert.True(File.Exists(receipt), "recovery receipts belong to UpdateProbation");
        Assert.False(File.Exists(oldSignal));
        Assert.True(File.Exists(newSignal));
    }

    [Fact]
    public void Elevated_updater_source_never_writes_to_ProgramData_or_stages_in_the_package_directory()
    {
        var installer = UpdateTestLinks.RepositoryFile("src", "GlDrive", "Services", "UpdateInstaller.cs");
        Assert.DoesNotContain("CommonApplicationData", installer);
        Assert.DoesNotContain("Path.Combine(fullExtract, \"staged\")", installer);
        Assert.Contains("UpdateSecurePaths.CreateStagingDirectory(fullInstall, fullExtract, installProtected)", installer);
        Assert.Contains("if (protectedStaging != null) UpdateSecurePaths.TryDeleteStaging(protectedStaging);", installer);

        // LOAD-BEARING ORDER (see the comment above the staging code): everything is
        // decompressed before the first installed file is renamed.
        var apply = installer[installer.IndexOf("public static void ApplyUpdate(int pid", StringComparison.Ordinal)..];
        var extract = apply.IndexOf("ExtractVerifiedArchiveToDirectory(verifiedZip!, stagedDir)", StringComparison.Ordinal);
        var links = apply.IndexOf("UpdateSecurePaths.RequireNoLinks(stagedDir)", StringComparison.Ordinal);
        var rename = apply.IndexOf("BackUpInstalledFiles(installDir, backups)", StringComparison.Ordinal);
        Assert.True(extract >= 0 && links > extract && rename > links);

        var program = UpdateTestLinks.RepositoryFile("src", "GlDrive", "Program.cs");
        Assert.DoesNotContain("CommonApplicationData", program);
    }

    // ---- logs and completion signals ---------------------------------------------

    [Fact]
    public void A_protected_install_logs_beside_its_recovery_receipts()
    {
        Assert.Equal(@"C:\Program Files\GlDrive\.update-recovery\update-install.log",
            UpdateSecurePaths.LogPath(@"C:\Program Files\GlDrive", true, UpdateSecurePaths.InstallLog, @"C:\Windows\Temp"));
        Assert.Equal(@"C:\Program Files\GlDrive\.update-recovery\update-task.log",
            UpdateSecurePaths.LogPath(@"C:\Program Files\GlDrive", true, UpdateSecurePaths.TaskLog, @"C:\Windows\Temp"));
    }

    [Fact]
    public void An_unprotected_copy_logs_to_the_elevated_accounts_temp_directory()
    {
        Assert.Equal(@"C:\Users\user0\AppData\Local\Temp\gldrive-update-install.log",
            UpdateSecurePaths.LogPath(@"D:\portable\GlDrive", false, UpdateSecurePaths.InstallLog,
                @"C:\Users\user0\AppData\Local\Temp"));
    }

    [Fact]
    public void Completion_signal_lives_in_the_installations_recovery_directory()
    {
        Assert.Equal(@"C:\Program Files\GlDrive\.update-recovery\update-complete-4242.signal",
            UpdateWatchdogWait.CompletionPath(@"C:\Program Files\GlDrive", 4242));
        Assert.True(UpdateProbation.IsMetadataPath(@"C:\Program Files\GlDrive",
            UpdateWatchdogWait.CompletionPath(@"C:\Program Files\GlDrive", 4242)));
    }

    [Fact]
    public void A_signal_older_than_the_replaced_process_belongs_to_an_earlier_update()
    {
        // The watchdog cannot delete from the protected directory, so a reused process ID can
        // find a signal already waiting for it.
        Directory.CreateDirectory(UpdateSecurePaths.PrivilegedDirectory(_root));
        var signal = UpdateWatchdogWait.CompletionPath(_root, 4242);
        File.WriteAllText(signal, "x");
        File.SetLastWriteTimeUtc(signal, Now);

        Assert.False(UpdateWatchdogWait.CompletionSignalled(signal, Now.AddMinutes(1)));
        Assert.True(UpdateWatchdogWait.CompletionSignalled(signal, Now.AddMinutes(-1)));
        Assert.True(UpdateWatchdogWait.CompletionSignalled(signal, null),
            "an unknown start time must not turn every completed update into a three-minute wait");
        Assert.False(UpdateWatchdogWait.CompletionSignalled(UpdateWatchdogWait.CompletionPath(_root, 1), null));
    }

    // ---- the process ID in the hand-off -------------------------------------------

    [Theory]
    [InlineData(@"C:\Program Files\GlDrive\GlDrive.exe", true)]
    [InlineData(@"c:\program files\gldrive\GLDRIVE.EXE", true)]
    [InlineData(@"C:\Program Files\GlDrive\..\GlDrive\GlDrive.exe", true)]
    [InlineData(@"C:\Windows\System32\lsass.exe", false)]
    [InlineData(@"C:\Users\user0\Downloads\GlDrive.exe", false)]
    [InlineData(@"C:\Program Files\GlDrive\GlDrive.Mcp.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_the_installed_application_may_be_waited_on_and_terminated(string? module, bool expected) =>
        Assert.Equal(expected, UpdateInstaller.IsInstalledApplication(module, @"C:\Program Files\GlDrive\GlDrive.exe"));

    [Fact]
    public void The_test_host_is_not_mistaken_for_the_installed_application()
    {
        using var self = Process.GetCurrentProcess();
        Assert.False(UpdateInstaller.IsInstalledApplication(self.MainModule?.FileName,
            @"C:\Program Files\GlDrive\GlDrive.exe"));
        Assert.True(UpdateInstaller.IsInstalledApplication(self.MainModule?.FileName, self.MainModule!.FileName));
    }

    [Fact]
    public void An_unidentified_process_is_never_terminated()
    {
        var installer = UpdateTestLinks.RepositoryFile("src", "GlDrive", "Services", "UpdateInstaller.cs");
        var apply = installer[installer.IndexOf("public static void ApplyUpdate(int pid", StringComparison.Ordinal)..];
        apply = apply[..apply.IndexOf("internal static string UpdateCompletionPath", StringComparison.Ordinal)];
        var guard = apply.IndexOf("if (IsInstalledApplication(module, Path.Combine(fullInstall, \"GlDrive.exe\")))", StringComparison.Ordinal);
        var kill = apply.IndexOf("proc.Kill()", StringComparison.Ordinal);
        var unidentified = apply.IndexOf("else if (!moduleReadable)", StringComparison.Ordinal);
        Assert.True(guard >= 0 && kill > guard && unidentified > kill);
        Assert.Equal(kill, apply.LastIndexOf("proc.Kill()", StringComparison.Ordinal));
    }

    // ---- registering the SYSTEM tasks ---------------------------------------------

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void Tasks_are_registered_only_when_directory_and_executable_are_both_protected(
        bool directory, bool executable, bool expected) =>
        Assert.Equal(expected, UpdateInstaller.ShouldRegisterUpdateTasks(directory, executable));

    [Fact]
    public void A_user_writable_directory_is_not_a_protected_install()
    {
        File.WriteAllText(Path.Combine(_root, "GlDrive.exe"), "x");
        Assert.False(UpdateInstaller.IsProtectedInstall(_root));
    }

    [Fact]
    public void Both_task_entry_points_refuse_before_touching_anything_when_unprotected()
    {
        var installer = UpdateTestLinks.RepositoryFile("src", "GlDrive", "Services", "UpdateInstaller.cs");
        foreach (var (entry, firstSideEffect) in new[]
                 {
                     ("public static int ApplyUpdateFromTask()", "UpdateTaskHandoff.TryRead("),
                     ("public static int CleanupOldUpdateFilesFromTask()", "CleanupWithRetry(")
                 })
        {
            var body = installer[installer.IndexOf(entry, StringComparison.Ordinal)..];
            var refusal = body.IndexOf("if (!IsProtectedInstall(installDir))", StringComparison.Ordinal);
            var log = body.IndexOf("UpdateSecurePaths.AppendLog(", StringComparison.Ordinal);
            var effect = body.IndexOf(firstSideEffect, StringComparison.Ordinal);
            Assert.True(refusal >= 0 && refusal < log && refusal < effect, entry);
        }
    }

    [Fact]
    public void Registration_script_and_installer_leave_only_the_handoff_folder_user_writable()
    {
        var script = UpdateTestLinks.RepositoryFile("src", "GlDrive", "register-update-task.ps1");
        Assert.Contains("Join-Path $root 'handoff'", script);
        Assert.Contains("'*S-1-5-32-545:(OI)(CI)RX'", script);
        Assert.Contains("icacls.exe $handoff /grant:r '*S-1-5-32-545:(OI)(CI)M'", script);
        Assert.True(script.IndexOf("icacls.exe $root /inheritance:r", StringComparison.Ordinal) <
                    script.IndexOf("icacls.exe $handoff", StringComparison.Ordinal),
            "the parent must be locked before the handoff folder is recreated beneath it");
        Assert.Contains("Unregister-ScheduledTask", script);

        var installer = UpdateTestLinks.RepositoryFile("installer", "GlDrive.iss");
        Assert.Contains("Name: \"{commonappdata}\\GlDrive\\handoff\"; Permissions: users-modify", installer);
        Assert.DoesNotContain("Name: \"{commonappdata}\\GlDrive\"; Permissions:", installer);
    }

    // ---- the app's own package directories ----------------------------------------

    [Fact]
    public void The_app_sweeps_only_its_own_expired_package_directories()
    {
        string Package(string name, TimeSpan age)
        {
            var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
            File.WriteAllText(Path.Combine(dir, "update.zip"), "zip");
            Directory.SetCreationTimeUtc(dir, Now - age);
            return dir;
        }
        var expired = Package(UpdateTaskHandoff.NewPackageDirName(), UpdateTaskHandoff.MaxAge + TimeSpan.FromMinutes(1));
        var inFlight = Package(UpdateTaskHandoff.NewPackageDirName(), TimeSpan.FromMinutes(2));
        var unrelated = Package("gldrive-update-process-" + Guid.NewGuid().ToString("N"), TimeSpan.FromDays(9));
        var other = Package("something-else", TimeSpan.FromDays(9));

        Assert.Equal(1, UpdateChecker.SweepStalePackages(_root, Now));

        Assert.False(Directory.Exists(expired));
        Assert.True(Directory.Exists(inFlight));
        Assert.True(Directory.Exists(unrelated));
        Assert.True(Directory.Exists(other));
        Assert.Equal(0, UpdateChecker.SweepStalePackages(Path.Combine(_root, "missing"), Now));
    }
}
