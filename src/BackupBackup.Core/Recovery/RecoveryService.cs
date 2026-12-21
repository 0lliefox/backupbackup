using System.Security.Cryptography;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Security;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Recovery;

/// <summary>A file in the backup that can be brought back, and where it would go.</summary>
public sealed record RecoveryItem(StoredFile File, string Destination);

public sealed record RecoveryResult(BackupOutcome Outcome, int Recovered, int AlreadyThere, int KeptBoth, int Total, long BytesNeeded, long BytesFree, IReadOnlyList<FileProblem> Problems);

/// <summary>Copies files from the backup to the PC. It never replaces or removes anything on either side.</summary>
public sealed class RecoveryService(BackupStore store, EngineOptions options, byte[]? dataKey = null)
{
    private const string PartialSuffix = ".recovering";

    /// <summary>Plans where picked files go: the same folders as in the backup, inside one "Recovered files" folder.</summary>
    public static IReadOnlyList<RecoveryItem> PlanPicked(IEnumerable<StoredFile> files, string recoveredFolder) =>
        files.Select(f => new RecoveryItem(f, PathNames.ToFullPath(recoveredFolder, f.Key))).ToList();

    /// <summary>
    /// Plans a full recovery. Ordinary folders go back to their usual places on this PC;
    /// program files, and folders with nowhere to go, are put in "Recovered files".
    /// </summary>
    public IReadOnlyList<RecoveryItem> PlanEverything(Func<string, string?> knownFolder, string profileFolder, string recoveredFolder)
    {
        var places = store.ReadSources()
            .Where(s => s.Kind == SourceKind.Folder)
            .Select(s => (Prefix: s.DriveFolder + "/", Folder: PlaceFor(s, knownFolder, profileFolder)))
            .Where(p => p.Folder is not null)
            .OrderByDescending(p => p.Prefix.Length)
            .ToList();
        return store.ListFiles().Select(f =>
        {
            var place = places.FirstOrDefault(p => f.Key.StartsWith(p.Prefix, PathNames.Comparison));
            return new RecoveryItem(f, place.Folder is null
                ? PathNames.ToFullPath(recoveredFolder, f.Key)
                : PathNames.ToFullPath(place.Folder, f.Key[place.Prefix.Length..]));
        }).ToList();
    }

