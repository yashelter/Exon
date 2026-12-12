using Exon.Core.Domain;

namespace Exon.Indexer;

public sealed class ServerTrackIndex
{
    private readonly Dictionary<string, TrackDescriptor?> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, TrackDescriptor?> _bySize = new();
    private readonly Dictionary<(long Size, string Title), TrackDescriptor?> _byTitle = new();

    public ServerTrackIndex(IReadOnlyList<TrackDescriptor> tracks)
    {
        foreach (TrackDescriptor track in tracks)
        {
            if (!string.IsNullOrWhiteSpace(track.RelativePath))
            {
                AddUnique(_byPath, NormalizePath(track.RelativePath), track);
            }
            if (track.FileSizeBytes > 0)
            {
                AddUnique(_bySize, track.FileSizeBytes, track);
            }
            string title = NormalizeToken(track.Title);
            string artistTitle = NormalizeToken(track.Artist) + title;
            AddUnique(_byTitle, (track.FileSizeBytes, title), track);
            AddUnique(_byTitle, (track.FileSizeBytes, artistTitle), track);
        }
    }

    public TrackDescriptor? Match(string relativePath, long fileSize)
    {
        if (_byPath.TryGetValue(NormalizePath(relativePath), out TrackDescriptor? match) && match is not null)
        {
            return match;
        }

        string stem = NormalizeToken(Path.GetFileNameWithoutExtension(relativePath));
        if (_byTitle.TryGetValue((fileSize, stem), out match) || _byTitle.TryGetValue((0, stem), out match))
        {
            return match;
        }

        if (_bySize.TryGetValue(fileSize, out match) && match is not null)
        {
            string title = NormalizeToken(match.Title);
            string artist = NormalizeToken(match.Artist);
            if ((title.Length > 0 && stem.Contains(title, StringComparison.Ordinal)) ||
                (artist.Length > 0 && stem.Contains(artist, StringComparison.Ordinal)))
            {
                return match;
            }
        }
        return null;
    }

    private static void AddUnique<TKey>(Dictionary<TKey, TrackDescriptor?> index, TKey key, TrackDescriptor track)
        where TKey : notnull
    {
        if (!index.TryAdd(key, track) && index[key]?.Id != track.Id)
        {
            index[key] = null;
        }
    }

    private static string NormalizePath(string path) => path.Trim().Replace('\\', '/').TrimStart('/');

    private static string NormalizeToken(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
