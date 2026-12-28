using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Settings;
using Microsoft.Win32;

namespace BackupBackup.App.Windows;

/// <summary>Everything the app needs to ask or tell Windows about this PC.</summary>
internal static class Computer
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "Backup Backup";

    /// <summary>The usual folders, in the order they're shown.</summary>
    public static IReadOnlyDictionary<string, Guid> UsualFolders { get; } = new Dictionary<string, Guid>
    {
        ["Documents"] = new("FDD39AD0-238F-46AF-ADB4-6C85480369C7"),
        ["Pictures"] = new("33E28130-4E1E-4676-835A-98395C3BC3BB"),
        ["Desktop"] = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"),
        ["Videos"] = new("18989B1D-99B5-455B-841C-AB7C74E4DDFC"),
        ["Music"] = new("4BD8D571-6D19-48D3-BE97-422220080E43"),
        ["Downloads"] = new("374DE290-123F-4565-9164-39C4925E467B"),
    };

    public static string ProfileFolder => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string AppDataFolder => Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData))!;

    public static IReadOnlyList<string> WindowsFolders { get; } = new[]
    {
        Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
    }.Select(Environment.GetFolderPath).Where(f => f.Length > 0).ToList();

    /// <summary>Asks Windows where a folder really is, since OneDrive can move it.</summary>
    public static string? FindUsualFolder(string name)
    {
        if (!UsualFolders.TryGetValue(name, out var id) || SHGetKnownFolderPath(id, 0, 0, out var text) != 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(text);
        }
        finally
        {
            Marshal.FreeCoTaskMem(text);
        }
    }

    public static string? FindPlace(Place place) => place switch
    {
        Place.AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Place.LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Place.ProgramData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Place.Profile => ProfileFolder,
        _ => FindUsualFolder("Documents"),
    };

    public static string PathOf(ChosenFolder folder) =>
        (folder.KnownFolder is null ? folder.Path : FindUsualFolder(folder.KnownFolder)) ?? folder.DriveFolder;

    /// <summary>The chosen folders, without the programs.</summary>
    public static IReadOnlyList<BackupSource> FoldersFor(AppSettings settings) =>
        settings.Folders.Select(f => new BackupSource(f.DriveFolder, PathOf(f), KnownFolder: f.KnownFolder)).ToList();

    /// <summary>Turns the choices made at setup into the folders to back up right now.</summary>
    public static IReadOnlyList<BackupSource> SourcesFor(AppSettings settings)
    {
        var folders = FoldersFor(settings);
        var programs = ProgramCatalog.Find(FindPlace, folders.Select(f => f.Path).ToList());
        return [.. folders, .. programs.Where(p => settings.Includes(p.Program)).SelectMany(p => p.Sources)];
    }

    /// <summary>How much this PC can save at once without its disks getting in their own way.</summary>
    public static Pace FullSpeedFor(IEnumerable<BackupSource> sources)
    {
        var disks = sources.Select(s => Path.GetPathRoot(s.Path)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Select(Drives.IsSpinning).ToList();
        bool? spinning = disks.Contains(true) ? true : disks.Contains(null) ? null : false;
        var pace = Pace.AtFullSpeed(spinning);
        Log.Write($"Full speed is {pace.FilesAtOnce} files at once: disk is {(spinning is { } s ? s ? "a hard disk" : "an SSD" : "unknown")}, {Environment.ProcessorCount} processors");
        return pace;
    }

    public static EngineOptions EngineOptionsFor(BackupDrive drive)
    {
        var running = new Dictionary<string, (bool Running, long At)>(StringComparer.OrdinalIgnoreCase);
        return new EngineOptions
        {
            LargestFile = drive.LargestFile,
            ProgramFiles = ProgramCatalog.CloseFirstRules,
            ProfileFolder = ProfileFolder,
            IsOnline = NetworkInterface.GetIsNetworkAvailable,
            IsInUse = IsInUse,
            IsRunning = name =>
            {
                // Asked for every file, so the answer is kept for a couple of seconds.
                if (!running.TryGetValue(name, out var known) || Environment.TickCount64 - known.At > 2000)
                {
                    var processes = Process.GetProcessesByName(name);
                    running[name] = known = (processes.Length > 0, Environment.TickCount64);
                    foreach (var process in processes)
                    {
                        process.Dispose();
                    }
                }

                return known.Running;
            },
        };
    }

    /// <summary>Encrypts something so only this person on this PC can read it.</summary>
    public static string Protect(byte[] data) => Convert.ToBase64String(ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));

    public static byte[]? Unprotect(string? text)
    {
        try
        {
            return text is null ? null : ProtectedData.Unprotect(Convert.FromBase64String(text), null, DataProtectionScope.CurrentUser);
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether the mouse or keyboard has been used in the last minute.</summary>
    public static bool IsInUse()
    {
        var last = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref last) && unchecked((uint)Environment.TickCount - last.At) < 60_000;
    }

    /// <summary>Runs something on its own thread that gives way to everything else, including when it uses the disk.</summary>
    public static Task<T> RunQuietly<T>(Func<T> work)
    {
        const int BackgroundMode = 0x10000;
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                SetThreadPriority(GetCurrentThread(), BackgroundMode);
                done.SetResult(work());
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        }) { IsBackground = true }.Start();
        return done.Task;
    }

    public static void StayAwake(bool awake) => SetThreadExecutionState(awake ? 0x80000001 : 0x80000000);

    public static void BlockShutdown(nint window, string reason) => ShutdownBlockReasonCreate(window, reason);

    public static void AllowShutdown(nint window) => ShutdownBlockReasonDestroy(window);

    /// <summary>Asks Windows to start the app again if it crashes.</summary>
    public static void RestartAfterCrash() => RegisterApplicationRestart("--background", 0b1110);

    /// <summary>
    /// Windows 11 tucks new icons away behind the arrow by the clock, where the status mark can't be seen.
    /// This asks Windows to show this app's icon instead, as the person could do in Settings. Windows 10 keeps
    /// this elsewhere, so there it does nothing. Returns whether the icon was found.
    /// </summary>
    public static bool ShowTrayIcon()
    {
        using var icons = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
        if (icons is null || Environment.ProcessPath is not { } path)
        {
            return false;
        }

        foreach (var name in icons.GetSubKeyNames())
        {
            using var icon = icons.OpenSubKey(name, writable: true);
            if (icon?.GetValue("ExecutablePath") is string exe && exe.Equals(path, StringComparison.OrdinalIgnoreCase))
            {
                icon.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                return true;
            }
        }

        return false;
    }

    public static void StartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } path)
        {
            key.SetValue(RunName, $"\"{path}\" --background");
        }
        else
        {
            key.DeleteValue(RunName, throwOnMissingValue: false);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, nint token, out nint path);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInput last);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(nint thread, int priority);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ShutdownBlockReasonCreate(nint window, string reason);

    [DllImport("user32.dll")]
    private static extern int ShutdownBlockReasonDestroy(nint window);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string commandLine, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size;

        /// <summary>When the mouse or keyboard was last used, on the same clock as <see cref="Environment.TickCount"/>.</summary>
        public uint At;
    }
}