    public RecoveryResult Recover(IReadOnlyList<RecoveryItem> items, string recoveredFolder, IProgress<BackupProgress>? progress = null, CancellationToken cancel = default)
    {
        var problems = new List<FileProblem>();
        int recovered = 0, alreadyThere = 0, keptBoth = 0;
        long done = 0;
        var total = items.Sum(i => PlainSize(i.File));
        RecoveryResult Result(BackupOutcome outcome, long needed = 0, long free = 0) =>
            new(outcome, recovered, alreadyThere, keptBoth, items.Count, needed, free, problems);

        try
        {
            progress?.Report(new BackupProgress(BackupPhase.Checking, 0, items.Count, 0, total));
            var hashes = BackupIndex.Read(store.DataFolder);

            // Files already recovered by an earlier, interrupted attempt don't need room again.
            var needed = items.Where(i => !(File.Exists(i.Destination) && new FileInfo(i.Destination).Length == PlainSize(i.File))).Sum(i => PlainSize(i.File));
            var free = items.Count == 0 ? long.MaxValue : options.FreeSpace(ExistingParent(items[0].Destination));
            if (needed > 0 && needed + options.SpaceToLeaveFree > free)
            {
                return Result(BackupOutcome.NotEnoughSpace, needed + options.SpaceToLeaveFree, free);
            }

            foreach (var item in items)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report(new BackupProgress(BackupPhase.Saving, recovered + alreadyThere, items.Count, done, total));
                var before = done;
                try
                {
                    switch (RecoverOne(item, hashes, bytes =>
                    {
                        done += bytes;
                        progress?.Report(new BackupProgress(BackupPhase.Saving, recovered + alreadyThere, items.Count, done, total));
                    }, problems, cancel))
                    {
                        case Outcome.AlreadyThere:
                            alreadyThere++;
                            break;
                        case Outcome.KeptBoth:
                            keptBoth++;
                            recovered++;
                            break;
                        default:
                            recovered++;
                            break;
                    }
                }
                catch (InvalidDataException)
                {
                    problems.Add(new FileProblem(ProblemKind.Damaged, item.Destination));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (!store.IsReachable())
                    {
                        return Result(BackupOutcome.DriveUnplugged);
                    }

                    problems.Add(new FileProblem(e is UnauthorizedAccessException ? ProblemKind.NoPermission : ProblemKind.CouldNotSave, item.Destination));
                }

                done = before + PlainSize(item.File);
            }

            WriteInstructions(items, recoveredFolder);
            return Result(BackupOutcome.Finished);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Result(BackupOutcome.Stopped);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && !store.IsReachable())
        {
            return Result(BackupOutcome.DriveUnplugged);
        }
    }

    public long PlainSize(StoredFile file) => store.IsLocked ? EncryptedFile.PlainSize(file.StoredSize) : file.StoredSize;

    private enum Outcome
    {
        Recovered,
        KeptBoth,
        AlreadyThere,
    }

    private static string? PlaceFor(SavedSource source, Func<string, string?> knownFolder, string profileFolder)
    {
        if (source.KnownFolder is not null)
        {
            return knownFolder(source.KnownFolder);
        }

        if (source.InProfile is not null)
        {
            return PathNames.ToFullPath(profileFolder, source.InProfile);
        }

        // Somewhere like "D:\Photos": only if this PC has that drive too.
        return Path.IsPathRooted(source.OriginalPath) && Directory.Exists(Path.GetPathRoot(source.OriginalPath)) ? source.OriginalPath : null;
    }

    private Outcome RecoverOne(RecoveryItem item, IReadOnlyDictionary<string, IndexEntry> hashes, Action<long> copied, List<FileProblem> problems, CancellationToken cancel)
    {
        var destination = item.Destination;
        var folder = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(folder);
        for (var n = 1; File.Exists(destination) || Directory.Exists(destination); n++)
        {
            if (File.Exists(destination) && IsSame(item.File, destination, cancel))
            {
                return Outcome.AlreadyThere;
            }

            var label = n == 1 ? "recovered" : $"recovered {n}";
            destination = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(item.Destination)} ({label}){Path.GetExtension(item.Destination)}");
        }

        var partial = destination + PartialSuffix;
        try
        {
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                using (var stored = File.OpenRead(item.File.FullPath))
                using (var input = dataKey is null ? stored : EncryptedFile.CreateReader(stored, dataKey))
                using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[1024 * 1024];
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                        hash.AppendData(buffer, 0, read);
                        copied(read);
                    }

                    output.Flush(flushToDisk: true);
                }

                // Password-protected files check themselves. For the rest, compare with the checksum from when they were saved.
                if (dataKey is null && item.File.FullPath == store.PathFor(item.File.Key)
                    && hashes.GetValueOrDefault(item.File.Key)?.StoredHash is { } expected
                    && Convert.ToHexString(hash.GetHashAndReset()) != expected)
                {
                    problems.Add(new FileProblem(ProblemKind.Damaged, destination));
                }
            }

            File.SetLastWriteTimeUtc(partial, item.File.ModifiedUtc);
            File.Move(partial, destination);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }

        return destination == item.Destination ? Outcome.Recovered : Outcome.KeptBoth;
    }

    private bool IsSame(StoredFile file, string existing, CancellationToken cancel)
    {
        var info = new FileInfo(existing);
        if (info.Length != PlainSize(file))
        {
            return false;
        }

        if ((info.LastWriteTimeUtc - file.ModifiedUtc).Duration() <= ChangeFinder.TimeTolerance)
        {
            return true;
        }

        using var stored = File.OpenRead(file.FullPath);
        using var left = dataKey is null ? stored : EncryptedFile.CreateReader(stored, dataKey);
        using var right = info.OpenRead();
        var a = new byte[256 * 1024];
        var b = new byte[a.Length];
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var read = left.ReadAtLeast(a, a.Length, throwOnEndOfStream: false);
            if (right.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) != read || !a.AsSpan(0, read).SequenceEqual(b.AsSpan(0, read)))
            {
                return false;
            }

            if (read == 0)
            {
                return true;
            }
        }
    }

    private static string ExistingParent(string path)
    {
        var folder = Path.GetDirectoryName(path)!;
        while (!Directory.Exists(folder))
        {
            folder = Path.GetDirectoryName(folder) ?? throw new DirectoryNotFoundException();
        }

        return folder;
    }

    /// <summary>Leaves a short note beside each program's recovered files saying what to do with them.</summary>
    private static void WriteInstructions(IReadOnlyList<RecoveryItem> items, string recoveredFolder)
    {
        foreach (var program in ProgramCatalog.All)
        {
            var prefix = $"{ProgramCatalog.DriveFolder}/{program.Name}/";
            var folder = Path.Combine(recoveredFolder, ProgramCatalog.DriveFolder, program.Name);
            if (items.Any(i => i.File.Key.StartsWith(prefix, PathNames.Comparison)) && Directory.Exists(folder))
            {
                try
                {
                    File.WriteAllText(Path.Combine(folder, "What to do with these files.txt"), program.HowToUse + Environment.NewLine);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // The files themselves are what matter.
                }
            }
        }
    }
}
