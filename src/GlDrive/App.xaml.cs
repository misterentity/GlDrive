using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using GlDrive.Config;
using GlDrive.Downloads;
using GlDrive.Downloads.ArchiveExtraction;
using GlDrive.Logging;
using GlDrive.Services;
using GlDrive.Services.Automation;
using GlDrive.Services.Recovery;
using GlDrive.Tls;
using GlDrive.UI;
using Serilog;

namespace GlDrive;

public partial class App
{
    private SingleInstanceGuard? _guard;

    /// <summary>Set by Program.Main after it has acquired the single-instance mutex.</summary>
    internal static SingleInstanceGuard? PreAcquiredGuard { get; set; }
    private ServerManager? _serverManager;
    private TrayViewModel? _trayViewModel;
    private H.NotifyIcon.TaskbarIcon? _taskbarIcon;
    private GlDrive.Services.HeartbeatMonitor? _heartbeat;
    private GlDrive.Services.ControlApi? _controlApi;
    private AutomationRegistry? _automation;
    public static AutomationApprovalBroker? AutomationApprovals { get; private set; }
    public static AutomationCallLedger? AutomationLedger { get; private set; }
    internal Services.Remote.RemoteHost? Remote { get; private set; }
    private DateTimeOffset _lastApprovalNotice;
    private AppConfig? _runtimeConfig;
    private bool _ownsCrashMarker;
    private Task _runtimeSettingsRefresh = Task.CompletedTask;
    private System.Windows.Threading.DispatcherTimer? _configLeaseTimer;
    public static ConfigChangeService? ConfigChanges { get; private set; }
    public static ProblemsService? Problems { get; private set; }
    public static GlDrive.Services.Statistics.StatisticsService? Statistics { get; private set; }
    public static GlDrive.Services.Operations.OpsJournal? Operations { get; private set; }
    public static GlDrive.Services.Operations.ReleaseDossierService? Dossiers { get; private set; }
    private GlDrive.Services.Operations.OpsJournalRuntime? _opsRuntime;

    internal static void RecordOperation(string kind, string serverId = "", string subject = "", string detail = "", string actor = "application", string correlation = "")
    {
        try { Operations?.TryRecord(new(DateTimeOffset.UtcNow, kind, "Information", serverId, subject, detail, actor, correlation)); }
        catch { /* Observational bookkeeping never changes operational decisions. */ }
    }

    private void QueueRuntimeSettingsRefresh()
    {
        // SyncAfterConfigChange serializes overlapping edits. Retain and observe the task;
        // the synchronous settings transaction never blocks the UI or an active FTP read.
        _runtimeSettingsRefresh = RefreshAsync();
        async Task RefreshAsync()
        {
            try
            {
                if (_runtimeConfig != null)
                {
                    SerilogSetup.SetLevel(_runtimeConfig.Logging.Level);
                    if (_runtimeConfig.Agent.Enabled) AgentRunner?.Start();
                    else AgentRunner?.Stop();
                }
                if (_serverManager != null)
                    await (await Dispatcher.InvokeAsync(() => _serverManager.SyncAfterConfigChange()));
            }
            catch (Exception ex) { Log.Warning(ex, "Settings saved; runtime service refresh failed"); }
        }
    }

