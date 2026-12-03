using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GlDrive.Util;
using Serilog;

namespace GlDrive.Irc;

/// <summary>
/// Per-line encryption for the channel logs in one directory. A random AES-256 key, protected
/// with DPAPI (CurrentUser), lives beside the logs in <c>irc-logs.key</c>; each line is stored as
/// <c>v1:base64(nonce | ciphertext | tag)</c>, so appending stays a plain append. Lines written
/// before this existed are plaintext and are passed through unchanged.
///
/// Nothing here throws: the writer runs on the IRC read loop. When no key can be stored the
/// writer falls back to plaintext, which is what these files always held.
/// </summary>
internal sealed class IrcLogCrypto
{
    internal const string KeyFileName = "irc-logs.key";
    private const string Prefix = "v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const long LoadRetryMs = 5000;

    private static readonly ConcurrentDictionary<string, IrcLogCrypto> Instances = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _keyPath;
    private readonly Func<byte[], byte[]> _protect;
    private readonly Func<byte[], byte[]> _unprotect;
    private readonly object _gate = new();
    private AesGcm? _aes;
    private bool _plaintextFallback;
    private long _nextLoadAt;
    private int _unreadableWarned;

    internal static IrcLogCrypto For(string directory) =>
        Instances.GetOrAdd(Path.GetFullPath(directory), path => new IrcLogCrypto(path));

    internal IrcLogCrypto(string directory, Func<byte[], byte[]>? protect = null, Func<byte[], byte[]>? unprotect = null)
    {
        _keyPath = Path.Combine(directory, KeyFileName);
        _protect = protect ?? (bytes => ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
        _unprotect = unprotect ?? (bytes => ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
    }

    internal static bool IsEncrypted(string line) => line.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The line to append: encrypted, or unchanged when no key could be stored.</summary>
    internal string Encode(string line)
    {
        try
        {
            var plain = Encoding.UTF8.GetBytes(line);
            var packed = new byte[NonceSize + plain.Length + TagSize];
            RandomNumberGenerator.Fill(packed.AsSpan(0, NonceSize));
            lock (_gate)
            {
                if (_aes == null && !_plaintextFallback) LoadOrCreateKey();
                if (_aes == null) return line;
                _aes.Encrypt(packed.AsSpan(0, NonceSize), plain, packed.AsSpan(NonceSize, plain.Length),
                    packed.AsSpan(NonceSize + plain.Length));
            }
            return Prefix + Convert.ToBase64String(packed);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "IRC log line could not be encrypted; written as before");
            return line;
        }
    }

    /// <summary>The readable line, or null for an encrypted line this key cannot open.</summary>
    internal string? Decode(string line)
    {
        if (!IsEncrypted(line)) return line;
        try
        {
            var packed = Convert.FromBase64String(line[Prefix.Length..]);
            if (packed.Length < NonceSize + TagSize) return null;
            var plain = new byte[packed.Length - NonceSize - TagSize];
            lock (_gate)
            {
                if (_aes == null) TryLoadKey();
                if (_aes == null) return Unreadable();
                _aes.Decrypt(packed.AsSpan(0, NonceSize), packed.AsSpan(NonceSize, plain.Length),
                    packed.AsSpan(NonceSize + plain.Length), plain);
            }
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return Unreadable();
        }
    }

    private string? Unreadable()
    {
        if (Interlocked.Exchange(ref _unreadableWarned, 1) == 0)
            Log.Warning("IRC channel log lines written under a different or missing log key cannot be read and are skipped");
        return null;
    }

    // Readers never create a key; a reader that started before the writer looks again later.
    private void TryLoadKey()
    {
        var now = Environment.TickCount64;
        if (now < _nextLoadAt) return;
        _nextLoadAt = now + LoadRetryMs;
        try
        {
            if (File.Exists(_keyPath)) Use(_unprotect(File.ReadAllBytes(_keyPath)));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "IRC log key could not be read");
        }
    }

    private void LoadOrCreateKey()
    {
        try
        {
            if (File.Exists(_keyPath))
            {
                try { Use(_unprotect(File.ReadAllBytes(_keyPath))); return; }
                catch (Exception ex)
                {
                    // Logging carries on under a new key; the old file is kept in case it is recoverable.
                    Log.Warning("IRC log key is unreadable ({Reason}); a new key is used and older encrypted lines are skipped",
                        ex.GetType().Name);
                    try { File.Move(_keyPath, _keyPath + ".unreadable", overwrite: true); }
                    catch (Exception moveError) { Log.Debug(moveError, "IRC log key could not be set aside"); }
                }
            }

            var key = RandomNumberGenerator.GetBytes(32);
            Directory.CreateDirectory(Path.GetDirectoryName(_keyPath)!);
            SecureFile.WriteAllBytesRestricted(_keyPath, _protect(key));
            // Only a key that reads back from disk may encrypt anything.
            var stored = _unprotect(File.ReadAllBytes(_keyPath));
            if (!CryptographicOperations.FixedTimeEquals(stored, key))
                throw new IOException("IRC log key verification failed");
            Use(key);
        }
        catch (Exception ex)
        {
            _plaintextFallback = true;
            Log.Warning("IRC log key could not be stored ({Reason}); channel logs stay in plaintext until restart",
                ex.GetType().Name);
        }
    }

    private void Use(byte[] key)
    {
        if (key.Length != 32) throw new CryptographicException("IRC log key has the wrong length");
        _aes = new AesGcm(key, TagSize);
        CryptographicOperations.ZeroMemory(key);
    }
}
