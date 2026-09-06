using System.Security.Cryptography;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Queue;

public class RarVolumeSizeTests
{
    [Theory]
    [InlineData(103809024, 98738536L)]
    [InlineData(6580266, 98738536L)]
    [InlineData(0, 98738536L)]
    [InlineData(1, 98738536L)]
    [InlineData(6580266, null, false)]
    public void RarImportPrefersMatchedPar2OverUnverifiedYencTotal(long declaredSize, long? expectedSize, bool hasPar2 = true)
    {
        var prefix = new byte[16384];
        new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 0x00 }.CopyTo(prefix, 0);
        var nzb = new NzbFile { Subject = "archive.part001.rar" };
        nzb.Segments.Add(new NzbSegment { MessageId = "first", Bytes = 103809024 });
        var file = new FetchFirstSegmentsStep.NzbFileWithFirstSegment {
            NzbFile = nzb, First16KB = prefix, MissingFirstSegment = false,
            ReleaseDate = DateTimeOffset.UnixEpoch,
            Header = new UsenetYencHeader { FileName = "archive.part001.rar", FileSize = declaredSize,
                PartOffset = 0, PartSize = 716800, PartNumber = 1, TotalParts = 145, LineLength = 128 },
        };
        var descriptor = new Descriptor(prefix);
        var result = Assert.Single(GetFileInfosStep.GetFileInfos([file], hasPar2 ? [descriptor] : []));
        Assert.True(result.IsRar);
        Assert.Equal(expectedSize, result.FileSize);
    }

    private sealed class Descriptor : FileDesc
    {
        public Descriptor(byte[] prefix) : base(default)
        {
            File16kHash = MD5.HashData(prefix);
            FileLength = 98738536;
            FileName = "archive.part001.rar";
        }
    }
}