    private void OnAutomationSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock) AutomationApprovals?.SetSessionLocked(true);
        else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock) AutomationApprovals?.SetSessionLocked(false);
    }

    private void OnAutomationApprovalRequested(AutomationApprovalRequest request)
    {
        if (Dispatcher.HasShutdownStarted) return;
        if (request.MobileReview && Remote?.State.Devices.Any(device => !device.Limited) == true)
            _trayViewModel?.Alerts.PublishApprovalRequired();
        // Avoid carrying request attribution into a window's later callbacks.
        using (ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow())
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_runtimeConfig == null || AutomationApprovals == null || !AutomationApprovals.Snapshot().Any(r => r.Id == request.Id)) return;
                var existing = Windows.OfType<AutomationSecurityWindow>().FirstOrDefault();
                if (existing != null) existing.ShowApprovals();
                else new AutomationSecurityWindow(_runtimeConfig, AutomationApprovals, showApprovals: true).Show();
                if (DateTimeOffset.UtcNow - _lastApprovalNotice < TimeSpan.FromMinutes(5)) return;
                _lastApprovalNotice = DateTimeOffset.UtcNow;
                _trayViewModel?.Alerts.Publish(new(GlDrive.Services.Alerts.AlertKind.General,
                    GlDrive.Services.Alerts.AlertSeverity.Warning, "Automation approval requested",
                    "Review the pending call from the tray. Unanswered requests expire to deny.",
                    Incident: "automation-approval", LocalOnly: true));
            });
    }

    public static GlDrive.AiAgent.TelemetryRecorder? TelemetryRecorder { get; private set; }
    public static GlDrive.AiAgent.HealthRollup? HealthRollup { get; private set; }
    public static GlDrive.AiAgent.SectionActivityRollup? SectionActivityRollup { get; private set; }
    public static GlDrive.AiAgent.TelemetryRetention? TelemetryRetention { get; private set; }
    public static GlDrive.AiAgent.NukePoller? NukePoller { get; private set; }
    public static GlDrive.AiAgent.FreezeStore? FreezeStore { get; private set; }
    public static GlDrive.AiAgent.AuditTrail? AuditTrail { get; private set; }
    public static GlDrive.AiAgent.SnapshotStore? SnapshotStore { get; private set; }
    public static GlDrive.AiAgent.AgentMemo? AgentMemo { get; private set; }
    public static GlDrive.AiAgent.ChangeApplier? ChangeApplier { get; private set; }
    public static GlDrive.AiAgent.LogDigester? LogDigester { get; private set; }
    public static GlDrive.AiAgent.AgentRunner? AgentRunner { get; private set; }

    internal async Task CommitAgentChangesAsync(string baseline, AppConfig candidate,
        List<GlDrive.AiAgent.AuditRow> rows)
    {
        var saved = false;
        await Dispatcher.InvokeAsync(() =>
        {
            (ChangeApplier ?? throw new InvalidOperationException("Agent validator service unavailable"))
                .GuardCommit(ConfigManager.ConfigPath, rows, candidate, () =>
                    saved = GlDrive.AiAgent.AgentConfigCommit.CommitAndPublish(
                        ConfigManager.ConfigPath, baseline, candidate, rows,
                        Path.Combine(ConfigManager.AppDataPath, "ai-data"), ConfigManager.Save,
                        AuditTrail ?? throw new InvalidOperationException("Audit trail is unavailable"),
                        _runtimeConfig ?? throw new InvalidOperationException("Runtime settings are unavailable")));
        });
        if (saved && _serverManager != null)
        {
            // Refresh listeners/pools that cache compiled rules or sizing. The
            // configuration itself is already published even if reconnection fails.
            try { await (await Dispatcher.InvokeAsync(() => _serverManager.SyncAfterConfigChange())); }
            catch (Exception ex) { Log.Warning(ex, "AI settings saved; runtime service refresh failed"); }
        }
    }

    internal void RefreshControlApi(AppConfig config)
    {
        Dispatcher.VerifyAccess();
        if (_automation == null) return;
        _controlApi?.Dispose();
        _controlApi = null;
        if (!config.ControlApi.Enabled) return;
        if (ControlApi.EnsureToken(config)) ConfigManager.Save(config, "system:control-api-token");
        _controlApi = new ControlApi(config, _automation);
        _controlApi.Start();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Screenshot mode is an isolated renderer, not a production app instance.
        // It must run before restart registration, the shared .running crash marker,
        // update cleanup, and log pruning. Otherwise a clean screenshot exit deletes
        // the marker owned by an already-running production instance and silently
        // disables that instance's watchdog recovery.
        //
        // ReadOnly is equally important: the renderer seeds demo data into the loaded
        // config and constructs VMs with background persistence paths.
        if (e.Args.Contains("--screenshots", StringComparer.OrdinalIgnoreCase))
        {
            CredentialStore.AccessDisabled = true;
            ConfigManager.ReadOnly = true;
            var screenshotTheme = e.Args.FirstOrDefault(a => a.StartsWith("--screenshot-theme=", StringComparison.OrdinalIgnoreCase))?.Split('=', 2)[1];
            var screenshotOutput = e.Args.FirstOrDefault(a => a.StartsWith("--screenshot-output=", StringComparison.OrdinalIgnoreCase))?.Split('=', 2)[1];
            try
            {
                ScreenshotCapture.CaptureAll(ConfigManager.Load(), screenshotTheme, screenshotOutput);
                Shutdown();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Screenshot capture failed: {ex.GetType().Name}: {ex.Message}");
                Shutdown(1);
            }
            return;
        }

        // Single instance check. Program.Main normally holds the mutex already (it must be
        // held before the watchdog is spawned); acquire here only when launched some other
        // way. Everything below this point — restart registration, the .running crash
        // marker, .updating cleanup — is production state that belongs to the ONE primary
        // instance, so nothing may run before the guard is held.
        _guard = PreAcquiredGuard;
        if (_guard == null)
        {
            _guard = new SingleInstanceGuard();
            if (!_guard.TryAcquire())
            {
                MessageBox.Show("GlDrive is already running.", "GlDrive",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
        }

        // Register with Windows Application Restart Manager — if the process crashes
        // (including native GnuTLS crashes), Windows will automatically restart it.
        // This is the only reliable way to survive native crashes that bypass all
        // managed exception handlers.
        // WER shares the watchdog's crashed-session identity, so competing restart paths
        // count once. Intended patch/reboot exits start a fresh chain from their marker. Safe mode
        // uses only its budgeted watchdog, preventing WER from bypassing retry backoff.
        if (Program.RecoveryStartup?.Decision.SafeMode != true)
            RegisterApplicationRestart(Program.CrashRestartArguments(e.Args.Contains("--recovery")), 0);

        // Preserve the previous marker before claiming this session's marker. Reporting
        // must wait until Serilog is configured, otherwise startup evidence is dropped.
        var crashMarker = Path.Combine(ConfigManager.AppDataPath, ".running");
        var previousSession = Program.PreviousSession ?? PreviousSessionDiagnostics.Capture(crashMarker);
        _ownsCrashMarker = Program.OwnsCrashMarker;
        try
        {
            File.WriteAllText(crashMarker, ExitMarker.Running(DateTime.UtcNow, Program.SessionId));
            _ownsCrashMarker = true;
        }
        catch { }

        // Global exception handlers to prevent silent crashes.
        //
        // IMPORTANT: do NOT call Log.CloseAndFlush() here when args.Handled=true. The
        // process keeps running, but a disposed Serilog pipeline silently drops every
        // subsequent log entry — observed 2026-05-14 where an H.NotifyIcon glitch at
        // 09:05 killed logging while the app continued running until ~12:58 with zero
        // diagnostics. Use Log.Logger.ForContext(...) flushes if needed instead.
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Fatal(args.Exception, "Unhandled UI exception");
            WriteCrashDump(args.Exception, "dispatcher");
            args.Handled = true; // Prevent crash for non-fatal UI exceptions
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            if (ex != null)
                Log.Fatal(ex, "Unhandled domain exception (terminating={Terminating})", args.IsTerminating);
            WriteCrashDump(ex, "appdomain");
            // CloseAndFlush is safe here — IsTerminating means the runtime is about to
            // tear the process down regardless.
            if (args.IsTerminating) Log.CloseAndFlush();
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            // Background FTP exceptions we observe but don't action:
            // 1. FluentFTP's NoopDaemon races with client disposal and throws NRE from a
            //    finalizer-rethrown task.
            // 2. FluentFTP.GnuTLS surfaces GnuTlsException (e.g. -50 INVALID_REQUEST,
            //    -9 TLS_PACKET_DECODING_ERROR) from background reads after a BNC drops us.
            // Both are harmless (we SetObserved) but spam [ERR] logs. Suppress to Debug.
            var inner = args.Exception?.Flatten().InnerExceptions
                ?? (IEnumerable<Exception>)Array.Empty<Exception>();
            bool suppress = false;
            foreach (var ex in inner)
            {
                // 3. Background socket reads (NOOP keepalive, SITE STATS / NewRelease
                //    polls) get their CancellationToken fired on timeout or teardown.
                //    The resulting OperationCanceledException is never observed because
                //    we deliberately fire-and-forget those probes — it's an expected
                //    cancellation, not an error. (~75/day of ERR noise pre-fix.)
                if (ex is OperationCanceledException)
                {
                    suppress = true;
                    break;
                }
                if (ex is NullReferenceException &&
                    ((ex.StackTrace?.Contains("BaseFtpClient.NoopDaemon", StringComparison.Ordinal) ?? false)
                     // Background GnuTLS read raced a connection teardown (socket
                     // close / m_customStream null in NeutralizeGnuTls) and
                     // dereferenced freed state. The NoopDaemon that produced
                     // these is now disabled (FtpClientFactory), but keep the
                     // suppression for any other path that reads a torn-down
                     // stream — it's a harmless use-after-free we've neutralized.
                     || (ex.StackTrace?.Contains("GnuTlsInternalStream.Read", StringComparison.Ordinal) ?? false)))
                {
                    suppress = true;
                    break;
                }
                if (GlDrive.Ftp.SerializedGnuTlsStream.IsGnuTlsIoFailure(ex))
                {
                    suppress = true;
                    break;
                }
            }
            if (suppress)
                Log.Debug(args.Exception, "Unobserved background-FTP exception (suppressed)");
            else
                Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved(); // Prevent process termination
        };

        // Offline modes precede migrations, update cleanup and every engine/network
        // constructor. Reading settings here has no migration or credential side effects.
        if (Program.RecoveryStartup?.Decision.SafeMode == true || e.Args.Contains("--recovery"))
        {
            var offlineConfig = await Task.Run(() => CrashRecoveryStartup.ReadConfiguration(ConfigManager.ConfigPath));
            _runtimeConfig = offlineConfig;
            try { await Task.Run(() => SerilogSetup.Configure(offlineConfig.Logging, offlineConfig)); }
            catch { /* Unavailable diagnostics storage must not prevent the recovery window. */ }
            try { ThemeManager.ApplyTheme(offlineConfig.Downloads?.Theme ?? "Light"); }
            catch { /* Keep the application's built-in theme when saved theme settings are damaged. */ }
            Window offlineWindow = Program.RecoveryStartup?.Decision.SafeMode == true
                ? new SafeModeWindow(offlineConfig, Program.RecoveryStartup)
                : new RecoveryCenterWindow(offlineConfig, offline: true);
            MainWindow = offlineWindow;
            offlineWindow.Closed += (_, _) => Shutdown();
            offlineWindow.Show();
            return;
        }

        try { File.Delete(Path.Combine(ConfigManager.AppDataPath, ".updating")); } catch { }

        // Load config
        var config = ConfigManager.Load(out var settingsLoaded);
        _runtimeConfig = config;
        GlDrive.Downloads.Segmented.DownloadNetworkServices.Initialize(config.Downloads);

        // Init logging
        SerilogSetup.Configure(config.Logging, config);
        // Include disabled/orphan stores before outbound consumers begin; recovery
        // continues independently so disk failure cannot hold engine startup.
        Irc.FishKeyRecovery.Start(ConfigManager.AppDataPath);
        PlaintextSecretCopies.Start(ConfigManager.AppDataPath);
        // Before any IRC service exists, so no live key store can later overwrite a moved key.
        if (settingsLoaded)
        {
            try
            {
                var moved = Irc.ChannelKeys.Migrate(config, id => new Irc.FishKeyStore(id));
                if (moved > 0)
                {
                    ConfigManager.Save(config, "migration:channel-keys");
                    Log.Information("Moved {Count} IRC channel keys from settings to protected storage", moved);
                }
            }
            catch (Exception ex) { Log.Warning("Channel key migration did not complete ({ErrorType}); remaining keys stay in settings", ex.GetType().Name); }
        }
        // Cleanup runs after logging is available, without delaying engine startup.
        using (ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow())
            _ = Task.Run(() =>
            {
                try { UpdateChecker.CleanupOldUpdateFiles(); } catch { }
                try { Irc.IrcLogStore.PruneOld(); } catch { }
                try { Util.SecureFile.SweepOrphanedTempFiles(ConfigManager.AppDataPath, TimeSpan.FromHours(1)); } catch { }
            });
        var asmVersion = System.Reflection.Assembly.GetExecutingAssembly()
            .GetName().Version?.ToString() ?? "unknown";
        Log.Information("GlDrive starting... version={Version}", asmVersion);
        if (Program.WatchdogJobNote is { } jobNote)
        {
            if (jobNote.IsWarning) Log.Warning("Watchdog: {Note}", jobNote.Text);
            else Log.Information("Watchdog: {Note}", jobNote.Text);
        }

        // Verify the private-member reflection that prevents native GnuTLS crashes
        // still resolves against the loaded FluentFTP/GnuTLS assemblies. If a package
        // bump renamed internals, IsGnuTlsHealthy/NeutralizeGnuTls silently become
        // no-ops and the native crashes return — so fail LOUD here. Per decision the
        // app keeps running (degraded) rather than refusing to start.
        GlDrive.Ftp.GnuTlsReflectionGuard.VerifyOrFail(msg =>
        {
            try { MessageBox.Show(msg, "GlDrive — TLS crash protection degraded",
                MessageBoxButton.OK, MessageBoxImage.Warning); }
            catch { /* headless/early — log already has it */ }
        });

        // A heartbeat survives clean exits and OS restarts. Its age measures elapsed
        // time, not a hang or crash. Only a retained running marker supports an
        // unclean-exit notification; even that does not establish the cause.
        var heartbeatCheck = GlDrive.Services.HeartbeatMonitor.CheckStaleHeartbeat();
        var previousExitIncomplete = previousSession.Report(Log.Logger, heartbeatCheck);
        _heartbeat = new GlDrive.Services.HeartbeatMonitor();

        // Initialize AI agent telemetry recorder
        TelemetryRecorder = new GlDrive.AiAgent.TelemetryRecorder(ConfigManager.AppDataPath);
        SerilogSetup.AgentSink.Recorder = TelemetryRecorder;
        FreezeStore = new GlDrive.AiAgent.FreezeStore(
            System.IO.Path.Combine(ConfigManager.AppDataPath, "ai-data"));
        AuditTrail = new GlDrive.AiAgent.AuditTrail(
            System.IO.Path.Combine(ConfigManager.AppDataPath, "ai-data"));
        SnapshotStore = new GlDrive.AiAgent.SnapshotStore(
            System.IO.Path.Combine(ConfigManager.AppDataPath, "ai-data"),
            config.Agent.SnapshotRetentionCount);
        AgentMemo = new GlDrive.AiAgent.AgentMemo(
            System.IO.Path.Combine(ConfigManager.AppDataPath, "ai-data"));

        var validators = new List<GlDrive.AiAgent.IChangeValidator>
        {
            new GlDrive.AiAgent.SkiplistValidator(),
            new GlDrive.AiAgent.PriorityValidator(),
            new GlDrive.AiAgent.SectionMappingValidator(),
            new GlDrive.AiAgent.AnnounceRuleValidator(),
            new GlDrive.AiAgent.ExcludedCategoriesValidator(),
            new GlDrive.AiAgent.WishlistPruneValidator(),
            new GlDrive.AiAgent.PoolSizingValidator(),
            new GlDrive.AiAgent.BlacklistValidator(),
            new GlDrive.AiAgent.AffilsValidator(),
            new GlDrive.AiAgent.ErrorReportValidator(
                System.IO.Path.Combine(ConfigManager.AppDataPath, "ai-data")),
            new GlDrive.AiAgent.DownloadOnlyValidator(),
            new GlDrive.AiAgent.RequestFillerValidator()
        };
        LogDigester = new GlDrive.AiAgent.LogDigester(
            System.IO.Path.Combine(ConfigManager.AppDataPath, "ai-data"), () => new GlDrive.Downloads.WishlistStore().Items);
        ChangeApplier = new GlDrive.AiAgent.ChangeApplier(validators, FreezeStore!, AuditTrail!,
            cfg => LogDigester.BuildRaceEvidence(cfg.Agent.WindowDays),
            transferLimit: id => _serverManager?.Spread?.ObservedTransferLimit(id),
            cancellableReplayEvidence: (cfg, ct) => GlDrive.AiAgent.ImpactSimulator.Read(ConfigManager.AppDataPath, cfg, cancellationToken: ct));
        AgentRunner = new GlDrive.AiAgent.AgentRunner(
            LogDigester,
            AgentMemo,
            FreezeStore!,
            ChangeApplier,
            AuditTrail!,
            SnapshotStore!,
            ConfigManager.ConfigPath,
            cfg => ConfigManager.Save(cfg),
            () => ConfigManager.Load(),
            System.IO.Path.Combine(ConfigManager.AppDataPath, "ai-data"), CommitAgentChangesAsync);
        AgentRunner.Start();

        // Check first run
        if (!ConfigManager.ConfigExists || config.Servers.Count == 0)
        {
            Log.Information("First run detected, showing wizard");
            var wizard = new WizardWindow();
            var result = wizard.ShowDialog();
            if (result != true)
            {
                Log.Information("Wizard cancelled, shutting down");
                Shutdown();
                return;
            }
            config = ConfigManager.Load(out settingsLoaded); // Reload after wizard saves
            _runtimeConfig = config;
            GlDrive.Downloads.Segmented.DownloadNetworkServices.Initialize(config.Downloads);
        }

        var reconcilingStartupLeases = true;
        var configuration = new ConfigurationAutomation(config, settingsApplied: () =>
        {
            // Startup MountAll consumes the reconciled config. A normal runtime
            // refresh here would start mounting before initialization completes.
            if (!reconcilingStartupLeases) QueueRuntimeSettingsRefresh();
        });
        ConfigChanges = new ConfigChangeService(config, configuration, serverId => _serverManager?.Spread != null &&
            (serverId != null ? _serverManager.Spread.IsRaceIdle(serverId)
                : config.Servers.All(s => _serverManager.Spread.IsRaceIdle(s.Id))));
        _configLeaseTimer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMinutes(1) };
        _configLeaseTimer.Tick += (_, _) => ConfigChanges?.Reconcile();
        _configLeaseTimer.Start();

        // Apply theme
        ThemeManager.ApplyTheme(config.Downloads.Theme);

        // Re-add the cyberpunk ProgressBar stripe-scroll animation that v1.85.1
        // pulled from the template. The in-template EventTrigger crashed with a
        // namescope error ('StripeRect' not in scope) because the template
        // namescope isn't fully built when the EventTrigger fires. Wiring this
        // via EventManager.RegisterClassHandler runs the handler AFTER the
        // template applies, so FindName resolves cleanly. Themes without a
        // StripeRect element (Dark/Light) just no-op.
        try { WireProgressBarStripeAnimation(); }
        catch (Exception ex) { Log.Debug(ex, "WireProgressBarStripeAnimation failed"); }
        GlDrive.UI.CopyAnywhere.Register();

        // Init services — certificates auto-trusted on first connect (TOFU model)
        // Users can clear per-server certs in Settings > Servers > Edit > Clear Certificate
        var certManager = new CertificateManager();
        certManager.DecisionRaised += _ => Dispatcher.BeginInvoke(() =>
        {
            var existing = Windows.OfType<CertificateDecisionsWindow>().FirstOrDefault();
            if (existing != null) existing.RefreshDecisions();
            else new CertificateDecisionsWindow(certManager).Show();
        });
        var notificationStore = new NotificationStore();
        try { notificationStore.Load(); }
        catch (Exception ex) { Log.Warning(ex, "Failed to load notification store"); }
        _serverManager = new ServerManager(config, certManager, notificationStore);
        // The manager has now restored its race queue, so idle is based on actual
        // active/starting/queued work, including work persisted before this startup.
        ConfigChanges.Reconcile();
        reconcilingStartupLeases = false;
        SerilogSetup.SetLevel(config.Logging.Level);
        if (config.Agent.Enabled) AgentRunner?.Start();
        else AgentRunner?.Stop();
        GlDrive.AiAgent.OutboundSecretInventory.ReadLiveSecrets = () =>
            GlDrive.AiAgent.OutboundSecretInventory.ConfigSecrets(System.Text.Json.JsonSerializer.SerializeToNode(config)!)
            .Concat(_serverManager.GetIrcServices().Values.SelectMany(service =>
                service.KeyStore.GetAllKeys().Values.SelectMany(key =>
                    new[] { key.Key, key.AltKey, key.DhSecretHex })));
        _serverManager.StartTorrentDownloads();
        HealthRollup = new GlDrive.AiAgent.HealthRollup(TelemetryRecorder, _serverManager);
        SectionActivityRollup = new GlDrive.AiAgent.SectionActivityRollup(
            TelemetryRecorder,
            Path.Combine(ConfigManager.AppDataPath, "ai-data"));
        TelemetryRetention = new GlDrive.AiAgent.TelemetryRetention(
            Path.Combine(ConfigManager.AppDataPath, "ai-data"),
            config.Agent.GzipAfterDays,
            config.Agent.DeleteAfterDays);
        var nukeCursors = new GlDrive.AiAgent.NukeCursorStore(
            Path.Combine(ConfigManager.AppDataPath, "ai-data"));
        NukePoller = new GlDrive.AiAgent.NukePoller(
            TelemetryRecorder, _serverManager, nukeCursors,
            Path.Combine(ConfigManager.AppDataPath, "ai-data"),
            config.Agent.NukePollIntervalHours);
        NukePoller.NukeObserved += _serverManager.ObservePolledNuke;
        Problems = new ProblemsService(config, _serverManager, certManager, configuration);
        Statistics = new GlDrive.Services.Statistics.StatisticsService(ConfigManager.AppDataPath,
            () => _serverManager.Spread?.History.ReadSnapshot(10_001) ?? [],
            () => new DiagnosticAutomation(config).CreateTextRedactor(requireCompleteInventory: true));
        Operations = new GlDrive.Services.Operations.OpsJournal(ConfigManager.AppDataPath,
            () => new DiagnosticAutomation(config).CreateTextRedactor(requireCompleteInventory: true));
        Dossiers = new GlDrive.Services.Operations.ReleaseDossierService(ConfigManager.AppDataPath,
            () => GlDrive.Services.Operations.ReleasePrediction.Capture(config), _serverManager.ReadDossierSnapshot,
            release => Operations.SnapshotForSubject(release),
            () => new DiagnosticAutomation(config).CreateTextRedactor(requireCompleteInventory: true));
        RecordOperation("session-start", detail: previousExitIncomplete ? "Previous shutdown was incomplete; cause unknown." : "Session started.");

        // Loopback control API — lets scripts start/inspect races without driving the WPF
        // UI (tray automation is unreliable). Off unless explicitly enabled in config.
        _automation = new AutomationRegistry(
            new AutomationLedgerAutomation(() => AutomationLedger),
            new AutomationService(config, _serverManager, notificationStore),
            new StatisticsAutomation(() => Statistics!),
            new OperationsAutomation(() => Dossiers!, () => Operations!),
            configuration,
            new ConfigHistoryAutomation(ConfigChanges, configuration),
            new DiagnosticAutomation(config),
            new ProblemAutomation(() => Problems!),
            new AlertAutomation(() => _trayViewModel!.Alerts),
            new FeedAutomation(notificationStore),
            new HookAutomation(() => _serverManager!.Hooks),
            new LibraryAutomation(config, indexRefreshed: _serverManager.ObserveLibraryIndex,
                ownedObserved: _serverManager.NukeWatch.ObserveOwned, nukeWatch: _serverManager.NukeWatch.Store.Snapshot),
            new NukeWatchAutomation(config, () => _serverManager!.NukeWatch),
            new WatchlistAutomation(config, () => _serverManager!.Watchlist),
            new CollectionAutomation(() => _serverManager!.Collections),
            new AgentAutomation(config, () => AgentRunner, () => FreezeStore, () => AuditTrail, () => ChangeApplier,
                onConfigChanged: QueueRuntimeSettingsRefresh),
            new UiAutomation(() =>
            {
                var existing = Windows.OfType<DashboardWindow>().FirstOrDefault();
                if (existing != null) return existing;
                _trayViewModel!.DashboardCommand.Execute(null);
                return Windows.OfType<DashboardWindow>().First();
            }),
            new ExtractorAutomation(),
            new PlexAutomation(config),
            new ApplicationAutomation(() => _trayViewModel!.AutomationUpdater),
            new MaintenanceAutomation(config, certManager, settingsApplied: QueueRuntimeSettingsRefresh),
            new InstallerAutomation());
        _automation.PhoneExtras = new(config, _serverManager);
        AutomationApprovals = new AutomationApprovalBroker();
        AutomationApprovals.Requested += OnAutomationApprovalRequested;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnAutomationSessionSwitch;
        AutomationApprovals.SetSessionLocked(!LocalApprovalSession.CanPrompt());
        _automation.Access = new AutomationAccessController(config.ControlApi, AutomationApprovals)
        { ServerName = id => config.Servers.FirstOrDefault(server => server.Id == id)?.Name };
        AutomationLedger = new AutomationCallLedger(ConfigManager.AppDataPath,
            () => config.ControlApi.Security.LedgerEnabled, () => config.ControlApi.Security.LedgerCapacity,
            knownTool: name => name is "control.auth" or "remote.auth" or "control.http" or "control.tools" or "spread.sections" ||
                Services.Remote.PhoneRequests.Catalog.Any(tool => tool.Name == name) ||
                _automation.Tools.Any(tool => tool.Name == name));
        _automation.Audit = AutomationLedger.Record;
        RefreshControlApi(config);
        if (settingsLoaded)
        {
            Remote = new(new(System.IO.Path.Combine(ConfigManager.AppDataPath, "remote-access.dat")), config, _automation);
            _serverManager.RemoteChanged += Remote.Notify;
            AutomationApprovals.Changed += () => Remote?.Notify("approvals");
            _serverManager.ServerStateChanged += (_, _, _) => Remote?.Notify("servers");
            _serverManager.IrcStateChanged += (_, _, _) => Remote?.Notify("servers");
            notificationStore.Changed += _ => Remote?.Notify("alerts");
            if (Problems != null) Problems.Changed += () => Remote?.Notify("alerts");
            Remote.Start();
        }
        // Include freshly generated tokens; failed config loads cannot replace recovery evidence.
        if (settingsLoaded)
            await Task.Run(() => new ConfigSecretCopy(ConfigManager.AppDataPath).CopyAndVerify(config, (server, channel) =>
            {
                var live = _serverManager.GetIrcService(server.Id)?.KeyStore;
                return Irc.ChannelKeys.Display(server, channel, name => live != null ? live.GetKey(name)
                    : GlDrive.Services.Recovery.PortableBackupService.ReadFishFile(server.Id).GetValueOrDefault(name));
            }));

        // Init tray
        _trayViewModel = new TrayViewModel(_serverManager, config, notificationStore);
        _trayViewModel.Alerts.Store.InboxChanged += () => Remote?.Notify("alerts");
        _opsRuntime = new GlDrive.Services.Operations.OpsJournalRuntime(Operations, _serverManager,
            _trayViewModel.AutomationUpdater, _trayViewModel.Alerts, AgentRunner);
        if (SerilogSetup.Recorder is { } flightRecorder)
            flightRecorder.SignatureDetected += (signature, correlation) => _trayViewModel?.Alerts.Publish(new(
                GlDrive.Services.Alerts.AlertKind.General, GlDrive.Services.Alerts.AlertSeverity.Warning,
                "Diagnostic signature", "Tell: " + signature + ". Open Logs to review local evidence.",
                Incident: "log-signature:" + signature + ":" + correlation, LocalOnly: true));
        _taskbarIcon = new H.NotifyIcon.TaskbarIcon();
        _taskbarIcon.DataContext = _trayViewModel;
        TrayIconSetup.Configure(_taskbarIcon, _trayViewModel);
        _taskbarIcon.ForceCreate(false);

        // One-shot tray balloon for an observed incomplete shutdown, without guessing why.
        // Best-effort: tray init may not have fully wired into the shell yet on
        // some boots; defer to Background dispatcher tick so the icon is live.
        if (previousExitIncomplete)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    _trayViewModel?.ShowNotification(
                        "GlDrive restarted",
                        "Previous shutdown did not complete; cause unknown. Logs in %AppData%\\GlDrive\\logs.",
                        severity: GlDrive.Services.Alerts.AlertSeverity.Warning);
                }
                catch (Exception ex) { Log.Debug(ex, "Heartbeat toast failed"); }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        // Auto-start extractor watch folders if enabled (headless extraction engine)
        AutoStartExtractorWatch();

        // Auto-mount all enabled servers in background — don't block the UI
        _ = Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                Log.Information("Initial server mounts started");
                await _serverManager.MountAll();
                Log.Information("All servers mounted in {Elapsed}ms", sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Auto-mount failed after {Elapsed}ms", sw.ElapsedMilliseconds);
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        _trayViewModel?.ShowNotification("GlDrive", $"Mount failed: {ex.Message}");
                    }
                    catch (Exception notifyEx)
                    {
                        Log.Debug(notifyEx, "Auto-mount failure notification failed");
                    }
                }));
            }
        });
    }

    /// <summary>
    /// If extractor watch folders are enabled in settings, start the shared extraction
    /// engine so the FileSystemWatchers start monitoring immediately on app launch.
    /// </summary>
    private void AutoStartExtractorWatch()
    {
        try
        {
            var settingsPath = Path.Combine(ConfigManager.AppDataPath, "extractor-settings.json");
            if (!File.Exists(settingsPath))
            {
                Log.Debug("AutoStartExtractorWatch: no settings file at {Path}", settingsPath);
                return;
            }

            var json = File.ReadAllText(settingsPath);
            ExtractorSettings? settings;
            try
            {
                settings = System.Text.Json.JsonSerializer.Deserialize<ExtractorSettings>(json,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (Exception jex)
            {
                Log.Warning(jex, "AutoStartExtractorWatch: failed to parse {Path}", settingsPath);
                return;
            }

            if (settings == null)
            {
                Log.Warning("AutoStartExtractorWatch: settings deserialized to null");
                return;
            }

            if (!settings.WatchEnabled || settings.WatchFolders == null || settings.WatchFolders.Count == 0)
            {
                Log.Debug(
                    "AutoStartExtractorWatch: disabled or empty (watchEnabled={We}, folders={Nf})",
                    settings.WatchEnabled, settings.WatchFolders?.Count ?? 0);
                return;
            }

            Log.Information(
                "Auto-starting extractor watch folders ({Count} folders)",
                settings.WatchFolders.Count);

            // Create the shared extraction engine. Its constructor loads the settings and
            // starts the FileSystemWatchers when WatchEnabled is true. No window is needed:
            // the extractor window, when opened, attaches to this same engine.
            ExtractorEngineHost.Acquire(
                new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher), startWatchers: true);
            Log.Information("AutoStartExtractorWatch: extraction engine created and watchers started");
        }
        catch (Exception ex)
        {
            // Warning (not Debug) so failures are visible at default log level
            Log.Warning(ex, "AutoStartExtractorWatch: unexpected failure");
        }
    }

    /// <summary>
    /// Re-adds the cyberpunk ProgressBar stripe-scroll animation that v1.85.1
    /// removed from the template. The in-template EventTrigger crashed with a
    /// 'StripeRect' namescope error because the template namescope isn't
    /// fully built when an inline FrameworkElement.LoadedEvent EventTrigger
    /// fires. RegisterClassHandler runs the handler AFTER the template
    /// applies, so FindName resolves cleanly. Themes whose template lacks
    /// StripeRect (Dark/Light) just no-op safely.
    /// </summary>
    private static void WireProgressBarStripeAnimation()
    {
        EventManager.RegisterClassHandler(
            typeof(System.Windows.Controls.ProgressBar),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                try
                {
                    if (sender is not System.Windows.Controls.ProgressBar pb) return;
                    pb.ApplyTemplate();
                    var stripe = pb.Template?.FindName("StripeRect", pb)
                                 as System.Windows.Shapes.Rectangle;
                    if (stripe?.Fill is not System.Windows.Media.DrawingBrush brush) return;
                    if (brush.Transform is not System.Windows.Media.TranslateTransform transform) return;
                    var anim = new System.Windows.Media.Animation.DoubleAnimation
                    {
                        From = 0,
                        To = 16,
                        Duration = TimeSpan.FromSeconds(0.8),
                        RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
                    };
                    transform.BeginAnimation(
                        System.Windows.Media.TranslateTransform.XProperty,
                        anim);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "ProgressBar stripe animation hook failed");
                }
            }),
            handledEventsToo: true);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string? commandLine, int flags);

    /// <summary>
    /// Best-effort crash dump writer — captures the exception chain plus the last 100
    /// lines of today's log into a timestamped file under %AppData%\GlDrive\logs.
    /// Never throws — all I/O is swallowed.
    /// </summary>
    private static void WriteCrashDump(Exception? ex, string source)
    {
        try
        {
            var logsDir = Path.Combine(
                GlDrive.Util.AppDataPaths.Root, "logs");
            try { Directory.CreateDirectory(logsDir); } catch { }

            var now = DateTime.Now;
            var dumpPath = Path.Combine(logsDir, $"crashdump-{now:yyyyMMdd-HHmmss}.log");
            var pid = Process.GetCurrentProcess().Id;

            using var sw = new StreamWriter(dumpPath, append: false);
            sw.WriteLine($"CRASH source={source} pid={pid} time={DateTime.UtcNow:o}");
            sw.WriteLine(ex?.ToString() ?? "<no exception object>");
            sw.WriteLine("--- recent log tail ---");

            try
            {
                // The live sink holds the file open: read it shared, and follow its size rolls.
                if (ActiveLogFile.Find(logsDir, now) is { } todayLogPath)
                {
                    sw.WriteLine($"<{Path.GetFileName(todayLogPath)}>");
                    sw.WriteLine(DiagnosticAutomation.ReadTail(todayLogPath, 100, 256 * 1024).Text);
                }
                else
                {
                    sw.WriteLine($"<no gldrive-{now:yyyyMMdd}*.log in {logsDir}>");
                }
            }
            catch (Exception logEx)
            {
                sw.WriteLine($"<failed to read today's log: {logEx.Message}>");
            }
        }
        catch
        {
            // Best-effort — never let the crash dumper itself crash.
        }
    }

    private int _exitMarked;

    /// <summary>
    /// Record that this session is exiting ON PURPOSE before teardown begins. Teardown takes
    /// seconds; Windows restart/logoff and the tray Exit's 3s Environment.Exit fallback can
    /// end the process first, and a marker still reading "running" made the watchdog call
    /// that an unclean exit and relaunch GlDrive (2026-10-01 17:07, during a Windows restart).
    /// </summary>
    internal static void MarkExiting(string reason)
    {
        if (Current is not App app || !app._ownsCrashMarker) return;
        if (Interlocked.Exchange(ref app._exitMarked, 1) != 0) return;
        try
        {
            File.WriteAllText(Path.Combine(ConfigManager.AppDataPath, ".running"),
                GlDrive.Services.ExitMarker.Exiting(DateTime.UtcNow, reason));
        }
        catch (Exception ex) { Log.Warning(ex, "Could not record intended exit in the running marker"); }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        AutomationApprovals?.DenyAll();
        MarkExiting($"Windows session ending ({e.ReasonSessionEnding})");
        Log.Information("Windows session ending ({Reason}) — shutting down", e.ReasonSessionEnding);
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnAutomationSessionSwitch;
        AutomationApprovals?.Dispose();
        AutomationApprovals = null;
        Remote?.Dispose();
        Remote = null;
        AutomationLedger?.Dispose();
        AutomationLedger = null;
        RecordOperation("session-exit", detail: "Application exit requested.");
        _opsRuntime?.Dispose();
        _opsRuntime = null;
        Operations?.Dispose();
        Operations = null;
        Dossiers = null;
        Problems?.Dispose();
        Problems = null;
        _configLeaseTimer?.Stop();
        ConfigChanges?.Dispose();
        ConfigChanges = null;
        MarkExiting("application exit");
        Log.Information("GlDrive shutting down...");
        _heartbeat?.Dispose();
        _heartbeat = null;
        _trayViewModel?.Alerts.Dispose();
        try { GlDrive.Logging.SerilogSetup.AgentSink.Flush(); }
        catch (Exception ex) { Log.Debug(ex, "AgentSink final flush failed"); }
        AgentRunner?.Dispose();
        AgentRunner = null;
        NukePoller?.Dispose();
        NukePoller = null;
        HealthRollup?.Dispose();
        HealthRollup = null;
        SectionActivityRollup?.Dispose();
        SectionActivityRollup = null;
        TelemetryRetention?.Dispose();
        TelemetryRetention = null;
        _automation?.Dispose();
        // A headless extraction engine (startup auto-watch or automation) has no window whose
        // close would save and stop it — end it here, as shutdown closing its window used to.
        try { if (ExtractorEngineHost.Current is { } extractor) ExtractorEngineHost.Release(extractor); }
        catch (Exception ex) { Log.Debug(ex, "Extractor engine shutdown failed"); }
        _controlApi?.Dispose();
        _controlApi = null;
        _serverManager?.Dispose();
        TelemetryRecorder?.Dispose();
        TelemetryRecorder = null;
        _taskbarIcon?.Dispose();

        // Remove only the crash marker this instance created, and do it while the
        // single-instance mutex is still held. Releasing the mutex first would let a new
        // primary write its own marker in the gap, only for this exiting instance to delete
        // it and silently disable the new primary's watchdog recovery.
        // Utility instances such as --screenshots never own the marker and leave it alone.
        if (_ownsCrashMarker)
        {
            try { File.Delete(Path.Combine(ConfigManager.AppDataPath, ".running")); } catch { }
        }
        _guard?.Dispose();

        Log.CloseAndFlush();
        SerilogSetup.Recorder?.Dispose();
        base.OnExit(e);
    }
}
