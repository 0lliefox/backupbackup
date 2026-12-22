namespace BackupBackup.Core.Engine;

/// <summary>Recognises the errors Windows gives when a disk can't read what's on it, rather than when a file is in use or missing.</summary>
internal static class DiskTrouble
{
    private const uint FromWindows = 0x8007;

    // Bad checksum, sector not found, read fault, device not working, timed out, hardware error, input/output error, damaged file, damaged disk.
    private static readonly int[] Codes = [23, 27, 30, 31, 121, 483, 1117, 1392, 1393];

    public static bool IsCause(Exception e) => (uint)e.HResult >> 16 == FromWindows && Codes.Contains(e.HResult & 0xFFFF);
}
