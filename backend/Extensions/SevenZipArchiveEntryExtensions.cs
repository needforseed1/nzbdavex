using System.Collections;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;

namespace NzbWebDAV.Extensions;

public static class SevenZipArchiveEntryExtensions
{
    public static CompressionType GetCompressionType(this SevenZipArchiveEntry entry)
    {
        if (!entry.HasStream()) return CompressionType.None;

        var coders = entry?.GetCoders()?.ToList();
        if (coders is { Count: > 0 })
        {
            const ulong copyMethodId = 0;
            const ulong aesMethodId = 0x06F10701;
            var allSupportedUncompressed = coders.All(c =>
            {
                var id = GetCoderMethodId(c);
                return id == copyMethodId || id == aesMethodId;
            });
            return allSupportedUncompressed ? CompressionType.None : CompressionType.Unknown;
        }

        try
        {
            return entry!.CompressionType;
        }
        catch (Exception e) when (e is NotImplementedException or InvalidFormatException)
        {
            return CompressionType.Unknown;
        }
    }

    public static string GetCompressionDescription(this SevenZipArchiveEntry entry)
    {
        if (!entry.HasStream()) return "None";

        var coders = entry?.GetCoders()?.ToList();
        if (coders is { Count: > 0 })
        {
            return string.Join("+", coders.Select(c => FormatCoderMethodId(GetCoderMethodId(c))));
        }

        try
        {
            return entry!.CompressionType.ToString();
        }
        catch (Exception e) when (e is NotImplementedException or InvalidFormatException)
        {
            return "Unknown";
        }
    }

    private static string FormatCoderMethodId(ulong? methodId) => methodId switch
    {
        null => "Unknown",
        0x00 => "Copy",
        0x03 => "Delta",
        0x21 => "LZMA2",
        0x030101 => "LZMA",
        0x03030103 => "BCJ",
        0x0303011B => "BCJ2",
        0x030401 => "PPMd",
        0x040108 => "Deflate",
        0x040109 => "Deflate64",
        0x040202 => "BZip2",
        0x06F10701 => "7zAES",
        _ => $"0x{methodId.Value:X}",
    };

    public static bool HasStream(this SevenZipArchiveEntry entry)
    {
        var filePart = entry?.GetReflectionProperty("FilePart");
        var header = filePart?.GetReflectionProperty("Header");
        return (bool?)header?.GetReflectionProperty("HasStream") ?? false;
    }

    internal static bool IsStoredAesStream(this SevenZipArchiveEntry entry)
    {
        if (entry.GetFolder()?.GetReflectionField("_packStreams") is not IList { Count: 1 })
            return false;
        var methods = entry.GetCoders()?.Select(GetCoderMethodId).ToArray();
        return methods is [0x06F10701] or [0x06F10701, 0] or [0, 0x06F10701];
    }

    public static byte[]? GetAesCoderInfoProps(this SevenZipArchiveEntry entry)
    {
        const ulong aesMethodId = 0x06F10701;
        return (byte[]?)entry
            ?.GetCoders()
            ?.FirstOrDefault(x => GetCoderMethodId(x) == aesMethodId)
            ?.GetReflectionField("_props");
    }

    public static long GetFolderStartByteOffset(this SevenZipArchiveEntry entry)
    {
        if (!entry.HasStream()) return 0;
        var filePart = entry?.GetReflectionProperty("FilePart");
        var folder = filePart?.GetReflectionProperty("Folder");
        if (folder is null) return 0;
        var database = filePart?.GetReflectionField("_database");
        var folderFirstPackStreamId = (int)folder.GetReflectionField("_firstPackStreamId")!;
        var databaseDataStartPosition = (long)database?.GetReflectionField("_dataStartPosition")!;
        var databasePackStreamStartPositions = (List<long>)database?.GetReflectionField("_packStreamStartPositions")!;
        return databaseDataStartPosition + databasePackStreamStartPositions[folderFirstPackStreamId];
    }

    public static (long StartOffset, long ByteLength) GetArchiveByteSpan(this SevenZipArchiveEntry entry)
    {
        if (!entry.HasStream()) return (0, 0);

        var filePart = entry.GetReflectionProperty("FilePart");
        var folder = filePart?.GetReflectionProperty("Folder");
        var database = filePart?.GetReflectionField("_database");
        if (folder is null || database is null) return (0, 0);

        var folderFirstPackStreamId = (int)folder.GetReflectionField("_firstPackStreamId")!;
        var dataStartPosition = (long)database.GetReflectionField("_dataStartPosition")!;
        var packStreamStartPositions = (List<long>)database.GetReflectionField("_packStreamStartPositions")!;
        var packSizes = (List<long>)database.GetReflectionField("_packSizes")!;
        var folderStart = dataStartPosition + packStreamStartPositions[folderFirstPackStreamId];

        if (entry.IsEncrypted)
        {
            // The packed span belongs to the whole encrypted folder.
            // SevenZipUtil narrows this to each stored member after grouping.
            return (folderStart, packSizes[folderFirstPackStreamId]);
        }

        // Uncompressed stored entries (including multi-file solid stored folders)
        // lie sequentially inside their folder at the sum of preceding file sizes.
        var folders = (IList)database.GetReflectionField("_folders")!;
        var folderIndex = folders.IndexOf(folder);
        var folderStartFileIndex = (List<int>)database.GetReflectionField("_folderStartFileIndex")!;
        var firstFileIndex = folderStartFileIndex[folderIndex];
        var entryIndex = (int)filePart!.GetReflectionProperty("Index")!;
        var files = (IList)database.GetReflectionField("_files")!;
        long skipSize = 0;
        for (var i = firstFileIndex; i < entryIndex; i++)
        {
            var prevSize = (long)files[i]!.GetReflectionProperty("Size")!;
            skipSize = checked(skipSize + prevSize);
        }

        return (checked(folderStart + skipSize), entry.Size);
    }

    public static long? GetPackedSize(this SevenZipArchiveEntry entry)
    {
        throw new NotImplementedException();
    }

    private static IEnumerable<object?>? GetCoders(this SevenZipArchiveEntry entry)
    {
        var coders = (IEnumerable?)entry
            ?.GetFolder()
            ?.GetReflectionField("_coders");
        return coders?.Cast<object?>();
    }

    internal static object? GetFolder(this SevenZipArchiveEntry entry)
    {
        return entry
            ?.GetReflectionProperty("FilePart")
            ?.GetReflectionProperty("Folder");
    }

    private static ulong? GetCoderMethodId(object? coder)
    {
        return (ulong?)coder
            ?.GetReflectionField("_methodId")
            ?.GetReflectionField("_id");
    }
}
