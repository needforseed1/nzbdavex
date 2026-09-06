using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Tests.Utils;

public class PasswordUtilTests
{
    [Theory]
    [InlineData(PasswordHasherCompatibilityMode.IdentityV2)]
    [InlineData(PasswordHasherCompatibilityMode.IdentityV3)]
    public void OlderPasswordHashesRemainValidAfterHasherUpgrades(PasswordHasherCompatibilityMode mode)
    {
        var oldHasher = new PasswordHasher<object>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = mode,
            IterationCount = 1_000,
        }));
        var hash = oldHasher.HashPassword(null!, "password");

        Assert.True(PasswordUtil.Verify(hash, "password"));
        Assert.False(PasswordUtil.Verify(hash, "wrong"));
    }
}
