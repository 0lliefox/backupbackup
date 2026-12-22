using System.Runtime.InteropServices;
using System.Text;
using BackupBackup.Core.Storage;
using Microsoft.Win32.SafeHandles;

namespace BackupBackup.App.Windows;

/// <param name="Root">For example "E:\".</param>
/// <param name="IsUsb">Whether it's plugged in by USB, as a backup drive usually is.</param>
/// <param name="IsRemovable">Whether Windows expects it to be taken out, such as a card in a built-in slot, which isn't USB.</param>
internal sealed record BackupDrive(string Root, string Name, string Serial, string Format, long Size, long Free, bool IsUsb, bool IsRemovable, IReadOnlyList<BackupStore> Backups)
{
    public bool IsFitted => !IsUsb && !IsRemovable;

    /// <summary>FAT32 can't hold files of 4 GB or more.</summary>
    public long? LargestFile => Format.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) ? uint.MaxValue : null;
}

/// <summary>Finds drives a backup could go on, and removes them safely.</summary>
internal static class Drives
{
    private const uint QueryStorageProperty = 0x2D1400;
    private const uint GetDeviceNumber = 0x2D1080;
    private const int BusUsb = 7;
    private const byte SeekPenalty = 7;

    public static IReadOnlyList<BackupDrive> List()
    {
        var drives = new List<BackupDrive>();
        var windowsDrive = Path.GetPathRoot(Environment.SystemDirectory);
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady
                    || drive.Name.Equals(windowsDrive, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = drive.VolumeLabel is { Length: > 0 } label ? label : "Drive";
                drives.Add(new BackupDrive(
                    drive.Name, $"{name} ({drive.Name.TrimEnd('\\')})", Serial(drive.Name), drive.DriveFormat,
                    drive.TotalSize, drive.AvailableFreeSpace, IsUsb(drive.Name), drive.DriveType == DriveType.Removable, BackupStore.FindAll(drive.Name)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Being plugged in or taken out right now. The next look will settle it.
            }
        }

        return drives.OrderByDescending(d => d.IsUsb).ThenBy(d => d.Root, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Does what "Safely remove hardware" does. Returns false if Windows says something is still using the drive.</summary>
    public static bool TryRemove(string root)
    {
        try
        {
            using var volume = OpenVolume(root);
            var number = new DeviceNumber();
            if (volume.IsInvalid || !DeviceIoControl(volume, GetDeviceNumber, 0, 0, ref number, Marshal.SizeOf<DeviceNumber>(), out _, 0))
            {
                Log.Write("Couldn't remove the drive: Windows didn't say which disk it's on");
                return false;
            }

            volume.Dispose();
            if (FindDisk(number.Number) is not { } disk || CM_Get_Parent(out var parent, disk, 0) != 0)
            {
                Log.Write($"Couldn't remove the drive: disk {number.Number} wasn't found");
                return false;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var veto = new char[260];
                var result = CM_Request_Device_EjectW(parent, out var reason, veto, veto.Length, 0);
                if (result == 0 && reason == 0)
                {
                    return true;
                }

                Log.Write($"Windows wouldn't remove {DeviceName(parent)}: result {result}, reason {reason}, {new string(veto).TrimEnd('\0')}");

                Thread.Sleep(700);
            }
        }
        catch (Exception e) when (e is ExternalException or IOException)
        {
            Log.Write("Couldn't remove the drive", e);
        }

        return false;
    }

    private static string DeviceName(uint instance)
    {
        var name = new char[260];
        return CM_Get_Device_IDW(instance, name, name.Length, 0) == 0 ? new string(name).TrimEnd('\0') : "the drive";
    }

    private static string Serial(string root)
    {
        return GetVolumeInformationW(root, null, 0, out var serial, out _, out _, null, 0) ? serial.ToString("X8") : "";
    }

    private static bool IsUsb(string root)
    {
        using var volume = OpenVolume(root);
        if (volume.IsInvalid)
        {
            return false;
        }

        var query = new byte[12];
        var answer = new byte[1024];
        return DeviceIoControl(volume, QueryStorageProperty, query, query.Length, answer, answer.Length, out var length, 0)
            && length >= 32 && BitConverter.ToInt32(answer, 28) == BusUsb;
    }

    /// <summary>Whether a disk has to move to reach each file, as a hard disk does and an SSD doesn't. Null if Windows doesn't know.</summary>
    public static bool? IsSpinning(string root)
    {
        using var volume = OpenVolume(root);
        if (volume.IsInvalid)
        {
            return null;
        }

        var query = new byte[12];
        query[0] = SeekPenalty;
        var answer = new byte[12];
        return DeviceIoControl(volume, QueryStorageProperty, query, query.Length, answer, answer.Length, out var length, 0) && length >= 9 ? answer[8] != 0 : null;
    }

    private static SafeFileHandle OpenVolume(string root) =>
        CreateFileW($@"\\.\{root.TrimEnd('\\')}", 0, 3, 0, 3, 0, 0);

    /// <summary>Goes through the connected disks to find the one with this number.</summary>
    private static uint? FindDisk(int number)
    {
        var diskInterface = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
        var devices = SetupDiGetClassDevsW(ref diskInterface, 0, 0, 0x12);
        if (devices == -1)
        {
            return null;
        }

        try
        {
            var found = new DeviceInterface { Size = Marshal.SizeOf<DeviceInterface>() };
            for (var n = 0; SetupDiEnumDeviceInterfaces(devices, 0, ref diskInterface, n, ref found); n++)
            {
                var info = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
                SetupDiGetDeviceInterfaceDetailW(devices, ref found, 0, 0, out var needed, 0);
                var detail = Marshal.AllocHGlobal(needed);
                try
                {
                    Marshal.WriteInt32(detail, 8);
                    if (!SetupDiGetDeviceInterfaceDetailW(devices, ref found, detail, needed, out _, ref info))
                    {
                        continue;
                    }

                    using var disk = CreateFileW(Marshal.PtrToStringUni(detail + 4)!, 0, 3, 0, 3, 0, 0);
                    var diskNumber = new DeviceNumber();
                    if (!disk.IsInvalid && DeviceIoControl(disk, GetDeviceNumber, 0, 0, ref diskNumber, Marshal.SizeOf<DeviceNumber>(), out _, 0) && diskNumber.Number == number)
                    {
                        return info.Instance;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devices);
        }

        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNumber
    {
        public int Type;
        public int Number;
        public int Partition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInterface
    {
        public int Size;
        public Guid Class;
        public int Flags;
        public nint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        public int Size;
        public Guid Class;
        public uint Instance;
        public nint Reserved;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint input, int inputSize, ref DeviceNumber output, int outputSize, out int returned, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string root, StringBuilder? name, int nameSize, out uint serial, out uint longestName, out uint flags, StringBuilder? format, int formatSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern nint SetupDiGetClassDevsW(ref Guid type, nint enumerator, nint window, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(nint devices, nint info, ref Guid type, int index, ref DeviceInterface found);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(nint devices, ref DeviceInterface found, nint detail, int size, out int needed, nint info);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(nint devices, ref DeviceInterface found, nint detail, int size, out int needed, ref DeviceInfo info);

    [DllImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint devices);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint instance, [Out] char[] name, int nameLength, int flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint parent, uint instance, int flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Request_Device_EjectW(uint instance, out int reason, [Out] char[] name, int nameLength, int flags);
}
