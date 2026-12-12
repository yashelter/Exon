namespace Exon.Core.Subsonic;

public sealed class SubsonicException(int code, string? message)
    : InvalidOperationException($"Navidrome Subsonic error {code}: {message}")
{
    public const int NOT_FOUND = 70;
    public int Code { get; } = code;
}
