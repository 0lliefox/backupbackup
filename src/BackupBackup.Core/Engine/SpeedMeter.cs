namespace BackupBackup.Core.Engine;

/// <summary>
/// Works out how fast files are being saved and how long is left. Small files take far longer for their size than large
/// ones, so it learns the time each file takes and the time each megabyte takes separately.
/// </summary>
public sealed class SpeedMeter
{
    private const double MB = 1024 * 1024;
    private const int RecentReadings = 5;
    private const int ReadingsForTimeLeft = 4;

    /// <summary>Older readings count for less, because the speed changes when someone starts using the PC.</summary>
    private const double Fade = 0.95;

    private static readonly TimeSpan BetweenReadings = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(20);

    private readonly Queue<(double Seconds, int Files, double Megabytes)> _recent = new();
    private (TimeSpan At, int Files, long Bytes)? _last;
    private TimeSpan _lastMoved;
    private int _readings;

    // Sums for a least-squares fit. They start as if a hard disk had been timed for a moment, until there's more to go on.
    private double _files2 = 50 * 50;
    private double _bytes2 = 40 * 40;
    private double _filesBytes;
    private double _timeFiles = 50;
    private double _timeBytes = 40;

    private double _seconds;
    private double _files;
    private double _megabytes;

    public double BytesPerSecond => Rate(r => r.Megabytes) * MB;

    public double FilesPerSecond => Rate(r => r.Files);

    /// <summary>Nothing has moved for a while, as when a failing disk keeps trying to read a file.</summary>
    public bool IsStuck { get; private set; }

    /// <param name="at">How long the backup has been running.</param>
    public void Add(TimeSpan at, int filesDone, long bytesDone)
    {
        if (_last is not { } last)
        {
            _last = (at, filesDone, bytesDone);
            _lastMoved = at;
            return;
        }

        if (at - last.At < BetweenReadings)
        {
            return;
        }

        var seconds = (at - last.At).TotalSeconds;
        var files = Math.Max(0, filesDone - last.Files);
        var megabytes = Math.Max(0, bytesDone - last.Bytes) / MB;
        _last = (at, filesDone, bytesDone);
        if (files > 0 || megabytes > 0)
        {
            _lastMoved = at;
        }

        IsStuck = at - _lastMoved >= StuckAfter;
        _recent.Enqueue((seconds, files, megabytes));
        if (_recent.Count > RecentReadings)
        {
            _recent.Dequeue();
        }

        _readings++;
        _files2 = (_files2 * Fade) + (files * files);
        _bytes2 = (_bytes2 * Fade) + (megabytes * megabytes);
        _filesBytes = (_filesBytes * Fade) + (files * megabytes);
        _timeFiles = (_timeFiles * Fade) + (seconds * files);
        _timeBytes = (_timeBytes * Fade) + (seconds * megabytes);
        _seconds = (_seconds * Fade) + seconds;
        _files = (_files * Fade) + files;
        _megabytes = (_megabytes * Fade) + megabytes;
    }

    /// <summary>An estimate, or null until there's enough to go on.</summary>
    public TimeSpan? TimeLeft(int files, long bytes)
    {
        if (_readings < ReadingsForTimeLeft)
        {
            return null;
        }

        var spread = (_files2 * _bytes2) - (_filesBytes * _filesBytes);
        var perFile = spread <= 0 ? 0 : ((_timeFiles * _bytes2) - (_timeBytes * _filesBytes)) / spread;
        var perMegabyte = spread <= 0 ? 0 : ((_timeBytes * _files2) - (_timeFiles * _filesBytes)) / spread;
        if (perFile <= 0)
        {
            (perFile, perMegabyte) = (0, _timeBytes / _bytes2);
        }
        else if (perMegabyte <= 0)
        {
            (perFile, perMegabyte) = (_timeFiles / _files2, 0);
        }

        // A slow PC takes a long time to outweigh the starting point, so correct for how long the work so far really took.
        var expected = (_files * perFile) + (_megabytes * perMegabyte);
        if (expected <= 0)
        {
            return null;
        }

        return TimeSpan.FromSeconds(Math.Max(0, (files * perFile) + (bytes / MB * perMegabyte)) * _seconds / expected);
    }

    private double Rate(Func<(double Seconds, int Files, double Megabytes), double> of) =>
        _recent.Count == 0 ? 0 : _recent.Sum(of) / _recent.Sum(r => r.Seconds);
}
