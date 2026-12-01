namespace Jellystream;

// One audiobook source. BrowseAsync is deliberately absent from this interface: only LibriVox has a
// shelf, so a source that can answer search alone is never forced to throw for a browse it cannot
// serve. Adding a source means implementing these five members and registering it - the four
// two-valued ternaries this replaces used to make it a four-site edit with no compile-time guard.
public interface IAudioBookCatalog
{
    string SourceId { get; }
    string DisplayName { get; }

    // Whether a book id from the item id stream belongs to this source.
    bool Accepts(string bookId);
    Task<AudioBook> GetAsync(string id, CancellationToken ct);
    Task<IReadOnlyList<AudioChapter>> ChaptersAsync(string bookId, CancellationToken ct);
}

// Sources keyed by their id. A miss is a hard failure rather than a fall-through: before this
// existed, an unrecognised source silently routed into the Internet Archive branch of all four
// call sites, so an id naming a third source would have been handed to archive.org.
public sealed class AudioBookRegistry(IEnumerable<IAudioBookCatalog> catalogs)
{
    private readonly IReadOnlyDictionary<string, IAudioBookCatalog> bySource =
        catalogs.ToDictionary(catalog => catalog.SourceId, StringComparer.Ordinal);

    public IAudioBookCatalog? Find(string sourceId)
        => bySource.TryGetValue(sourceId, out var catalog) ? catalog : null;

    // Every lookup that gates playback or validates an id: unknown is never "probably fine".
    public IAudioBookCatalog Require(string sourceId)
        => Find(sourceId) ?? throw new ProviderException("Unknown audiobook source.");

    public string DisplayName(string sourceId) => Find(sourceId)?.DisplayName ?? sourceId;
}
