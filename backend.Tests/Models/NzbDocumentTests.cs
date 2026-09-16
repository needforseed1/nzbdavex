using System.Text;
using NzbWebDAV.Models.Nzb;

namespace NzbWebDAV.Tests.Models;

public class NzbDocumentTests
{
    [Fact]
    public async Task UsesSegmentNumbersForPreparationAndPlaybackOrder()
    {
        var document = await LoadAsync("""
            <nzb><file subject="video.mkv"><segments>
              <segment bytes="30" number="3">last</segment>
              <segment bytes="10" number="1">first</segment>
              <segment bytes="20" number="2">middle</segment>
            </segments></file></nzb>
            """);

        var file = Assert.Single(document.Files);
        Assert.Equal(["first", "middle", "last"], file.GetSegmentIds());
        Assert.Equal([10L, 20L, 30L], file.Segments.Select(segment => segment.Bytes));
        Assert.Equal(60, file.GetTotalYencodedSize());
    }

    [Fact]
    public async Task KeepsLegacyUnnumberedSegmentsInDocumentOrder()
    {
        var document = await LoadAsync("""
            <nzb><file subject="video.mkv"><segments>
              <segment bytes="10">first</segment>
              <segment bytes="20">second</segment>
            </segments></file></nzb>
            """);

        Assert.Equal(["first", "second"], Assert.Single(document.Files).GetSegmentIds());
    }

    [Fact]
    public async Task ReadsPrefixedNamespaceMetadataAndConsecutiveFiles()
    {
        var document = await LoadAsync("""
            <n:nzb xmlns:n="http://www.newzbin.com/DTD/2003/nzb">
              <n:head><n:meta type="password">secret</n:meta></n:head>
              <n:file subject="first.mkv"><n:segments><n:segment bytes="10" number="1">first</n:segment></n:segments></n:file>
              <n:file subject="second.mkv"><n:segments><n:segment bytes="20" number="1">second</n:segment></n:segments></n:file>
            </n:nzb>
            """);

        Assert.Equal("secret", document.Metadata["password"]);
        Assert.Equal(["first.mkv", "second.mkv"], document.Files.Select(file => file.Subject));
        Assert.Equal(["first", "second"], document.Files.SelectMany(file => file.GetSegmentIds()));
    }

    [Fact]
    public async Task RepeatedMetadataDoesNotRejectTheNzbOrLoseTheArchivePassword()
    {
        var document = await LoadAsync("""
            <nzb><head><meta type="tag">one</meta><meta type="tag">two</meta><meta type="password">secret</meta></head>
            <file subject="video.mkv"><segments><segment bytes="10" number="1">article</segment></segments></file></nzb>
            """);

        Assert.Equal("one", document.Metadata["tag"]);
        Assert.Equal("secret", document.Metadata["password"]);
        Assert.Single(document.Files);
    }

    [Fact]
    public async Task TrimsFormattingWhitespaceFromMessageIds()
    {
        var document = await LoadAsync("""
            <nzb><file subject="video.mkv"><segments><segment bytes="10" number="1">
              article@example
            </segment></segments></file></nzb>
            """);

        Assert.Equal("article@example", Assert.Single(Assert.Single(document.Files).Segments).MessageId);
    }

    private static async Task<NzbDocument> LoadAsync(string xml)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return await NzbDocument.LoadAsync(stream);
    }
}
