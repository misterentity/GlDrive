using Meziantou.Framework.Win32;
using Serilog;

namespace GlDrive.Config;

public static class CredentialStore
{
    /// <summary>
    /// Prevents isolated utility modes (currently screenshot rendering) from reading,
    /// writing, or deleting credentials belonging to the interactive production app.
    /// Screenshot mode runs in its own short-lived process, so this is deliberately
    /// process-wide rather than an ambient async scope.
    /// </summary>
    private static bool _accessDisabled;
    private static bool _testAccessDisabled;
    internal static bool AccessDisabled
    {
        get => _accessDisabled || _testAccessDisabled;
        set => _accessDisabled = value;
    }

    // A test may temporarily restore AccessDisabled after exercising screenshot mode;
    // that must never re-enable access to the user's credential vault in the test host.
    internal static void DisableAccessForTests() => _testAccessDisabled = true;

    private static string GetTargetName(string host, int port, string username) =>
        $"GlDrive:{host}:{port}:{username}";

    private static string GetProxyTargetName(string host, int port, string username) =>
        $"GlDrive:proxy:{host}:{port}:{username}";

    public static string? GetProxyPassword(string host, int port, string username)
    {
        if (AccessDisabled) return null;
        var target = GetProxyTargetName(host, port, username);
        try
        {
            var cred = CredentialManager.ReadCredential(target);
            return cred?.Password;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read proxy credential");
            return null;
        }
    }

