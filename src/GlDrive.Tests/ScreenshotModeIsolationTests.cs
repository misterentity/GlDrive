using System;
using System.IO;
using GlDrive.Config;
using Xunit;

namespace GlDrive.Tests;

public sealed class ScreenshotModeIsolationTests
{
    private static string ReadSource(string relativePath)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 12 && dir != null; i++)
        {
            var candidate = Path.Combine(dir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException($"Could not locate {relativePath}");
    }

    [Fact]
    public void Screenshot_mode_exits_before_touching_production_lifecycle_state()
    {
        var source = ReadSource("src/GlDrive/App.xaml.cs");
        var screenshot = source.IndexOf("e.Args.Contains(\"--screenshots\"", StringComparison.Ordinal);
        var disableCredentials = source.IndexOf("CredentialStore.AccessDisabled = true", screenshot, StringComparison.Ordinal);
        var loadConfig = source.IndexOf("ConfigManager.Load()", screenshot, StringComparison.Ordinal);
        var restartRegistration = source.IndexOf("RegisterApplicationRestart(Program.CrashRestartArguments(", StringComparison.Ordinal);
        var crashMarker = source.IndexOf("var crashMarker =", StringComparison.Ordinal);
        var updateCleanup = source.IndexOf("UpdateChecker.CleanupOldUpdateFiles()", StringComparison.Ordinal);

        Assert.True(screenshot >= 0);
        Assert.True(disableCredentials > screenshot && disableCredentials < loadConfig);
        Assert.True(restartRegistration >= 0 && screenshot < restartRegistration);
        Assert.True(screenshot < crashMarker);
        Assert.True(screenshot < updateCleanup);
        Assert.Contains("return;", LifecycleSourceGuard.BlockAfter(source,
            "if (e.Args.Contains(\"--screenshots\", StringComparer.OrdinalIgnoreCase))"), StringComparison.Ordinal);
        Assert.Contains("if (_ownsCrashMarker)", source);
        Assert.Contains("_ownsCrashMarker = true", source);
    }

    [Fact]
    public void Screenshot_mode_blocks_every_credential_manager_operation()
    {
        var source = ReadSource("src/GlDrive/Config/CredentialStore.cs");

        Assert.Equal(14, source.Split("if (AccessDisabled)", StringSplitOptions.None).Length - 1);

        CredentialStore.AccessDisabled = true;
        try
        {
            Assert.Null(CredentialStore.GetProxyPassword("unused.invalid", 1, "unused"));
            Assert.Null(CredentialStore.GetPassword("unused.invalid", 1, "unused"));
            Assert.Null(CredentialStore.GetIrcPassword("unused.invalid", 1, "unused"));
            Assert.Null(CredentialStore.GetSshPassword("unused.invalid", 1, "unused"));
            Assert.Null(CredentialStore.GetApiKey("unused-screenshot-test"));
            CredentialStore.DeleteProxyPassword("unused.invalid", 1, "unused");
        }
        finally
        {
            CredentialStore.AccessDisabled = false;
        }
    }

    [Fact]
    public void Screenshot_settings_use_only_demo_state()
    {
        var source = ReadSource("src/GlDrive/UI/ScreenshotCapture.cs");

        Assert.Contains("config.Downloads.LocalPath = @\"C:\\Downloads\\GlDrive\"", source);
        Assert.Contains("new SettingsWindow(config, serverManager, readLocalState: false)", source);
        Assert.Contains("new CleanupWindow(readLocalState: false)", source);
        Assert.Contains("new NotificationStore(persistToDisk: false)", source);
    }

    /// <summary>
    /// Updater modes must be dispatched by the custom entry point before WPF is constructed.
    /// SYSTEM scheduled tasks run without an interactive desktop, so putting this in OnStartup
    /// makes the hand-off depend on WPF startup succeeding in session 0.
    /// </summary>
    [Fact]
    public void Updater_modes_run_before_WPF_initialization()
    {
        var program = ReadSource("src/GlDrive/Program.cs");
        var taskDispatch = program.IndexOf("UpdateInstaller.ApplyUpdateFromTask()", StringComparison.Ordinal);
        var cleanupDispatch = program.IndexOf("UpdateInstaller.CleanupOldUpdateFilesFromTask()", StringComparison.Ordinal);
        var interactiveDispatch = program.IndexOf("UpdateInstaller.ApplyUpdate(updatePid", StringComparison.Ordinal);
        var wpfConstruction = program.IndexOf("var app = new App()", StringComparison.Ordinal);

        Assert.True(taskDispatch >= 0 && taskDispatch < wpfConstruction);
        Assert.True(cleanupDispatch >= 0 && cleanupDispatch < wpfConstruction);
        Assert.True(interactiveDispatch >= 0 && interactiveDispatch < wpfConstruction);
        // Screenshot mode must still bypass BOTH the single-instance guard and the watchdog.
        var screenshots = program.IndexOf("Array.IndexOf(args, \"--screenshots\") >= 0", StringComparison.Ordinal);
        var guardedBlock = program.IndexOf("if (!isScreenshots)", StringComparison.Ordinal);
        var spawn = program.IndexOf("SpawnWatchdog(args.Contains(\"--recovery\"));", StringComparison.Ordinal);
        Assert.True(screenshots >= 0 && guardedBlock > screenshots && spawn > guardedBlock);
        var endGuardedBlock = program.IndexOf("App.PreAcquiredGuard = guard", guardedBlock, StringComparison.Ordinal);
        Assert.True(spawn < endGuardedBlock && endGuardedBlock < wpfConstruction,
            "The recovery-aware watchdog launch must remain within the non-screenshot branch");
        Assert.Contains("SpawnWatchdog(args.Contains(\"--recovery\"));",
            LifecycleSourceGuard.BlockAfter(program, "if (!isScreenshots)"), StringComparison.Ordinal);

        var app = ReadSource("src/GlDrive/App.xaml.cs");
        Assert.DoesNotContain("ApplyUpdateFromTask", app);
        Assert.DoesNotContain("--apply-update", app);
    }

    [Fact]
    public void System_task_consumes_handoff_before_nonreturning_update_dispatch()
    {
        var source = ReadSource("src/GlDrive/Services/UpdateInstaller.cs");
        var entry = source.IndexOf("public static int ApplyUpdateFromTask()", StringComparison.Ordinal);
        var clear = source.IndexOf("consume: true)", entry, StringComparison.Ordinal);
        var dispatch = source.IndexOf("ApplyUpdate(handoff.Pid", entry, StringComparison.Ordinal);

        Assert.True(entry >= 0);
        Assert.True(clear > entry && clear < dispatch);
        Assert.Contains("if (File.Exists(path))", source[clear..dispatch]);
        // SYSTEM must never delete the hand-off by NAME: the folder is user-writable, so the
        // name can be redirected. It is deleted through the handle that was validated.
        Assert.DoesNotContain("UpdateTaskHandoff.Clear(", source[entry..dispatch]);
    }

    [Fact]
    public void Interactive_watchdog_owns_post_SYSTEM_update_relaunch()
    {
        var program = ReadSource("src/GlDrive/Program.cs");
        Assert.Contains("UpdateWatchdogWait.CompletionPath(", program);
        Assert.Contains("UpdateWatchdogWait.CompletionSignalled(completionPath, targetStartedUtc)", program);
        Assert.Contains("Update completed; relaunched GlDrive", program);

        var checker = ReadSource("src/GlDrive/Services/UpdateInstaller.cs");
        var signal = checker.IndexOf("SignalUpdateCompletion(pid)", StringComparison.Ordinal);
        var kill = checker.IndexOf("TerminateUpdaterProcess(exitCode)", signal, StringComparison.Ordinal);
        Assert.True(signal >= 0 && signal < kill);

        var tray = ReadSource("src/GlDrive/UI/TrayViewModel.cs");
        Assert.DoesNotContain("File.WriteAllText(Path.Combine(appData, \".updating\")", tray);
    }
}

internal static class LifecycleSourceGuard
{
    internal static string BlockAfter(string source, string header)
    {
        var start = source.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0, "Missing lifecycle branch: " + header);
        start = source.IndexOf('{', start);
        Assert.True(start >= 0, "Missing lifecycle branch body: " + header);
        var depth = 0;
        for (var index = start; index < source.Length; index++)
        {
            if (source[index] == '{') depth++;
            if (source[index] == '}' && --depth == 0) return source[(start + 1)..index];
        }
        throw new InvalidOperationException("Unclosed lifecycle branch: " + header);
    }
}
