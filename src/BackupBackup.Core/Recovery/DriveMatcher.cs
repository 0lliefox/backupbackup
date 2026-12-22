using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Recovery;

internal enum Match
{
    Same,
    NewerOnPc,
    NewerOnDrive,
}

/// <summary>
/// Pairs files on a drive with files on the PC. The drive's folders may be named and arranged in any way, so the
/// files that haven't changed show which PC folder each one came from, and that helps to place the ones that have.
/// When there isn't enough to go on, a file is left unpaired: wrongly saying it's on the PC would be the worse mistake.
/// </summary>
internal sealed partial class DriveMatcher(IReadOnlyList<DriveFile> onPc, Func<string, bool> isChosen, TimeSpan timeForReading, CancellationToken cancel)
{
    private const int Sample = 64 * 1024;
    private const int Samples = 5;

    /// <summary>Files up to this size are read in full, and larger ones in pieces.</summary>
    private const int ReadInFull = 1024 * 1024;

    /// <summary>Beyond this many identical copies, any of them will do.</summary>
    private const int MostToChooseFrom = 20;

    /// <summary>A name in more places than this, such as "index.html", says nothing about where a file came from.</summary>
    private const int TooManyPlaces = 200;

    /// <summary>How many files must agree before they say something about the others in their folder.</summary>
    private const int EnoughToAgree = 3;

