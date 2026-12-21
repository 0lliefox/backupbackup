using System.Security.Cryptography;
using System.Text;

namespace BackupBackup.Core.Security;

/// <summary>
/// The locked copies of a backup's data key: one opens with the password, the other with the recovery code.
/// This is stored on the drive. The key itself never is.
/// </summary>
public sealed record BackupLock(int Iterations, BackupLock.SealedKey Password, BackupLock.SealedKey Recovery)
{
    private const int DefaultIterations = 600_000;
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";
    private const int CodeLength = 25;

    public sealed record SealedKey(byte[] Salt, byte[] Nonce, byte[] Data, byte[] Tag);

    public static (BackupLock Lock, byte[] DataKey, string RecoveryCode) Create(string password, int iterations = DefaultIterations)
    {
        var dataKey = RandomNumberGenerator.GetBytes(32);
        var code = RandomNumberGenerator.GetString(CodeAlphabet, CodeLength);
        var backupLock = new BackupLock(iterations, Seal(dataKey, password, iterations), Seal(dataKey, code, iterations));
        return (backupLock, dataKey, string.Join('-', code.Chunk(5).Select(c => new string(c))));
    }

    /// <summary>Opens the lock with either the password or the recovery code. Returns null if neither fits.</summary>
    public byte[]? TryOpen(string passwordOrCode)
    {
        if (Iterations is < 1 or > 10_000_000)
        {
            throw new InvalidDataException("The backup's password details are damaged.");
        }

        var code = new string(passwordOrCode.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return Open(Password, passwordOrCode) ?? (code.Length == CodeLength ? Open(Recovery, code) : null);
    }

    private static SealedKey Seal(byte[] dataKey, string secret, int iterations)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = new byte[dataKey.Length];
        var tag = new byte[16];
        using var cipher = new AesGcm(Derive(secret, salt, iterations), tag.Length);
        cipher.Encrypt(nonce, dataKey, data, tag);
        return new SealedKey(salt, nonce, data, tag);
    }

    private byte[]? Open(SealedKey key, string secret)
    {
        var dataKey = new byte[key.Data.Length];
        using var cipher = new AesGcm(Derive(secret, key.Salt, Iterations), key.Tag.Length);
        try
        {
            cipher.Decrypt(key.Nonce, key.Data, key.Tag, dataKey);
            return dataKey;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }

    private static byte[] Derive(string secret, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, 32);
}
