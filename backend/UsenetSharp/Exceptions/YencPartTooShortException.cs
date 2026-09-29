namespace UsenetSharp.Exceptions;

/// <summary>
/// A complete article whose yEnc data decodes to fewer bytes than its part
/// header declares. The article as stored is short, so every attempt on the
/// same copy ends the same way. The decoded bytes that did arrive are valid
/// and sit at the start of the part. The inner <see cref="InvalidDataException"/>
/// keeps it classified as corrupt data.
/// </summary>
public class YencPartTooShortException(long decodedBytes, long declaredBytes, bool trailerReceived)
    : Exception(Describe(decodedBytes, declaredBytes, trailerReceived),
        new InvalidDataException(Describe(decodedBytes, declaredBytes, trailerReceived)))
{
    public long DecodedBytes { get; } = decodedBytes;
    public long DeclaredBytes { get; } = declaredBytes;
    public bool TrailerReceived { get; } = trailerReceived;

    private static string Describe(long decodedBytes, long declaredBytes, bool trailerReceived) =>
        $"yEnc part decoded to {decodedBytes} bytes but declares {declaredBytes}" +
        (trailerReceived ? "." : " (no =yend trailer).");
}
