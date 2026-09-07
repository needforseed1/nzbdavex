using System.Security.Cryptography;
using System.Text;

namespace NzbWebDAV.Utils;

/// <summary>Domain-separated proofs for read-only downloader discovery. Never transmit the API key.</summary>
internal static class HealthRecoveryTargetProof
{
    internal const string RequestHeader = "X-Nzbdav-Recovery-Proof";

    internal static string NewChallenge() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    internal static bool IsChallenge(string? challenge) => challenge is { Length: 64 }
        && challenge.All(c => char.IsAsciiHexDigit(c));

    internal static string Request(string apiKey, Guid runId, string challenge) =>
        Create(apiKey, runId, challenge, "request");

    internal static string Response(string apiKey, Guid runId, string challenge) =>
        Create(apiKey, runId, challenge, "response");

    internal static bool Matches(string expected, string? received)
    {
        if (!IsChallenge(received)) return false;
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(received!));
    }

    private static string Create(string apiKey, Guid runId, string challenge, string direction) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(apiKey),
            Encoding.UTF8.GetBytes($"nzbdavex:health-recovery-target:v1:{direction}:{runId:D}:{challenge}")));
}
