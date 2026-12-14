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
    // finish at 2 MiB/s, reserving setup time within the existing 3x ceiling.
    internal static int RaceCompletionSeconds(int configured, long bytes)
    {
        int baseline = configured > 0 ? configured : 60;
        return (int)Math.Clamp(Math.Ceiling(bytes / 2097152d), baseline,
            Math.Min(int.MaxValue, baseline * 2.5));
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
