using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace BackupBackup.Core.Storage;

public static class StoredHash
{
    private const int BlockSize = 1024 * 1024;
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    /// <summary>
    /// Reads a file back and returns its checksum. On Windows this skips the memory cache,
    /// so it checks what actually reached the drive rather than what Windows remembers sending.
    /// </summary>
    /// <param name="afterEachBlock">Called between pieces, so the work can be paced.</param>
    public static unsafe string Compute(string path, CancellationToken cancel = default, Action? afterEachBlock = null)
    {
        var options = OperatingSystem.IsWindows() ? NoBuffering : FileOptions.SequentialScan;
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, options);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var memory = NativeMemory.AlignedAlloc(BlockSize, 4096);
        try
        {
            var buffer = new Span<byte>(memory, BlockSize);
            long offset = 0;
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var read = RandomAccess.Read(handle, buffer, offset);
                hash.AppendData(buffer[..read]);
                offset += read;
                afterEachBlock?.Invoke();
                if (read < BlockSize && offset >= RandomAccess.GetLength(handle))
                {
                    return Convert.ToHexString(hash.GetHashAndReset());
                }
            }
        }
        finally
        {
            NativeMemory.AlignedFree(memory);
        }
    }
}
