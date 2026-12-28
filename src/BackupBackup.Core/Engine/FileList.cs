using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Engine;

/// <summary>How many files are new or have changed since the last backup.</summary>
/// <param name="Certain">False if part of the PC couldn't be checked, so finding nothing doesn't mean there's nothing.</param>
public sealed record NewFiles(DateTime LookedUtc, int Photos, int Videos, int Recordings, int Documents, int Others, bool Certain)
{
    /// <summary>Kinds of file people make themselves, which matter more than ones a program keeps rewriting.</summary>
    public int Personal => Photos + Videos + Recordings + Documents;

    public static NewFiles Unknown(DateTime nowUtc) => new(nowUtc, 0, 0, 0, 0, 0, Certain: false);
}

/// <summary>
/// What the chosen folders held at the last backup, kept on the PC so new files can be noticed while the drive is
/// away. It holds a fingerprint of each file rather than its name, and leaves out programs' own files, which change
/// all the time by themselves.
/// </summary>
public sealed class FileList
{
    private readonly HashSet<ulong> _files;
    private readonly bool _complete;

    private FileList(HashSet<ulong> files, bool complete)
    {
        _files = files;
        _complete = complete;
    }

    /// <param name="complete">Whether that backup saved everything.</param>
    public static FileList Of(IEnumerable<SourceFile> files, bool complete) =>
        new(files.Where(f => f.Program is null).Select(Fingerprint).ToHashSet(), complete);

    /// <summary>Returns null if there's no list, it can't be read, or it belongs to a different backup.</summary>
    public static FileList? Read(string path, Guid backupId)
    {
        var saved = AtomicFile.Read(path, text => JsonSerializer.Deserialize<Saved>(text, CoreJson.Compact));
        if (saved?.Files is not { } bytes || saved.BackupId != backupId)
        {
            return null;
        }

        var files = new HashSet<ulong>();
        for (var at = 0; at + sizeof(ulong) <= bytes.Length; at += sizeof(ulong))
        {
            files.Add(BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at)));
        }

        return new FileList(files, saved.Complete);
    }

    public void Write(string path, Guid backupId)
    {
        var bytes = new byte[_files.Count * sizeof(ulong)];
        var at = 0;
        foreach (var file in _files)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(at), file);
            at += sizeof(ulong);
        }

        AtomicFile.Write(path, JsonSerializer.Serialize(new Saved(backupId, _complete, bytes), CoreJson.Compact));
    }

    /// <param name="couldCheckAll">Whether every chosen folder could be looked at.</param>
    public NewFiles Compare(IEnumerable<SourceFile> files, bool couldCheckAll, DateTime nowUtc)
    {
        // Files kept only in OneDrive aren't at risk on this PC, so they count but not as the person's own.
        var kinds = files.Where(f => f.Program is null && !_files.Contains(Fingerprint(f)))
            .CountBy(f => f.OnlineOnly ? FileKind.Other : PersonalFiles.KindOf(f.Key))
            .ToDictionary();
        int Count(FileKind kind) => kinds.GetValueOrDefault(kind);
        return new NewFiles(nowUtc, Count(FileKind.Photo), Count(FileKind.Video), Count(FileKind.Recording), Count(FileKind.Document), Count(FileKind.Other), couldCheckAll && _complete);
    }

    private static ulong Fingerprint(SourceFile file) =>
        BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes($"{file.Key.ToUpperInvariant()}|{file.Size}|{file.ModifiedUtc.Ticks}")));

    private sealed record Saved(Guid BackupId, bool Complete, byte[] Files);
}
