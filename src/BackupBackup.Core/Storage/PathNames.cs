using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BackupBackup.Core.Storage;

/// <summary>Helpers for the relative paths used as keys. Keys always use '/' and compare without case.</summary>
public static partial class PathNames
{
    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    public const StringComparison Comparison = StringComparison.OrdinalIgnoreCase;

    public static string Combine(string left, string right) =>
        left.Length == 0 ? right : right.Length == 0 ? left : left + "/" + right;

    public static string ToKey(string relativePath) =>
        Path.DirectorySeparatorChar == '/' ? relativePath : relativePath.Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>Turns a key into a full path, refusing anything that would escape the base folder.</summary>
    public static string ToFullPath(string baseFolder, string key)
    {
        var parts = key.Split('/');
        if (Path.IsPathRooted(key) || parts.Any(p => p is "" or "." or ".." || p.Contains('\\') || p.Contains(':')))
        {
            throw new InvalidDataException("The backup contains a file path that isn't valid.");
        }

        return Path.Combine([baseFolder, .. parts]);
    }

    public static string Normalise(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public static bool IsSameOrInside(string path, string folder)
    {
        var child = Normalise(path);
        var parent = Normalise(folder);
        return child.Equals(parent, Comparison)
            || child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, Comparison);
    }

    /// <summary>Makes text safe to use as one folder name on any Windows drive.</summary>
    public static string SafeFolderName(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text)
        {
            builder.Append(c < ' ' || "<>:\"/\\|?*".Contains(c) ? '-' : c);
        }

        var name = builder.ToString().Trim().TrimEnd('.', ' ');
        if (name.Length > 80)
        {
            name = name[..80].TrimEnd('.', ' ');
        }

        return name.Length == 0 ? "Folder" : ReservedName().IsMatch(name) ? name + "-" : name;
    }

    /// <summary>"photo.jpg" becomes "photo (2026-01-31 14.05.09).jpg".</summary>
    public static string VersionName(string fileName, DateTime savedAt, int attempt = 0)
    {
        var (stem, extension) = SplitName(fileName);
        var stamp = savedAt.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture);
        return attempt == 0 ? $"{stem} ({stamp}){extension}" : $"{stem} ({stamp} {attempt + 1:000}){extension}";
    }

    /// <summary>Whether a name in the older versions folder is a version of the given file.</summary>
    public static bool IsVersionOf(string versionName, string fileName)
    {
        var (stem, extension) = SplitName(fileName);
        return versionName.StartsWith(stem + " (", Comparison)
            && versionName.EndsWith(")" + extension, Comparison)
            && versionName.Length >= stem.Length + extension.Length + 3
            && VersionStamp().IsMatch(versionName[(stem.Length + 1)..(versionName.Length - extension.Length)]);
    }

    /// <summary>Sorts versions of one file by when they were saved.</summary>
    public static string VersionOrder(string versionName, string fileName)
    {
        var (stem, extension) = SplitName(fileName);
        return versionName[(stem.Length + 2)..(versionName.Length - extension.Length - 1)];
    }

    /// <summary>Works out which file an older version belongs to and when it was replaced. Returns null for any other name.</summary>
    public static (string FileName, DateTime ReplacedAt)? ReadVersionName(string versionName)
    {
        var match = VersionInName().Match(versionName);
        return match.Success && DateTime.TryParseExact(match.Groups["at"].Value, "yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? (match.Groups["stem"].Value + match.Groups["extension"].Value, at)
            : null;
    }

    private static (string Stem, string Extension) SplitName(string fileName)
    {
        var locked = fileName.EndsWith(Security.EncryptedFile.Extension, Comparison) ? fileName[^Security.EncryptedFile.Extension.Length..] : "";
        var plain = fileName[..^locked.Length];
        var extension = Path.GetExtension(plain);
        var stem = plain[..^extension.Length];
        return stem.Length == 0 ? (plain, locked) : (stem, extension + locked);
    }

    [GeneratedRegex(@"^(?<stem>.+) \((?<at>\d{4}-\d\d-\d\d \d\d\.\d\d\.\d\d)( \d{3})?\)(?<extension>(\.[^.]*)?)$")]
    private static partial Regex VersionInName();

    [GeneratedRegex(@"^\(\d{4}-\d\d-\d\d \d\d\.\d\d\.\d\d( \d{3})?\)$")]
    private static partial Regex VersionStamp();

    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedName();
}
