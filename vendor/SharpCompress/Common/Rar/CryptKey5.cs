using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SharpCompress.Common.Rar.Headers;

namespace SharpCompress.Common.Rar;

internal class CryptKey5 : ICryptKey
{
    const int AES_256 = 256;
    const int DERIVED_KEY_LENGTH = 0x10;
    const int SHA256_DIGEST_SIZE = 32;
    // Use native OpenSSL PBKDF2 (hardware SHA-NI) for practical RAR5 work factors
    // (LG2 <= 18, ~4-33 ms/call). Larger synthetic counts stay on the cancellable
    // per-round loop so mid-derivation cancellation remains responsive.
    internal const int NativePbkdf2MaxIterations = 1 << 18;

    private string _password;
    private Rar5CryptoInfo _cryptoInfo;
    private readonly Rar5DerivedKeyCache _derivedKeyCache;
    private byte[] _pswCheck = [];
    private byte[]? _hashKey;
    private byte[]? _lastSalt;

    public CryptKey5(string? password, Rar5CryptoInfo rar5CryptoInfo)
        : this(password, rar5CryptoInfo, new Rar5DerivedKeyCache()) { }

    internal CryptKey5(
        string? password,
        Rar5CryptoInfo rar5CryptoInfo,
        Rar5DerivedKeyCache derivedKeyCache
    )
    {
        _password = password ?? "";
        _cryptoInfo = rar5CryptoInfo;
        _derivedKeyCache = derivedKeyCache;
    }

    public byte[] PswCheck => _pswCheck;

    public byte[] HashKey
    {
        get
        {
            if (_hashKey is not null) return _hashKey;
            if (_lastSalt is null) return [];
            var iterations = 1 << _cryptoInfo.LG2Count;
            _hashKey = DerivePbkdf2Block(_password, _lastSalt, iterations + 16, CancellationToken.None);
            return _hashKey;
        }
    }

    internal static byte[] DerivePbkdf2Block(
        string password,
        byte[] rawSalt,
        int iterations,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        byte[]? derived = null;
        try
        {
            derived = Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes,
                rawSalt,
                iterations,
                HashAlgorithmName.SHA256,
                SHA256_DIGEST_SIZE);
            if (cancellationToken.IsCancellationRequested)
            {
                CryptographicOperations.ZeroMemory(derived);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return derived;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    internal static List<byte[]> DeriveNativeKeys(
        string password,
        byte[] rawSalt,
        int iterations,
        bool includePswCheck,
        CancellationToken cancellationToken = default)
    {
        var key = DerivePbkdf2Block(password, rawSalt, iterations, cancellationToken);
        byte[]? pswCheckBlock = null;
        try
        {
            if (includePswCheck)
                pswCheckBlock = DerivePbkdf2Block(password, rawSalt, iterations + 32, cancellationToken);
            return [key, null!, pswCheckBlock!];
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            if (pswCheckBlock is not null) CryptographicOperations.ZeroMemory(pswCheckBlock);
            throw;
        }
    }

    internal static List<byte[]> GenerateRarPBKDF2Key(
        string password,
        byte[] salt,
        int iterations,
        int keyLength,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        var block = new byte[SHA256_DIGEST_SIZE];
        var nextBlock = new byte[SHA256_DIGEST_SIZE];
        var finalHash = new byte[SHA256_DIGEST_SIZE];
        var result = new List<byte[]>();
        var succeeded = false;
        try
        {
            using var hmac = new HMACSHA256(passwordBytes);
            void ComputeHmac(ReadOnlySpan<byte> input, Span<byte> output)
            {
                if (!hmac.TryComputeHash(input, output, out var written)
                    || written != SHA256_DIGEST_SIZE)
                    throw new CryptographicException("Unable to derive the RAR5 encryption key.");
            }
            ComputeHmac(salt, block);
            block.CopyTo(finalHash, 0);
            foreach (var rounds in new[] { iterations, 17, 17 })
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var i = 1; i < rounds; i++)
                {
                    if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    ComputeHmac(block, nextBlock);
                    (block, nextBlock) = (nextBlock, block);
                    for (var j = 0; j < finalHash.Length; j++)
                        finalHash[j] ^= block[j];
                }
                cancellationToken.ThrowIfCancellationRequested();
                result.Add((byte[])finalHash.Clone());
            }
            succeeded = true;
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(block);
            CryptographicOperations.ZeroMemory(nextBlock);
            CryptographicOperations.ZeroMemory(finalHash);
            if (!succeeded)
                foreach (var bytes in result) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public ICryptoTransform Transformer(byte[] salt, CancellationToken cancellationToken = default)
    {
        var iterations = (1 << _cryptoInfo.LG2Count); // Adjust the number of iterations as needed
        var checkPassword = _cryptoInfo.UsePswCheck && !_derivedKeyCache.DeferPswCheck;
        var useNativePbkdf2 = iterations <= NativePbkdf2MaxIterations;

        var derivedKey = _derivedKeyCache.GetOrCreate(
            _password,
            salt,
            _cryptoInfo.LG2Count,
            () => useNativePbkdf2
                ? DeriveNativeKeys(_password, salt, iterations, checkPassword, cancellationToken)
                : GenerateRarPBKDF2Key(
                    _password,
                    salt.Concat(new byte[] { 0, 0, 0, 1 }).ToArray(),
                    iterations,
                    DERIVED_KEY_LENGTH,
                    cancellationToken
                ),
            cancellationToken
        );
        cancellationToken.ThrowIfCancellationRequested();
        _lastSalt = (byte[])salt.Clone();
        _hashKey = derivedKey.Count > 1 && derivedKey[1] is not null
            ? (byte[])derivedKey[1].Clone()
            : null;

        if (checkPassword)
        {
            var pswCheckSource = derivedKey.Count > 2 ? derivedKey[2] : null;
            byte[]? transientPswCheckSource = null;
            if (pswCheckSource is null)
            {
                transientPswCheckSource = DerivePbkdf2Block(_password, salt, iterations + 32, cancellationToken);
                pswCheckSource = transientPswCheckSource;
            }
            try
            {
                _pswCheck = new byte[EncryptionConstV5.SIZE_PSWCHECK];
                for (var i = 0; i < SHA256_DIGEST_SIZE; i++)
                {
                    _pswCheck[i % EncryptionConstV5.SIZE_PSWCHECK] ^= pswCheckSource[i];
                }

                if (!_cryptoInfo.PswCheck.SequenceEqual(_pswCheck))
                {
                    throw new CryptographicException("The password did not match.");
                }
            }
            finally
            {
                if (transientPswCheckSource is not null)
                    CryptographicOperations.ZeroMemory(transientPswCheckSource);
            }
        }
        else if (derivedKey.Count > 2 && derivedKey[2] is { } existingPswSource)
        {
            _pswCheck = new byte[EncryptionConstV5.SIZE_PSWCHECK];
            for (var i = 0; i < SHA256_DIGEST_SIZE; i++)
            {
                _pswCheck[i % EncryptionConstV5.SIZE_PSWCHECK] ^= existingPswSource[i];
            }
        }
        else
        {
            _pswCheck = [];
        }

        using var aes = Aes.Create();
        aes.KeySize = AES_256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = derivedKey[0];
        aes.IV = _cryptoInfo.InitV;
        return aes.CreateDecryptor();
    }
}
