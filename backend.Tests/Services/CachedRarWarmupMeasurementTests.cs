using System.Diagnostics;
using MemoryPack;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue.FileAggregators;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using NzbWebDAV.Tests.Queue;
using NzbWebDAV.Utils;
using SharpCompress.Common.Rar.Headers;
using Xunit.Abstractions;

namespace NzbWebDAV.Tests.Services;

// A paired measurement of where cached parsing runs, with real encrypted
// headers, persistence serialization and multipart/AES playback. Health is a
// fixed synthetic interval; provider qualification, SQLite transactions and
// ordinary resolver blob writes are intentionally outside this experiment.
public class CachedRarWarmupMeasurementTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportPairedSyntheticEncryptedHeaderWarmup(bool rar5)
    {
        var fixture = new RarPrefixFixture(rar5, lg2: 15);
        var clear = Enumerable.Range(0, 65531).Select(i => (byte)(i * 13 + i / 127)).ToArray();
        var packed = fixture.Encrypt(clear);
        int[] sizes = [16389, 17103, packed.Length - 33492];
        var prefixes = sizes.Select((size, i) => fixture.Volume(size, clear.Length,
            first: i == 0, last: i == 2, encryptedPayload: true, encryptedHeaders: true, volumeNumber: i)).ToArray();
        var volumes = new Dictionary<string, byte[]>();
        var offset = 0;
        for (var i = 0; i < sizes.Length; i++)
        {
            volumes[$"volume-{i}"] = [..prefixes[i], ..packed.AsSpan(offset, sizes[i]).ToArray(), 0xde, 0xad];
            offset += sizes[i];
        }

        // Prime both complete paths before recording the pair, including EF
        // tracking, MemoryPack and AES reads. This is not a cold-start benchmark
        // and no derived key cache crosses operations.
        var prepared = await Prepare();
        Assert.NotNull((await CachedRarHeaderParser.BuildCompleteMapAsync(prepared, CancellationToken.None)).FileParts);
        await Measure(enabled: false);
        await Measure(enabled: true);
        var off = await Measure(enabled: false);
        var on = await Measure(enabled: true);
        output.WriteLine("Synthetic only: fixed 150ms health interval; in-memory article bodies; " +
            "deferred cached parser substitutes for resolver at open; real provider and production speed not measured.");
        output.WriteLine($"RAR{(rar5 ? 5 : 3)} encrypted headers/payload; generated decoded bytes={clear.Length}; " +
            $"RAR5 KDF exponent={(rar5 ? 15 : 0)}; bytes equal in both arms.");
        Report("off", off);
        Report("on", on);

        void Report(string mode, Measurement m) => output.WriteLine(
            $"warmup={mode} applied={m.Applied} health_ms={m.HealthMs:F3} " +
            $"completion_ms={m.CompletionMs:F3} open_after_completion_ms={m.OpenMs:F3} " +
            $"first_byte_after_completion_ms={m.FirstByteMs:F3} tail_after_completion_ms={m.TailMs:F3} " +
            $"total_request_to_tail_ms={m.TotalMs:F3} playback_body_reads={m.BodyReads}");

        async Task<Measurement> Measure(bool enabled)
        {
            var source = await Prepare();
            using var context = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
                .UseSqlite("Data Source=:memory:").Options);
            _ = context.Model;
            using var worker = new SemaphoreSlim(1, 1);
            using var client = new CachedRarImportTests.VolumeClient(volumes);
            var request = Stopwatch.StartNew();
            var health = Task.Delay(TimeSpan.FromMilliseconds(150));
            using var warmup = CachedRarHeaderWarmup.TryStart(health,
                ct => CachedRarHeaderParser.BuildCompleteMapAsync(source, ct), CancellationToken.None,
                Guid.NewGuid(), enabled, worker);
            source.CompleteFileParts = await CachedRarHeaderWarmup.CompleteAfterHealthAsync(
                health, warmup, CancellationToken.None);
            var healthMs = request.Elapsed.TotalMilliseconds;
            var mount = new DavItem
            {
                Id = Guid.NewGuid(), Name = "measurement", Path = "/content/measurement",
                Type = DavItem.ItemType.Directory, SubType = DavItem.ItemSubType.Directory,
                HistoryItemId = Guid.NewGuid(),
            };
            new RarAggregator(new DavDatabaseClient(context), mount, checkedFullHealth: true)
                .UpdateDatabase([source]);
            var imported = Assert.Single(context.BlobMultipartFiles);
            var file = MemoryPackSerializer.Deserialize<DavMultipartFile>(MemoryPackSerializer.Serialize(imported))!;
            var completionMs = request.Elapsed.TotalMilliseconds;
            var playback = Stopwatch.StartNew();
            var applied = !file.Metadata.IsLazy;
            if (file.Metadata.IsLazy)
            {
                // Model the existing AES requirement to resolve all cached
                // continuation headers before opening the encrypted stream.
                // Use the same parser so this pair isolates placement of work.
                var deferred = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None);
                Assert.NotNull(deferred.FileParts);
                file.Metadata.FileParts = deferred.FileParts;
                file.Metadata.PendingParts = [];
                file.Metadata.IsLazy = false;
            }
            await using var stream = new AesDecoderStream(
                new DavMultipartFileStream(file, client, readAheadBytes: 0, resolver: null), file.Metadata.AesParams!);
            var openMs = playback.Elapsed.TotalMilliseconds;
            var first = new byte[32];
            await stream.ReadExactlyAsync(first);
            var firstMs = playback.Elapsed.TotalMilliseconds;
            stream.Position = clear.Length - 37;
            var tail = new byte[37];
            await stream.ReadExactlyAsync(tail);
            var tailMs = playback.Elapsed.TotalMilliseconds;
            var totalMs = request.Elapsed.TotalMilliseconds;
            var bodyReads = client.BodyReads.Count;
            Assert.Equal(clear[..32], first);
            Assert.Equal(clear[^37..], tail);
            stream.Position = 0;
            var all = new byte[clear.Length];
            await stream.ReadExactlyAsync(all);
            Assert.Equal(clear, all);
            Assert.Equal(0, client.HeaderCalls);
            // Cleanup is outside measured import/playback; neither arm waits
            // for unfinished speculation to publish or service the request.
            if (warmup is not null) await warmup.CleanupCompletion;
            return new Measurement(applied, healthMs, completionMs, openMs, firstMs, tailMs, totalMs, bodyReads);
        }

        async Task<LazyRarProcessor.Result> Prepare()
        {
            using var stream = new MemoryStream(prefixes[0], writable: false);
            var headers = await RarUtil.ReadHeadersUntilFirstFileAsync(stream,
                RarPrefixFixture.Password, CancellationToken.None);
            var header = headers.Last(h => h.HeaderType == HeaderType.File);
            return new LazyRarProcessor.Result
            {
                ArchiveName = "measurement", PathInArchive = "movie.mkv",
                Password = RarPrefixFixture.Password, TotalFileSize = clear.Length,
                AesParams = fixture.Aes(clear.Length), ReleaseDate = DateTimeOffset.UnixEpoch,
                FirstHeaderFingerprint = CachedRarHeaderParser.CaptureFingerprint(header),
                FirstPart = new DavMultipartFile.FilePart
                {
                    SegmentIds = ["volume-0"], SegmentIdByteRange = new(0, volumes["volume-0"].Length),
                    FilePartByteRange = LongRange.FromStartAndSize(header.GetDataStartPosition(), sizes[0]),
                },
                PendingParts = prefixes.Skip(1).Select((prefix, i) => new DavMultipartFile.PendingPart
                {
                    SegmentIds = [$"volume-{i + 1}"], HeaderPrefix = prefix,
                    SegmentIdByteRange = new(0, volumes[$"volume-{i + 1}"].Length), EstimatedDataSize = sizes[i + 1],
                }).ToArray(),
            };
        }
    }

    private sealed record Measurement(bool Applied, double HealthMs, double CompletionMs,
        double OpenMs, double FirstByteMs, double TailMs, double TotalMs, int BodyReads);
}
