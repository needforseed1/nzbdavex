using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SharpCompress.Common.Rar.Headers;

namespace SharpCompress.Common.Rar;

[SuppressMessage(
    "Security",
    "CA5350:Do Not Use Weak Cryptographic Algorithms",
    Justification = "RAR3 key derivation is SHA-1 based by format definition."
)]
internal class CryptKey3 : ICryptKey
{
    const int AES_128 = 128;

    private readonly string _password;
    private readonly Rar3DerivedKeyCache _derivedKeyCache;

    public CryptKey3(string? password)
        : this(password, new Rar3DerivedKeyCache()) { }

    internal CryptKey3(string? password, Rar3DerivedKeyCache derivedKeyCache)
    {
        _password = password ?? string.Empty;
        _derivedKeyCache = derivedKeyCache;
    }

    public ICryptoTransform Transformer(byte[] salt, CancellationToken cancellationToken = default)
    {
        var derivedKey = _derivedKeyCache.GetOrCreate(
            _password,
            salt,
            () => DeriveKey(_password, salt, cancellationToken),
            cancellationToken
        );

        cancellationToken.ThrowIfCancellationRequested();
        using var aes = Aes.Create();
        aes.KeySize = AES_128;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = derivedKey.Key;
        aes.IV = derivedKey.InitV;
        return aes.CreateDecryptor();
    }

    internal static Rar3DerivedKeyMaterial DeriveKey(
        string password, byte[] salt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var aesIV = new byte[EncryptionConstV5.SIZE_INITV];
        var aesKey = new byte[EncryptionConstV5.SIZE_INITV];
        var rawLength = checked(2 * password.Length);
        var prefixLength = checked(rawLength + EncryptionConstV5.SIZE_SALT30);
        var entryLength = checked(prefixLength + 3);
        var rawPassword = new byte[prefixLength];
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        // Batch multiple rounds into one L1-sized buffer per OpenSSL SHA-1 update
        // to eliminate ~524k per-round P/Invoke transitions while keeping scratch
        // memory bounded (~16 KiB) and cooperative cancellation <= 256 rounds.
        const int maxBatchBytes = 16 * 1024;
        const int maxBatchRounds = 256;
        var batchRounds = Math.Clamp(maxBatchBytes / entryLength, 1, maxBatchRounds);
        var batchBufferLength = checked(entryLength * batchRounds);
        var batchBuffer = ArrayPool<byte>.Shared.Rent(batchBufferLength);
        Span<byte> digest = stackalloc byte[20];
        var succeeded = false;
        try
        {
            // Preserve the existing RAR3 password encoding for archive compatibility.
            for (var p = 0; p < password.Length; p++)
                rawPassword[p * 2] = passwordBytes[p];
            salt.CopyTo(rawPassword, rawLength);

            for (var slot = 0; slot < batchRounds; slot++)
                rawPassword.CopyTo(batchBuffer, slot * entryLength);

            // Keep only the incremental SHA state instead of the entire 262144-round
            // input. GetCurrentHash snapshots the state for the format's IV samples.
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            const int rounds = 1 << 18;
            const int ivStep = rounds / EncryptionConstV5.SIZE_INITV; // 16384
            var i = 0;
            while (i < rounds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((i & (ivStep - 1)) == 0)
                {
                    batchBuffer[prefixLength] = (byte)i;
                    batchBuffer[prefixLength + 1] = (byte)(i >> 8);
                    batchBuffer[prefixLength + 2] = (byte)(i >> 16);
                    hash.AppendData(batchBuffer.AsSpan(0, entryLength));
                    hash.GetCurrentHash(digest);
                    cancellationToken.ThrowIfCancellationRequested();
                    aesIV[i / ivStep] = digest[19];
                    i++;
                    continue;
                }

                var nextIv = ((i / ivStep) + 1) * ivStep;
                var count = Math.Min(batchRounds, Math.Min(rounds - i, nextIv - i));
                var counterOffset = prefixLength;
                for (var k = 0; k < count; k++)
                {
                    var r = i + k;
                    batchBuffer[counterOffset] = (byte)r;
                    batchBuffer[counterOffset + 1] = (byte)(r >> 8);
                    batchBuffer[counterOffset + 2] = (byte)(r >> 16);
                    counterOffset += entryLength;
                }

                hash.AppendData(batchBuffer.AsSpan(0, count * entryLength));
                i += count;
            }
            cancellationToken.ThrowIfCancellationRequested();
            hash.GetCurrentHash(digest);
            cancellationToken.ThrowIfCancellationRequested();
            for (var a = 0; a < 4; a++)
                for (var j = 0; j < 4; j++)
                    aesKey[(a * 4) + j] = digest[(a * 4) + 3 - j];
            succeeded = true;
            return new Rar3DerivedKeyMaterial(aesKey, aesIV);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(batchBuffer.AsSpan(0, batchBufferLength));
            ArrayPool<byte>.Shared.Return(batchBuffer);
            CryptographicOperations.ZeroMemory(rawPassword);
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(digest);
            if (!succeeded)
            {
                CryptographicOperations.ZeroMemory(aesKey);
                CryptographicOperations.ZeroMemory(aesIV);
            }
        }
    }
}
