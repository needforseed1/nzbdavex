using MemoryPack;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using SharpCompress.Common.Rar;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Tests.Services;

public class CachedRarHeaderEvidenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledWarmupReusesOnlyValidatedVolumesAndPreservesEncryptedSeeks(bool rar5)
    {
        var fixture = new RarPrefixFixture(rar5);
        var clear = Enumerable.Range(0, 109).Select(i => (byte)(i * 7)).ToArray();
        var packed = fixture.Encrypt(clear);
        int[] sizes = [37, 41, packed.Length - 78];
        var prefixes = sizes.Select((size, i) => fixture.Volume(size, clear.Length, i == 0, i == 2,
            encryptedPayload: true, encryptedHeaders: true, volumeNumber: i)).ToArray();
        var source = await Source(fixture, prefixes, sizes, clear.Length);
        using var cache = new CachedRarHeaderEvidenceCache();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CachedRarHeaderParser.BuildCompleteMapAsync(
            source, cancellation.Token, cache, new InlineProgress(n => { if (n == 1) cancellation.Cancel(); })));

        // Use deserialized metadata, as a playback request does after import.
        var mpf = Multipart(source);
        var evidence = cache.ForArchive(mpf.Metadata)!;
        Assert.True(evidence.TryGet(mpf.Metadata.PendingParts[0], out _));
        Assert.False(evidence.TryGet(mpf.Metadata.PendingParts[1], out _));
        using var resolver = new LazyRarResolver(null!, null!);
        using var rar3 = new Rar3DerivedKeyCache();
        using var rar5Cache = new Rar5DerivedKeyCache();
        LazyRarResolutionMetrics.Summary? summary = null;
        var metrics = new LazyRarResolutionMetrics(mpf.Id, rar3, rar5Cache, value => summary = value);
        var reused = await resolver.DoResolveAsync(mpf, mpf.Metadata.PendingParts[0], rar3, rar5Cache,
            CancellationToken.None, evidence, metrics);
        Assert.Equal(0, rar3.DerivationCount + rar5Cache.DerivationCount);
        var parsed = await resolver.DoResolveAsync(mpf, mpf.Metadata.PendingParts[1], rar3, rar5Cache,
            CancellationToken.None, evidence, metrics);
        Assert.Equal(1, rar3.DerivationCount + rar5Cache.DerivationCount);
        metrics.Finish("complete");
        Assert.NotNull(summary);
        Assert.Equal(1, summary.WarmupReusedParts);
        Assert.Equal(1, summary.CachedPrefixAttempts);
        Assert.Equal(0, summary.NetworkHeaderAttempts);
        Assert.Equal(0, summary.BoundsRepairAttempts);

        DavMultipartFile.FilePart[] parts = [mpf.Metadata.FileParts[0], reused, parsed];
        LazyRarResolver.ValidateCompleteEncryptedMap(mpf.Metadata.AesParams, parts);
        var mapped = new List<byte>();
        var offset = 0;
        for (var i = 0; i < sizes.Length; i++)
        {
            byte[] volume = [..prefixes[i], ..packed.AsSpan(offset, sizes[i]).ToArray(), 0xde, 0xad];
            var range = parts[i].FilePartByteRange;
            mapped.AddRange(volume.AsSpan((int)range.StartInclusive, (int)range.Count).ToArray());
            offset += sizes[i];
        }
        using var stream = new AesDecoderStream(new MemoryStream(mapped.ToArray()), mpf.Metadata.AesParams!);
        foreach (var position in new[] { 0, 1, 36, 37, 38, 77, 78, 79, 108 })
        {
            stream.Seek(position, SeekOrigin.Begin);
            var actual = new byte[Math.Min(9, clear.Length - position)];
            await stream.ReadExactlyAsync(actual);
            Assert.Equal(clear.AsSpan(position, actual.Length).ToArray(), actual);
        }
    }

    [Theory]
    [InlineData("prefix")]
    [InlineData("password")]
    [InlineData("member")]
    [InlineData("key")]
    [InlineData("iv")]
    [InlineData("total")]
    [InlineData("segments")]
    [InlineData("bounds")]
    [InlineData("first-part")]
    [InlineData("topology")]
    public async Task EvidenceCannotBeReusedForChangedArchiveInputs(string changed)
    {
        var source = await ExampleSource();
        using var cache = new CachedRarHeaderEvidenceCache();
        Assert.NotNull((await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None, cache)).FileParts);
        var meta = Multipart(source).Metadata;
        Assert.True(cache.ForArchive(meta)!.TryGet(meta.PendingParts[0], out var original));
        switch (changed)
        {
            case "prefix": meta.PendingParts[0].HeaderPrefix![0] ^= 1; break;
            case "password": meta.ArchivePassword += "different"; break;
            case "member": meta.PathInArchive += "different"; break;
            case "key": meta.AesParams!.Key[0] ^= 1; break;
            case "iv": meta.AesParams!.Iv[0] ^= 1; break;
            case "total": meta.AesParams!.DecodedSize++; break;
            case "segments": meta.PendingParts[0].SegmentIds = ["other"]; break;
            case "bounds": meta.PendingParts[0].SegmentIdByteRange.EndExclusive++; break;
            case "first-part": meta.FileParts[0].FilePartByteRange.StartInclusive++; break;
            case "topology":
                meta.PendingParts = [meta.PendingParts[0],
                    MemoryPackSerializer.Deserialize<DavMultipartFile.PendingPart>(
                        MemoryPackSerializer.Serialize(meta.PendingParts[0]))!];
                break;
        }
        Assert.False(cache.ForArchive(meta)!.TryGet(meta.PendingParts[0], out _));
        // A caller cannot mutate retained evidence through a returned DTO.
        original.FilePartByteRange.EndExclusive++;
        var fresh = Multipart(source).Metadata;
        Assert.True(cache.ForArchive(fresh)!.TryGet(fresh.PendingParts[0], out var unaffected));
        Assert.NotEqual(original.FilePartByteRange.EndExclusive, unaffected.FilePartByteRange.EndExclusive);
    }

    [Theory]
    [InlineData(42)]
    [InlineData(59)]
    public async Task InvalidFinalTotalNeverPublishesEvenWhenIndividualEvidenceWasValidated(int lastSize)
    {
        var fixture = new RarPrefixFixture(true);
        var source = await Source(fixture,
            [fixture.Volume(37, 77, true, false, true, true), fixture.Volume(lastSize, 77, false, true, true, true)],
            [37, lastSize], 77);
        using var cache = new CachedRarHeaderEvidenceCache();
        var outcome = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None, cache);
        Assert.Equal(CachedRarHeaderParser.SkipReason.InvalidTotal, outcome.Reason);
        var mpf = Multipart(source);
        var beforeMeta = mpf.Metadata;
        var before = MemoryPackSerializer.Serialize(mpf.Metadata);
        Assert.True(cache.ForArchive(mpf.Metadata)!.TryGet(mpf.Metadata.PendingParts[0], out var validated));
        using var resolver = new LazyRarResolver(null!, null!);
        Assert.Throws<InvalidDataException>(() => resolver.CommitResolvedBatch(mpf, [validated]));
        Assert.Same(beforeMeta, mpf.Metadata);
        Assert.Equal(before, MemoryPackSerializer.Serialize(mpf.Metadata));
    }

    [Fact]
    public async Task IdenticalVolumeBytesInDifferentPositionsCannotReuseSplitValidation()
    {
        var fixture = new RarPrefixFixture(true);
        var source = await Source(fixture,
            [fixture.Volume(37, 109, true, false, true, true),
                fixture.Volume(41, 109, false, false, true, true),
                fixture.Volume(34, 109, false, true, true, true)],
            [37, 41, 34], 109);
        // Distinct pending objects have identical IDs, bounds and bytes. Those
        // bytes describe a middle volume and cannot validate the final slot.
        source.PendingParts[1] = MemoryPackSerializer.Deserialize<DavMultipartFile.PendingPart>(
            MemoryPackSerializer.Serialize(source.PendingParts[0]))!;
        using var cache = new CachedRarHeaderEvidenceCache();
        var outcome = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None, cache);
        Assert.Equal(CachedRarHeaderParser.SkipReason.InvalidSplit, outcome.Reason);
        Assert.Null(outcome.FileParts);
        var meta = Multipart(source).Metadata;
        var evidence = cache.ForArchive(meta)!;
        Assert.True(evidence.TryGet(meta.PendingParts[0], out _));
        Assert.False(evidence.TryGet(meta.PendingParts[1], out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredOrUnadmittedEvidenceFallsBackToRealPrefixParsing(bool expire)
    {
        var source = await ExampleSource();
        using var cache = new CachedRarHeaderEvidenceCache(capacity: expire ? 8 : 0,
            lifetime: expire ? TimeSpan.FromMilliseconds(1) : TimeSpan.FromMinutes(2));
        var completed = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None, cache);
        Assert.NotNull(completed.FileParts);
        if (expire) await Task.Delay(30);
        var mpf = Multipart(source);
        var evidence = cache.ForArchive(mpf.Metadata)!;
        Assert.False(evidence.TryGet(mpf.Metadata.PendingParts[0], out _));
        using var resolver = new LazyRarResolver(null!, null!);
        using var rar3 = new Rar3DerivedKeyCache();
        using var rar5 = new Rar5DerivedKeyCache();
        var parsed = await resolver.DoResolveAsync(mpf, mpf.Metadata.PendingParts[0], rar3, rar5,
            CancellationToken.None, evidence);
        Assert.Equal(1, rar5.DerivationCount);
        Assert.Equal(MemoryPackSerializer.Serialize(completed.FileParts![1]), MemoryPackSerializer.Serialize(parsed));
    }

    [Fact]
    public async Task HealthBoundaryRetainsCompletedNetworkWorkWithoutWaitingForRemainingArticles()
    {
        var fixture = new RarPrefixFixture(true);
        var source = await Source(fixture,
            [fixture.Volume(37, 109, true, false, true, true),
             fixture.Volume(41, 109, false, false, true, true),
             fixture.Volume(34, 109, false, true, true, true, volumeNumber: 2)],
            [37, 41, 34], 109);
        var expected = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None);
        var first = source.PendingParts[0].HeaderPrefix!;
        foreach (var part in source.PendingParts) part.HeaderPrefix = null;
        var health = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<byte[]?> Fetch(string id, CancellationToken token)
        {
            if (id == "volume-1") return first;
            started.SetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
            return null;
        }
        using var warmup = DeferredRarPrefixWarmup.TryStart(["volume-1", "volume-2"], health.Task, Fetch, 2,
            CancellationToken.None, Guid.NewGuid())!;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        health.SetResult();
        var prefixes = warmup.TakeCompleted();
        Assert.False(warmup.Completion.IsCompleted);
        release.SetResult();
        await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(prefixes);
        var mpf = Multipart(source);
        DeferredRarPrefixWarmup.Publish(mpf.Id, prefixes);
        Assert.Null(DeferredRarPrefixWarmup.Find(Guid.NewGuid(), "volume-1"));
        Assert.Null(DeferredRarPrefixWarmup.Find(mpf.Id, "volume-2"));
        var pending = mpf.Metadata.PendingParts[0];
        Assert.Null(pending.HeaderPrefix);
        using var resolver = new LazyRarResolver(null!, null!);
        using var rar5 = new Rar5DerivedKeyCache();
        var resolved = await resolver.DoResolveAsync(mpf, pending, null, rar5, CancellationToken.None);
        Assert.Equal(MemoryPackSerializer.Serialize(expected.FileParts![1]), MemoryPackSerializer.Serialize(resolved));
        pending.ExpectedPrefixHash = new byte[16];
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            resolver.DoResolveAsync(mpf, pending, null, rar5, CancellationToken.None));
    }

    [Fact]
    public async Task DeferredNetworkWarmupCancelsOnFailedHealth()
    {
        var source = await ExampleSource();
        var health = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<byte[]?> Fetch(string id, CancellationToken token)
        {
            started.SetResult();
            using var registration = token.Register(() => cancelled.TrySetResult());
            await Task.Delay(Timeout.Infinite, token);
            return null;
        }
        Assert.Null(DeferredRarPrefixWarmup.TryStart([], health.Task, Fetch, 8, default, Guid.NewGuid()));
        source.PendingParts[0].HeaderPrefix = null;
        var ids = source.PendingParts[0].SegmentIds;
        Assert.Null(DeferredRarPrefixWarmup.TryStart(ids, Task.FromCanceled(new CancellationToken(true)), Fetch, 8, default, Guid.NewGuid()));
        using var warmup = DeferredRarPrefixWarmup.TryStart(ids, health.Task, Fetch, 8, default, Guid.NewGuid())!;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        health.SetCanceled();
        warmup.Dispose();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(source.PendingParts[0].HeaderPrefix);
    }

    private static Task<LazyRarProcessor.Result> ExampleSource()
    {
        var fixture = new RarPrefixFixture(true);
        return Source(fixture,
            [fixture.Volume(37, 77, true, false, true, true), fixture.Volume(43, 77, false, true, true, true)],
            [37, 43], 77);
    }

    private static DavMultipartFile Multipart(LazyRarProcessor.Result source) => new()
    {
        Id = Guid.NewGuid(),
        Metadata = MemoryPackSerializer.Deserialize<DavMultipartFile.Meta>(MemoryPackSerializer.Serialize(
            new DavMultipartFile.Meta
            {
                AesParams = source.AesParams, ArchivePassword = source.Password, PathInArchive = source.PathInArchive,
                FileParts = [source.FirstPart], PendingParts = source.PendingParts, IsLazy = true,
            }))!,
    };

    private static async Task<LazyRarProcessor.Result> Source(RarPrefixFixture fixture, byte[][] prefixes,
        int[] sizes, long total)
    {
        await using var stream = new MemoryStream(prefixes[0]);
        var headers = await RarUtil.ReadHeadersUntilFirstFileAsync(stream, RarPrefixFixture.Password, CancellationToken.None);
        var header = headers.Last(h => h.HeaderType == HeaderType.File);
        return new LazyRarProcessor.Result
        {
            ArchiveName = "fixture", PathInArchive = "movie.mkv", Password = RarPrefixFixture.Password,
            TotalFileSize = total, AesParams = fixture.Aes(total), ReleaseDate = DateTimeOffset.UnixEpoch,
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

    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
