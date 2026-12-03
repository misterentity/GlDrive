using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Globalization;
using GlDrive.Config;
using GlDrive.Services;

namespace GlDrive.UI;

/// <summary>What the APP CONNECTION callout signals: dim when off, neutral while unknown, mint when connected, red on error.</summary>
public enum McpConnectionState { Off, Unknown, Checking, Connected, Error }

public sealed class McpSettingsViewModel : INotifyPropertyChanged
{
    private readonly AppConfig _config;
    private readonly bool _readLocalState;
    private bool _enabled;
    private string _port;
    private bool _isBusy;
    private string _selectedClient = "Claude Code";
    private string _status;
    private string _feedback = "";
    private McpConnectionState _connectionState;

    private readonly Func<AutomationClientConfig, string> _issueClient;
    private string? _scopedToken;

    public McpSettingsViewModel(AppConfig config, bool readLocalState = true) : this(config, readLocalState, null) { }

    internal McpSettingsViewModel(AppConfig config, bool readLocalState, Func<AutomationClientConfig, string>? issueClient)
    {
        _issueClient = issueClient ?? new Services.Automation.AutomationClientManagement(config).Issue;
        _config = config;
        _readLocalState = readLocalState;
        _enabled = config.ControlApi.Enabled;
        _port = config.ControlApi.Port.ToString(CultureInfo.InvariantCulture);
        _status = _enabled ? "App connection has not been checked yet." : "MCP is off. Enable it and apply your settings to connect.";
        _connectionState = _enabled ? McpConnectionState.Unknown : McpConnectionState.Off;
        Setup = McpSetupService.GetSetup();
    }

    public McpSetupInfo Setup { get; private set; }
    public bool AdapterMissing => !Setup.AdapterAvailable;
    public bool Enabled
    {
        get => _enabled;
        set { if (_enabled == value) return; _enabled = value; Feedback = ""; Changed(); PendingChanged(); }
    }
    public string Port
    {
        get => _port;
        set { if (_port == value) return; _port = value; Feedback = ""; Changed(); PendingChanged(); }
    }

    public McpConnectionState ConnectionState
    {
        get => _connectionState;
        private set { if (_connectionState == value) return; _connectionState = value; Changed(); Changed(nameof(ConnectionStateLabel)); }
    }

    public string ConnectionStateLabel => ConnectionState switch
    {
        McpConnectionState.Connected => "● APP CONNECTION · CONNECTED",
        McpConnectionState.Error => "✕ APP CONNECTION · ERROR",
        McpConnectionState.Checking => "◌ APP CONNECTION · CHECKING",
        McpConnectionState.Off => "○ APP CONNECTION · OFF",
        _ => "◌ APP CONNECTION · NOT CHECKED"
    };

    /// <summary>The panel's single primary action: Apply while edits are pending, otherwise Copy (when there is an adapter to register).</summary>
    public bool HasPendingChanges => Enabled != _config.ControlApi.Enabled ||
        !TryGetPort(out var port, out _) || port != _config.ControlApi.Port;
    public bool CopyIsPrimary => !HasPendingChanges && !AdapterMissing;

    private void PendingChanged()
    {
        Changed(nameof(PendingChangesText)); Changed(nameof(HasPendingChanges)); Changed(nameof(CopyIsPrimary));
    }

    /// <summary>Maps a probe of the saved settings onto the callout state.</summary>
    internal void ApplyProbeResult(McpProbeResult result)
    {
        Status = result.Message;
        ConnectionState = result.Connected ? McpConnectionState.Connected
            : _config.ControlApi.Enabled ? McpConnectionState.Error : McpConnectionState.Off;
    }
    public bool IsBusy
    {
        get => _isBusy;
        private set { _isBusy = value; Changed(); Changed(nameof(IsIdle)); }
    }
    public bool IsIdle => !IsBusy;
    public string Status { get => _status; private set { _status = value; Changed(); } }
    public string Feedback { get => _feedback; set { _feedback = value; Changed(); } }
    public string PendingChangesText => HasPendingChanges
        ? "Unsaved MCP changes. Apply below, or use Save at the bottom of Settings."
        : "Connection checks use the applied settings.";

    public string[] Clients { get; } = ["Claude Code", "Codex", "Claude Desktop"];
    public string SelectedClient
    {
        get => _selectedClient;
        set
        {
            if (!Clients.Contains(value) || _selectedClient == value) return;
            _selectedClient = value;
            Feedback = "";
            Changed(); Changed(nameof(ClientInstructions)); Changed(nameof(ClientSnippet)); Changed(nameof(CopyLabel));
        }
    }
    public string ClientSnippet => SelectedClient switch
    {
        "Codex" => Setup.CodexCommand,
        "Claude Desktop" => Setup.ClaudeDesktopJson,
        _ => Setup.ClaudeCodeCommand
    };
    /// <summary>True when the last copied snippet carried a scoped token rather than relying on the owner token.</summary>
    public bool CopiedScoped { get; private set; }

