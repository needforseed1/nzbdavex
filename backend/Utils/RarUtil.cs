using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Streams;
using SharpCompress.Common;
using SharpCompress.Common.Rar;
using SharpCompress.Common.Rar.Headers;
using SharpCompress.IO;
using SharpCompress.Readers;

namespace NzbWebDAV.Utils;

public static class RarUtil
{
    public static async Task<List<IRarHeader>> GetRarHeadersAsync
    (
        Stream stream,
        string? password,
        CancellationToken ct
    )
    {
        await using var cancellableStream = new CancellableStream(stream, ct);
        return await Task.Run(() => GetRarHeaders(cancellableStream, password, ct), ct).ConfigureAwait(false);
    }

    // Stops iterating as soon as `predicate` matches a file header. Critical
    // for LazyRarResolver: walking past the matching header would trigger
    // SharpCompress's `Position += compressedSize` seek, which on
    // NzbFileStream costs ~log2(segments) STAT calls per seek — turning a
    // sub-100ms parse into a 500ms+ pause at every volume boundary.
    public static Task<IRarHeader?> FindFirstFileHeaderAsync
    (
        Stream stream,
        string? password,
        Func<IRarHeader, bool> predicate,
        CancellationToken ct
    ) => FindFirstFileHeaderAsync(
        stream,
        password,
        predicate,
        rar3DerivedKeyCache: null,
        rar5DerivedKeyCache: null,
        ct);

    internal static Task<IRarHeader?> FindContinuationHeaderAsync(
        Stream stream,
        string? archivePassword,
        string pathInArchive,
        Rar3DerivedKeyCache? rar3DerivedKeyCache,
        Rar5DerivedKeyCache? rar5DerivedKeyCache,
        CancellationToken ct,
        int? expectedVolumeNumber = null) =>
        FindFirstFileHeaderAsync(
            stream, archivePassword, header => header.GetFileName() == pathInArchive,
            rar3DerivedKeyCache, rar5DerivedKeyCache, ct, expectedVolumeNumber);

    internal static async Task<IRarHeader?> FindFirstFileHeaderAsync
    (
        Stream stream,
        string? password,
        Func<IRarHeader, bool> predicate,
        Rar3DerivedKeyCache? rar3DerivedKeyCache,
        Rar5DerivedKeyCache? rar5DerivedKeyCache,
        CancellationToken ct,
        int? expectedVolumeNumber = null
    )
    {
        await using var cancellableStream = new CancellableStream(stream, ct);
        try
        {
            var readerOptions = new ReaderOptions { Password = password };
            var headerFactory = rar3DerivedKeyCache is null && rar5DerivedKeyCache is null
                ? new RarHeaderFactory(StreamingMode.Seekable, readerOptions)
                : new RarHeaderFactory(
                    StreamingMode.Seekable,
                    readerOptions,
                    rar3DerivedKeyCache ?? new Rar3DerivedKeyCache(),
                    rar5DerivedKeyCache ?? new Rar5DerivedKeyCache());
            await foreach (var header in headerFactory
                               .ReadHeadersAsync(cancellableStream, ct)
                               .WithCancellation(ct)
                               .ConfigureAwait(false))
            {
                if (header.HeaderType == HeaderType.Archive && expectedVolumeNumber is { } expected &&
                    (header.GetIsFirstVolume() || header.GetVolumeNumber() is { } number && number != expected))
                    throw new InvalidDataException($"Expected RAR continuation volume {expected}.");
                if (header.HeaderType == HeaderType.Service)
                {
                    await SkipServiceCommentAsync(cancellableStream, header, ct).ConfigureAwait(false);
                    continue;
                }
                if (header.HeaderType != HeaderType.File || header.IsDirectory()) continue;
                if (header.GetCompressionMethod() != 0)
                    throw new UnsupportedRarCompressionMethodException(
                        "Only rar files with compression method m0 are supported.");
                if (predicate(header)) return header;
            }
            return null;
        }
        catch (Exception e) when (e.TryGetCausingException(out UsenetArticleNotFoundException? missingArticleException))
        {
            throw missingArticleException!;
        }
        catch (InvalidFormatException e)
        {
            throw AddStreamPosition(e, cancellableStream);
        }
    }

