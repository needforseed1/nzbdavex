using System.Security.Cryptography;
using SharpCompress.Common.Rar;
using NzbWebDAV.Models;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Extensions;

public static class RarHeaderExtensions
{
    public static byte GetCompressionMethod(this IRarHeader header)
    {
        return (byte)header.GetReflectionProperty("CompressionMethod")!;
    }

    public static long GetDataStartPosition(this IRarHeader header)
    {
        return (long)header.GetReflectionProperty("DataStartPosition")!;
    }

    public static long GetAdditionalDataSize(this IRarHeader header)
    {
        return (long)header.GetReflectionProperty("AdditionalDataSize")!;
    }

    public static long GetCompressedSize(this IRarHeader header)
    {
        return (long)header.GetReflectionProperty("CompressedSize")!;
    }

    public static long GetUncompressedSize(this IRarHeader header)
    {
        return (long)header.GetReflectionProperty("UncompressedSize")!;
    }

    public static string GetFileName(this IRarHeader header)
    {
        return (string)header.GetReflectionProperty("FileName")!;
    }

    public static bool IsDirectory(this IRarHeader header)
    {
        return (bool)header.GetReflectionProperty("IsDirectory")!;
    }

    public static int? GetVolumeNumber(this IRarHeader header)
    {
        return header.HeaderType == HeaderType.Archive
            ? (int?)header.GetReflectionProperty("VolumeNumber")
            : (short?)header.GetReflectionProperty("VolumeNumber");
    }

    public static bool GetIsFirstVolume(this IRarHeader header)
    {
        return (bool)header.GetReflectionProperty("IsFirstVolume")!;
    }

    public static bool GetIsSplitBefore(this IRarHeader header)
    {
        return (bool)header.GetReflectionProperty("IsSplitBefore")!;
    }

    public static bool GetIsSplitAfter(this IRarHeader header)
    {
        return (bool)header.GetReflectionProperty("IsSplitAfter")!;
    }

    public static bool GetIsVolume(this IRarHeader header)
    {
        return (bool)header.GetReflectionProperty("IsVolume")!;
    }

    public static bool GetArchiveIsEncrypted(this IRarHeader header)
    {
        return header.GetReflectionProperty("IsEncrypted") as bool? == true;
    }

    public static bool GetIsRar5(this IRarHeader header)
    {
        return (bool)header.GetReflectionProperty("IsRar5")!;
    }

    public static byte[]? GetR4Salt(this IRarHeader header)
    {
        return (byte[]?)header.GetReflectionProperty("R4Salt")!;
    }

    public static object? GetRar5CryptoInfo(this IRarHeader header)
    {
        return header.GetReflectionProperty("Rar5CryptoInfo")!;
    }

    public static bool GetIsEncrypted(this IRarHeader header)
    {
        return (bool)header.GetReflectionProperty("IsEncrypted")!;
    }

    public static bool GetIsSolid(this IRarHeader header)
    {
        return (bool)header.GetReflectionProperty("IsSolid")!;
    }

    public static AesParams? GetAesParams(this IRarHeader header, string? password, CancellationToken cancellationToken = default)
    {
        // sanity checks
        if (header.HeaderType != HeaderType.File) return null;
        if (password == null) return null;

        // rar3 aes params
        var r4Salt = header.GetR4Salt();
        if (r4Salt != null) return GetRar3AesParams(r4Salt, password, header.GetUncompressedSize(), cancellationToken);

        // rar5 aes params
        var rar5CryptoInfo = header.GetRar5CryptoInfo();
        if (rar5CryptoInfo != null) return GetRar5AesParams(rar5CryptoInfo, password, header.GetUncompressedSize(), cancellationToken);

        // no aes params
        return null;
    }

    private static AesParams GetRar3AesParams(
        byte[] salt, string password, long decodedSize, CancellationToken cancellationToken)
    {
        var material = CryptKey3.DeriveKey(password, salt, cancellationToken);
        return new AesParams { Iv = material.InitV, Key = material.Key, DecodedSize = decodedSize };
    }

    private static AesParams GetRar5AesParams(
        object rar5CryptoInfo, string password, long decodedSize, CancellationToken cancellationToken)
    {
        var info = (Rar5CryptoInfo)rar5CryptoInfo;
        var iterations = 1 << info.LG2Count;
        var derived = iterations <= CryptKey5.NativePbkdf2MaxIterations
            ? CryptKey5.DeriveNativeKeys(password, info.Salt, iterations, info.UsePswCheck, cancellationToken)
            : CryptKey5.GenerateRarPBKDF2Key(
                password, info.Salt.Concat(new byte[] { 0, 0, 0, 1 }).ToArray(), iterations, 16, cancellationToken);
        var check = new byte[8];
        try
        {
            if (info.UsePswCheck)
            {
                var pswSource = derived[2];
                for (var i = 0; i < pswSource.Length; i++) check[i % check.Length] ^= pswSource[i];
                if (!info.PswCheck.SequenceEqual(check))
                    throw new CryptographicException("The password did not match.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new AesParams
            {
                Iv = (byte[])info.InitV.Clone(),
                Key = (byte[])derived[0].Clone(),
                DecodedSize = decodedSize,
            };
        }
        finally
        {
            foreach (var bytes in derived)
                if (bytes is not null)
                    CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(check);
        }
    }
}
