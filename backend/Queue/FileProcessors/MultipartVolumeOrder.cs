using NzbWebDAV.Exceptions;
using FileInfo = NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos.GetFileInfosStep.FileInfo;

namespace NzbWebDAV.Queue.FileProcessors;

internal static class MultipartVolumeOrder
{
    internal static List<FileInfo> SortAndValidate(
        IEnumerable<FileInfo> fileInfos,
        Func<string, int> getPartNumber)
    {
        var ordered = fileInfos
            .Select(file => (File: file, Number: getPartNumber(file.FileName)))
            .OrderBy(part => part.Number)
            .ToList();
        int? previousNumber = null;
        foreach (var part in ordered)
        {
            // Standalone/unnumbered first volumes retain their existing handling.
            if (part.Number < 0) continue;
            if (previousNumber == part.Number)
                throw new NonRetryableDownloadException(
                    $"Duplicate multipart volume number {part.Number} in `{part.File.FileName}`.");
            if (previousNumber.HasValue && (long)part.Number - previousNumber.Value != 1)
                throw new NonRetryableDownloadException(
                    $"Missing multipart volume between {previousNumber} and {part.Number} in `{part.File.FileName}`.");
            previousNumber = part.Number;
        }

        // Do not infer the first/last expected number: contiguous zero-based,
        // one-based and custom starting numbers all remain supported.
        return ordered.Select(part => part.File).ToList();
    }
}
