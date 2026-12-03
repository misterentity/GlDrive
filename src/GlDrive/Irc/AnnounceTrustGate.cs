using Serilog;

namespace GlDrive.Irc;

/// <summary>
/// Decides whether a channel line that already parsed as an announce (or a request event) may
/// act. A channel with a FiSH key has a shared secret: a plaintext line there comes from someone
/// without it. Until <c>irc.requireEncryptedAnnounces</c> is set that is only reported, because a
/// sitebot that really posts in the clear on a keyed channel must keep working.
/// </summary>
public sealed class AnnounceTrustGate
{
    private readonly string _serverId;
    private readonly Func<string, bool> _channelIsKeyed;
    private readonly Func<bool> _requireEncrypted;
    private readonly Action<string>? _alert;
    private readonly Func<DateTime> _utcNow;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ChannelState> _channels = new(StringComparer.OrdinalIgnoreCase);
    private bool _alerted;

    private sealed class ChannelState
    {
        public long Plaintext;
        public DateOnly PlaintextReported;
        public DateOnly EncryptedReported;
        public bool UnauthenticatedReported;
    }

    /// <param name="channelIsKeyed">True when incoming lines on the channel are FiSH-decrypted.</param>
    /// <param name="alert">Raised once per server for the first unauthenticated announce channel.</param>
    public AnnounceTrustGate(string serverId, Func<string, bool> channelIsKeyed, Func<bool> requireEncrypted,
        Action<string>? alert = null, Func<DateTime>? utcNow = null)
    {
        _serverId = serverId;
        _channelIsKeyed = channelIsKeyed;
        _requireEncrypted = requireEncrypted;
        _alert = alert;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Plaintext announce-shaped lines seen on keyed channels (dropped or, in observe mode, let through).</summary>
    public long PlaintextOnKeyedChannels
    {
        get { lock (_lock) return _channels.Values.Sum(c => c.Plaintext); }
    }

    /// <summary>
    /// Whether a line's sender is authenticated, for telemetry that feeds the agent. No logging
    /// or counting. A plaintext line on a keyed channel counts until enforcement is switched on,
    /// matching what <see cref="Admit"/> lets through.
    /// </summary>
    public bool IsAuthenticated(string channel, bool wasEncrypted, bool senderConfigured)
    {
        try
        {
            if (senderConfigured) return true;
            if (!_channelIsKeyed(channel)) return false;
            return wasEncrypted || !_requireEncrypted();
        }
        catch { return true; }
    }

    /// <summary>False when the line must be ignored. Never throws: it runs on the IRC read loop.</summary>
    public bool Admit(string channel, bool wasEncrypted, bool senderConfigured)
    {
        try { return AdmitCore(channel, wasEncrypted, senderConfigured); }
        catch (Exception ex)
        {
            Log.Debug(ex, "Announce trust check failed for {Server}; line admitted", _serverId);
            return true;
        }
    }

    private bool AdmitCore(string channel, bool wasEncrypted, bool senderConfigured)
    {
        var keyed = _channelIsKeyed(channel);
        var today = DateOnly.FromDateTime(_utcNow());
        if (!keyed)
        {
            if (senderConfigured) return true;
            bool raise;
            lock (_lock)
            {
                var state = State(channel);
                if (state.UnauthenticatedReported) return true;
                state.UnauthenticatedReported = true;
                raise = !_alerted;
                _alerted = true;
            }
            Log.Warning("IRC {Server}: announces on {Channel} are unauthenticated — the channel has no FiSH key and no " +
                        "trusted bot nick, so any member can trigger a race, wishlist download or request fill",
                _serverId, channel);
            // Channel names stay out of the alert inbox, as for mentions.
            if (raise)
                _alert?.Invoke("An announce channel has no FiSH key and no trusted bot nick; any channel member can " +
                               "trigger races and downloads. The log names the channel.");
            return true;
        }

        if (wasEncrypted)
        {
            lock (_lock)
            {
                var state = State(channel);
                if (state.EncryptedReported == today) return true;
                state.EncryptedReported = today;
            }
            Log.Information("IRC {Server}: announces on keyed channel {Channel} arrive FiSH-encrypted", _serverId, channel);
            return true;
        }

        var enforce = _requireEncrypted();
        long count;
        bool report;
        lock (_lock)
        {
            var state = State(channel);
            count = ++state.Plaintext;
            report = state.PlaintextReported != today;
            state.PlaintextReported = today;
        }
        if (report)
        {
            if (enforce)
                Log.Warning("IRC {Server}: dropped plaintext announce on keyed channel {Channel} ({Count} so far) — " +
                            "the sender does not hold the channel key", _serverId, channel, count);
            else
                Log.Warning("IRC {Server}: would have dropped plaintext announce on keyed channel {Channel} ({Count} so far) — " +
                            "set irc.requireEncryptedAnnounces to enforce", _serverId, channel, count);
        }
        return !enforce;
    }

    private ChannelState State(string channel)
    {
        if (!_channels.TryGetValue(channel, out var state)) _channels[channel] = state = new ChannelState();
        return state;
    }
}
