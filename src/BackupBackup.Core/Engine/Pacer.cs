using System.Diagnostics;

namespace BackupBackup.Core.Engine;

/// <summary>
/// Takes short rests while someone is using the PC, so a backup doesn't slow down what they're doing. A lower priority
/// isn't enough by itself: much of the work is the antivirus reading each file as it's saved, which only eases off
/// when the backup does.
/// </summary>
internal sealed class Pacer(EngineOptions options, CancellationToken cancel)
{
    /// <summary>Measured on a PC with few cores: longer rests helped little more, and made backups take much longer.</summary>
    private const double RestForEachWorked = 0.5;

    private static readonly TimeSpan ShortestTurn = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan LongestRest = TimeSpan.FromMilliseconds(500);

    private long _since = Stopwatch.GetTimestamp();

    /// <summary>Called between small pieces of work. Rests in proportion to how long the work since the last rest took.</summary>
    public void Rest()
    {
        var worked = Stopwatch.GetElapsedTime(_since);
        if (worked < ShortestTurn)
        {
            return;
        }

        if (options.IsInUse())
        {
            var rest = worked * RestForEachWorked;
            cancel.WaitHandle.WaitOne(rest < LongestRest ? rest : LongestRest);
        }

        _since = Stopwatch.GetTimestamp();
    }
}
