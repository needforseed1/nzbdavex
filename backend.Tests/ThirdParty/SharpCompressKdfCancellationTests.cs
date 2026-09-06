using System.Diagnostics;
using System.Security.Cryptography;
using SharpCompress.Common.Rar;
using Xunit;
using Xunit.Abstractions;

namespace NzbWebDAV.Tests.ThirdParty;

public class SharpCompressKdfCancellationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedRar3DerivationDoesNotRelabelPreviousKey(bool changePassword)
    {
        using var cache = new Rar3DerivedKeyCache();
        var salt = new byte[8];
        var otherSalt = changePassword ? salt : Enumerable.Repeat((byte)1, 8).ToArray();
        var otherPassword = changePassword ? "other" : "test";
        var first = cache.GetOrCreate("test", salt, Material3);
        Assert.Throws<OperationCanceledException>(() => cache.GetOrCreate(
            otherPassword, otherSalt, () => throw new OperationCanceledException()));
        Assert.Same(first, cache.GetOrCreate("test", salt, () => throw new Exception("Cache lost its identity.")));
        Assert.NotSame(first, cache.GetOrCreate(otherPassword, otherSalt, Material3));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void InterruptedRar5DerivationDoesNotRelabelPreviousKey(int changedParameter)
    {
        using var cache = new Rar5DerivedKeyCache();
        var salt = new byte[16];
        var otherSalt = changedParameter == 0 ? Enumerable.Repeat((byte)1, 16).ToArray() : salt;
        var otherPassword = changedParameter == 1 ? "other" : "test";
        var otherCount = changedParameter == 2 ? 16 : 15;
        var first = cache.GetOrCreate("test", salt, 15, Material5);
        Assert.Throws<OperationCanceledException>(() => cache.GetOrCreate(
            otherPassword, otherSalt, otherCount, () => throw new OperationCanceledException()));
        Assert.Same(first, cache.GetOrCreate("test", salt, 15, () => throw new Exception("Cache lost its identity.")));
        Assert.NotSame(first, cache.GetOrCreate(otherPassword, otherSalt, otherCount, Material5));
    }

    [Fact]
    public void CancellationBeforePublicationClearsPartialMaterial()
    {
        using var cts = new CancellationTokenSource();
        using var cache = new Rar3DerivedKeyCache();
        var material = Material3();
        Array.Fill(material.Key, (byte)42);
        Array.Fill(material.InitV, (byte)43);
        Assert.Throws<OperationCanceledException>(() => cache.GetOrCreate("test", new byte[8], () =>
        {
            cts.Cancel();
            return material;
        }, cts.Token));
        Assert.All(material.Key.Concat(material.InitV), value => Assert.Equal(0, value));
        var retry = cache.GetOrCreate("test", new byte[8], Material3);
        Assert.NotSame(material, retry);
        cache.Dispose();
        Assert.All(retry.Key.Concat(retry.InitV), value => Assert.Equal(0, value));
    }

    [Fact]
    public async Task WaitingOnDerivationLockIsCancellable()
    {
        using var cache = new Rar5DerivedKeyCache();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cts = new CancellationTokenSource();
        var owner = Task.Run(() => cache.GetOrCreate("test", new byte[16], 15, () =>
        {
            entered.Set();
            release.Wait();
            return Material5();
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            var waiter = Task.Run(() => cache.GetOrCreate("test", new byte[16], 15, Material5, cts.Token));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await waiter.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.Set();
            await owner;
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void ActiveDerivationCooperatesWithCancellationAndBoundsScratchMemory(int format)
    {
        // These work factors run well beyond the cancellation timer. The timer
        // measures cooperative KDF exit, not a scheduler/publication race.
        using var cts = new CancellationTokenSource();
        var password = new string('p', 2048);
        var salt = new byte[format == 3 ? 8 : 20];
        var watch = Stopwatch.StartNew();
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        cts.CancelAfter(TimeSpan.FromMilliseconds(10));
        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            if (format == 3) CryptKey3.DeriveKey(password, salt, cts.Token);
            else CryptKey5.GenerateRarPBKDF2Key(password, salt, 1 << 24, 16, cts.Token);
        });
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        watch.Stop();
        output.WriteLine($"RAR{format}: cancellation completed in {watch.Elapsed.TotalMilliseconds:F2} ms; {allocated} managed bytes allocated.");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(allocated < 128 * 1024, $"Unexpected KDF scratch allocation: {allocated} bytes.");
    }

    [Fact]
    public void CancelledActualRar3DerivationCanRetryWithSameAndChangedSalt()
    {
        using var cache = new Rar3DerivedKeyCache();
        using var cts = new CancellationTokenSource();
        var password = new string('p', 128);
        var salt = new byte[8];
        cts.CancelAfter(TimeSpan.FromMilliseconds(10));
        Assert.ThrowsAny<OperationCanceledException>(() => new CryptKey3(password, cache).Transformer(salt, cts.Token));
        foreach (var nextSalt in new[] { salt, Enumerable.Repeat((byte)1, 8).ToArray() })
        {
            using var cached = new CryptKey3(password, cache).Transformer(nextSalt);
            using var fresh = new CryptKey3(password).Transformer(nextSalt);
            var ciphertext = new byte[32];
            Assert.Equal(fresh.TransformFinalBlock(ciphertext, 0, ciphertext.Length),
                cached.TransformFinalBlock(ciphertext, 0, ciphertext.Length));
        }
    }

    [Theory]
    [InlineData("", "b8f7987f1661b4e88140ad3233d0f26f", "4942941d0ed03d33954a2f7d4ab35891")]
    [InlineData("test", "827f67c351dfab377d3a650b9990123e", "9a584bf3698b17fd5ffc2a28b95c23ce")]
    [InlineData("påsswörd-密码", "126b3e5c5cd84f775a15dcd5d6d1da31", "6cf2b7bac8ee3da3591e269ca1bd05d8")]
    public void IncrementalRar3PreservesExistingDerivationVectors(string password, string keyHex, string ivHex)
    {
        var material = CryptKey3.DeriveKey(password, Enumerable.Range(0, 8).Select(i => (byte)i).ToArray());
        Assert.Equal(Convert.FromHexString(keyHex), material.Key);
        Assert.Equal(Convert.FromHexString(ivHex), material.InitV);
    }

    [Fact]
    public void CancelledActualRar5DerivationCanRetryWithSameAndChangedParameters()
    {
        using var cache = new Rar5DerivedKeyCache();
        using var cts = new CancellationTokenSource();
        var info = (Rar5CryptoInfo)Activator.CreateInstance(typeof(Rar5CryptoInfo), nonPublic: true)!;
        info.LG2Count = 18;
        info.Salt = new byte[16];
        info.InitV = new byte[16];
        cts.CancelAfter(TimeSpan.FromMilliseconds(10));
        Assert.ThrowsAny<OperationCanceledException>(() => new CryptKey5("test", info, cache).Transformer(info.Salt, cts.Token));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt == 1) info.Salt[0]++;
            if (attempt == 2) info.LG2Count--;
            using var cached = new CryptKey5("test", info, cache).Transformer(info.Salt);
            using var fresh = new CryptKey5("test", info).Transformer(info.Salt);
            var ciphertext = new byte[32];
            Assert.Equal(fresh.TransformFinalBlock(ciphertext, 0, ciphertext.Length),
                cached.TransformFinalBlock(ciphertext, 0, ciphertext.Length));
        }
    }

    private static Rar3DerivedKeyMaterial Material3() => new(new byte[16], new byte[16]);
    private static List<byte[]> Material5() => [new byte[32], new byte[32], new byte[32]];
}
