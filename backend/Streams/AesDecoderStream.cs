using System.Security.Cryptography;
using NzbWebDAV.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Streams
{
    internal sealed class AesDecoderStream : Stream, IPlaybackRangeHintStream
    {
        private readonly Stream _mStream;
        private Aes _aes; // keep Aes alive for transform lifetime
        private ICryptoTransform _mDecoder;
        private readonly byte[] _plainBuffer; // decrypted bytes cache
        private int _plainStart;
        private int _plainEnd;
        private readonly byte[] _cipherBuffer; // buffer to read ciphertext blocks in chunks
        private int _partialCipherCount; // unaligned tail bytes preserved across interrupted reads

        private long _mWritten; // number of decoded bytes returned already
        private readonly long _mLimit;
        private readonly int _decodedPrefixLength;
        private bool _isDisposed;
        private long? _pendingSeekPosition = null;

        // store for reinitializing on Seek
        private readonly byte[] _mKey;
        private readonly byte[] _mBaseIv;

        private const int BlockSize = 16;
        private const int DefaultPlainBufferSize = 64 << 10; // 65536 (matches PlaybackTransferPump.CopyBufferSize)

        public AesDecoderStream(Stream input, AesParams aesParams)
        {
            _mStream = input ?? throw new ArgumentNullException(nameof(input));
            _mLimit = aesParams.DecodedSize;
            _decodedPrefixLength = aesParams.DecodedPrefixLength;
            if (_decodedPrefixLength != 0)
            {
                if (_decodedPrefixLength >= 2 * BlockSize || _mLimit < 0 ||
                    _mLimit > input.Length - _decodedPrefixLength)
                    throw new InvalidDataException("Invalid encrypted member range.");
                _pendingSeekPosition = 0;
            }
            _mKey = aesParams.Key ?? throw new ArgumentNullException(nameof(aesParams.Key));
            _mBaseIv = aesParams.Iv ?? throw new ArgumentNullException(nameof(aesParams.Iv));

            if (((uint)input.Length & (BlockSize - 1)) != 0)
            {
                throw new NotSupportedException("AES decoder does not support padding.");
            }

            // Create and hold Aes instance for the lifetime of this stream (safer)
            _aes = Aes.Create();
            _aes.Mode = CipherMode.CBC;
            _aes.Padding = PaddingMode.None;

            _mDecoder = _aes.CreateDecryptor(_mKey, _mBaseIv);

            // plain buffer - capacity should be multiple of block size and >= one block
            var psize = DefaultPlainBufferSize;
            if ((psize & (BlockSize - 1)) != 0) psize += BlockSize - (psize & (BlockSize - 1));
            if (psize < BlockSize) psize = BlockSize;
            _plainBuffer = new byte[psize];

            // Match the plaintext capacity so a normal playback read decrypts
            // 4 KB at a time instead of issuing 32 separate 128-byte reads.
            _cipherBuffer = new byte[psize];

            _plainStart = _plainEnd = 0;
            _mWritten = 0;
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (_isDisposed) return;
                _isDisposed = true;
                if (disposing)
                {
                    _mStream.Dispose();
                    _mDecoder?.Dispose();
                    _aes?.Dispose();
                }
            }
            finally
            {
                base.Dispose(disposing);
            }
        }

        public override void Flush() => throw new NotImplementedException();

        public override long Position
        {
            get => _pendingSeekPosition ?? _mWritten;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override bool CanWrite => false;
        public override long Length => _mLimit;
        public override bool CanRead => true;
        public override bool CanSeek => true;

        public override int Read(byte[] buffer, int offset, int count)
        {
            return ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset > buffer.Length || count > buffer.Length - offset)
                throw new ArgumentOutOfRangeException();
            ct.ThrowIfCancellationRequested();
            if (count == 0 || Position == _mLimit) return 0;

            // Perform pending seek (deferred heavy work)
            if (_pendingSeekPosition != null)
            {
                var pos = _pendingSeekPosition.Value;
                await SeekInternalAsync(pos, ct).ConfigureAwait(false);
                _pendingSeekPosition = null;
            }

            // Cap to remaining logical decoded bytes
            int toReturnAllowed = (int)Math.Min(count, _mLimit - _mWritten);
            int totalCopied = 0;

            // First, deliver any already-decrypted bytes in the plain buffer
            if (_plainEnd > _plainStart)
            {
                int have = _plainEnd - _plainStart;
                int take = Math.Min(have, toReturnAllowed);
                Buffer.BlockCopy(_plainBuffer, _plainStart, buffer, offset, take);
                _plainStart += take;
                _mWritten += take;
                totalCopied += take;
                toReturnAllowed -= take;
                offset += take;

                if (_plainStart == _plainEnd)
                {
                    _plainStart = _plainEnd = 0;
                }

                if (toReturnAllowed == 0 || _mWritten == _mLimit)
                    return totalCopied;
            }

            // Now read ciphertext and decrypt blocks without over-reading past
            // the block-aligned span needed by the caller.
            while (totalCopied == 0 && toReturnAllowed > 0 && _mWritten < _mLimit)
            {
                int neededAligned = ((toReturnAllowed + BlockSize - 1) / BlockSize) * BlockSize;
                int desiredTotal = Math.Min(_cipherBuffer.Length, Math.Max(BlockSize, neededAligned));
                int cipherRead = _partialCipherCount;
                if (cipherRead < desiredTotal)
                {
                    int toRead = desiredTotal - cipherRead;
                    int firstRead = await _mStream.ReadAsync(_cipherBuffer, cipherRead, toRead, ct)
                        .ConfigureAwait(false);
                    if (firstRead == 0)
                    {
                        if (cipherRead == 0)
                            throw new EndOfStreamException("Ciphertext ended before the declared decoded length.");
                        throw new EndOfStreamException(
                            "Unexpected end of ciphertext stream (not a multiple of block size).");
                    }

                    cipherRead += firstRead;
                    _partialCipherCount = cipherRead;
                }

                // If we didn't read an integral number of blocks, finish the partial
                // block while keeping _partialCipherCount updated so a mid-block
                // cancellation or error never desyncs CBC block alignment.
                while ((cipherRead & (BlockSize - 1)) != 0)
                {
                    int need = BlockSize - (cipherRead & (BlockSize - 1));
                    int r = await _mStream.ReadAsync(_cipherBuffer, cipherRead, need, ct).ConfigureAwait(false);
                    if (r == 0)
                    {
                        // corrupt ciphertext (not multiple of blocksize)
                        throw new EndOfStreamException(
                            "Unexpected end of ciphertext stream (not a multiple of block size).");
                    }

                    cipherRead += r;
                    _partialCipherCount = cipherRead;
                }

                // All bytes in _cipherBuffer[0..cipherRead] now form whole AES blocks.
                _partialCipherCount = 0;

                // Decrypt as many whole blocks as will fit into the plainBuffer
                int decryptOffset = 0;
                while (decryptOffset < cipherRead)
                {
                    int cipherRemaining = cipherRead - decryptOffset;
                    int plainSpace = _plainBuffer.Length - _plainEnd;
                    // If there is no plain space, compact the buffer if possible
                    if (plainSpace < BlockSize && _plainStart > 0)
                    {
                        int existing = _plainEnd - _plainStart;
                        if (existing > 0)
                            Buffer.BlockCopy(_plainBuffer, _plainStart, _plainBuffer, 0, existing);
                        _plainStart = 0;
                        _plainEnd = existing;
                        plainSpace = _plainBuffer.Length - _plainEnd;
                    }

                    // How many cipher bytes (multiple of blocksize) can we process now?
                    int processBytes = Math.Min(cipherRemaining, plainSpace & ~(BlockSize - 1));
                    if (processBytes == 0)
                    {
                        // plain buffer cannot accept even one block; we must stop decrypting and allow copying out
                        break;
                    }

                    int processed = _mDecoder.TransformBlock(_cipherBuffer, decryptOffset, processBytes, _plainBuffer,
                        _plainEnd);
                    decryptOffset += processBytes;
                    _plainEnd += processed;
                }

                // Copy decrypted bytes to destination
                if (_plainEnd > _plainStart)
                {
                    int have = _plainEnd - _plainStart;
                    int take = Math.Min(have, toReturnAllowed);
                    Buffer.BlockCopy(_plainBuffer, _plainStart, buffer, offset, take);
                    _plainStart += take;
                    _mWritten += take;
                    totalCopied += take;
                    toReturnAllowed -= take;
                    offset += take;

                    if (_plainStart == _plainEnd)
                    {
                        _plainStart = _plainEnd = 0;
                    }
                }
            }

            return totalCopied;
        }

        public void SetReadBudget(long? maxBytes)
        {
            if (_mStream is not IPlaybackRangeHintStream hint) return;
            if (maxBytes is not { } b)
            {
                hint.SetReadBudget(null);
                return;
            }

            // Include headroom for CBC previous-block IV read and block-boundary alignment.
            const long overhead = BlockSize * 3;
            var padded = b > long.MaxValue - overhead ? long.MaxValue : Math.Max(0L, b) + overhead;
            hint.SetReadBudget(padded);
        }

        public override void SetLength(long value) => throw new NotImplementedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotImplementedException();

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            long target;
            switch (origin)
            {
                case SeekOrigin.Begin:
                    target = offset;
                    break;
                case SeekOrigin.Current:
                    target = checked(Position + offset);
                    break;
                case SeekOrigin.End:
                    target = checked(_mLimit + offset);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(origin), origin, null);
            }

            if (target < 0 || target > _mLimit)
                throw new ArgumentOutOfRangeException(nameof(offset), "Seek position outside stream limits");

            if (!_pendingSeekPosition.HasValue && target == _mWritten)
                return target;

            // Defer heavy work to next ReadAsync (seek is "instant")
            _pendingSeekPosition = target;
            // clear decrypted and partial ciphertext buffers so they don't leak across seeks
            _plainStart = _plainEnd = 0;
            _partialCipherCount = 0;
            return target;
        }

        /// <summary>
        /// Perform the real seek work: set underlying stream position to correct ciphertext block,
        /// create a decryptor with appropriate IV (previous ciphertext block or base IV),
        /// and populate the plain buffer if seeking into the middle of a block.
        /// </summary>
        private async Task SeekInternalAsync(long offset, CancellationToken ct)
        {
            if (offset < 0 || offset > _mLimit) throw new ArgumentOutOfRangeException(nameof(offset));

            using var discardZeroFill = new PlaybackZeroFillScope(discard: true);
            // Position and Length stay relative to the member. Only CBC
            // block selection uses the offset within the mapped ciphertext.
            long decodedOffset = checked(offset + _decodedPrefixLength);
            long blockIndex = decodedOffset / BlockSize;
            int blockOffset = (int)(decodedOffset % BlockSize);

            long cipherPosForRead = (blockIndex > 0) ? (blockIndex - 1) * BlockSize : 0L;
            _mStream.Seek(cipherPosForRead, SeekOrigin.Begin);
            _partialCipherCount = 0;

            // determine IV: previous ciphertext block (if blockIndex>0) or base IV
            var iv = new byte[BlockSize];
            if (blockIndex > 0)
            {
                int read = 0;
                while (read < BlockSize)
                {
                    int r = await _mStream.ReadAsync(iv, read, BlockSize - read, ct).ConfigureAwait(false);
                    if (r == 0) throw new EndOfStreamException("Unable to read previous block for IV during seek.");
                    read += r;
                }
                // after this read, stream at start of target block
            }
            else
            {
                Buffer.BlockCopy(_mBaseIv, 0, iv, 0, BlockSize);
                // stream already at start (0)
            }

            // recreate decryptor using existing Aes instance
            _mDecoder?.Dispose();
            _mDecoder = _aes.CreateDecryptor(_mKey, iv);

            // reset plain buffer
            _plainStart = _plainEnd = 0;

            // If seeking into middle of block, decrypt that block and store remainder
            if (blockOffset > 0)
            {
                var block = new byte[BlockSize];
                int read = 0;
                while (read < BlockSize)
                {
                    int r = await _mStream.ReadAsync(block, read, BlockSize - read, ct).ConfigureAwait(false);
                    if (r == 0) throw new EndOfStreamException("Unable to read target block during seek.");
                    read += r;
                }

                var tempPlain = new byte[BlockSize];
                int dec = _mDecoder.TransformBlock(block, 0, BlockSize, tempPlain, 0);
                if (dec != BlockSize) throw new CryptographicException("Unexpected decrypted block size during seek.");

                int remainder = BlockSize - blockOffset;
                if (remainder > 0)
                {
                    if (remainder > _plainBuffer.Length)
                        throw new InvalidOperationException("Plain buffer too small for remainder.");
                    Buffer.BlockCopy(tempPlain, blockOffset, _plainBuffer, 0, remainder);
                    _plainStart = 0;
                    _plainEnd = remainder;
                }
            }
            _mWritten = offset;
        }

        public override void Close()
        {
            Dispose(true);
            base.Close();
        }
    }
}
