using System.Collections.Concurrent;
using System.Security.Cryptography;
using BackupBackup.Core.Security;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Engine;

/// <summary>The file on the PC changed while it was being read.</summary>
internal sealed class SourceChangedException : IOException;

/// <summary>The file on the PC couldn't be read. Kept apart from problems with the drive.</summary>
internal sealed class SourceReadException(Exception inner) : IOException("The file could not be read.", inner);

/// <summary>
/// Saves files so that a good copy exists at every moment:
/// copy to a holding area, read it back and check it, set the old copy aside, then move the new one into place.
/// Replacements are written down first, so <see cref="SettleUnfinished"/> can complete them after a crash.
/// Several files can be copied and checked at once, but they're moved into place one by one.
/// </summary>
internal sealed class FileSaver(BackupStore store, BackupIndex index, EngineOptions options, byte[]? dataKey, CancellationToken stop)
{
    private const int BufferSize = 1024 * 1024;
    private readonly Lock _placing = new();
    private readonly ConcurrentStack<Worker> _workers = new();

    /// <summary>Finishes or undoes replacements that were interrupted, then clears the holding area. Only for when nothing is being saved.</summary>
    public void SettleUnfinished()
    {
        SettleReplacements();
        Directory.CreateDirectory(store.IncomingFolder);
        foreach (var leftover in Directory.EnumerateFiles(store.IncomingFolder))
        {
            File.Delete(leftover);
        }
    }

    /// <summary>Finishes or undoes replacements that were interrupted, leaving alone any files still being copied.</summary>
    public void SettleReplacements()
    {
        lock (_placing)
        {
            foreach (var pending in index.Pending)
            {
                Settle(pending);
            }
        }
    }

    private void Settle(PendingReplace pending)
    {
        var final = store.PathFor(pending.Key);
        var incoming = PathNames.ToFullPath(store.IncomingFolder, pending.Incoming);
        var older = pending.OlderVersion is null ? null : PathNames.ToFullPath(store.OlderVersionsFolder, pending.OlderVersion);

        // The incoming copy was checked before the record was written, but check again: it's cheap insurance.
        if (File.Exists(incoming) && new FileInfo(incoming).Length == pending.StoredSize && StoredHash.Compute(incoming) == pending.Entry.StoredHash)
        {
            if (File.Exists(final))
            {
                SetAside(final, older is not null && !File.Exists(older) ? older : NewVersionPath(pending.Key));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            File.Move(incoming, final);
            index.Saved(pending.Key, pending.Entry, durable: true);
        }
        else if (File.Exists(final) && new FileInfo(final).Length == pending.StoredSize && IsSameTime(File.GetLastWriteTimeUtc(final), pending.Entry.ModifiedUtc))
        {
            index.Saved(pending.Key, pending.Entry, durable: true);
        }
        else
        {
            if (!File.Exists(final) && older is not null && File.Exists(older))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                File.Move(older, final);
            }

            index.Forget(pending.Key);
        }
    }

    public void Save(SourceFile file, Action<long> copied, CancellationToken cancel)
    {
        var worker = _workers.TryPop(out var free) ? free : new Worker(new byte[BufferSize], new Pacer(options, stop));
        var incomingName = Guid.NewGuid().ToString("N");
        var incoming = Path.Combine(store.IncomingFolder, incomingName);
        try
        {
            var (size, modified, hash) = CopyIn(file, incoming, worker, copied, cancel);
            Checkpoint("copied");
            if (StoredHash.Compute(incoming, cancel, worker.Pacer.Rest) != hash)
            {
                throw new IOException("The copy on the drive didn't match the original.");
            }

            File.SetLastWriteTimeUtc(incoming, modified);
            Checkpoint("checked");
            lock (_placing)
            {
                Place(file.Key, incomingName, incoming, new IndexEntry(size, modified, hash));
            }
        }
        catch
        {
            TryDelete(incoming);
            throw;
        }
        finally
        {
            _workers.Push(worker);
        }
    }

    private static bool IsSameTime(DateTime a, DateTime b) => (a - b).Duration() <= ChangeFinder.TimeTolerance;