    public static void SaveProxyPassword(string host, int port, string username, string password)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        if (AccessDisabled) return;
        var target = GetProxyTargetName(host, port, username);
        try
        {
            CredentialManager.WriteCredential(target, username, password, CredentialPersistence.Enterprise);
        }
        catch (Exception ex)
        {
            // Write failure is logged and swallowed (consistent with reads + SaveApiKey) so a locked Credential Manager doesn't crash first-run setup; a later GetProxyPassword==null surfaces as a normal auth failure.
            Log.Error(ex, "Failed to save proxy credential");
        }
    }

    public static string? GetPassword(string host, int port, string username)
    {
        if (AccessDisabled) return null;
        var target = GetTargetName(host, port, username);
        try
        {
            var cred = CredentialManager.ReadCredential(target);
            return cred?.Password;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read credential");
            return null;
        }
    }

    public static void DeleteProxyPassword(string host, int port, string username)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        if (AccessDisabled) return;
        try { CredentialManager.DeleteCredential(GetProxyTargetName(host, port, username)); }
        catch (Exception ex) { Log.Warning(ex, "Failed to delete proxy credential"); }
    }

    public static void SavePassword(string host, int port, string username, string password)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        if (AccessDisabled) return;
        var target = GetTargetName(host, port, username);
        try
        {
            CredentialManager.WriteCredential(
                target,
                username,
                password,
                CredentialPersistence.Enterprise);
        }
        catch (Exception ex)
        {
            // Write failure is logged and swallowed (consistent with reads + SaveApiKey) so a locked Credential Manager doesn't crash first-run setup; a later GetPassword==null surfaces as a normal auth failure.
            Log.Error(ex, "Failed to save credential");
        }
    }

    public static void DeletePassword(string host, int port, string username)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        if (AccessDisabled) return;
        var target = GetTargetName(host, port, username);
        try
        {
            CredentialManager.DeleteCredential(target);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to delete credential");
        }
    }

    private static string GetIrcTargetName(string host, int port, string nick) =>
        $"GlDrive:irc:{host}:{port}:{nick}";

    public static string? GetIrcPassword(string host, int port, string nick)
    {
        if (AccessDisabled) return null;
        var target = GetIrcTargetName(host, port, nick);
        try
        {
            var cred = CredentialManager.ReadCredential(target);
            return cred?.Password;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read IRC credential");
            return null;
        }
    }

    public static void SaveIrcPassword(string host, int port, string nick, string password)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        if (AccessDisabled) return;
        var target = GetIrcTargetName(host, port, nick);
        try
        {
            CredentialManager.WriteCredential(target, nick, password, CredentialPersistence.Enterprise);
        }
        catch (Exception ex)
        {
            // Write failure is logged and swallowed (consistent with reads + SaveApiKey) so a locked Credential Manager doesn't crash first-run setup; a later GetIrcPassword==null surfaces as a normal auth failure.
            Log.Error(ex, "Failed to save IRC credential");
        }
    }

    public static void DeleteIrcPassword(string host, int port, string nick)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        if (AccessDisabled) return;
        var target = GetIrcTargetName(host, port, nick);
        try
        {
            CredentialManager.DeleteCredential(target);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to delete IRC credential");
        }
    }

    // SSH credentials for glftpd installer

    private static string GetSshTargetName(string host, int port, string username) =>
        $"GlDrive:ssh:{host}:{port}:{username}";

    public static string? GetSshPassword(string host, int port, string username)
    {
        if (AccessDisabled) return null;
        var target = GetSshTargetName(host, port, username);
        try
        {
            var cred = CredentialManager.ReadCredential(target);
            return cred?.Password;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read SSH credential");
            return null;
        }
    }

    public static void SaveSshPassword(string host, int port, string username, string password)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        if (AccessDisabled) return;
        var target = GetSshTargetName(host, port, username);
        try
        {
            CredentialManager.WriteCredential(target, username, password, CredentialPersistence.Enterprise);
        }
        catch (Exception ex)
        {
            // Write failure is logged and swallowed (consistent with reads + SaveApiKey) so a locked Credential Manager doesn't crash first-run setup; a later GetSshPassword==null surfaces as a normal auth failure.
            Log.Error(ex, "Failed to save SSH credential");
        }
    }

    // Secrets that used to live in appsettings.json. Unlike the stores above these verify
    // by read-back, because the caller clears the settings field only on a proven write.

    internal interface ISecretVault
    {
        string? Read(string target);
        void Write(string target, string user, string secret);
        void Delete(string target);
    }

    private sealed class WindowsVault : ISecretVault
    {
        public string? Read(string target) => CredentialManager.ReadCredential(target)?.Password;
        public void Write(string target, string user, string secret) =>
            CredentialManager.WriteCredential(target, user, secret, CredentialPersistence.Enterprise);
        public void Delete(string target)
        {
            if (CredentialManager.ReadCredential(target) != null) CredentialManager.DeleteCredential(target);
        }
    }

    private static readonly ISecretVault Windows = new WindowsVault();
    private static readonly AsyncLocal<ISecretVault?> TestVault = new();
    private static ISecretVault? Vault => TestVault.Value ?? (AccessDisabled ? null : Windows);

    internal static IDisposable UseVaultForTests(ISecretVault vault)
    {
        var previous = TestVault.Value;
        TestVault.Value = vault;
        return new VaultScope(previous);
    }

    private sealed class VaultScope(ISecretVault? previous) : IDisposable
    {
        public void Dispose() => TestVault.Value = previous;
    }

    // The MCP bridge reads this target by name; keep it in step with GlDrive.Mcp/WindowsCredential.cs.
    internal const string ControlTokenTarget = "GlDrive:control-api:token";

    internal static string ChannelKeyTarget(string serverId, string channel) =>
        $"GlDrive:irc-channel:{serverId}:{channel.ToLowerInvariant()}";

    public static string? GetControlToken() => ReadSecret(ControlTokenTarget);
    internal static bool TrySaveControlToken(string token) => TrySaveVerified(ControlTokenTarget, "control-api", token);

    public static string? GetChannelKey(string serverId, string channel) =>
        string.IsNullOrEmpty(serverId) || string.IsNullOrEmpty(channel) ? null : ReadSecret(ChannelKeyTarget(serverId, channel));
    internal static bool TrySaveChannelKey(string serverId, string channel, string key) =>
        !string.IsNullOrEmpty(serverId) && !string.IsNullOrEmpty(channel) &&
        TrySaveVerified(ChannelKeyTarget(serverId, channel), channel, key);

    internal static void DeleteChannelKey(string serverId, string channel)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        try { Vault?.Delete(ChannelKeyTarget(serverId, channel)); }
        catch (Exception ex) { Log.Warning("Failed to delete a channel key credential ({ErrorType})", ex.GetType().Name); }
    }

    private static string? ReadSecret(string target)
    {
        try { return Vault?.Read(target); }
        catch { return null; }
    }

    private static bool TrySaveVerified(string target, string user, string secret)
    {
        if (string.IsNullOrEmpty(secret)) return false;
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        try
        {
            if (Vault is not { } vault) return false;
            if (vault.Read(target) == secret) return true;
            vault.Write(target, user, secret);
            return vault.Read(target) == secret;
        }
        catch (Exception ex)
        {
            Log.Warning("A settings secret could not be moved to Credential Manager ({ErrorType}); it stays in settings", ex.GetType().Name);
            return false;
        }
    }

    // API keys stored securely in Credential Manager

    public static string? GetApiKey(string service)
    {
        if (AccessDisabled) return null;
        try
        {
            var cred = CredentialManager.ReadCredential($"GlDrive:api:{service}");
            return cred?.Password;
        }
        catch { return null; }
    }

    public static void SaveApiKey(string service, string key)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        if (AccessDisabled) return;
        if (string.IsNullOrEmpty(key)) return;
        try
        {
            CredentialManager.WriteCredential($"GlDrive:api:{service}", service, key, CredentialPersistence.Enterprise);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to save API key for {Service}", service);
        }
    }

    public static void DeleteApiKey(string service)
    {
        using var inventoryChange = Logging.DiagnosticRedactorCache.BeginInputChange();
        if (AccessDisabled) return;
        try
        {
            CredentialManager.DeleteCredential($"GlDrive:api:{service}");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to delete API key for {Service}", service);
        }
    }
}
