using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using static NzbWebDAV.Tests.Queue.SyntheticRarArchiveBuilder;

namespace NzbWebDAV.Tests.Queue;

public class Par2HashPrepTests
{
    [Theory]
    [InlineData("file-id", 3)]
    [InlineData("large-index", 3)]
    [InlineData("full-hash", 3)]
    [InlineData("prefix-hash", 3)]
    [InlineData("unmatched", 20)]
    [InlineData("swapped", 20)]
    [InlineData("swapped-interior", 3)]
    public async Task HashSubjectsReduceProbesWithoutServingMisorderedVolumes(
        string naming, int expectedProbes)
    {
        var count = naming == "large-index" ? 335 : 20;
        var limits = Enumerable.Repeat(20_000, count - 1).ToArray();
        limits[7] += 1_000;
        limits[8] -= 1_000;
        var movie = CreateDeterministicBytes(limits.Sum() + 18_000, 832);
        var names = Enumerable.Range(1, count).Select(i => $"Movie.2026.part{i:D3}.rar").ToArray();
        var volumes = BuildMultiVolume(names, true, [new("Movie.2026.mkv", movie)], limits);
        var descriptors = volumes.Select(DescriptorBody).ToArray();
        var offset = naming switch { "file-id" => 0, "prefix-hash" => 32, _ => 16 };
        var hashes = descriptors.Select(d => Convert.ToHexStringLower(d.AsSpan(offset, 16))).ToArray();
        if (naming == "unmatched") hashes[6] = "c0fefeed0123456789abcdef01234567";
        if (naming == "swapped") (hashes[0], hashes[1]) = (hashes[1], hashes[0]);
        if (naming == "swapped-interior") (hashes[3], hashes[4]) = (hashes[4], hashes[3]);

        using var client = new SyntheticNntpClient();
        var files = volumes.Select((v, i) => client.AddFile(hashes[i], v.Bytes, 17_000, $"vol{i}")).ToArray();
        new Random(832).Shuffle(files);
        var index = descriptors.Reverse()
            .SelectMany(d => Par2PreparationTests.Packet(FileDesc.PacketType, d)).ToArray();
        if (naming == "large-index") Assert.True(index.Length > 16 * 1024);
        var par2 = client.AddFile("movie.par2", index, index.Length, "index");
        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);

        var history = await harness.ImportNzbAsync(client, [.. files, par2]);

        Assert.True(history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed, history.FailMessage);
        Assert.Equal(expectedProbes, files.Count(f => client.BodyReads.Contains(f.Segments[0].MessageId)));
        Assert.Single(client.BodyReads, id => id == "index-0@test.nzb");
        var item = Assert.Single(await harness.GetPublishedFilesAsync(history.Id), i => i.Name.EndsWith(".mkv"));
        var mapped = await harness.LoadMultipartFileAsync(item);
        using var scope = harness.UseBlobStore();
        using var resolver = new LazyRarResolver(client, harness.ConfigManager);
        await using var stream = new DavMultipartFileStream(mapped, client, 0, resolver);
        if (naming == "swapped-interior")
        {
            stream.Seek(limits.Take(3).Sum() + 100, SeekOrigin.Begin);
            await Assert.ThrowsAsync<InvalidDataException>(() => stream.ReadAsync(new byte[100], 0, 100));
            return;
        }
        var actual = new byte[stream.Length];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(movie, actual);
    }

    private static byte[] DescriptorBody(BuiltVolume volume)
    {
        var name = Encoding.UTF8.GetBytes(volume.FileName);
        var body = new byte[56 + (name.Length + 3) / 4 * 4];
        MD5.HashData(volume.Bytes, body.AsSpan(16));
        MD5.HashData(volume.Bytes.AsSpan(0, 16 * 1024), body.AsSpan(32));
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(48), (ulong)volume.Bytes.Length);
        name.CopyTo(body, 56);
        MD5.HashData(body.AsSpan(32, 24 + name.Length), body.AsSpan(0, 16));
        return body;
    }
}
