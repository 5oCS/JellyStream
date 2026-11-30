using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellystream;

// The Books channel, which browses and does not fetch.
//
// Every folder below is a list of records, and a book acquires bytes only when someone decides to
// read it — never because a shelf was opened. The Archive is the only catalogue here that orders
// by popularity, so all three shelves come from it; Open Library has no such endpoint, which is
// why trending and popular are Archive-shaped rather than source-agnostic.
public sealed class BookChannel(BookCatalog catalog) : IChannel, IHasCacheKey
{
    public const string ChannelName = "Books";

    public static bool IsAvailable => Plugin.Instance?.Configuration is { Enabled: true };

    public string Name => ChannelName;
    public string Description => "Jellystream · Browse books and read them online.";
    public string DataVersion => "jellystream-book-1-" + IsAvailable + "-" + (Plugin.Instance?.Configuration.CacheRevision ?? 0);
    public string HomePageUrl => "https://github.com/5oCS/JellyStream";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    // The search landing shares its key with the global search provider, so the folder the search
    // box files its books under and the folder this channel shows first are the same folder. Both
    // derive it from names rather than storing one, so a restart cannot leave results pointing at a
    // folder nobody created.
    public const string SearchShelf = "search" + ChannelName + "16";
    public const string TrendingShelf = "trending";
    public const string PopularShelf = "popular";
    public const string RecentShelf = "recent";

    // The three Archive sorts, named so a shelf asks for a shelf rather than for an arbitrary field
    // on a catalogue that would happily return one. An unknown sort falls back to trending inside
    // the Archive rather than failing the channel. Public because the names and their order are
    // the channel's contract with its readers and are worth pinning down in a test.
    public static readonly (string Id, string Title, string Sort)[] Shelves =
    [
        (TrendingShelf, "Trending this week", InternetArchiveCatalog.ShelfSorts[0]),
        (PopularShelf, "Popular", InternetArchiveCatalog.ShelfSorts[1]),
        (RecentShelf, "Recently added", InternetArchiveCatalog.ShelfSorts[2]),
    ];

    public bool IsEnabledFor(string userId) => IsAvailable && Guid.TryParse(userId, out var id) && Plugin.Allows(id);

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        // Jellyfin's channel model has no book content type: ChannelMediaType is Audio, Video and
        // Photo, and ChannelMediaContentType stops at Song, MovieExtra and TvExtra. This channel
        // serves lists of records rather than anything playable, so it declares nothing to play —
        // and SupportsContentDownloading is false on purpose, because "opening a shelf fetches
        // nothing" is the entire point of the channel.
        MediaTypes = [],
        ContentTypes = [],
        AutoRefreshLevels = 0,
        SupportsContentDownloading = false,
    };

    // The audiobook artwork stands in for the channel: a book icon would mean shipping a binary
    // asset, and the audiobook tile already reads as reading rather than as film or music.
    public IEnumerable<ImageType> GetSupportedChannelImages() => [ImageType.Primary];
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken ct) => Task.FromResult(new DynamicImageResponse
    {
        HasImage = type == ImageType.Primary, Format = ImageFormat.Png,
        Stream = typeof(BookChannel).Assembly.GetManifestResourceStream("Jellystream.Assets.audiobook.png")
    });

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken ct)
    {
        // Access is decided here rather than left to the folders: a channel that answers an
        // unauthorised caller with an empty shelf looks broken, and one that answers with content
        // is worse.
        if (!IsAvailable) throw new UnauthorizedAccessException("Jellystream is not enabled for this account.");
        if (query.UserId != Guid.Empty && !Plugin.Allows(query.UserId))
            throw new UnauthorizedAccessException("Jellystream is not enabled for this account.");

        if (!string.IsNullOrEmpty(query.FolderId)) return await FolderAsync(query.FolderId, query.Limit, ct);

        var items = new List<ChannelItemInfo> { Folder(SearchShelf, "Search results") };
        items.AddRange(Shelves.Select(shelf => Folder(shelf.Id, shelf.Title)));
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    // One folder's rows. Nothing here fetches a book: a shelf asks the Archive for ranked metadata,
    // which is the only request it makes, and the search landing asks for nothing at all.
    private async Task<ChannelItemResult> FolderAsync(string folderId, int? requested, CancellationToken ct)
    {
        if (folderId == SearchShelf) return Result([]);
        var shelf = Shelves.FirstOrDefault(entry => entry.Id == folderId);
        if (shelf.Id is null) return Result([]);

        // A shelf asks for a page of metadata and no more. The limit is clamped rather than trusted:
        // a caller can ask for one row or for ten thousand, and the Archive is asked for at most
        // fifty either way.
        var limit = requested is int count ? Math.Clamp(count, 1, 50) : 24;
        var rows = await catalog.ShelfAsync(shelf.Sort, limit, ct);
        var items = new List<ChannelItemInfo>(rows.Count);
        foreach (var row in rows)
        {
            // ParseEbook sets the record's own id to the Archive identifier, so a shelf row carries
            // the one thing needed to point at it without a second round trip.
            var archiveId = row.Id;
            items.Add(new ChannelItemInfo
            {
                Id = "ia:" + archiveId,
                Name = row.Title,
                Type = ChannelItemType.Media,
                // No book content type exists in the channel model, so rows are filed as songs —
                // the same workaround AudiobookChannel documents for its chapters. They carry no
                // playable media: the channel declares SupportsContentDownloading false, so a row
                // is a listing and never a source of bytes.
                ContentType = ChannelMediaContentType.Song,
                MediaType = ChannelMediaType.Audio,
                Overview = row.Description,
                ProductionYear = row.Year,
                HomePageUrl = "https://archive.org/details/" + archiveId,
                DateCreated = DateTime.UtcNow,
                DateModified = DateTime.UtcNow,
            });
        }
        return Result(items);
    }

    private static ChannelItemInfo Folder(string id, string name) => new()
    {
        Id = id, Name = name, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container,
        Overview = "", Tags = ["Jellystream"]
    };

    private static ChannelItemResult Result(IReadOnlyList<ChannelItemInfo> items)
        => new() { Items = items, TotalRecordCount = items.Count };

    // Backing out of a shelf and into it again must not re-ask the Archive: the answer is bucketed
    // into the same window the metadata cache uses, so navigation inside it is free and the
    // revision still folds in, so a settings change invalidates it.
    public string GetCacheKey(string? userId) => $"{userId}-{DateTime.UtcNow.Ticks / TimeSpan.FromMinutes(Math.Clamp(Plugin.Instance?.Configuration.MetadataCacheMinutes ?? 60, 1, 1440)).Ticks}";
}
