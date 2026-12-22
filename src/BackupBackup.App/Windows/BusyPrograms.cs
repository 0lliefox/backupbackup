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
    /// <summary>Lighter use than this made no difference to a backup when measured.</summary>
    private const double BusyShareOfPc = 0.4;
    private const double BusyBytesPerSecond = 25 * 1024 * 1024;
    private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(8);
    private readonly Timer _timer;
    private Dictionary<int, Use> _before = [];
    private long _at;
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
            var now = new Dictionary<int, Use>();
            var programs = new Dictionary<string, (double Processor, double Bytes, string? Title)>(StringComparer.OrdinalIgnoreCase);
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
                            sum.Bytes + (use.Bytes - before.Bytes),
                            sum.Title ?? NameIfClosable(process));
                    }
                }
            }

            _before = now;
            var busiest = programs.Values
                .Where(p => p.Title is not null && (p.Processor > BusyShareOfPc * seconds * Environment.ProcessorCount || p.Bytes > BusyBytesPerSecond * seconds))
                .OrderByDescending(p => p.Processor).FirstOrDefault().Title;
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

    private static string? NameIfClosable(Process process)
    {
        // The desktop itself belongs to Explorer, which can't be closed.
        if (process.MainWindowHandle == 0 || process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return process.MainModule?.FileVersionInfo.FileDescription is { Length: > 0 } name ? name : process.ProcessName;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            return process.ProcessName;
        }
    }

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
