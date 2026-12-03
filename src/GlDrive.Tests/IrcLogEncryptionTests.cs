using System.IO;
using System.Security.Cryptography;
using GlDrive.Config;
using GlDrive.Irc;
using Xunit;

namespace GlDrive.Tests;

public sealed class IrcLogEncryptionTests : IDisposable
{
    private const string Line = "12:34:56\t#chan1\tuser0\tExample.Release.2026-GRP är här";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gldrive-irclog-" + Guid.NewGuid().ToString("N"));
    private readonly string _serverId = "enc" + Guid.NewGuid().ToString("N")[..8];

    public IrcLogEncryptionTests() => Directory.CreateDirectory(_root);

    private string LogPath(string directory, string serverId, int daysAgo = 0) =>
        Path.Combine(directory, $"{serverId}-{DateTime.Today.AddDays(-daysAgo):yyyy-MM-dd}.log");

    private static string StoreFolder => Path.Combine(ConfigManager.AppDataPath, "irc-logs");

    [Fact]
    public void LineRoundTripsAndTheKeyIsReadBackFromDisk()
    {
        var stored = new IrcLogCrypto(_root).Encode(Line);
        Assert.StartsWith("v1:", stored);
        Assert.DoesNotContain("Example", stored);
        Assert.DoesNotContain('\t', stored);
        Assert.NotEqual(stored, new IrcLogCrypto(_root).Encode(Line));

        // A second instance has only the key file to go on.
        Assert.Equal(Line, new IrcLogCrypto(_root).Decode(stored));
        var keyFile = File.ReadAllBytes(Path.Combine(_root, IrcLogCrypto.KeyFileName));
        Assert.Equal(32, ProtectedData.Unprotect(keyFile, null, DataProtectionScope.CurrentUser).Length);
    }

