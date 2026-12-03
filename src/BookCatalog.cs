namespace Jellystream;

// Every configured catalogue asked for a term, with the rows interleaved.
//
// This lives outside the controller because three things need it and only one of them can reach a
// controller: the settings page's search has always had this logic, while the global search
// provider and the Books channel are driven by Jellyfin's own pipelines and have no controller to
// call. Three copies of the interleave rule would be three chances for them to disagree about what
// "every configured catalogue" means, and a search that quietly drops a configured source is a
// setting the operator believes is on and is not.
public sealed class BookCatalog(
    OpenLibraryCatalog openLibrary,
    InternetArchiveCatalog archive,
    OpdsCatalog opds)
{
    // The books vocabulary, moved here from the Books channel (removed in #42): the global search
    // provider, the library shelves and the settings page all need these names and none of them
    // can reference a controller — or a channel that no longer exists. Every value is byte-for-byte
    // what the channel had, because these strings are id seeds: changing one would orphan every
    // book and shelf already in a database.
    public const string ChannelName = "Books";
    public const string SearchShelf = "search" + ChannelName + "16";
    public const string TrendingShelf = "trending";
    public const string PopularShelf = "popular";
    public const string RecentShelf = "recent";

    // The three Archive sorts, named so a shelf asks for a shelf rather than for an arbitrary field
    // on a catalogue that would happily return one. An unknown sort falls back to trending inside
    // the Archive rather than failing the caller. Public because the names and their order are the
    // contract with readers and are worth pinning down in a test.
    public static readonly (string Id, string Title, string Sort)[] Shelves =
    [
        (TrendingShelf, "Trending this week", InternetArchiveCatalog.ShelfSorts[0]),
        (PopularShelf, "Popular", InternetArchiveCatalog.ShelfSorts[1]),
        (RecentShelf, "Recently added", InternetArchiveCatalog.ShelfSorts[2]),
    ];

    public async Task<IReadOnlyList<EbookRecord>> SearchAsync(string q, int limit, CancellationToken ct)
    {
        var settings = Plugin.Instance?.Configuration;
        var wanted = Plugin.Ordered(settings?.BookSourceOrder, OpenLibraryCatalog.SourceId,
            InternetArchiveCatalog.SourceId, OpdsCatalog.SourceId);

        // Each source is asked for the whole page rather than a slice of it, and the interleave
        // below decides which of those rows actually make the list. That is what stops one
        // catalogue from filling the page on its own: Open Library alone will return twenty-four
        // Dunes, so taking its rows first would leave every other configured source unreachable in
        // practice no matter how many there are.
        var perSource = new List<IReadOnlyList<EbookRecord>>();
        foreach (var id in wanted)
        {
            if (id == OpdsCatalog.SourceId)
            {
                // Every configured catalog is a group of its own, so two addresses interleave with
                // each other exactly as two sources do instead of the first filling the page.
                foreach (var address in settings?.OpdsAddresses ?? [])
                    perSource.Add(await AskAsync(() => opds.SearchAsync(address, q, limit, ct)));
                continue;
            }
            perSource.Add(await AskAsync(() => SourceAsync(id, q, limit, ct)));
        }
        return Interleave(perSource, limit);
    }

    // One catalogue's rows, for callers that have already decided which source they mean.
    public Task<IReadOnlyList<EbookRecord>> SearchSourceAsync(string id, string q, int limit, CancellationToken ct)
        => SourceAsync(id, q, limit, ct);

    // A shelf, which is only the Archive's ranked listing under another name: it is the one
    // catalogue here that orders by popularity, so every shelf the library shows comes from it.
    public Task<IReadOnlyList<EbookRecord>> ShelfAsync(string sort, int limit, CancellationToken ct)
        => archive.ShelfAsync(sort, limit, ct);

    private Task<IReadOnlyList<EbookRecord>> SourceAsync(string id, string q, int limit, CancellationToken ct)
        => id switch
        {
            OpenLibraryCatalog.SourceId => openLibrary.SearchAsync(q, limit, ct),
            InternetArchiveCatalog.SourceId => archive.SearchEbooksAsync(q, limit, ct),
            _ => Task.FromResult<IReadOnlyList<EbookRecord>>([]),
        };

    // One catalogue being unreachable is not a failed search: the rest still answer, which is the
    // only reason a broken feed can be left in the list without emptying every result.
    private static async Task<IReadOnlyList<EbookRecord>> AskAsync(Func<Task<IReadOnlyList<EbookRecord>>> ask)
    {
        try { return await ask(); }
        catch (ProviderException) { return []; }
        catch (HttpRequestException) { return []; }
        catch (OperationCanceledException) { return []; }
    }

    // Catalogue A's rows, then B's, then A's next row, and so on: a group that ran out first stops
    // being drawn from, which is exactly what keeps a single catalogue from filling the list while
    // still letting it contribute every row it had. Terminates when no catalogue has a row at this
    // position any more, which is the only way out once every source is exhausted.
    private static IReadOnlyList<EbookRecord> Interleave(List<IReadOnlyList<EbookRecord>> groups, int limit)
    {
        var found = new List<EbookRecord>();
        for (var index = 0; found.Count < limit; index++)
        {
            var any = false;
            foreach (var hits in groups)
            {
                if (index >= hits.Count) continue;
                any = true;
                var hit = hits[index];
                if (found.Count >= limit) break;
                // The catalogues can return the same work; one row per id.
                if (!found.Any(other => other.Id == hit.Id)) found.Add(hit);
            }
            if (!any) break;
        }
        return found;
    }
}
