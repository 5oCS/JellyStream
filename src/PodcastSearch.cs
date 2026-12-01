using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellystream;

// Search walks the feeds this server follows and matches a show by its own words and by its episode titles.
// A hit is kept as a library album stub whose external ID is the channel's show folder: making an episode now
// would cost a feed fetch per result, and the episode list is one fetch away behind the stub.
public sealed class PodcastSearch(PodcastCatalog catalog, PodcastDiscovery discovery, ILibraryManager library, SearchHistory history,
    IHttpContextAccessor contexts, IAuthorizationContext authorization, ILogger<PodcastSearch> logger) : IInternalSearchProvider
{
    // Jellyfin derives channel item IDs from external ID + channel name + "16".
    public const string FolderKey = "search" + PodcastChannel.ChannelName + "16";

    // Where the stub keeps the feed address. The show id is a hash of it and cannot be inverted, so
    // this is what lets an un-followed show be opened again after a restart.
    public const string FeedKey = "JellystreamFeed";

    // Shows found past the shelf are not followed yet; the tag is what keeps that visible rather
    // than letting a result read as something this server has already subscribed to.
    public const string DiscoveryTag = "Jellystream-NotFollowed";
    public string Name => "Jellystream Podcasts";
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;
    public int Priority => 52;
    public Guid ChannelId => library.GetNewItemId("Channel " + PodcastChannel.ChannelName, typeof(Channel));
    public Guid SearchFolderId => library.GetNewItemId(FolderKey, typeof(Folder));
    private static bool Wants(SearchProviderQuery query, BaseItemKind kind) => query.IncludeItemTypes.Length == 0
        ? !query.ExcludeItemTypes.Contains(kind) : query.IncludeItemTypes.Contains(kind);
    public bool CanSearch(SearchProviderQuery query) => query.SearchTerm.Trim().Length is >= 2 and <= 100
        && Wants(query, BaseItemKind.MusicAlbum)
        // A feed may publish video, so a video search finds it too.
        && (query.MediaTypes.Length == 0 || query.MediaTypes.Contains(MediaType.Audio) || query.MediaTypes.Contains(MediaType.Video))
        && (!query.ParentId.HasValue || query.ParentId == Guid.Empty || query.ParentId == ChannelId || query.ParentId == SearchFolderId);

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken ct)
    {
        if (!CanSearch(query) || !PodcastChannel.IsAvailable || contexts.HttpContext is not { } context) return [];
        var auth = await authorization.GetAuthorizationInfo(context);
        if (!auth.IsAuthenticated || !Plugin.Allows(auth.UserId) || (query.UserId is { } user && user != Guid.Empty && user != auth.UserId)) return [];
        try
        {
            var generation = history.Generation;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var limit = Math.Clamp(query.Limit ?? 20, 1, 20);
            var term = query.SearchTerm.Trim();
            var followed = (await catalog.ShowsAsync(timeout.Token)).Where(feed => Matches(term, feed))
                .OrderByDescending(feed => feed.Title.Contains(term, StringComparison.OrdinalIgnoreCase))
                .ThenBy(feed => feed.Title, StringComparer.OrdinalIgnoreCase).Take(limit).ToArray();
            // The shelf only walks feeds this server follows, so with the shipped defaults it answered
            // for five shows and nothing else, and every other provider in the plugin can return
            // something the server has never seen. Past the shelf an index is asked rather than RSS:
            // one request, no feed fetch, and the episode list still sits one fetch behind the stub.
            var found = new List<PodcastFeed>(followed);
            if (found.Count < limit)
            {
                var known = followed.Select(feed => feed.Id).ToHashSet();
                foreach (var extra in await discovery.SearchAsync(term, limit - found.Count, timeout.Token))
                    if (known.Add(extra.Id)) found.Add(extra);
            }
            await ChannelNavigation.Gate.WaitAsync(timeout.Token);
            try
            {
                // A search that started before Clear must not refill the list.
                if (generation != history.Generation) return [];
                if (library.GetItemById(ChannelId) is not Channel channel) return [];
                var parent = library.GetItemById(SearchFolderId) as Folder;
                if (parent is null)
                {
                    parent = new Folder { Id = SearchFolderId, Name = "Search results", ExternalId = "search", ChannelId = ChannelId, ParentId = ChannelId, Tags = ["Jellystream"] };
                    parent.OnMetadataChanged();
                    library.CreateItem(parent, channel);
                }
                var results = new List<SearchResult>();
                foreach (var feed in found.DistinctBy(hit => hit.Id))
                {
                    // The id is a hash of this address and cannot be inverted, so the catalog is told
                    // now; that is what lets an un-followed show be opened rather than dead-end.
                    catalog.Remember(feed.Url);
                    var info = PodcastChannel.Show(feed);
                    // The address rides on the stub as well, so a show found this way can still be
                    // opened after a restart, when the in-process memory of the search is gone.
                    info.ProviderIds[FeedKey] = feed.Url;
                    var tags = followed.Any(item => item.Id == feed.Id) ? Array.Empty<string>() : [DiscoveryTag];
                    var id = await SearchStub.CreateAsync(library, parent, info, PodcastChannel.ChannelName, tags, timeout.Token);
                    results.Add(new SearchResult(id, 80 - results.Count));
                }
                return results;
            }
            finally { ChannelNavigation.Gate.Release(); }
        }
        // Apps search as you type and cancel the previous search with each letter; that is not a failure.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return []; }
        catch (Exception ex) when (ex is ProviderException or HttpRequestException or System.Text.RegularExpressions.RegexMatchTimeoutException or UriFormatException or System.Text.Json.JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Jellystream podcast search unavailable ({ErrorType}); local search remains available", ex.GetType().Name);
            return [];
        }
    }

    // Every word must appear somewhere in the show: its title, its author, its description or an episode title.
    private static bool Matches(string term, PodcastFeed feed)
    {
        var words = term.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return false;
        var haystack = string.Join(" ", new string?[] { feed.Title, feed.Author, feed.Description }
            .Concat(feed.Episodes.Select(episode => episode.Title)).OfType<string>());
        foreach (var word in words)
            if (!haystack.Contains(word, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}
