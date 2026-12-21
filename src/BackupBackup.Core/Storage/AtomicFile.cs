using System.Text;

namespace BackupBackup.Core.Storage;

/// <summary>
/// Saves small files so that a crash leaves either the old contents or the new contents, never half of each.
/// The previous contents are kept beside the file and used if the main copy can't be read.
/// </summary>
public static class AtomicFile
{
    public static void Write(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var next = path + ".new";
        using (var stream = new FileStream(next, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(Encoding.UTF8.GetBytes(contents));
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
        {
            File.Move(path, path + ".old", overwrite: true);
        }

        File.Move(next, path, overwrite: true);
    }

    /// <summary>Reads the newest copy that parses. Returns null when there is nothing usable.</summary>
    public static T? Read<T>(string path, Func<string, T?> parse) where T : class
    {
        foreach (var candidate in new[] { path, path + ".new", path + ".old" })
        {
            try
            {
                if (File.Exists(candidate) && parse(File.ReadAllText(candidate, Encoding.UTF8)) is { } value)
                {
                    return value;
                }
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or FormatException or DecoderFallbackException)
            {
                // Damaged copy: fall through to the next one.
            }
        }

        return null;
    }
}
