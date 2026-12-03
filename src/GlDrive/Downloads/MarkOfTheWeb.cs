using System.IO;

namespace GlDrive.Downloads;

/// <summary>
/// Tags a file as having come from the Internet zone, so SmartScreen, Office Protected View and
/// image mounting treat it as untrusted. Apply it to the temporary file BEFORE the rename into
/// place: writing the stream bumps the file's last-write time, and the extraction checkpoints
/// compare that on finished files.
/// </summary>
internal static class MarkOfTheWeb
{
    internal const string StreamSuffix = ":Zone.Identifier";
    private static readonly byte[] InternetZone = "[ZoneTransfer]\r\nZoneId=3\r\n"u8.ToArray();

    /// <summary>Best effort: false on volumes without alternate data streams (FAT, most NAS shares).</summary>
    internal static bool TryApply(string path)
    {
        try
        {
            using var stream = new FileStream(path + StreamSuffix, FileMode.Create, FileAccess.Write,
                FileShare.None, bufferSize: 1);
            stream.Write(InternetZone);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
