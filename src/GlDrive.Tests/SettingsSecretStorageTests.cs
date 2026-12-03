using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GlDrive.Config;
using GlDrive.Irc;
using GlDrive.Services;
using GlDrive.Services.Automation;
using GlDrive.UI;
using Xunit;

namespace GlDrive.Tests;

internal sealed class MemoryVault : CredentialStore.ISecretVault
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool FailWrites { get; set; }
    public bool CorruptWrites { get; set; }
    public int Writes { get; private set; }
    public string? Read(string target) => Values.GetValueOrDefault(target);
    public void Write(string target, string user, string secret)
    {
        if (FailWrites) throw new IOException("Synthetic vault failure");
        Writes++;
        Values[target] = CorruptWrites ? secret + "?" : secret;
    }
    public void Delete(string target) => Values.Remove(target);
}

[Collection("Config downgrade")]
public sealed class SettingsSecretStorageTests : IDisposable
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly byte[] Prefix = [0x70, 0x72, 0x6f, 0x74, 0x3a];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gldrive-secret-storage-" + Guid.NewGuid().ToString("N"));
    private readonly string? _priorRoot = ConfigManager.AppDataPathOverride;
    private readonly bool _priorReadOnly = ConfigManager.ReadOnly;
    private readonly MemoryVault _vault = new();
    private readonly IDisposable _vaultScope;
    private bool _failProtect;

    public SettingsSecretStorageTests()
    {
        Directory.CreateDirectory(_root);
        ConfigManager.AppDataPathOverride = _root;
        ConfigManager.ReadOnly = false;
        _vaultScope = CredentialStore.UseVaultForTests(_vault);
    }

    public void Dispose()
    {
        _vaultScope.Dispose();
        ConfigManager.AppDataPathOverride = _priorRoot;
        ConfigManager.ReadOnly = _priorReadOnly;
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static JsonObject Saved() => JsonNode.Parse(File.ReadAllText(ConfigManager.ConfigPath))!.AsObject();
    private static string SavedToken() => Saved()["controlApi"]!["token"]!.GetValue<string>();
    private static void WriteSettings(string token) => File.WriteAllText(ConfigManager.ConfigPath,
        """{"controlApi":{"enabled":true,"port":9123,"token":"TOKEN"},"downloads":{"cyberpunkPromoted":true}}""".Replace("TOKEN", token));

    private FishKeyStore Store(string id = "sitea") => new(Path.Combine(_root, $"fish-keys-{id}.json"),
        plain => _failProtect ? throw new CryptographicException("Synthetic protect failure") : Prefix.Concat(plain).ToArray(),
        value => value.AsSpan().StartsWith(Prefix) ? value.AsSpan(Prefix.Length).ToArray() : throw new CryptographicException("Synthetic decode failure"));

    private static ServerConfig Server(params (string Name, string Key)[] channels)
    {
        var server = new ServerConfig { Id = "sitea", Name = "sitea" };
        server.Irc.FishMode = FishMode.ECB;
        server.Irc.Channels = channels.Select(c => new IrcChannelConfig { Name = c.Name, Key = c.Key }).ToList();
        return server;
    }

    // ---- control API token ----

    [Fact]
    public void Token_leaves_settings_on_load_and_every_later_read_still_resolves_it()
    {
        WriteSettings(Token);
        var config = ConfigManager.Load();
        Assert.Equal(Token, config.ControlApi.Token);
        Assert.Equal("", SavedToken());
        Assert.Equal(Token, _vault.Values[CredentialStore.ControlTokenTarget]);
        Assert.DoesNotContain(Token, File.ReadAllText(ConfigManager.ConfigPath));

        var bytes = File.ReadAllBytes(ConfigManager.ConfigPath);
        var writes = _vault.Writes;
        Assert.Equal(Token, ConfigManager.Load().ControlApi.Token);
        Assert.Equal(bytes, File.ReadAllBytes(ConfigManager.ConfigPath));
        Assert.Equal(writes, _vault.Writes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Token_stays_in_settings_when_the_vault_cannot_be_verified(bool fail, bool corrupt)
    {
        _vault.FailWrites = fail; _vault.CorruptWrites = corrupt;
        WriteSettings(Token);
        var original = File.ReadAllText(ConfigManager.ConfigPath);
        Assert.Equal(Token, ConfigManager.Load().ControlApi.Token);
        Assert.Equal(original, File.ReadAllText(ConfigManager.ConfigPath));
        var config = ConfigManager.Load();
        ConfigManager.Save(config);
        Assert.Equal(Token, SavedToken());
        Assert.Equal(Token, ConfigManager.Load().ControlApi.Token);
    }

    [Fact]
    public void Settings_edits_after_the_move_neither_rotate_nor_lose_the_token()
    {
        WriteSettings(Token);
        var runtime = ConfigManager.Load();

        McpSettingsPersistence.Apply(runtime, true, 9124);
        Assert.Equal(Token, runtime.ControlApi.Token);
        McpSettingsPersistence.SaveAll(runtime, candidate => candidate.Logging.Level = "Warning");
        Assert.Equal(Token, runtime.ControlApi.Token);
        Assert.Equal("Warning", runtime.Logging.Level);

        var automation = new ConfigurationAutomation(runtime);
        automation.Apply([new JsonObject { ["op"] = "replace", ["path"] = "/logging/level", ["value"] = "Debug" }]);
        Assert.Equal(Token, runtime.ControlApi.Token);
        new AutomationClientManagement(runtime).Edit(security => security.LedgerCapacity = 500);

        Assert.Equal("", SavedToken());
        Assert.Equal(Token, _vault.Values[CredentialStore.ControlTokenTarget]);
        Assert.Equal(Token, ConfigManager.Load().ControlApi.Token);
    }

    [Fact]
    public void Regenerated_token_goes_to_the_vault_not_the_file()
    {
        WriteSettings(Token);
        var runtime = ConfigManager.Load();
        McpSettingsPersistence.RegenerateToken(runtime);
        Assert.NotEqual(Token, runtime.ControlApi.Token);
        Assert.Equal(64, runtime.ControlApi.Token.Length);
        Assert.Equal(runtime.ControlApi.Token, _vault.Values[CredentialStore.ControlTokenTarget]);
        Assert.Equal("", SavedToken());
        Assert.Equal(runtime.ControlApi.Token, ConfigManager.Load().ControlApi.Token);
    }

    [Fact]
    public void Predicted_and_saved_settings_agree_about_the_token()
    {
        var config = new AppConfig { ControlApi = new() { Enabled = true, Token = Token } };
        var json = JsonSerializer.Serialize(config, ConfigurationAutomation.Json);
        Assert.Contains(Token, ConfigManager.PrepareSerializedSettings(json, null));
        ConfigManager.Save(config);
        Assert.True(JsonNode.DeepEquals(Saved(), JsonNode.Parse(ConfigManager.PrepareSerializedSettings(json, null))));
        Assert.DoesNotContain(Token, File.ReadAllText(ConfigManager.ConfigPath));
    }

    [Fact]
    public void Downgrade_preparation_gives_the_previous_release_its_settings_secrets_back()
    {
        var config = new AppConfig { ControlApi = new() { Enabled = true, Token = Token } };
        config.Servers.Add(Server(("#chan1", "joinkey"), ("#chan2", "[cbc:fishkey]")));
        Assert.Equal(2, ChannelKeys.Migrate(config, _ => Store()));
        ConfigManager.Save(config);
        Assert.DoesNotContain("joinkey", File.ReadAllText(ConfigManager.ConfigPath));

        var preparation = ConfigDowngradeCompatibility.Prepare(ConfigManager.ConfigPath);
        var projected = Saved();
        Assert.Equal(Token, projected["controlApi"]!["token"]!.GetValue<string>());
        var channels = projected["servers"]![0]!["irc"]!["channels"]!.AsArray();
        Assert.Equal("joinkey", channels[0]!["key"]!.GetValue<string>());
        Assert.Equal("", channels[1]!["key"]!.GetValue<string>());
        Assert.DoesNotContain(Token, File.ReadAllText(preparation.BackupPath!));
    }

    // ---- channel keys ----

    [Fact]
    public void Channel_keys_move_once_and_resolve_exactly_as_before()
    {
        var server = Server(("#chan1", "[cbc:alpha]"), ("#chan2", "[bravo]"), ("#chan3", "joinkey"), ("#chan4", ""));
        var config = new AppConfig { Servers = [server] };
        var expected = server.Irc.Channels.Select(c => (c.Name, Join: ChannelKeys.JoinKey(server, c),
            Fish: ChannelKeys.ParseFish(c.Key, server.Irc.FishMode))).ToArray();

        Assert.Equal(3, ChannelKeys.Migrate(config, _ => Store()));
        Assert.All(server.Irc.Channels, c => Assert.Equal("", c.Key));
        ConfigManager.Save(config);
        var text = File.ReadAllText(ConfigManager.ConfigPath);
        Assert.DoesNotContain("alpha", text); Assert.DoesNotContain("bravo", text); Assert.DoesNotContain("joinkey", text);

        var reloaded = ConfigManager.Load().Servers.Single();
        var store = Store();
        foreach (var (name, join, fish) in expected)
        {
            var channel = reloaded.Irc.Channels.Single(c => c.Name == name);
            Assert.Equal(join, ChannelKeys.JoinKey(reloaded, channel));
            var entry = store.GetKey(name);
            Assert.Equal(fish?.Key, entry?.Key);
            if (fish != null) { Assert.Equal(fish.Value.Mode, entry!.Mode); Assert.True(entry.Manual); }
        }
        Assert.Equal(FishMode.CBC, store.GetKey("#chan1")!.Mode);
        Assert.Equal(FishMode.ECB, store.GetKey("#chan2")!.Mode);

        var keyFile = File.ReadAllBytes(Path.Combine(_root, "fish-keys-sitea.json"));
        var writes = _vault.Writes;
        Assert.Equal(0, ChannelKeys.Migrate(ConfigManager.Load(), _ => Store()));
        Assert.Equal(keyFile, File.ReadAllBytes(Path.Combine(_root, "fish-keys-sitea.json")));
        Assert.Equal(writes, _vault.Writes);
    }

    [Fact]
    public void A_stored_entry_with_the_same_key_keeps_its_negotiated_state()
    {
        var store = Store();
        store.SetKeyWithAlt("#chan1", "alpha", "alpha-alt", FishMode.CBC);
        var before = File.ReadAllBytes(Path.Combine(_root, "fish-keys-sitea.json"));
        var server = Server(("#chan1", "[ecb:alpha]"));

        Assert.True(ChannelKeys.TryMove(server, server.Irc.Channels[0], store));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_root, "fish-keys-sitea.json")));
        Assert.Equal(FishMode.CBC, store.GetKey("#chan1")!.Mode);
        Assert.Equal("alpha-alt", store.GetKey("#chan1")!.AltKey);
    }

    [Fact]
    public void Settings_win_over_a_different_stored_key_and_the_result_is_manual()
    {
        var store = Store();
        store.SetKey("#chan1", "older", FishMode.ECB, manual: false);
        var server = Server(("#chan1", "[cbc:alpha]"));

        Assert.True(ChannelKeys.TryMove(server, server.Irc.Channels[0], store));
        var entry = Store().GetKey("#chan1")!;
        Assert.Equal("alpha", entry.Key); Assert.Equal(FishMode.CBC, entry.Mode); Assert.True(entry.Manual);
        Assert.False(Store().SetDh1080Keys("#chan1", "dh", "dh-alt", "00", FishMode.CBC));
    }

    [Fact]
    public void A_key_that_cannot_be_verified_stays_in_settings_and_keeps_resolving()
    {
        var server = Server(("#chan1", "[cbc:alpha]"), ("#chan2", "joinkey"));
        var config = new AppConfig { Servers = [server] };
        var store = Store();
        _failProtect = true; _vault.FailWrites = true;

        Assert.Equal(0, ChannelKeys.Migrate(config, _ => store));
        Assert.Equal("[cbc:alpha]", server.Irc.Channels[0].Key);
        Assert.Equal("joinkey", server.Irc.Channels[1].Key);
        Assert.Equal("joinkey", ChannelKeys.JoinKey(server, server.Irc.Channels[1]));
        Assert.Null(ChannelKeys.JoinKey(server, server.Irc.Channels[0]));

        _vault.FailWrites = false; _vault.CorruptWrites = true;
        Assert.Equal(0, ChannelKeys.Migrate(config, _ => store));
        Assert.Equal("joinkey", ChannelKeys.JoinKey(server, server.Irc.Channels[1]));

        _failProtect = false; _vault.CorruptWrites = false;
        Assert.Equal(2, ChannelKeys.Migrate(config, _ => store));
        Assert.Equal("joinkey", ChannelKeys.JoinKey(server, server.Irc.Channels[1]));
        Assert.Equal("alpha", Store().GetKey("#chan1")!.Key);
    }

    [Fact]
    public void An_unavailable_key_store_leaves_that_servers_keys_alone()
    {
        var server = Server(("#chan1", "[cbc:alpha]"));
        Assert.Equal(0, ChannelKeys.Migrate(new AppConfig { Servers = [server] }, _ => throw new IOException("Synthetic")));
        Assert.Equal("[cbc:alpha]", server.Irc.Channels[0].Key);
    }

    [Fact]
    public void Editor_shows_stored_keys_and_changes_only_what_was_edited()
    {
        var server = Server(("#chan1", "[cbc:alpha]"), ("#chan2", "joinkey"), ("#chan3", "[cbc:charlie]"), ("#chan4", "oldjoin"));
        var store = Store();
        ChannelKeys.Migrate(new AppConfig { Servers = [server] }, _ => store);
        var shown = server.Irc.Channels.ToDictionary(c => c.Name, c => ChannelKeys.Display(server, c, store.GetKey), StringComparer.OrdinalIgnoreCase);
        Assert.Equal("[cbc:alpha]", shown["#chan1"]);
        Assert.Equal("joinkey", shown["#chan2"]);
        var keyFile = File.ReadAllBytes(Path.Combine(_root, "fish-keys-sitea.json"));
        var previous = server.Irc.Channels;

        // Untouched lines: nothing is written anywhere.
        server.Irc.Channels = IrcChannelEditor.Parse(string.Join("\n", previous.Select(c => $"{c.Name} {shown[c.Name]}")), previous);
        var writes = _vault.Writes;
        ChannelKeys.Commit(server, previous, shown, store);
        Assert.All(server.Irc.Channels, c => Assert.Equal("", c.Key));
        Assert.Equal(keyFile, File.ReadAllBytes(Path.Combine(_root, "fish-keys-sitea.json")));
        Assert.Equal(writes, _vault.Writes);

        // One changed, one cleared FiSH key, one cleared JOIN key, one new channel.
        previous = server.Irc.Channels;
        server.Irc.Channels = IrcChannelEditor.Parse("#chan1 [ecb:changed]\n#chan2 joinkey\n#chan3\n#chan4\n#chan5 newjoin", previous);
        ChannelKeys.Commit(server, previous, shown, store);
        Assert.All(server.Irc.Channels, c => Assert.Equal("", c.Key));
        Assert.Equal("changed", store.GetKey("#chan1")!.Key);
        Assert.Equal(FishMode.ECB, store.GetKey("#chan1")!.Mode);
        Assert.Null(store.GetKey("#chan3"));
        Assert.Equal("joinkey", CredentialStore.GetChannelKey("sitea", "#chan2"));
        Assert.Null(CredentialStore.GetChannelKey("sitea", "#chan4"));
        Assert.Equal("newjoin", CredentialStore.GetChannelKey("sitea", "#CHAN5"));
    }

    [Fact]
    public void Protected_copy_keeps_channel_keys_that_left_settings()
    {
        var server = Server(("#chan1", "[cbc:alpha]"), ("#chan2", "joinkey"));
        var config = new AppConfig { Servers = [server], ControlApi = new() { Token = Token } };
        var store = Store();
        ChannelKeys.Migrate(config, _ => store);
        var copy = new ConfigSecretCopy(_root, bytes => bytes, bytes => bytes);
        Assert.True(copy.CopyAndVerify(config, (s, c) => ChannelKeys.Display(s, c, store.GetKey)));
        var content = Encoding.UTF8.GetString(Convert.FromBase64String(File.ReadAllText(Path.Combine(_root, "config-secrets.dpapi"))));
        Assert.Contains("[cbc:alpha]", content); Assert.Contains("joinkey", content); Assert.Contains(Token, content);
    }

    // ---- MCP bridge setup ----

    [Fact]
    public void New_bridge_setup_carries_a_scoped_token_without_secret_access()
    {
        var issued = new List<AutomationClientConfig>();
        var bridge = Path.Combine(AppContext.BaseDirectory, "mcp", "GlDrive.Mcp.exe");
        var created = !File.Exists(bridge);
        if (created) { Directory.CreateDirectory(Path.GetDirectoryName(bridge)!); File.WriteAllText(bridge, ""); }
        try
        {
            var vm = new McpSettingsViewModel(new AppConfig(), true, client => { issued.Add(client); return "abc123"; });
            var claude = vm.SnippetForCopy();
            Assert.True(vm.CopiedScoped);
            Assert.Contains("--env GLDRIVE_CONTROL_TOKEN=abc123 fmountr -- ", claude);
            vm.SelectedClient = "Claude Desktop";
            using var json = JsonDocument.Parse(vm.SnippetForCopy());
            Assert.Equal("abc123", json.RootElement.GetProperty("mcpServers").GetProperty("fmountr").GetProperty("env").GetProperty("GLDRIVE_CONTROL_TOKEN").GetString());
            var client = Assert.Single(issued);
            Assert.DoesNotContain("Secrets", client.Scopes);
            Assert.DoesNotContain("LocalFiles", client.Scopes);
            AutomationSecurityConfig.Validate(new() { Clients = [new() { Id = client.Id, Name = client.Name, Scopes = client.Scopes, TokenHash = new string('a', 64) }] });
            Assert.DoesNotContain("GLDRIVE_CONTROL_TOKEN", vm.ClientSnippet);

            var failing = new McpSettingsViewModel(new AppConfig(), true, _ => throw new InvalidOperationException("Synthetic"));
            Assert.Equal(failing.ClientSnippet, failing.SnippetForCopy());
            Assert.False(failing.CopiedScoped);
        }
        finally { if (created) File.Delete(bridge); }
    }

    [Fact]
    public void Scoped_bridge_client_cannot_reach_secrets_and_legacy_setups_are_unchanged()
    {
        var profile = McpSetupService.NewBridgeClient(DateTimeOffset.UtcNow);
        var principal = AutomationAccessController.FromProfile(profile);
        Assert.False(principal.Capabilities.HasFlag(AutomationCapability.Secrets));
        Assert.False(principal.IsLegacy);
        Assert.False(new AutomationSecurityConfig().RequireLegacyApproval);
        Assert.Equal("codex mcp add fmountr -- ", McpSetupService.GetSetup(_root).CodexCommand[..25]);
        Assert.Throws<ArgumentException>(() => McpSetupService.GetSetup(_root, "bad token"));
    }

    // ---- old copies ----

    [Fact]
    public void Old_settings_copies_with_secrets_are_reported_and_left_alone()
    {
        WriteSettings("");
        File.WriteAllText(Path.Combine(_root, "appsettings.json.bak-old"), """{"controlApi":{"token":"abc"}}""");
        File.WriteAllText(Path.Combine(_root, "appsettings.pre-change.json"), """{"servers":[{"irc":{"channels":[{"name":"#chan1","key":"[cbc:alpha]"}]}}]}""");
        File.WriteAllText(Path.Combine(_root, "appsettings.corrupt-20260101-000000.json"), """{"controlApi":{"token":"abc" """);
        File.WriteAllText(Path.Combine(_root, "appsettings.clean.bak"), """{"controlApi":{"token":""},"servers":[{"irc":{"channels":[{"name":"#chan1","key":""}]}}]}""");
        var before = Directory.GetFiles(_root).Select(p => (p, File.ReadAllText(p))).ToArray();

        var found = PlaintextSecretCopies.Scan(_root);
        Assert.Equal(["appsettings.corrupt-20260101-000000.json", "appsettings.json.bak-old", "appsettings.pre-change.json"], found.Order());
        Assert.All(before, file => Assert.Equal(file.Item2, File.ReadAllText(file.p)));

        var problem = Assert.Single(HealthDoctor.Evaluate(new(new AppConfig(), [], [], [], [], PlaintextSecretCopies: found), DateTimeOffset.UtcNow).Problems);
        Assert.Contains("appsettings.json.bak-old", problem.Evidence);
        Assert.Empty(HealthDoctor.Evaluate(new(new AppConfig(), [], [], [], [], PlaintextSecretCopies: []), DateTimeOffset.UtcNow).Problems);
    }
}
