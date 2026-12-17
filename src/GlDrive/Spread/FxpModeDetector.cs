using GlDrive.Ftp;

namespace GlDrive.Spread;

public enum FxpMode { PasvPasv, CpsvPasv, PasvCpsv, Relay, SourceCpsvDirect }

public static class FxpModeDetector
{
    // The dual-CPSV pair needs the source to listen and the destination to
    // connect. Never select the probe-and-relay strategy for a race.
    internal static FxpMode RaceMode(bool sourceCpsv, bool destinationCpsv) =>
        (sourceCpsv, destinationCpsv) switch
        {
            (true, true) => FxpMode.SourceCpsvDirect,
            (true, false) => FxpMode.CpsvPasv,
            (false, true) => FxpMode.PasvCpsv,
            _ => FxpMode.PasvPasv
        };

    // Direct transfers have no local byte stream. Allow a large file time to
    // finish at 2 MiB/s. Bound silent peers even for untrusted listing sizes.
    // At the default timeout the old 150s cap cut off every volume above
    // 300 MiB before it could finish at that rate.
    internal static int RaceCompletionSeconds(int configured, long bytes)
    {
        int baseline = configured > 0 ? configured : 60;
        return (int)Math.Clamp(Math.Ceiling(bytes / 2097152d), baseline,
            Math.Min(int.MaxValue, baseline * 5d));
    }

    public static FxpMode Detect(FtpConnectionPool source, FtpConnectionPool dest)
    {
        return (source.UseCpsv, dest.UseCpsv) switch
        {
            (false, false) => FxpMode.PasvPasv,
            (true, false) => FxpMode.CpsvPasv,
            (false, true) => FxpMode.PasvCpsv,
            (true, true) => FxpMode.Relay,
        };
    }
}