    private (long Size, DateTime Modified, string Hash) CopyIn(SourceFile file, string incoming, Worker worker, Action<long> copied, CancellationToken cancel)
    {
        var buffer = worker.Buffer;
        using var source = OpenSource(file.FullPath);
        var (size, modified) = ReadSource(() => (source.Length, File.GetLastWriteTimeUtc(file.FullPath)));
        using var output = new FileStream(incoming, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);
        using var hashing = new HashingStream(output);
        Checkpoint("created");

        long total = 0;
        var writer = dataKey is null ? hashing : EncryptedFile.CreateWriter(hashing, dataKey);
        try
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var read = ReadSource(() =>
                {
                    Checkpoint("reading");
                    return source.Read(buffer, 0, buffer.Length);
                });
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > size)
                {
                    // Still being written to. Following it to the end might never finish.
                    throw new SourceChangedException();
                }

                writer.Write(buffer, 0, read);
                copied(read);
                Checkpoint("part copied");
                worker.Pacer.Rest();
            }
        }
        finally
        {
            if (writer != hashing)
            {
                writer.Dispose();
            }
        }

        if (total != size || ReadSource(() => (source.Length, File.GetLastWriteTimeUtc(file.FullPath))) != (size, modified))
        {
            throw new SourceChangedException();
        }

        output.Flush(flushToDisk: true);
        return (size, modified, hashing.Finish());
    }

    private void Place(string key, string incomingName, string incoming, IndexEntry entry)
    {
        var final = store.PathFor(key);
        ClearTheWay(key, final);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);

        // A brand new file needs no record: if we stop here, the next backup recognises it by size and time.
        var replacing = File.Exists(final);
        if (replacing)
        {
            var older = NewVersionPath(key);
            var olderName = PathNames.ToKey(Path.GetRelativePath(store.OlderVersionsFolder, older));
            index.Begin(new PendingReplace(key, incomingName, olderName, new FileInfo(incoming).Length, entry));
            Checkpoint("recorded");
            SetAside(final, older);
            Checkpoint("old copy set aside");
        }

        File.Move(incoming, final);
        Checkpoint("placed");
        index.Saved(key, entry, durable: replacing);
        Checkpoint("noted");
        if (replacing)
        {
            foreach (var extra in store.OlderVersionsOf(key).Skip(options.VersionsToKeep))
            {
                File.Delete(extra);
            }
        }
    }

    /// <summary>Handles a folder that became a file on the PC, or the other way round, without losing either.</summary>
    private void ClearTheWay(string key, string final)
    {
        if (Directory.Exists(final))
        {
            var older = NewVersionPath(key);
            Directory.CreateDirectory(Path.GetDirectoryName(older)!);
            Directory.Move(final, older);
            foreach (var inside in index.Entries.Keys.Where(k => k.StartsWith(key + "/", PathNames.Comparison)).ToList())
            {
                index.Forget(inside);
            }
        }

        var parts = key.Split('/');
        for (var depth = 1; depth < parts.Length; depth++)
        {
            var parentKey = string.Join('/', parts[..depth]);
            var parent = PathNames.ToFullPath(store.FilesFolder, parentKey);
            if (File.Exists(parent))
            {
                SetAside(parent, NewVersionPath(parentKey));
                index.Forget(parentKey);
            }
        }
    }

    private string NewVersionPath(string key)
    {
        var full = PathNames.ToFullPath(store.OlderVersionsFolder, store.StoredName(key));
        var folder = Path.GetDirectoryName(full)!;
        var now = options.Now();
        for (var attempt = 0; ; attempt++)
        {
            var candidate = Path.Combine(folder, PathNames.VersionName(Path.GetFileName(full), now, attempt));
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static void SetAside(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to);
    }

    private static FileStream OpenSource(string path) =>
        ReadSource(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan));

    private static T ReadSource<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SourceReadException(e);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Cleared at the start of the next backup.
        }
    }

    private void Checkpoint(string step) => options.Checkpoint?.Invoke(step);

    /// <summary>What one file at a time needs while it's being copied.</summary>
    private sealed record Worker(byte[] Buffer, Pacer Pacer);

    private sealed class HashingStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public string Finish() => Convert.ToHexString(_hash.GetHashAndReset());

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            _hash.AppendData(buffer);
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
