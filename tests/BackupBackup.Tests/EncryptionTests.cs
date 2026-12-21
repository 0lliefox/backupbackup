using System.Security.Cryptography;
using System.Text;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Security;

namespace BackupBackup.Tests;

public sealed class EncryptionTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(131072)]
    [InlineData(300000)]
    public void Any_length_comes_back_the_same(int length)
    {
        var plain = RandomNumberGenerator.GetBytes(length);
        var stored = Lock(plain);

        Assert.Equal(EncryptedFile.StoredSize(length), stored.Length);
        Assert.Equal(plain, Unlock(stored));
    }

    [Fact]
    public void Damage_and_missing_parts_are_noticed()
    {
        var stored = Lock(RandomNumberGenerator.GetBytes(200_000));
        var flipped = stored.ToArray();
        flipped[100_000] ^= 1;

        Assert.Throws<InvalidDataException>(() => Unlock(flipped));
        Assert.Throws<InvalidDataException>(() => Unlock(stored[..^10]));
        // Cut exactly between two blocks.
        Assert.Throws<InvalidDataException>(() => Unlock(stored[..(20 + 2 * (65536 + 16))]));
        Assert.Throws<InvalidDataException>(() => Unlock(stored[..20]));
    }

    [Fact]
    public void Opens_with_the_password_or_the_recovery_code_only()
    {
        var (backupLock, key, code) = BackupLock.Create("café 123", iterations: 1000);

        Assert.Equal(key, backupLock.TryOpen("café 123"));
        Assert.Equal(key, backupLock.TryOpen(code));
        Assert.Equal(key, backupLock.TryOpen(" " + code.ToLowerInvariant().Replace('-', ' ')));
        Assert.Null(backupLock.TryOpen("cafe 123"));
        Assert.Null(backupLock.TryOpen(""));
    }

    [Fact]
    public void A_locked_backup_hides_contents_and_still_spots_changes()
    {
        var (backupLock, key, _) = BackupLock.Create("secret", iterations: 1000);
        using var folders = new TestFolders(backupLock);
        folders.Write("letter.txt", "private words");

        Assert.True(folders.Run(dataKey: key).EverythingSaved);
        Assert.Equal(0, folders.Run(dataKey: key).FilesToSave);
        folders.Write("letter.txt", "more private words", new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(1, folders.Run(dataKey: key).FilesReplaced);

        Assert.Single(folders.Store.OlderVersionsOf("Documents/letter.txt"));
        foreach (var file in Directory.EnumerateFiles(folders.Store.Folder, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("private words", Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        }

        using var stored = File.OpenRead(folders.Store.PathFor("Documents/letter.txt"));
        using var reader = EncryptedFile.CreateReader(stored, key);
        Assert.Equal("more private words", new StreamReader(reader).ReadToEnd());
    }

    private static byte[] Lock(byte[] plain)
    {
        var output = new MemoryStream();
        using (var writer = EncryptedFile.CreateWriter(output, Key))
        {
            writer.Write(plain);
        }

        return output.ToArray();
    }

    private static byte[] Unlock(byte[] stored)
    {
        using var reader = EncryptedFile.CreateReader(new MemoryStream(stored), Key);
        var plain = new MemoryStream();
        reader.CopyTo(plain);
        return plain.ToArray();
    }
}
