using System.Collections.Concurrent;
using System.IO;
using GlDrive.Config;
using Serilog;

namespace GlDrive.Irc;

/// <summary>
/// Persistent per-server IRC channel log. Writes files at
/// %AppData%\GlDrive\irc-logs\{serverId}-{yyyy-MM-dd}.log with one line per
/// message. Used by AI Setup and IrcPatternDetector to survive restarts.
///
/// Line format: HH:mm:ss\t{channel}\t{nick}\t{text}, encrypted per line at rest
/// (<see cref="IrcLogCrypto"/>). Files from before that hold plaintext lines, and a file
/// may hold both; every reader goes through <c>TryParseLine</c>
/// or <see cref="ReadRecent"/>, which accept either.
///
/// Only real channel messages (#channel target, Normal/Notice type) are logged.
/// PMs and system messages are skipped to keep the log focused on announces
/// and chat that matters for site config detection.
/// </summary>
public static class IrcLogStore
{
    private static readonly ConcurrentDictionary<string, object> _writeLocks = new();
    private const int RetentionDays = 30;
    private const int MaxLineLength = 2000;

    private static string LogFolder => Path.Combine(ConfigManager.AppDataPath, "irc-logs");

    private static string GetLogPath(string serverId, DateTime date) =>
        Path.Combine(LogFolder, $"{Sanitize(serverId)}-{date:yyyy-MM-dd}.log");

    /// <summary>
    /// Append a single IRC channel message to the server's log file. Safe to
    /// call from any thread. Silently drops lines if writing fails — must not
    /// break the IRC pipeline.
    /// </summary>
    public static void Append(string serverId, string channel, string nick, string text)
    {
        if (string.IsNullOrEmpty(serverId) || string.IsNullOrEmpty(channel)) return;
        if (!IsChannelName(channel)) return; // channel only, no PMs
        if (string.IsNullOrEmpty(text)) return;

        try
        {
            Directory.CreateDirectory(LogFolder);
            var path = GetLogPath(serverId, DateTime.Now);

            // Clean any control chars and clamp length
            var safeText = Sanitize(text);
            if (safeText.Length > MaxLineLength) safeText = safeText[..MaxLineLength];

            var line = IrcLogCrypto.For(LogFolder).Encode($"{DateTime.Now:HH:mm:ss}\t{channel}\t{nick}\t{safeText}");

            var gate = _writeLocks.GetOrAdd(serverId, _ => new object());
            lock (gate)
            {
                GlDrive.Util.LogFileRetry.Append(() => File.AppendAllText(path, line + Environment.NewLine));
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "IrcLogStore: append failed for {Server} on {Channel}", serverId, channel);
        }
    }

    /// <summary>
    /// Read the most recent <paramref name="maxLines"/> channel messages for a
    /// server, pulled from today and yesterday's files if needed. Returns them
    /// in chronological order (oldest first).
    /// </summary>
    public static List<string> ReadRecent(string serverId, int maxLines = 100)
    {
        var results = new List<string>();
        try
        {
            var today = GetLogPath(serverId, DateTime.Now);
            var yesterday = GetLogPath(serverId, DateTime.Now.AddDays(-1));

            var raw = new List<string>();
            if (File.Exists(yesterday))
                raw.AddRange(SafeReadAllLines(yesterday));
            if (File.Exists(today))
                raw.AddRange(SafeReadAllLines(today));

            // Newest first, so only the lines that are returned get decrypted.
            var crypto = IrcLogCrypto.For(LogFolder);
            for (var i = raw.Count - 1; i >= 0 && results.Count < maxLines; i--)
                if (crypto.Decode(raw[i]) is { } line) results.Add(line);
            results.Reverse();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "IrcLogStore: read failed for {Server}", serverId);
        }
        return results;
    }

    /// <summary>
    /// True for any IRC channel prefix (#, &amp;, !, +) — matches IrcService.IsChannel,
    /// not just '#', so e.g. &amp;-channels get logged too.
    /// </summary>
    public static bool IsChannelName(string target) =>
        target.Length > 0 && (target[0] == '#' || target[0] == '&' || target[0] == '!' || target[0] == '+');

    /// <summary>
    /// Like <see cref="ReadRecent"/> but parsed, with full timestamps reconstructed
    /// from each file's date. Malformed lines are skipped. Chronological order.
    /// Used to seed the in-memory scrollback at IrcService startup.
    /// </summary>
    public static List<(DateTime Timestamp, string Channel, string Nick, string Text)> ReadRecentEntries(
        string serverId, int maxLines = 100)
    {
        var results = new List<(DateTime, string, string, string)>();
        try
        {
            var crypto = IrcLogCrypto.For(LogFolder);
            foreach (var date in new[] { DateTime.Now, DateTime.Now.AddDays(-1) })
            {
                var path = GetLogPath(serverId, date);
                if (!File.Exists(path)) continue;
                var lines = SafeReadAllLines(path);
                for (var i = lines.Count - 1; i >= 0 && results.Count < maxLines; i--)
                    if (TryParseLine(lines[i], date.Date, crypto, out var entry)) results.Add(entry);
            }
            results.Reverse();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "IrcLogStore: parsed read failed for {Server}", serverId);
        }
        return results;
    }

    /// <summary>
    /// Parses one stored log line (encrypted, or plaintext "HH:mm:ss\t#channel\tnick\ttext")
    /// from the app's own log folder against the file's date.
    /// </summary>
    public static bool TryParseLine(string line, DateTime fileDate,
        out (DateTime Timestamp, string Channel, string Nick, string Text) entry)
    {
        entry = default;
        // Old plaintext lines need no key, so the log folder is only resolved for encrypted ones.
        return TryParseLine(line, fileDate, IrcLogCrypto.IsEncrypted(line) ? IrcLogCrypto.For(LogFolder) : null, out entry);
    }

    internal static bool TryParseLine(string line, DateTime fileDate, IrcLogCrypto? crypto,
        out (DateTime Timestamp, string Channel, string Nick, string Text) entry)
    {
        entry = default;
        if (crypto != null)
        {
            if (crypto.Decode(line) is not { } decoded) return false;
            line = decoded;
        }
        var parts = line.Split('\t', 4);
        if (parts.Length < 4) return false;
        if (!TimeSpan.TryParseExact(parts[0], @"hh\:mm\:ss", null, out var time)) return false;
        var channel = parts[1];
        if (!IsChannelName(channel)) return false;
        entry = (fileDate.Date + time, channel, parts[2], parts[3]);
        return true;
    }

    /// <summary>
    /// Delete log files older than <see cref="RetentionDays"/> days. Called on
    /// app startup or lazily; must not throw on failure.
    /// </summary>
    public static void PruneOld()
    {
        try
        {
            if (!Directory.Exists(LogFolder)) return;
            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            foreach (var file in Directory.EnumerateFiles(LogFolder, "*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                        File.Delete(file);
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "IrcLogStore: prune failed");
        }
    }

    private static List<string> SafeReadAllLines(string path)
    {
        // Share append/delete access with live writers and retention.
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line) lines.Add(line);
            return lines;
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static string Sanitize(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var sb = new System.Text.StringBuilder(input.Length);
        foreach (var c in input)
        {
            if (c == '\t' || c == '\n' || c == '\r') sb.Append(' ');
            else if (c >= 32 || c == 0x03 /* mIRC color */) sb.Append(c);
        }
        return sb.ToString();
    }
}
