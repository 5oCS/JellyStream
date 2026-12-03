using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellystream;

// Jellyfin's own search box, which has never had a book in it.
//
// The extension point has been there all along — FilmSearch, MusicSearch, PodcastSearch,
// OnlineSearch and the audiobook BookSearch are all registered — and books are simply not among
// them, which is why finding one has meant opening a settings page. This is the first provider
// that answers for BaseItemKind.Book. (BookSearch is a trap of a name: it targets MusicAlbum and
// returns LibriVox audiobooks, so nothing about it covers a book.)
//
// A provider can only return item ids, not catalogue rows, so every hit has to become a real
// library item first — that is why the result is a Book stub under the books library's Search
// results folder rather than a row of metadata. Book rather than a placeholder type because BookResolver's
// extension check only runs against files during a disk scan, so an item created in code is never
// re-resolved against the filesystem and cannot be rejected for having no file yet.
public sealed class EbookSearch(BookCatalog catalog, ILibraryManager library, ILogger<EbookSearch> logger)
    : IInternalSearchProvider
{
    public const string SourceName = "Jellystream Books";

    // Derived rather than stored, so a restart cannot leave results pointing at a folder nobody
    // created. The shelf key is the one BookCatalog derives, so the search box and the library's
    // shelves agree on where the folder is without either holding a reference to the other. The
    // root takes the place of the channel this provider used to file its folders under — the Books
    // channel was removed in #42 — so search results hang off the same physical folder the shelves
    // do instead of off an item that no longer exists.
    public Guid BooksRootId => BooksRoot?.Id ?? Guid.Empty;
    public Guid SearchFolderId => library.GetNewItemId(BookCatalog.SearchShelf, typeof(Folder));

    // The configured book folder as the library sees it: the parent the shelves are created under
    // and now the parent search results are created under too. Null while the setting is empty or
    // the folder is not part of a library yet — both are settings the operator still has to make
    // rather than faults, which is why the search logs quietly and answers nothing.
    private Folder? BooksRoot
    {
        get
        {
            var path = Plugin.Instance?.Configuration.BookFolder;
            return string.IsNullOrWhiteSpace(path) ? null : library.FindByPath(path, isFolder: true) as Folder;
        }
    }

    public string Name => SourceName;
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;
    public int Priority => 50;

    private static bool Wants(SearchProviderQuery query, BaseItemKind kind)
        => query.IncludeItemTypes.Length == 0
            ? !query.ExcludeItemTypes.Contains(kind)
            : query.IncludeItemTypes.Contains(kind);

    // Jellyfin asks every provider on every keystroke, so this answers for books and nothing else:
    // a query that excludes books, or that scopes to a parent this provider does not own, is not
    // ours to answer and must not cost a catalogue round trip.
    public bool CanSearch(SearchProviderQuery query) => Matches(query, BooksRootId, SearchFolderId);

    // The rule stated apart from the ids it is checked against, so it can be exercised without a
    // library behind it. Three things need proving: a book query is answered, a query for anything
    // else is not, and a parent belonging to another provider is never answered here — the last of
    // which is what stops two search providers from both claiming the same hit.
    public static bool Matches(SearchProviderQuery query, Guid channelId, Guid folderId)
        => query.SearchTerm.Trim().Length is >= 2 and <= 100
            && Wants(query, BaseItemKind.Book)
            && (query.MediaTypes.Length == 0 || query.MediaTypes.Contains(MediaType.Book))
            && (!query.ParentId.HasValue || query.ParentId == Guid.Empty || query.ParentId == channelId || query.ParentId == folderId);

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken ct)
    {
        if (!CanSearch(query)) return [];
        var term = query.SearchTerm.Trim();
        if (string.IsNullOrEmpty(term)) return [];

        // The catalogues are reached directly rather than through the controller. Jellyfin invokes
        // this from its own search pipeline, and the ebooks controller requires elevation — so
        // going through it would make every non-admin search come back empty. This is the one place
        // a book is reachable without that gate, which is the whole reason for the provider.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var limit = Math.Clamp(query.Limit ?? 20, 1, 20);
        IReadOnlyList<EbookRecord> found;
        try
        {
            found = await catalog.SearchAsync(term, limit, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Apps search as you type and cancel the previous search with each letter; that is not
            // a failure and must not be logged as one.
            return [];
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Book search failed for {Term}", term);
            return [];
        }

        // The folder has to exist before anything is created beneath it, and it is checked here
        // rather than by the shelves because a search can arrive before the first refresh has run.
        var root = BooksRoot;
        if (root is null)
        {
            logger.LogDebug("Book search skipped: the book folder is empty or not in a library yet");
            return [];
        }
        var parent = library.GetItemById(SearchFolderId) as Folder;
        if (parent is null)
        {
            parent = new Folder
            {
                Id = SearchFolderId, Name = "Search results", ExternalId = "search",
                ParentId = root.Id, Tags = ["Jellystream"]
            };
            parent.OnMetadataChanged();
            library.CreateItem(parent, root);
        }

        var results = new List<SearchResult>();
        foreach (var book in found.DistinctBy(hit => hit.Id).Take(limit))
        {
            var id = library.GetNewItemId(book.Id + BookCatalog.ChannelName + "16", typeof(Book));
            var existing = library.GetItemById(id) as Book;
            var item = existing ?? new Book { Id = id, DateCreated = DateTime.UtcNow };
            item.ExternalId = book.Id;
            item.ChannelId = parent.ChannelId;
            item.ParentId = parent.Id;
            item.Name = book.Title;
            item.Overview = book.Description;
            item.ProductionYear = book.Year;
            // The hidden marker is dropped every time a row is rewritten: a result that was hidden
            // once and matches a later search should be searchable again, and the tag is only ever
            // a local preference about hiding rather than a fact about the book.
            item.Tags = item.Tags.Where(tag => tag != SearchHistory.HiddenTag).Append("Jellystream").Distinct().ToArray();
            item.PresentationUniqueKey = "jellystream-search-" + book.Id;
            if (book.Image is not null && !item.HasImage(ImageType.Primary)) item.SetImagePath(ImageType.Primary, book.Image);
            item.OnMetadataChanged();
            if (existing is null) library.CreateItem(item, parent);
            else await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, timeout.Token);
            // Scores run down from eighty so the catalogues' own order survives the interleave: the
            // first row is the most confident hit of the whole page and the last is the least.
            results.Add(new SearchResult(id, 80 - results.Count));
        }
        return results;
    }
}
