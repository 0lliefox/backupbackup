namespace BackupBackup.Core.Programs;

public enum FileKind
{
    /// <summary>Anything that isn't a kind people usually make themselves.</summary>
    Other,
    Photo,
    Video,
    Recording,
    Document,
}

/// <summary>Knows which kinds of file people make or keep themselves, going by the end of the name.</summary>
public static class PersonalFiles
{
    private static readonly Dictionary<string, FileKind> Kinds = new (FileKind Kind, string[] Extensions)[]
    {
        (FileKind.Photo, [ ".jpg", ".jpeg", ".png", ".heic", ".tif", ".tiff", ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".psd"]),
        (FileKind.Video, [".mp4", ".mov", ".avi", ".m4v", ".mts"]),
        (FileKind.Recording, [".mp3", ".m4a", ".wav", ".flac"]),
        (FileKind.Document,
        [
            ".doc", ".docx", ".odt", ".rtf", ".pages", ".pdf", ".txt", ".xls", ".xlsx", ".ods", ".csv", ".ppt", ".pptx", ".pub",
            ".ai", ".indd", ".pst", ".ged",
        ]),
    }.SelectMany(k => k.Extensions.Select(e => KeyValuePair.Create(e, k.Kind))).ToDictionary(StringComparer.OrdinalIgnoreCase);

    public static FileKind KindOf(string file) => Kinds.GetValueOrDefault(Path.GetExtension(file));
}