    [Fact]
    public void PlaintextLinesPassThroughWithoutCreatingAKey()
    {
        Assert.Equal(Line, new IrcLogCrypto(_root).Decode(Line));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public void ReadersNeverCreateAKey()
    {
        var other = Path.Combine(_root, "other");
        var stored = new IrcLogCrypto(other).Encode(Line);
        Assert.Null(new IrcLogCrypto(_root).Decode(stored));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData("v1:")]
    [InlineData("v1:not base64!")]
    [InlineData("v1:AAAA")]
    public void DamagedLinesAreSkippedNotThrown(string stored)
    {
        var crypto = new IrcLogCrypto(_root);
        crypto.Encode(Line);
        Assert.Null(crypto.Decode(stored));
        Assert.False(IrcLogStore.TryParseLine(stored, DateTime.Today, crypto, out _));
    }

    [Fact]
    public void AppendEncryptsAndReadersSeeOldPlaintextAndNewLinesInOneFile()
    {
        Directory.CreateDirectory(StoreFolder);
        var path = LogPath(StoreFolder, _serverId);
        File.WriteAllText(path, "00:00:01\t#chan1\tuser0\told plaintext line" + Environment.NewLine);

        IrcLogStore.Append(_serverId, "#chan1", "user1", "new secret line");

        var raw = File.ReadAllLines(path);
        Assert.Equal(2, raw.Length);
        Assert.Equal("00:00:01\t#chan1\tuser0\told plaintext line", raw[0]);
        Assert.StartsWith("v1:", raw[1]);
        Assert.DoesNotContain("secret", raw[1]);

        var recent = IrcLogStore.ReadRecent(_serverId);
        Assert.Equal(2, recent.Count);
        Assert.Equal(raw[0], recent[0]);
        Assert.EndsWith("\t#chan1\tuser1\tnew secret line", recent[1]);

        Assert.Equal(new[] { "old plaintext line", "new secret line" },
            IrcLogStore.ReadRecentEntries(_serverId).Select(e => e.Text));
        Assert.True(IrcLogStore.TryParseLine(raw[1], DateTime.Today, out var entry));
        Assert.Equal(("#chan1", "user1", "new secret line"), (entry.Channel, entry.Nick, entry.Text));
        Assert.Equal(["new secret line"], IrcLogStore.ReadRecent(_serverId, 1).Select(l => l.Split('\t')[3]));
    }

    [Fact]
    public void LinesWrittenUnderAnotherKeyAreSkippedAndLoggingContinues()
    {
        var first = new IrcLogCrypto(_root);
        var old = first.Encode(Line);
        File.Delete(Path.Combine(_root, IrcLogCrypto.KeyFileName));

        var second = new IrcLogCrypto(_root);
        var fresh = second.Encode("13:00:00\t#chan1\tuser0\tafter the key was lost");
        Assert.StartsWith("v1:", fresh);
        Assert.Null(second.Decode(old));
        Assert.Null(second.Decode(old));
        Assert.Equal("13:00:00\t#chan1\tuser0\tafter the key was lost", second.Decode(fresh));
        Assert.False(IrcLogStore.TryParseLine(old, DateTime.Today, second, out _));
    }

    [Fact]
    public void UnreadableKeyFileIsSetAsideAndANewKeyIsUsed()
    {
        var keyPath = Path.Combine(_root, IrcLogCrypto.KeyFileName);
        File.WriteAllBytes(keyPath, [1, 2, 3, 4]);

        var crypto = new IrcLogCrypto(_root);
        var stored = crypto.Encode(Line);

        Assert.StartsWith("v1:", stored);
        Assert.Equal(Line, new IrcLogCrypto(_root).Decode(stored));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(keyPath + ".unreadable"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhenNoKeyCanBeStoredTheLogStaysPlaintext(bool protectFails)
    {
        // Either the key cannot be protected, or what was stored does not read back.
        var crypto = new IrcLogCrypto(_root,
            protect: bytes => protectFails ? throw new CryptographicException() : bytes,
            unprotect: _ => new byte[32]);
        Assert.Equal(Line, crypto.Encode(Line));
        Assert.Equal(Line, crypto.Encode(Line));
        Assert.Equal(Line, crypto.Decode(Line));
    }

    [Fact]
    public async Task SearchReadsEncryptedPlaintextAndForeignKeyLinesInOneFile()
    {
        var foreign = new IrcLogCrypto(Path.Combine(_root, "foreign")).Encode("11:00:00\t#chan1\tuser0\texample foreign");
        var crypto = IrcLogCrypto.For(_root);
        File.WriteAllLines(LogPath(_root, "fixture"),
        [
            "10:00:00\t#chan1\tuser0\texample plaintext",
            foreign,
            crypto.Encode("12:00:00\t#chan1\tuser1\texample encrypted"),
            crypto.Encode("12:30:00\t#chan1\tuser1\tnothing to see"),
        ]);
        File.WriteAllLines(LogPath(_root, "fixture", 1), [crypto.Encode("09:00:00\t#chan2\tuser2\tEXAMPLE yesterday")]);

        var result = await IrcLogSearch.SearchAsync(_root, "fixture", "example", false);

        Assert.Equal("complete", result.Status);
        Assert.Equal(new[] { "example encrypted", "example plaintext", "EXAMPLE yesterday" }, result.Matches.Select(m => m.Text));
        Assert.Equal(DateTime.Today.AddDays(-1).AddHours(9), result.Matches[^1].Timestamp);
    }

    [Fact]
    public async Task SearchHandlesAnEncryptedLineOfMaximumLength()
    {
        var crypto = IrcLogCrypto.For(_root);
        var text = "example " + new string('é', 1990);
        File.WriteAllLines(LogPath(_root, "fixture"), [crypto.Encode("12:00:00\t#chan1\tuser0\t" + text)]);
        var result = await IrcLogSearch.SearchAsync(_root, "fixture", "^example", false);
        Assert.Equal("complete", result.Status);
        Assert.Equal(text, Assert.Single(result.Matches).Text);
    }

    [Fact]
    public async Task SearchStreamsThroughDaysOfEncryptedLogsInsideItsBudget()
    {
        // A full month (180k lines, 17 MB of text) measured 0.8 s in Release against the 2 s
        // budget; five days keeps this test far from that budget on a loaded machine.
        var crypto = IrcLogCrypto.For(_root);
        for (var day = 0; day < 5; day++)
            File.WriteAllLines(LogPath(_root, "fixture", day), Enumerable.Range(0, 6000).Select(i => crypto.Encode(
                $"{TimeSpan.FromSeconds(i * 14):hh\\:mm\\:ss}\t#chan1\tbot0\t[ NEW ] in [ TV ] Synthetic.Show.S01E{i % 100:00}.1080p.WEB.h264-GRP{(i == 4242 ? " needle" : "")}")));

        var result = await IrcLogSearch.SearchAsync(_root, "fixture", "needle", false);

        Assert.Equal("complete", result.Status);
        Assert.Equal(5, result.Matches.Count);
        Assert.Equal(5, result.FilesRead);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
        try { File.Delete(LogPath(StoreFolder, _serverId)); } catch { }
    }
}
