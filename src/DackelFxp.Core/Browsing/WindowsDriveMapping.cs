using System.Runtime.InteropServices;
using System.Text;

namespace DackelFxp.Core.Browsing;

internal static class WindowsDriveMapping
{
    private const uint ConnectionUnavailable = 1201;
    private const uint UsePaused = 1;
    private const uint UseDisconnected = 2;
    private const uint UseNetworkError = 3;

    // Check the redirector's cached status before touching the drive root. A filesystem
    // probe can attempt to reconnect the drive and wait on an offline server.
    public static bool IsDisconnected(string root)
    {
        var drive = root.TrimEnd('\\');
        var result = NetUseGetInfo(null, drive, 1, out var buffer);
        try
        {
            if (result == 0 && buffer != IntPtr.Zero)
            {
                var use = Marshal.PtrToStructure<UseInfo>(buffer);
                if (use.Status is UsePaused or UseDisconnected or UseNetworkError) return true;
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
        }

        // Also covers persistent mappings that are outside the SMB redirector.
        var remote = new StringBuilder(256);
        var length = (uint)remote.Capacity;
        return WNetGetConnection(drive, remote, ref length) == ConnectionUnavailable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UseInfo
    {
        public IntPtr Local;
        public IntPtr Remote;
        public IntPtr Password;
        public uint Status;
        public uint AssignmentType;
        public uint ReferenceCount;
        public uint UseCount;
    }

    [DllImport("netapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint NetUseGetInfo(string? server, string useName, uint level, out IntPtr buffer);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern uint NetApiBufferFree(IntPtr buffer);

    [DllImport("mpr.dll", EntryPoint = "WNetGetConnectionW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint WNetGetConnection(string localName, StringBuilder remoteName, ref uint length);
}
