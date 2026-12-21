using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BackupBackup.Core.Security;

/// <summary>
/// The format of a password-protected file: a header with a random salt, then 64 KB blocks sealed with
/// AES-256-GCM. Each block is bound to its position and to whether it is the last, so blocks can't be
/// swapped, dropped or cut off without being noticed.
/// </summary>
public static class EncryptedFile
{
    public const string Extension = ".locked";

    internal const int BlockSize = 64 * 1024;
    internal const int TagSize = 16;
    internal const int HeaderSize = 4 + SaltSize;
    private const int SaltSize = 16;

    private static ReadOnlySpan<byte> Magic => "BBK1"u8;

    public static long StoredSize(long plainSize) =>
        HeaderSize + plainSize + TagSize * Math.Max(1, (plainSize + BlockSize - 1) / BlockSize);

    public static long PlainSize(long storedSize)
    {
        var sealedBytes = Math.Max(0, storedSize - HeaderSize);
        var blocks = Math.Max(1, (sealedBytes + BlockSize + TagSize - 1) / (BlockSize + TagSize));
        return Math.Max(0, sealedBytes - blocks * TagSize);
    }

    public static Stream CreateWriter(Stream output, byte[] dataKey) => new Writer(output, dataKey);

    public static Stream CreateReader(Stream input, byte[] dataKey) => new Reader(input, dataKey);

    private static AesGcm FileCipher(byte[] dataKey, ReadOnlySpan<byte> salt)
    {
        Span<byte> fileKey = stackalloc byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, dataKey, fileKey, salt, "BackupBackup file"u8);
        return new AesGcm(fileKey, TagSize);
    }

    private static void FillNonce(Span<byte> nonce, long block, bool last)
    {
        nonce.Clear();
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], block);
        nonce[0] = last ? (byte)1 : (byte)0;
    }

    private sealed class Writer : ForwardStream
    {
        private readonly Stream _output;
        private readonly AesGcm _cipher;
        private readonly byte[] _block = new byte[BlockSize];
        private readonly byte[] _sealed = new byte[BlockSize + TagSize];
        private int _filled;
        private long _index;
        private bool _finished;

        public Writer(Stream output, byte[] dataKey)
        {
            _output = output;
            Span<byte> salt = stackalloc byte[SaltSize];
            RandomNumberGenerator.Fill(salt);
            _cipher = FileCipher(dataKey, salt);
            output.Write(Magic);
            output.Write(salt);
        }

        public override bool CanWrite => true;

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                // A full block is only written once more data arrives, so the last one can be marked.
                if (_filled == BlockSize)
                {
                    Seal(last: false);
                }

                var take = Math.Min(buffer.Length, BlockSize - _filled);
                buffer[..take].CopyTo(_block.AsSpan(_filled));
                _filled += take;
                buffer = buffer[take..];
            }
        }

        public override void Flush()
        {
        }

        /// <summary>Seals the last block. If copying failed part way, the caller must discard the output.</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_finished)
            {
                _finished = true;
                try
                {
                    Seal(last: true);
                }
                finally
                {
                    _cipher.Dispose();
                    CryptographicOperations.ZeroMemory(_block);
                }
            }

            base.Dispose(disposing);
        }

        private void Seal(bool last)
        {
            Span<byte> nonce = stackalloc byte[12];
            FillNonce(nonce, _index++, last);
            _cipher.Encrypt(nonce, _block.AsSpan(0, _filled), _sealed.AsSpan(0, _filled), _sealed.AsSpan(_filled, TagSize));
            _output.Write(_sealed, 0, _filled + TagSize);
            _filled = 0;
        }
    }

    private sealed class Reader : ForwardStream
    {
        private readonly Stream _input;
        private readonly AesGcm _cipher;
        private readonly byte[] _plain = new byte[BlockSize];
        private byte[] _current = new byte[BlockSize + TagSize];
        private byte[] _next = new byte[BlockSize + TagSize];
        private int _currentLength;
        private int _nextLength;
        private int _available;
        private int _position;
        private long _index;
        private bool _ended;

        public Reader(Stream input, byte[] dataKey)
        {
            _input = input;
            Span<byte> header = stackalloc byte[HeaderSize];
            if (input.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize || !header[..4].SequenceEqual(Magic))
            {
                throw new InvalidDataException("This isn't a password-protected backup file.");
            }

            _cipher = FileCipher(dataKey, header[4..]);
            _nextLength = input.ReadAtLeast(_next, _next.Length, throwOnEndOfStream: false);
        }

        public override bool CanRead => true;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            while (_position == _available)
            {
                if (_ended || buffer.Length == 0)
                {
                    return 0;
                }

                Open();
            }

            var take = Math.Min(buffer.Length, _available - _position);
            _plain.AsSpan(_position, take).CopyTo(buffer);
            _position += take;
            return take;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _cipher.Dispose();
                CryptographicOperations.ZeroMemory(_plain);
            }

            base.Dispose(disposing);
        }

        private void Open()
        {
            (_current, _next) = (_next, _current);
            _currentLength = _nextLength;
            _nextLength = _currentLength == _current.Length ? _input.ReadAtLeast(_next, _next.Length, throwOnEndOfStream: false) : 0;
            var last = _nextLength == 0;
            if (_currentLength < TagSize)
            {
                throw new InvalidDataException("The backup file is incomplete.");
            }

            Span<byte> nonce = stackalloc byte[12];
            FillNonce(nonce, _index++, last);
            var length = _currentLength - TagSize;
            try
            {
                _cipher.Decrypt(nonce, _current.AsSpan(0, length), _current.AsSpan(length, TagSize), _plain.AsSpan(0, length));
            }
            catch (AuthenticationTagMismatchException e)
            {
                throw new InvalidDataException("The backup file is damaged.", e);
            }

            _available = length;
            _position = 0;
            _ended = last;
        }
    }

    private abstract class ForwardStream : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
