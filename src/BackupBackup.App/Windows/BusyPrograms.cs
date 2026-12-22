using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BackupBackup.App.Windows;

/// <summary>
/// Notices when another program is slowing a backup down. It only names programs with a window, which the person can
/// close. Suspending them instead would leave them looking crashed, with any unsaved work stuck inside.
/// </summary>
internal sealed class BusyPrograms : IDisposable
{
    /// <summary>A backup only slowed down when measured once there was hardly any processor time to spare.</summary>
    private const double FullyBusy = 0.9;
    private const double LargeShare = 0.4;
    private const double BusyBytesPerSecond = 25 * 1024 * 1024;
    private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(8);
    private readonly Timer _timer;
    private Dictionary<int, Use> _before = [];
    private long _at;
    private long _idleBefore;
    private string? _suspect;
    private int _looking;

    public BusyPrograms()
    {
        _timer = new Timer(_ => Look(), null, TimeSpan.Zero, LookEvery);
    }

    /// <summary>The program to mention, once it has been busy twice in a row.</summary>
    public string? Busiest { get; private set; }

    public void Dispose() => _timer.Dispose();

    private void Look()
    {
        if (Interlocked.Exchange(ref _looking, 1) == 1)
        {
            return;
        }

        try
        {
            var seconds = Stopwatch.GetElapsedTime(_at).TotalSeconds;
            _at = Stopwatch.GetTimestamp();
            GetSystemTimes(out var idle, out _, out _);
            var available = seconds * Environment.ProcessorCount;
            var fullyBusy = TimeSpan.FromTicks(idle - _idleBefore).TotalSeconds < (1 - FullyBusy) * available;
            _idleBefore = idle;
            var now = new Dictionary<int, Use>();
            var programs = new Dictionary<string, (double Processor, double Bytes)>(StringComparer.OrdinalIgnoreCase);
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    if (process.Id == Environment.ProcessId || Measure(process) is not { } use)
                    {
                        continue;
                    }

                    now[process.Id] = use;
                    if (_before.TryGetValue(process.Id, out var before) && before.Started == use.Started)
                    {
                        var sum = programs.GetValueOrDefault(process.ProcessName);
                        programs[process.ProcessName] = (
                            sum.Processor + (use.Processor - before.Processor).TotalSeconds,
                            sum.Bytes + (use.Bytes - before.Bytes));
                    }
                }
            }

            _before = now;
            var busiest = programs
                .Where(p => (fullyBusy && p.Value.Processor > LargeShare * available) || p.Value.Bytes > BusyBytesPerSecond * seconds)
                .OrderByDescending(p => p.Value.Processor)
                .Select(p => NameIfClosable(p.Key)).FirstOrDefault(name => name is not null);
            Busiest = busiest == _suspect ? busiest : null;
            _suspect = busiest;
        }
        catch (Exception e)
        {
            // Only a hint, so never worth interrupting a backup for.
            Log.Write("Couldn't look for busy programs", e);
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        finally
        {
            _looking = 0;
        }
    }

    /// <summary>Returns null for the parts of Windows that ordinary programs aren't allowed to ask about.</summary>
    private static Use? Measure(Process process)
    {
        try
        {
            return new Use(process.StartTime, process.TotalProcessorTime, GetProcessIoCounters(process.Handle, out var io) ? io.ReadBytes + io.WriteBytes : 0);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Only asked about programs already known to be busy, because it means reading each one from the disk.</summary>
    private static string? NameIfClosable(string processName)
    {
        // The desktop itself belongs to Explorer, which can't be closed.
        if (processName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? found = null;
        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                if (found is not null || process.MainWindowHandle == 0)
                {
                    continue;
                }

                try
                {
                    found = process.MainModule?.FileVersionInfo.FileDescription is { Length: > 0 } name ? name : processName;
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
                {
                    found = processName;
                }
            }
        }

        return found;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);

    private readonly record struct Use(DateTime Started, TimeSpan Processor, long Bytes);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public long ReadCount;
        public long WriteCount;
        public long OtherCount;
        public long ReadBytes;
        public long WriteBytes;
        public long OtherBytes;
    }
}
