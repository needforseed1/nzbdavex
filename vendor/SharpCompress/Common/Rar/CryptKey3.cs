using System;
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
        var rawPassword = new byte[checked(rawLength + EncryptionConstV5.SIZE_SALT30)];
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        Span<byte> counter = stackalloc byte[3];
        Span<byte> digest = stackalloc byte[20];
        var succeeded = false;
        try
        {
            // Preserve the existing RAR3 password encoding for archive compatibility.
            for (var i = 0; i < password.Length; i++)
                rawPassword[i * 2] = passwordBytes[i];
            salt.CopyTo(rawPassword, rawLength);

            // Keep only the incremental SHA state instead of the entire 262144-round
            // input. GetCurrentHash snapshots the state for the format's IV samples.
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            const int rounds = 1 << 18;
            for (var i = 0; i < rounds; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                counter[0] = (byte)i;
                counter[1] = (byte)(i >> 8);
                counter[2] = (byte)(i >> 16);
                hash.AppendData(rawPassword);
                hash.AppendData(counter);
                if (i % (rounds / EncryptionConstV5.SIZE_INITV) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.GetCurrentHash(digest);
                    cancellationToken.ThrowIfCancellationRequested();
                    aesIV[i / (rounds / EncryptionConstV5.SIZE_INITV)] = digest[19];
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            hash.GetCurrentHash(digest);
            cancellationToken.ThrowIfCancellationRequested();
            for (var i = 0; i < 4; i++)
                for (var j = 0; j < 4; j++)
                    aesKey[(i * 4) + j] = digest[(i * 4) + 3 - j];
            succeeded = true;
            return new Rar3DerivedKeyMaterial(aesKey, aesIV);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawPassword);
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(counter);
            CryptographicOperations.ZeroMemory(digest);
            if (!succeeded)
            {
                CryptographicOperations.ZeroMemory(aesKey);
                CryptographicOperations.ZeroMemory(aesIV);
            }
        }
    }
}