    // Reads headers from the start of a RAR volume and stops as soon as the
    // first file header is yielded. Same motivation as FindFirstFileHeaderAsync
    // — never let SharpCompress seek past file data, because that triggers
    // NzbFileStream's InterpolationSearch (~7 STATs). Returned list typically
    // contains [archive_header, file_header]; callers use the archive header
    // for the IsFirstVolume eligibility check and the file header for
    // path/size/AES metadata.
    public static Task<List<IRarHeader>> ReadHeadersUntilFirstFileAsync
    (
        Stream stream,
        string? password,
        CancellationToken ct
    ) => ReadHeadersUntilMatchingFileAsync(stream, password, _ => true, ct);

    internal static async Task<List<IRarHeader>> ReadHeadersUntilMatchingFileAsync
    (
        Stream stream,
        string? password,
        Func<IRarHeader, bool> shouldStop,
        CancellationToken ct
    )
    {
        await using var cancellableStream = new CancellableStream(stream, ct);
        try
        {
            var readerOptions = new ReaderOptions { Password = password };
            var headerFactory = new RarHeaderFactory(StreamingMode.Seekable, readerOptions);
            var headers = new List<IRarHeader>();
            await foreach (var header in headerFactory
                               .ReadHeadersAsync(cancellableStream, ct)
                               .WithCancellation(ct)
                               .ConfigureAwait(false))
            {
                if (header.HeaderType == HeaderType.Service)
                {
                    await SkipServiceCommentAsync(cancellableStream, header, ct).ConfigureAwait(false);
                    continue;
                }
                headers.Add(header);
                if (header.HeaderType != HeaderType.File || header.IsDirectory() ||
                    header.GetFileName() == "QO") continue;
                if (header.GetCompressionMethod() != 0)
                    throw new UnsupportedRarCompressionMethodException(
                        "Only rar files with compression method m0 are supported.");
                if (shouldStop(header)) return headers;
            }
            return headers;
        }
        catch (Exception e) when (e.TryGetCausingException(out UsenetArticleNotFoundException? missingArticleException))
        {
            throw missingArticleException!;
        }
        catch (InvalidFormatException e)
        {
            throw AddStreamPosition(e, cancellableStream);
        }
    }

    internal sealed record NestedVolumeHeadersResult(
        List<IRarHeader> Headers,
        bool HasEncryptedHeaders);

    // Reads headers from an assembled virtual inner RAR volume for one-level
    // nested RAR expansion. Unlike GetRarHeadersAsync, this:
    // - returns compressed entries so the caller can diagnose unsupported videos,
    // - detects encrypted inner headers without attempting password decryption,
    // - stops immediately after a split-after file header to avoid seeking past
    //   its payload to EndArchive.
    internal static async Task<NestedVolumeHeadersResult> ReadNestedVolumeHeadersAsync(
        Stream stream,
        CancellationToken ct)
    {
        await using var cancellableStream = new CancellableStream(stream, ct);
        try
        {
            var readerOptions = new ReaderOptions { Password = null };
            var headerFactory = new RarHeaderFactory(StreamingMode.Seekable, readerOptions);
            var headers = new List<IRarHeader>();
            await foreach (var header in headerFactory
                               .ReadHeadersAsync(cancellableStream, ct)
                               .WithCancellation(ct)
                               .ConfigureAwait(false))
            {
                if (header.HeaderType == HeaderType.Crypt)
                    return new NestedVolumeHeadersResult(headers, HasEncryptedHeaders: true);

                if (header.HeaderType == HeaderType.Archive)
                {
                    headers.Add(header);
                    if (header.GetArchiveIsEncrypted())
                        return new NestedVolumeHeadersResult(headers, HasEncryptedHeaders: true);
                    continue;
                }

                if (header.HeaderType == HeaderType.EndArchive)
                {
                    headers.Add(header);
                    continue;
                }

                if (header.HeaderType == HeaderType.Service)
                {
                    await SkipServiceCommentAsync(cancellableStream, header, ct).ConfigureAwait(false);
                    continue;
                }

                if (header.HeaderType != HeaderType.File || header.IsDirectory() ||
                    header.GetFileName() == "QO")
                    continue;

                headers.Add(header);

                // A split-after file consumes the remainder of this volume;
                // stop scanning here rather than seeking past its payload.
                if (header.GetIsSplitAfter())
                    break;
            }

            return new NestedVolumeHeadersResult(headers, HasEncryptedHeaders: false);
        }
        catch (Exception e) when (e.TryGetCausingException(out UsenetArticleNotFoundException? missingArticleException))
        {
            throw missingArticleException!;
        }
        catch (Exception e) when (e.TryGetCausingException(out RetryableDownloadException? retryableException))
        {
            throw retryableException!;
        }
        catch (Exception e) when (e.TryGetCausingException(out UsenetArticleUnverifiableException? unverifiableException))
        {
            throw unverifiableException!;
        }
        catch (InvalidFormatException e)
        {
            throw AddStreamPosition(e, cancellableStream);
        }
    }

