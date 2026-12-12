using MemoryPack;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Tests.Services;

public class CachedRarHeaderParserTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task CompleteMapPreservesGeneratedBytesAndAesSeeksAfterReload(
        bool rar5, bool payloadEncrypted, bool headersEncrypted)
    {
        var fixture = new RarPrefixFixture(rar5);
        var clear = Enumerable.Range(0, 109).Select(i => (byte)(i * 7)).ToArray();
        var packed = payloadEncrypted ? fixture.Encrypt(clear) : clear;
        int[] sizes = [37, 41, packed.Length - 78]; // deliberately split within AES blocks
        var prefixes = sizes.Select((size, i) => fixture.Volume(size, clear.Length, i == 0, i == 2,
            payloadEncrypted, headersEncrypted, volumeNumber: i)).ToArray();
        var source = await Source(fixture, prefixes, sizes, clear.Length, payloadEncrypted);
        var before = MemoryPackSerializer.Serialize(source.PendingParts);
        var outcome = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None);
        Assert.Equal(CachedRarHeaderParser.SkipReason.None, outcome.Reason);
        Assert.Equal(before, MemoryPackSerializer.Serialize(source.PendingParts));
        Assert.NotSame(source.FirstPart, outcome.FileParts![0]);
        Assert.NotSame(source.FirstPart.SegmentIds, outcome.FileParts[0].SegmentIds);
        Assert.NotSame(source.FirstPart.FilePartByteRange, outcome.FileParts[0].FilePartByteRange);
        Assert.NotSame(source.PendingParts[0].SegmentIds, outcome.FileParts[1].SegmentIds);

        var meta = MemoryPackSerializer.Deserialize<DavMultipartFile.Meta>(MemoryPackSerializer.Serialize(
            new DavMultipartFile.Meta { FileParts = outcome.FileParts, AesParams = source.AesParams }))!;
        var mapped = new List<byte>();
        var offset = 0;
        for (var i = 0; i < sizes.Length; i++)
        {
            byte[] volume = [..prefixes[i], ..packed.AsSpan(offset, sizes[i]).ToArray(), 0xde, 0xad];
            var range = meta.FileParts[i].FilePartByteRange;
            mapped.AddRange(volume.AsSpan((int)range.StartInclusive, (int)range.Count).ToArray());
            offset += sizes[i];
        }
        using Stream stream = payloadEncrypted
            ? new AesDecoderStream(new MemoryStream(mapped.ToArray()), meta.AesParams!)
            : new MemoryStream(mapped.ToArray());
        Assert.Equal(clear.Length, stream.Length);
        foreach (var position in new[] { 0, 1, 36, 37, 38, 77, 78, 79, 108 })
        {
            stream.Seek(position, SeekOrigin.Begin);
            var actual = new byte[Math.Min(9, clear.Length - position)];
            await stream.ReadExactlyAsync(actual);
            Assert.Equal(clear.AsSpan(position, actual.Length).ToArray(), actual);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("short")]
    [InlineData("oversized")]
    [InlineData("bounds")]
    [InlineData("total")]
    [InlineData("split")]
    [InlineData("member")]
    public async Task UnusableEvidenceDeclinesWithoutChangingOriginal(string failure)
    {
        var f = new RarPrefixFixture(true);
        int[] sizes = [37, 41];
        var prefix = f.Volume(41, 78, false, failure != "split", name: failure == "member" ? "other.mkv" : "movie.mkv");
        var source = await Source(f, [f.Volume(37, 78, true, false), prefix], sizes, failure == "total" ? 79 : 78);
        if (failure == "missing") source.PendingParts[0].HeaderPrefix = null;
        if (failure == "short") source.PendingParts[0].HeaderPrefix = prefix[..12];
        if (failure == "oversized") source.PendingParts[0].HeaderPrefix = new byte[16385];
        if (failure == "bounds") source.PendingParts[0].SegmentIdByteRange.EndExclusive = prefix.Length + 40;
        var before = MemoryPackSerializer.Serialize(source.PendingParts);
        var outcome = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None);
        Assert.Null(outcome.FileParts);
        Assert.NotEqual(CachedRarHeaderParser.SkipReason.None, outcome.Reason);
        Assert.Equal(before, MemoryPackSerializer.Serialize(source.PendingParts));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedCipherParametersAndWrongHeaderPasswordsDecline(bool rar5)
    {
        var f = new RarPrefixFixture(rar5);
        var other = new RarPrefixFixture(rar5, 9);
        var first = f.Volume(37, 77, true, false, true, true);
        var changed = await Source(f, [first, other.Volume(43, 77, false, true, true, true)], [37, 43], 77, true);
        var mismatch = await CachedRarHeaderParser.BuildCompleteMapAsync(changed, CancellationToken.None);
        Assert.Equal(CachedRarHeaderParser.SkipReason.InconsistentEncryption, mismatch.Reason);
        var wrong = await Source(f, [first, f.Volume(43, 77, false, true, true, true)], [37, 43], 77, true, "wrong");
        Assert.Null((await CachedRarHeaderParser.BuildCompleteMapAsync(wrong, CancellationToken.None)).FileParts);
        var truncated = await Source(f, [first, f.Volume(43, 77, false, true, true, true)[..^1]], [37, 43], 77, true);
        Assert.Null((await CachedRarHeaderParser.BuildCompleteMapAsync(truncated, CancellationToken.None)).FileParts);
    }

    [Fact]
    public async Task CancellationRemainsCancellation()
    {
        var f = new RarPrefixFixture(true);
        var source = await Source(f, [f.Volume(37, 78, true, false), f.Volume(41, 78, false, true)], [37, 41], 78);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CachedRarHeaderParser.BuildCompleteMapAsync(source, cancellation.Token));
    }

    [Theory]
    [InlineData(false, 42)]
    [InlineData(true, 42)]
    [InlineData(false, 59)]
    [InlineData(true, 59)]
    public async Task CiphertextMustHaveExactRoundedLength(bool rar5, int trailingSize)
    {
        var f = new RarPrefixFixture(rar5);
        var source = await Source(f,
            [f.Volume(37, 77, true, false, true), f.Volume(trailingSize, 77, false, true, true)],
            [37, trailingSize], 77, true);
        var outcome = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None);
        Assert.Equal(CachedRarHeaderParser.SkipReason.InvalidTotal, outcome.Reason);
        Assert.Null(outcome.FileParts);
    }

    [Theory]
    [InlineData("negative")]
    [InlineData("empty")]
    [InlineData("outside")]
    [InlineData("segments")]
    public async Task FirstExactPartMustHaveValidStoredBounds(string invalid)
    {
        var f = new RarPrefixFixture(true);
        var source = await Source(f, [f.Volume(37, 78, true, false), f.Volume(41, 78, false, true)], [37, 41], 78);
        var range = source.FirstPart.FilePartByteRange;
        if (invalid == "negative") range.StartInclusive = -1;
        if (invalid == "empty") range.EndExclusive = range.StartInclusive;
        if (invalid == "outside") range.EndExclusive = long.MaxValue;
        if (invalid == "segments") source.FirstPart.SegmentIds = [];
        var outcome = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None);
        Assert.Equal(CachedRarHeaderParser.SkipReason.InvalidFirstPart, outcome.Reason);
        Assert.Equal(0, outcome.PrefixesAttempted);
    }

    [Fact]
    public async Task CipherWorkFactorMustMatchTheFirstVolumeWithoutRederivingPayloadKeys()
    {
        var first = new RarPrefixFixture(true);
        var different = new RarPrefixFixture(true, lg2: 4);
        var source = await Source(first,
            [first.Volume(37, 77, true, false, true), different.Volume(43, 77, false, true, true)],
            [37, 43], 77, true);
        var outcome = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None);
        Assert.Equal(CachedRarHeaderParser.SkipReason.InconsistentEncryption, outcome.Reason);
    }

    private static async Task<LazyRarProcessor.Result> Source(RarPrefixFixture fixture, byte[][] prefixes,
        int[] sizes, long total, bool encrypted = false, string? password = RarPrefixFixture.Password)
    {
        await using var firstStream = new MemoryStream(prefixes[0]);
        var headers = await RarUtil.ReadHeadersUntilFirstFileAsync(firstStream, RarPrefixFixture.Password, CancellationToken.None);
        var header = headers.Last(h => h.HeaderType == HeaderType.File);
        return new LazyRarProcessor.Result
        {
            ArchiveName = "fixture", PathInArchive = "movie.mkv", Password = password,
            TotalFileSize = total, AesParams = encrypted ? fixture.Aes(total) : null,
            ReleaseDate = DateTimeOffset.UnixEpoch,
            FirstHeaderFingerprint = CachedRarHeaderParser.CaptureFingerprint(header),
            FirstPart = new DavMultipartFile.FilePart
            {
                SegmentIds = ["first"], SegmentIdByteRange = new(0, prefixes[0].Length + sizes[0] + 2),
                FilePartByteRange = LongRange.FromStartAndSize(header.GetDataStartPosition(), sizes[0]),
            },
            PendingParts = prefixes.Skip(1).Select((prefix, i) => new DavMultipartFile.PendingPart
            {
                SegmentIds = [$"volume-{i + 1}"], HeaderPrefix = prefix,
                SegmentIdByteRange = new(0, prefix.Length + sizes[i + 1] + 2), EstimatedDataSize = sizes[i + 1],
            }).ToArray(),
        };
    }
}