    /// <summary>
    /// The snippet to put on the clipboard. A new registration gets its own client token without
    /// secret access, issued once per open panel. If that cannot be saved the plain snippet is
    /// returned, which registers a bridge on the owner token exactly as before.
    /// </summary>
    public string SnippetForCopy()
    {
        CopiedScoped = false;
        if (!_readLocalState || ConfigManager.ReadOnly || AdapterMissing) return ClientSnippet;
        try { _scopedToken ??= _issueClient(McpSetupService.NewBridgeClient(DateTimeOffset.Now)); }
        catch (Exception ex)
        {
            Serilog.Log.Warning("A scoped MCP client token could not be issued ({ErrorType}); copying the owner-token setup", ex.GetType().Name);
            return ClientSnippet;
        }
        var scoped = McpSetupService.GetSetup(scopedToken: _scopedToken);
        CopiedScoped = true;
        return SelectedClient switch
        {
            "Codex" => scoped.CodexCommand,
            "Claude Desktop" => scoped.ClaudeDesktopJson,
            _ => scoped.ClaudeCodeCommand
        };
    }

    public string CopyLabel => SelectedClient == "Claude Desktop" ? "Copy JSON" : "Copy command";
    public string ClientInstructions => SelectedClient switch
    {
        "Claude Desktop" => "Merge this fmountr entry into %APPDATA%\\Claude\\claude_desktop_config.json, keeping your other servers. Fully restart Claude Desktop afterward. Copy adds a scoped access token that cannot read stored credentials.",
        "Codex" => "Run this command once in PowerShell, then restart or reconnect Codex. Use /mcp to check the server. If fmountr already exists, check its path with codex mcp get fmountr. Copy adds a scoped access token that cannot read stored credentials.",
        _ => "Run this command once in PowerShell, then use /mcp in Claude Code to reconnect. If fmountr already exists, check its path with claude mcp get fmountr. Copy adds a scoped access token that cannot read stored credentials."
    };

    public bool TryGetPort(out int port, out string error)
    {
        if (int.TryParse(Port, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) && port is >= 1024 and <= 65535)
        {
            error = "";
            return true;
        }
        error = "Enter a local port between 1024 and 65535 (default 8756).";
        return false;
    }

    public void ApplyTo(AppConfig config)
    {
        if (!TryGetPort(out var port, out var error)) throw new ArgumentException(error);
        config.ControlApi.Enabled = Enabled;
        config.ControlApi.Port = port;
        ControlApi.EnsureToken(config);
    }

    public async Task ApplyAsync(CancellationToken ct = default)
    {
        if (IsBusy) return;
        if (!TryGetPort(out var port, out var error)) { Status = error; ConnectionState = McpConnectionState.Error; return; }
        if (!_readLocalState || ConfigManager.ReadOnly) { Status = "MCP settings cannot be saved in preview mode."; return; }
        IsBusy = true;
        var saved = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            McpSettingsPersistence.Apply(_config, Enabled, port);
            saved = true;
            PendingChanged();
            Feedback = "MCP settings saved.";
            if (System.Windows.Application.Current is App app) app.RefreshControlApi(_config);
            await ProbeCoreAsync(ct);
        }
        catch (OperationCanceledException)
        {
            Status = saved ? "Connection check cancelled. Saved settings remain applied." : "Apply cancelled before saving.";
            ConnectionState = _config.ControlApi.Enabled ? McpConnectionState.Unknown : McpConnectionState.Off;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("MCP settings {Stage} failed ({ErrorType})", saved ? "activation" : "save", ex.GetType().Name);
            Status = saved ? "Settings were saved, but the app connection could not be started. Check the app log and retry."
                : "Could not save MCP settings. Check the app log and try again.";
            ConnectionState = McpConnectionState.Error;
        }
        finally { IsBusy = false; }
    }

    public async Task CheckAsync(CancellationToken ct = default)
    {
        if (IsBusy || !_readLocalState || ConfigManager.ReadOnly) return;
        IsBusy = true;
        try { await ProbeCoreAsync(ct); }
        catch (OperationCanceledException)
        {
            Status = "Connection check cancelled.";
            ConnectionState = _config.ControlApi.Enabled ? McpConnectionState.Unknown : McpConnectionState.Off;
        }
        catch (Exception)
        {
            Status = "Connection check failed. Check that GlDrive is running and try again.";
            ConnectionState = McpConnectionState.Error;
        }
        finally { IsBusy = false; }
    }

    public async Task RegenerateTokenAsync(CancellationToken ct = default)
    {
        if (IsBusy || !_readLocalState || ConfigManager.ReadOnly) return;
        IsBusy = true;
        var saved = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            McpSettingsPersistence.RegenerateToken(_config);
            saved = true;
            Feedback = "Control-API token regenerated. The MCP bridge reads it automatically on its next request.";
            await ProbeCoreAsync(ct);
        }
        catch (OperationCanceledException)
        {
            Status = saved ? "Token regenerated; connection check cancelled." : "Token regeneration cancelled.";
            ConnectionState = _config.ControlApi.Enabled ? McpConnectionState.Unknown : McpConnectionState.Off;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("MCP token regeneration {Stage} failed ({ErrorType})", saved ? "check" : "save", ex.GetType().Name);
            Status = saved ? "Token regenerated, but the connection check failed. Check the app log and retry."
                : "Could not regenerate the token. The existing token is unchanged.";
            ConnectionState = McpConnectionState.Error;
        }
        finally { IsBusy = false; }
    }

    private async Task ProbeCoreAsync(CancellationToken ct)
    {
        Setup = McpSetupService.GetSetup();
        Changed(nameof(Setup)); Changed(nameof(ClientSnippet)); Changed(nameof(AdapterMissing)); PendingChanged();
        Status = "Checking the applied app connection…";
        ConnectionState = McpConnectionState.Checking;
        var result = await McpSetupService.ProbeAsync(_config.ControlApi, ct);
        ApplyProbeResult(result);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