    private static List<IRarHeader> GetRarHeaders(Stream stream, string? password, CancellationToken ct)
    {
        try
        {
            var readerOptions = new ReaderOptions() { Password = password };
            var headerFactory = new RarHeaderFactory(StreamingMode.Seekable, readerOptions);
            var headers = new List<IRarHeader>();
            foreach (var header in headerFactory.ReadHeaders(stream, ct))
            {
                // add archive headers
                if (header.HeaderType is HeaderType.Archive or HeaderType.EndArchive)
                {
                    headers.Add(header);
                    continue;
                }

                // skip comments
                if (header.HeaderType == HeaderType.Service)
                {
                    SkipServiceComment(stream, header);
                    continue;
                }

                // we only care about file headers
                if (header.HeaderType != HeaderType.File || header.IsDirectory() ||
                    header.GetFileName() == "QO") continue;

                // Only stored entries map directly to NNTP byte ranges. A
                // compressed companion must never be exposed as plaintext.
                if (header.GetCompressionMethod() != 0)
                {
                    if (!FilenameUtil.IsVideoFile(header.GetFileName())) continue;
                    throw new UnsupportedRarCompressionMethodException(
                        "Only rar files with compression method m0 are supported.");
                }

                // TODO: support solid archives
                if (header.GetIsEncrypted() && header.GetIsSolid())
                    throw new Exception("Password-protected rar archives cannot be solid.");

                // add the headers
                headers.Add(header);
            }

            return headers;
        }
        catch (Exception e) when (e.TryGetCausingException(out UsenetArticleNotFoundException? missingArticleException))
        {
            throw missingArticleException!;
        }
        catch (InvalidFormatException e)
        {
            throw AddStreamPosition(e, stream);
        }
    }

    private static async Task SkipServiceCommentAsync(Stream stream, IRarHeader header, CancellationToken ct)
    {
        if (header.GetFileName() != "CMT") return;
        var size = header.GetCompressedSize();
        if (size <= 0) return;
        if (stream.CanSeek)
            stream.Position = checked(stream.Position + size);
        else
            await stream.DiscardBytesAsync(size, ct).ConfigureAwait(false);
    }

    private static void SkipServiceComment(Stream stream, IRarHeader header)
    {
        if (header.GetFileName() != "CMT") return;
        var size = header.GetCompressedSize();
        if (size <= 0) return;
        if (stream.CanSeek)
        {
            stream.Position = checked(stream.Position + size);
            return;
        }

        var scratch = new byte[(int)Math.Min(size, 4096)];
        var remaining = size;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(remaining, scratch.Length);
            var read = stream.Read(scratch, 0, toRead);
            if (read == 0) break;
            remaining -= read;
        }
    }

    private static InvalidFormatException AddStreamPosition(InvalidFormatException exception, Stream stream)
    {
        try
        {
            return new InvalidFormatException(
                $"{exception.Message} (byte offset {stream.Position}).", exception);
        }
        catch (NotSupportedException)
        {
            return exception;
        }
    }
}
