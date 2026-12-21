using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BackupBackup.Core.Storage;

/// <summary>What the source file looked like when it was last saved, and a checksum of the stored copy.</summary>
public sealed record IndexEntry(long Size, DateTime ModifiedUtc, string? StoredHash);

/// <summary>A replacement that was about to happen when the record was written.</summary>
public sealed record PendingReplace(string Key, string Incoming, string? OlderVersion, long StoredSize, IndexEntry Entry);

/// <summary>
/// Remembers what has been saved. It is a snapshot plus an append-only journal, and only a cache:
/// if both are lost, the engine recognises files already on the drive and rebuilds it.
/// </summary>
public sealed class BackupIndex : IDisposable
{
    private readonly string _snapshotPath;
    private readonly string _journalPath;
    private readonly Dictionary<string, IndexEntry> _entries = new(PathNames.Comparer);
    private readonly Dictionary<string, PendingReplace> _pending = new(PathNames.Comparer);
    private FileStream? _journal;

    private BackupIndex(string dataFolder)
    {
        _snapshotPath = Path.Combine(dataFolder, "index.json");
        _journalPath = Path.Combine(dataFolder, "journal.log");
    }

    public IReadOnlyDictionary<string, IndexEntry> Entries => _entries;

    public IReadOnlyCollection<PendingReplace> Pending => _pending.Values.ToList();

    public static BackupIndex Open(string dataFolder)
    {
        Directory.CreateDirectory(dataFolder);
        var index = new BackupIndex(dataFolder);
        index.Load();
        index._journal = new FileStream(index._journalPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        index._journal.Seek(0, SeekOrigin.End);

        // Start on a fresh line, so a record cut short by a crash can't spoil the next one.
        index._journal.Write("\n"u8);
        return index;
    }

    /// <summary>Reads the index without changing anything on the drive.</summary>
    public static IReadOnlyDictionary<string, IndexEntry> Read(string dataFolder)
    {
        using var index = new BackupIndex(dataFolder);
        index.Load();
        return index._entries;
    }

    public void Begin(PendingReplace replace)
    {
        _pending[replace.Key] = replace;
        Append(new Line("begin", replace.Key, replace.Entry, replace), durable: true);
    }

    public void Saved(string key, IndexEntry entry, bool durable)
    {
        _entries[key] = entry;
        _pending.Remove(key);
        Append(new Line("saved", key, entry, null), durable);
    }

    public void Forget(string key)
    {
        _entries.Remove(key);
        _pending.Remove(key);
        Append(new Line("forget", key, null, null), durable: true);
    }

    /// <summary>Folds the journal into a fresh snapshot.</summary>
    public void Compact()
    {
        if (_pending.Count > 0)
        {
            throw new InvalidOperationException("Unfinished replacements must be settled first.");
        }

        var body = JsonSerializer.Serialize(_entries, CoreJson.Compact);
        AtomicFile.Write(_snapshotPath, Checksum(body) + "\n" + body);
        _journal!.SetLength(0);
        _journal.Flush(flushToDisk: true);
    }

    public void Dispose() => _journal?.Dispose();

    private void Load()
    {
        var snapshot = AtomicFile.Read(_snapshotPath, ParseSnapshot);
        foreach (var (key, entry) in snapshot ?? [])
        {
            _entries[key] = entry;
        }

        if (!File.Exists(_journalPath))
        {
            return;
        }

        foreach (var text in File.ReadLines(_journalPath, Encoding.UTF8))
        {
            // Each line carries its own checksum, so a torn or damaged line is ignored.
            if (ParseLine(text) is not { } line)
            {
                continue;
            }

            switch (line.Kind)
            {
                case "begin" when line.Replace is not null:
                    _pending[line.Key] = line.Replace;
                    break;
                case "saved" when line.Entry is not null:
                    _entries[line.Key] = line.Entry;
                    _pending.Remove(line.Key);
                    break;
                case "forget":
                    _entries.Remove(line.Key);
                    _pending.Remove(line.Key);
                    break;
            }
        }
    }

    private static Dictionary<string, IndexEntry>? ParseSnapshot(string text)
    {
        var split = text.IndexOf('\n');
        if (split < 0 || Checksum(text[(split + 1)..]) != text[..split])
        {
            return null;
        }

        return JsonSerializer.Deserialize<Dictionary<string, IndexEntry>>(text[(split + 1)..], CoreJson.Compact);
    }

    private static Line? ParseLine(string text)
    {
        var split = text.IndexOf(' ');
        if (split < 0 || Checksum(text[(split + 1)..]) != text[..split])
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Line>(text[(split + 1)..], CoreJson.Compact);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Append(Line line, bool durable)
    {
        var body = JsonSerializer.Serialize(line, CoreJson.Compact);
        _journal!.Write(Encoding.UTF8.GetBytes(Checksum(body) + " " + body + "\n"));
        _journal.Flush(durable);
    }

    private static string Checksum(string body) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)), 0, 8);

    private sealed record Line(string Kind, string Key, IndexEntry? Entry, PendingReplace? Replace);
}
