using System.Text.RegularExpressions;
using GlDrive.Config;
using Serilog;

namespace GlDrive.Irc;

/// <summary>
/// The settings field <c>irc.channels[].key</c> held either a FiSH key in brackets or a plain
/// JOIN key. Both now live in protected stores (the server's FishKeyStore, Credential Manager).
/// A value still present in settings is one that has not been moved yet and stays authoritative.
/// </summary>
internal static class ChannelKeys
{
    /// <summary>[cbc:key], [ecb:key] or [key]; null for a plain JOIN key.</summary>
    internal static (string Key, FishMode Mode)? ParseFish(string value, FishMode defaultMode)
    {
        var explicitMode = Regex.Match(value, @"^\[(cbc|ecb):(.+)\]$", RegexOptions.IgnoreCase);
        if (explicitMode.Success)
            return (explicitMode.Groups[2].Value,
                explicitMode.Groups[1].Value.Equals("cbc", StringComparison.OrdinalIgnoreCase) ? FishMode.CBC : FishMode.ECB);
        return value.StartsWith('[') && value.EndsWith(']') && value.Length > 2 ? (value[1..^1], defaultMode) : null;
    }

    internal static string Format(FishKeyEntry entry) => $"[{(entry.Mode == FishMode.CBC ? "cbc" : "ecb")}:{entry.Key}]";

    /// <summary>The key in the form the settings field used, for editors, backups and inventories.</summary>
    internal static string Display(ServerConfig server, IrcChannelConfig channel, Func<string, FishKeyEntry?>? fishKey)
    {
        if (!string.IsNullOrEmpty(channel.Key)) return channel.Key;
        if (CredentialStore.GetChannelKey(server.Id, channel.Name) is { Length: > 0 } joinKey) return joinKey;
        return fishKey?.Invoke(channel.Name) is { Key.Length: > 0 } entry ? Format(entry) : "";
    }

    /// <summary>The JOIN key of a channel whose settings field carries no FiSH key.</summary>
    internal static string? JoinKey(ServerConfig server, IrcChannelConfig channel) =>
        string.IsNullOrEmpty(channel.Key) ? CredentialStore.GetChannelKey(server.Id, channel.Name)
        : ParseFish(channel.Key, server.Irc.FishMode) == null ? channel.Key : null;

    /// <summary>
    /// Moves one channel's key out of settings. The field is cleared only after the protected
    /// store returned the same key; otherwise it is left untouched and keeps working.
    /// </summary>
    internal static bool TryMove(ServerConfig server, IrcChannelConfig channel, FishKeyStore store)
    {
        if (string.IsNullOrEmpty(channel.Key) || string.IsNullOrWhiteSpace(channel.Name)) return false;
        try
        {
            if (ParseFish(channel.Key, server.Irc.FishMode) is { } fish)
            {
                // Every join used to re-apply this key, so settings win over a different stored one.
                // A stored entry that already carries it keeps its negotiated mode and alphabet.
                if (!store.HoldsPersisted(channel.Name, fish.Key) &&
                    (string.IsNullOrWhiteSpace(fish.Key) || !store.TryImportVerified(channel.Name,
                        new FishKeyEntry { Key = fish.Key, Mode = fish.Mode, Manual = true }, replaceExisting: true) ||
                     !store.HoldsPersisted(channel.Name, fish.Key)))
                    return false;
                CredentialStore.DeleteChannelKey(server.Id, channel.Name);
            }
            else if (!CredentialStore.TrySaveChannelKey(server.Id, channel.Name, channel.Key)) return false;
            channel.Key = "";
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning("A channel key could not be moved to protected storage ({ErrorType}); it stays in settings", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>Per-channel and repeatable. Returns how many settings fields were cleared.</summary>
    internal static int Migrate(AppConfig config, Func<string, FishKeyStore> storeFor)
    {
        var moved = 0;
        foreach (var server in config.Servers)
        {
            var pending = server.Irc.Channels.Where(c => !string.IsNullOrEmpty(c.Key)).ToArray();
            if (pending.Length == 0 || string.IsNullOrWhiteSpace(server.Id)) continue;
            FishKeyStore store;
            try { store = storeFor(server.Id); }
            catch (Exception ex)
            {
                Log.Warning("FiSH storage for a server was unavailable ({ErrorType}); its channel keys stay in settings", ex.GetType().Name);
                continue;
            }
            var before = moved;
            foreach (var channel in pending)
                if (TryMove(server, channel, store)) moved++;
            if (moved - before < pending.Length)
                Log.Warning("{Count} channel keys on {Server} could not be verified in protected storage and stay in settings",
                    pending.Length - (moved - before), server.Name);
        }
        return moved;
    }

    /// <summary>
    /// Applies an edited channel list. <paramref name="shown"/> is what the editor displayed, so
    /// an untouched line changes nothing and an emptied one removes the stored key.
    /// </summary>
    internal static void Commit(ServerConfig server, IReadOnlyList<IrcChannelConfig> previous,
        IReadOnlyDictionary<string, string> shown, FishKeyStore store)
    {
        foreach (var channel in server.Irc.Channels)
        {
            var displayed = shown.GetValueOrDefault(channel.Name, "");
            var legacy = previous.FirstOrDefault(c => c.Name.Equals(channel.Name, StringComparison.OrdinalIgnoreCase))?.Key ?? "";
            if (channel.Key == displayed && legacy.Length == 0) { channel.Key = ""; continue; }
            if (channel.Key.Length > 0) { TryMove(server, channel, store); continue; }
            if (displayed.Length == 0) continue;
            CredentialStore.DeleteChannelKey(server.Id, channel.Name);
            if (ParseFish(displayed, server.Irc.FishMode) != null) store.RemoveKey(channel.Name);
        }
    }
}
