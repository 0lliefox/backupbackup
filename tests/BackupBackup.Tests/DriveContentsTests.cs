using BackupBackup.Core.Alerts;
using BackupBackup.Core.Recovery;
using ZXing;
using ZXing.Common;

namespace BackupBackup.Tests;

public sealed class DriveContentsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "backup-backup-tests", Guid.NewGuid().ToString("N"));

    private string Drive => Path.Combine(_root, "drive");

    private string Pc => Path.Combine(_root, "pc");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private static void Write(string path, int size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
    }

    [Fact]
    public void Finds_which_drive_folders_are_on_the_pc_and_which_files_are_only_on_the_drive()
    {
        for (var n = 0; n < 20; n++)
        {
            Write(Path.Combine(Pc, "Pictures", "2025", $"IMG_{n}.jpg"), 100 + n);
            Write(Path.Combine(Drive, "Family photos", "2025", $"IMG_{n}.jpg"), 100 + n);
            Write(Path.Combine(Pc, "Old Stuff", "Family tree", $"page {n}.doc"), 200 + n);
            Write(Path.Combine(Drive, "Family tree", $"page {n}.doc"), 200 + n);
        }

        Write(Path.Combine(Drive, "Family photos", "2009", "wedding.jpg"), 999);
        Write(Path.Combine(Drive, "Backup Backup", "PC (Sam)", "Files", "x.txt"), 5);
        Write(Path.Combine(Drive, "System Volume Information", "x"), 5);

        var scan = DriveContents.Scan(Drive, [Pc], [Path.Combine(Pc, "Pictures")], CancellationToken.None);

        var photos = scan.Folders.Single(f => f.Name == "Family photos");
        Assert.Equal((21, 20, true), (photos.Files, photos.OnPc, photos.Covered));
        Assert.Equal(Path.Combine(Pc, "Pictures"), photos.PcFolder);
        var tree = Assert.Single(scan.Suggestions);
        Assert.Equal(("Family tree", Path.Combine(Pc, "Old Stuff", "Family tree")), (tree.Name, tree.PcFolder));
        Assert.Equal("wedding.jpg", Path.GetFileName(Assert.Single(scan.OnlyOnDrive).Path));
        Assert.Equal(2, scan.Folders.Count);
    }

    [Fact]
    public void An_empty_drive_or_one_with_only_a_backup_has_nothing_to_show()
    {
        Directory.CreateDirectory(Drive);
        Assert.True(DriveContents.Scan(Drive, [Pc], [], CancellationToken.None).IsEmpty);
        Write(Path.Combine(Drive, "Backup Backup", "PC (Sam)", "Files", "x.txt"), 5);
        Assert.True(DriveContents.Scan(Drive, [Pc], [], CancellationToken.None).IsEmpty);
    }

    [Fact]
    public void Copying_back_never_replaces_anything_and_can_be_repeated()
    {
        Write(Path.Combine(Drive, "Old", "a.jpg"), 10);
        Write(Path.Combine(Drive, "Old", "b.jpg"), 20);
        var scan = DriveContents.Scan(Drive, [Pc], [], CancellationToken.None);
        var into = Path.Combine(Pc, "Desktop", DriveContents.BroughtBackFolder);
        Write(Path.Combine(into, "Old", "b.jpg"), 3);

        Assert.Equal(2, DriveContents.CopyToPc(scan.OnlyOnDrive, into, CancellationToken.None).Copied);
        Assert.Equal(3, new FileInfo(Path.Combine(into, "Old", "b.jpg")).Length);
        Assert.Equal(20, new FileInfo(Path.Combine(into, "Old", "b (2).jpg")).Length);
        Assert.Equal(0, DriveContents.CopyToPc(scan.OnlyOnDrive, into, CancellationToken.None).Copied);
        Assert.True(File.Exists(Path.Combine(Drive, "Old", "a.jpg")));
    }

    [Fact]
    public void The_qr_code_opens_the_ntfy_app_on_the_right_topic()
    {
        var code = SupportCode.Create();
        var squares = SupportCode.QrCode(code);

        // Draw it as a phone camera would see it, with a quiet border, and read it back.
        const int Scale = 6, Border = 4;
        var size = (squares.GetLength(0) + Border * 2) * Scale;
        var pixels = new byte[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var (row, column) = (y / Scale - Border, x / Scale - Border);
                var dark = row >= 0 && column >= 0 && row < squares.GetLength(0) && column < squares.GetLength(0) && squares[row, column];
                pixels[y * size + x] = dark ? (byte)0 : (byte)255;
            }
        }

        var reader = new BarcodeReaderGeneric { Options = new DecodingOptions { PossibleFormats = [BarcodeFormat.QR_CODE], PureBarcode = true } };
        var text = reader.Decode(new PlanarYUVLuminanceSource(pixels, size, size, 0, 0, size, size, false))?.Text;

        Assert.Equal($"ntfy://ntfy.sh/{code}?display=Backup+Backup", text);
    }
}
