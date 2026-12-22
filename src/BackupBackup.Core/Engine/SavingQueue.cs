using System.Runtime.ExceptionServices;

namespace BackupBackup.Core.Engine;

/// <summary>Works through files in order, several at once if the pace allows. The pace can change at any time.</summary>
internal static class SavingQueue
{
    private static readonly TimeSpan LookAgainAfter = TimeSpan.FromMilliseconds(500);

    /// <param name="save">Throws only if the whole backup should stop. The first failure stops the others, and is the one thrown from here.</param>
    public static void Run(IReadOnlyList<SourceFile> files, Func<Pace> pace, Action<SourceFile, CancellationToken> save, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var gate = new object();
        var active = 0;
        var bytes = 0L;
        Exception? failure = null;

        foreach (var file in files)
        {
            Pace now;
            lock (gate)
            {
                while (true)
                {
                    now = pace();
                    if (failure is not null || cancel.IsCancellationRequested || active == 0 || (active < now.FilesAtOnce && bytes + file.Size <= now.BytesAtOnce))
                    {
                        break;
                    }

                    Monitor.Wait(gate, LookAgainAfter);
                }

                if (failure is not null || cancel.IsCancellationRequested)
                {
                    break;
                }

                active++;
                bytes += file.Size;
            }

            if (now.FilesAtOnce > 1)
            {
                // Its own thread, because a pool on a PC with few cores is slow to add more while these wait for the drive.
                new Thread(() => Work(file)) { IsBackground = true, Name = "Saving" }.Start();
            }
            else
            {
                Work(file);
            }
        }

        lock (gate)
        {
            while (active > 0)
            {
                Monitor.Wait(gate);
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        cancel.ThrowIfCancellationRequested();

        void Work(SourceFile file)
        {
            try
            {
                save(file, stop.Token);
            }
            catch (Exception e)
            {
                lock (gate)
                {
                    failure ??= e;
                }

                stop.Cancel();
            }
            finally
            {
                lock (gate)
                {
                    active--;
                    bytes -= file.Size;
                    Monitor.PulseAll(gate);
                }
            }
        }
    }
}
