namespace GlDrive.Irc;

internal sealed class IrcConnectTimeouts
{
    public int Count { get; private set; }
    public DateTime FirstUtc { get; private set; }
    private DateTime _lastWarningUtc;

    public bool Record(DateTime nowUtc)
    {
        if (Count++ == 0)
            FirstUtc = nowUtc;
        else if (nowUtc - _lastWarningUtc < TimeSpan.FromHours(1))
            return false;

        _lastWarningUtc = nowUtc;
        return true;
    }

    public void Reset() => Count = 0;
}
