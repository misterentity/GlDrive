using System.IO;
using System.Reflection;
using GlDrive.Config;
using GlDrive.Irc;
using GlDrive.Tls;
using Xunit;

namespace GlDrive.Tests;

/// <summary>The cleartext "+OK" / "+OK *" prefix is attacker-controlled; it must not pick our outgoing cipher mode.</summary>
public sealed class FishModeDowngradeTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Key = "a-shared-fixture-key";
    private const string Plain = "A readable message long enough to score as real text.";
    private readonly string _id = "mode-test-" + Guid.NewGuid().ToString("N");
    private readonly IrcService _service;

    public FishModeDowngradeTests() =>
        _service = new IrcService(new ServerConfig { Id = _id, Irc = new() { FishEnabled = true } },
            new CertificateManager(Path.Combine(Path.GetTempPath(), _id + ".json")));

    private void Receive(string command, string target, string text) =>
        typeof(IrcService).GetMethod(command == "NOTICE" ? "HandleNotice" : "HandlePrivmsg", Private)!
            .Invoke(_service, [IrcMessage.Parse($":user0!u@fixture {command} {target} :{text}")]);

    private void StoreDhKey(FishMode mode) =>
        Assert.True(_service.KeyStore.SetDh1080Keys("user0", Key, "an-alternate-fixture-key", "", mode));

    [Theory]
    [InlineData("PRIVMSG", "+OK x")]
    [InlineData("NOTICE", "+OK x")]
    [InlineData("PRIVMSG", "+OK 0123456789ab")]
    public void UndecryptableEcbPrefixLeavesDhKeyInCbc(string command, string cipher)
    {
        StoreDhKey(FishMode.CBC);
        Receive(command, "me", cipher);
        Assert.Equal(FishMode.CBC, _service.KeyStore.GetKey("user0")!.Mode);
    }

    [Theory]
    [InlineData("PRIVMSG", FishMode.CBC, FishMode.ECB)]
    [InlineData("PRIVMSG", FishMode.ECB, FishMode.CBC)]
    [InlineData("NOTICE", FishMode.CBC, FishMode.ECB)]
    public void MessageThatDecryptsInTheOtherModeSwitchesDhKey(string command, FishMode stored, FishMode peer)
    {
        StoreDhKey(stored);
        Receive(command, "me", FishCipher.Encrypt(Plain, Key, peer));
        Assert.Equal(peer, _service.KeyStore.GetKey("user0")!.Mode);
        Assert.Equal(Plain, _service.GetScrollback("user0").Last().Text);
    }

    [Fact]
    public void AlternateAlphabetKeyThatDecryptsSwitchesDhKey()
    {
        Assert.True(_service.KeyStore.SetDh1080Keys("user0", "the-wrong-primary-key", Key, "", FishMode.CBC));
        Receive("PRIVMSG", "me", FishCipher.Encrypt(Plain, Key, FishMode.ECB));
        var entry = _service.KeyStore.GetKey("user0")!;
        Assert.Equal(FishMode.ECB, entry.Mode);
        Assert.Equal(Key, entry.Key);
    }

    [Theory]
    [InlineData("PRIVMSG")]
    [InlineData("NOTICE")]
    public void ManualKeyNeverSwitches(string command)
    {
        _service.KeyStore.SetKey("user0", Key, FishMode.CBC);
        Receive(command, "me", "+OK x");
        Receive(command, "me", FishCipher.Encrypt(Plain, Key, FishMode.ECB));
        Assert.Equal(FishMode.CBC, _service.KeyStore.GetKey("user0")!.Mode);
        Assert.True(_service.GetScrollback("user0").Last().WasEncrypted);
    }

    [Theory]
    [InlineData("PRIVMSG", true)]
    [InlineData("NOTICE", true)]
    [InlineData("PRIVMSG", false)]
    public void ChannelKeyNeverSwitches(string command, bool manual)
    {
        _service.KeyStore.SetKey("#chan1", Key, FishMode.CBC, manual);
        Receive(command, "#chan1", "+OK x");
        Receive(command, "#chan1", FishCipher.Encrypt(Plain, Key, FishMode.ECB));
        Assert.Equal(FishMode.CBC, _service.KeyStore.GetKey("#chan1")!.Mode);
        var shown = _service.GetScrollback("#chan1").Last();
        Assert.True(shown.WasEncrypted);
        Assert.Equal(Plain, shown.Text);
    }

    public void Dispose()
    {
        _service.Dispose();
        foreach (var name in new[] { $"fish-keys-{_id}.json", $"pm-history-{_id}.json", $"irc-unread-{_id}.dat" })
            try { File.Delete(Path.Combine(ConfigManager.AppDataPath, name)); } catch { }
    }
}
