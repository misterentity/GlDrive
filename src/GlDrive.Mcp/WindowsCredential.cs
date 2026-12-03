using System.Runtime.InteropServices;

namespace GlDrive.Mcp;

/// <summary>Reads one generic Windows credential. The bridge never writes or enumerates credentials.</summary>
internal static class WindowsCredential
{
    // Written by the app; keep in step with CredentialStore.ControlTokenTarget.
    internal const string ControlTokenTarget = "GlDrive:control-api:token";
    private const int Generic = 1;

    internal static string? Read(string target)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (!CredReadW(target, Generic, 0, out var handle)) return null;
            try
            {
                var credential = Marshal.PtrToStructure<Credential>(handle);
                return credential.Blob == IntPtr.Zero || credential.BlobSize < 2
                    ? null : Marshal.PtrToStringUni(credential.Blob, (int)credential.BlobSize / 2);
            }
            finally { CredFree(handle); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