    private static readonly HashSet<string> CommonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "document", "doc", "new", "newdocument", "newtextdocument", "newmicrosoftworddocument", "untitled", "letter", "note", "notes", "list", "report",
        "invoice", "receipt", "statement", "book", "presentation", "readme", "index", "file", "copy", "test", "draft", "backup", "data", "page", "scan", "image",
    };

    private static readonly HashSet<string> Pictures = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".heic", ".tif", ".tiff", ".gif", ".bmp", ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng",
        ".mp4", ".mov", ".avi", ".m4v", ".mts", ".3gp", ".mp3", ".m4a", ".wav",
    };

    private readonly ILookup<string, DriveFile> _byName = onPc.ToLookup(f => Path.GetFileName(f.Path), PathNames.Comparer);
    private readonly Dictionary<string, DriveFile> _byPath = onPc.DistinctBy(f => f.Path, PathNames.Comparer).ToDictionary(f => f.Path, PathNames.Comparer);
    private readonly ILookup<(string Name, long Size), DriveFile> _byNameAndSize = onPc.ToLookup(f => (Upper(Path.GetFileName(f.Path)), f.Size));
    private readonly ILookup<(string Extension, long Size), DriveFile> _byKindAndSize = onPc.Where(f => f.Size > 0).ToLookup(f => (Upper(Path.GetExtension(f.Path)), f.Size));
    private readonly Dictionary<(string, long, bool), ILookup<string, DriveFile>> _byContents = [];
    private readonly Dictionary<DriveFile, string?> _contents = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, Dictionary<string, int>> _agreed = new(PathNames.Comparer);
    private readonly Dictionary<DriveFile, (DriveFile Pc, Match Match)> _pairs = [];
    private readonly Stopwatch _reading = new();

    /// <summary>Whether time ran out before every file that needed reading was read, so some pairs may be missing or unchecked.</summary>
    public bool RanOutOfTime { get; private set; }

    public IReadOnlyDictionary<DriveFile, (DriveFile Pc, Match Match)> Pair(IReadOnlyList<DriveFile> onDrive)
    {
        PairCopies(onDrive);
        PairRenamed(Unpaired(onDrive));
        PairVersions(Unpaired(onDrive));
        return _pairs;
    }

    private List<DriveFile> Unpaired(IEnumerable<DriveFile> files) => files.Where(f => !_pairs.ContainsKey(f)).ToList();

    private void PairCopies(IReadOnlyList<DriveFile> onDrive)
    {
        var severalPlaces = new List<(DriveFile File, List<DriveFile> Copies)>();
        foreach (var file in onDrive)
        {
            cancel.ThrowIfCancellationRequested();
            var copies = SameContents(file, _byNameAndSize, (Upper(Path.GetFileName(file.Path)), file.Size), sameName: true);
            if (copies.Count == 1)
            {
                Add(file, copies[0], Match.Same);
            }
            else if (copies.Count > 1)
            {
                severalPlaces.Add((file, copies));
            }
        }

        // The files with only one possible place come first, because they help to choose between the others.
        foreach (var (file, copies) in severalPlaces)
        {
            Add(file, MostLikely(file, copies), Match.Same);
        }
    }

    private void PairRenamed(IReadOnlyList<DriveFile> files)
    {
        foreach (var file in files)
        {
            cancel.ThrowIfCancellationRequested();
            var copies = SameContents(file, _byKindAndSize, (Upper(Path.GetExtension(file.Path)), file.Size), sameName: false);
            if (copies.Count > 0)
            {
                Add(file, MostLikely(file, copies), Match.Same);
            }
        }
    }

    /// <summary>
    /// Finds the copies of a file among those that could be. A matching name, size and date is enough without reading
    /// it. If a file can't be read, a matching name or date is taken as good enough.
    /// </summary>
    private List<DriveFile> SameContents(DriveFile file, ILookup<(string, long), DriveFile> candidates, (string, long) key, bool sameName)
    {
        var possible = candidates[key];
        if (sameName && possible.Where(pc => IsSameDate(file, pc)).Take(MostToChooseFrom).ToList() is { Count: > 0 } sameDate)
        {
            return sameDate;
        }

        if (!possible.Any())
        {
            return [];
        }

        if (file.Size == 0)
        {
            return possible.Take(MostToChooseFrom).ToList();
        }

        if (ContentsOf(file) is not { } contents)
        {
            return possible.Where(pc => sameName || IsSameDate(file, pc)).Take(MostToChooseFrom).ToList();
        }

        if (!_byContents.TryGetValue((key.Item1, key.Item2, sameName), out var byContents))
        {
            _byContents[(key.Item1, key.Item2, sameName)] = byContents = possible.ToLookup(pc => ContentsOf(pc) ?? "");
        }

        var copies = byContents[contents].Take(MostToChooseFrom).ToList();
        return copies.Count > 0 ? copies : byContents[""].Where(pc => sameName || IsSameDate(file, pc)).Take(MostToChooseFrom).ToList();
    }

    private void PairVersions(IReadOnlyList<DriveFile> files)
    {
        foreach (var folder in files.GroupBy(FolderOf, PathNames.Comparer))
        {
            cancel.ThrowIfCancellationRequested();
            var agreed = _agreed.GetValueOrDefault(folder.Key) ?? [];

            // If nothing in the folder is unchanged, several names turning up together in one PC folder say the same thing.
            var names = folder.Where(f => !IsFromCamera(f)).Select(f => _byName[Path.GetFileName(f.Path)]).Where(v => v.Take(TooManyPlaces + 1).Count() <= TooManyPlaces)
                .SelectMany(v => v.Select(FolderOf).Distinct(PathNames.Comparer))
                .GroupBy(f => f, PathNames.Comparer).Where(g => g.Count() >= EnoughToAgree).ToDictionary(g => g.Key, g => g.Count(), PathNames.Comparer);
            foreach (var file in folder)
            {
                var versions = _byName[Path.GetFileName(file.Path)].Take(TooManyPlaces + 1).ToList();
                if (versions.Count > TooManyPlaces)
                {
                    versions = agreed.Keys.Select(f => _byPath.GetValueOrDefault(Path.Combine(f, Path.GetFileName(file.Path)))).OfType<DriveFile>().ToList();
                }

                if (versions.Count > 0 && FindVersion(file, versions, agreed, names) is { } pc)
                {
                    Add(file, pc, pc.ModifiedUtc - file.ModifiedUtc > ChangeFinder.TimeTolerance ? Match.NewerOnPc : Match.NewerOnDrive, agree: false);
                }
            }
        }
    }

    private static DriveFile? FindVersion(DriveFile file, List<DriveFile> versions, Dictionary<string, int> agreed, Dictionary<string, int> names)
    {
        var camera = IsFromCamera(file);
        var common = camera || IsCommon(file);
        if (Leader(versions, agreed, common ? EnoughToAgree : 1) is { } beside)
        {
            return beside;
        }

        if (camera)
        {
            return null;
        }

        if (Leader(versions, names, EnoughToAgree) is { } together)
        {
            return together;
        }

        if (common || !FolderSuggestions.IsPersonal(file.Path))
        {
            return null;
        }

        var sameFolderName = versions.Where(pc => Path.GetFileName(FolderOf(pc)).Equals(Path.GetFileName(FolderOf(file)), PathNames.Comparison)).ToList();
        return sameFolderName.Count == 1 ? sameFolderName[0] : versions.Count == 1 ? versions[0] : null;
    }

    /// <summary>The file in the folder with the most support, unless two are level.</summary>
    private static DriveFile? Leader(List<DriveFile> versions, Dictionary<string, int> support, int fewest)
    {
        var ranked = versions.Select(pc => (File: pc, Support: support.GetValueOrDefault(FolderOf(pc)))).Where(v => v.Support >= fewest).OrderByDescending(v => v.Support).Take(2).ToList();
        return ranked.Count == 0 || (ranked.Count == 2 && ranked[0].Support == ranked[1].Support) ? null : ranked[0].File;
    }

    private DriveFile MostLikely(DriveFile file, List<DriveFile> copies)
    {
        var agreed = _agreed.GetValueOrDefault(FolderOf(file)) ?? [];
        return copies.OrderByDescending(pc => isChosen(pc.Path)).ThenByDescending(pc => agreed.GetValueOrDefault(FolderOf(pc))).ThenByDescending(pc => IsSameDate(file, pc)).First();
    }

    private void Add(DriveFile file, DriveFile pc, Match match, bool agree = true)
    {
        _pairs[file] = (pc, match);
        if (agree && file.Size > 0)
        {
            var folder = FolderOf(file);
            if (!_agreed.TryGetValue(folder, out var places))
            {
                _agreed[folder] = places = new Dictionary<string, int>(PathNames.Comparer);
            }

            places[FolderOf(pc)] = places.GetValueOrDefault(FolderOf(pc)) + 1;
        }
    }

    private static string FolderOf(DriveFile file) => Path.GetDirectoryName(file.Path)!;

    /// <summary>Drives formatted as FAT can be an hour out when the clocks change.</summary>
    private static bool IsSameDate(DriveFile a, DriveFile b)
    {
        var apart = (a.ModifiedUtc - b.ModifiedUtc).Duration();
        return apart <= ChangeFinder.TimeTolerance || (apart - TimeSpan.FromHours(1)).Duration() <= ChangeFinder.TimeTolerance;
    }

    /// <summary>Names a camera or phone gives out again and again, such as IMG_0001. One with a full date in it is different.</summary>
    private static bool IsFromCamera(DriveFile file)
    {
        var stem = Path.GetFileNameWithoutExtension(file.Path);
        return Pictures.Contains(Path.GetExtension(file.Path)) && stem.Any(char.IsDigit) && stem.Count(char.IsDigit) < 8
            && (stem.Count(char.IsLetter) <= 4 || CameraWords().IsMatch(stem));
    }

    private static bool IsCommon(DriveFile file) =>
        CommonNames.Contains(string.Concat(Path.GetFileNameWithoutExtension(file.Path).Where(char.IsLetter)));

    private static string Upper(string text) => text.ToUpperInvariant();

    /// <summary>
    /// A fingerprint of what's in a file, taken from pieces across a large one. Null if it can't be read, isn't really
    /// on this PC, or enough time has been spent reading already. Each file is only read once.
    /// </summary>
    private string? ContentsOf(DriveFile file)
    {
        if (_contents.TryGetValue(file, out var known))
        {
            return known;
        }

        if (file.OnlineOnly)
        {
            return null;
        }

        if (_reading.Elapsed >= timeForReading)
        {
            RanOutOfTime = true;
            return null;
        }

        _reading.Start();
        try
        {
            cancel.ThrowIfCancellationRequested();
            using var handle = File.OpenHandle(file.Path, share: FileShare.ReadWrite | FileShare.Delete);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[Sample];
            var pieces = file.Size <= ReadInFull ? (int)((file.Size + Sample - 1) / Sample) : Samples;
            for (var piece = 0; piece < pieces; piece++)
            {
                var at = file.Size <= ReadInFull ? (long)piece * Sample : (file.Size - Sample) * piece / (pieces - 1);
                hash.AppendData(buffer, 0, RandomAccess.Read(handle, buffer, at));
            }

            return _contents[file] = Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return _contents[file] = null;
        }
        finally
        {
            _reading.Stop();
        }
    }

    [GeneratedRegex(@"^\W*(image|photo|picture|video|clip|scan|track|audio|recording|screenshot)[\W_]*\d+\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex CameraWords();
}
