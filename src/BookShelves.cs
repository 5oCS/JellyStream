using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellystream;

// The three shelf pages of the books library — trending this week, popular and recently added.
// They used to live only in the Books channel (removed in #42 as redundant: the library shows
// every book actually downloaded to the server, which is the section a user actually opens) and
// were mirrored here so Read's output would be findable. The mirror is now the only home.
//
// Jellyfin does not let a plugin add a page to a library directly. CollectionFolder derives its
// children from GetPhysicalFolders — a library has no children of its own — and a folder rebuilds
// its list from the filesystem on every scan. So the shelves are children of the configured book
// folder (the physical root the library was pointed at) rather than of the library itself, and they
// carry no path. That last part is what keeps them: only items whose PathProtocol is File are
// deleted when a scan finds nothing on disk, and an item with no path has no protocol, so a
// scheduled scan leaves these standing instead of pruning them as stray files.
internal sealed class BookShelves(
    ILibraryManager library,
    BookCatalog catalog,
    ILogger<BookShelves> logger) : IHostedService
{
    // The Archive is the only catalogue that ranks, so all three shelves are its sorts, under the
    // names BookCatalog defines — one list shared with the search provider rather than a second one
    // that could drift away from the pages it is meant to mirror.
    private const int ShelfSize = 24;

    private readonly SemaphoreSlim gate = new(1, 1);
    private Timer? timer;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Jellyfin awaits StartAsync while it is still booting, and this reaches the Archive over
        // the network: the work is started rather than joined so the server does not wait on a shelf.
        _ = RefreshAsync(CancellationToken.None);

        var minutes = Math.Clamp(Plugin.Instance?.Configuration.MetadataCacheMinutes ?? 60, 1, 1440);
        timer = new Timer(
            _ => _ = RefreshAsync(CancellationToken.None),
            null,
            TimeSpan.FromMinutes(minutes),
            TimeSpan.FromMinutes(minutes));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        timer?.Dispose();
        timer = null;
        return Task.CompletedTask;
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            var folder = Plugin.Instance?.Configuration.BookFolder;

            // Not configured, or configured but not in a library yet — both are settings the user
            // still has to make rather than faults, so both are logged quietly and left for the
            // next tick instead of being retried inside this request.
            if (string.IsNullOrWhiteSpace(folder)) return;
            if (library.FindByPath(folder, isFolder: true) is not Folder root)
            {
                logger.LogDebug("Jellystream shelves skipped: {Folder} is not part of a library yet", folder);
                return;
            }

            await gate.WaitAsync(ct);
            try
            {
                foreach (var (id, title, sort) in BookCatalog.Shelves)
                {
                    var shelf = EnsureFolder(root, id, title);
                    foreach (var row in await catalog.ShelfAsync(sort, ShelfSize, ct))
                    {
                        await AddAsync(shelf, row, ct);
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // A stop or a disposed timer, which is the only cancellation this sees.
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Jellystream could not refresh the books library shelves");
        }
    }

    // Ids come from the shelf's own id, so a refresh finds the folder it made last time instead of
    // adding a second copy of Trending this week on every run.
    private Folder EnsureFolder(Folder root, string id, string title)
    {
        var itemId = library.GetNewItemId(id + BookCatalog.ChannelName + "libraryshelf", typeof(Folder));
        if (library.GetItemById(itemId) is Folder existing) return existing;

        var shelf = new Folder
        {
            Id = itemId,
            Name = title,
            ExternalId = "jellystream-shelf-" + id,
            Tags = ["Jellystream"]
        };
        shelf.OnMetadataChanged();
        library.CreateItem(shelf, root);
        logger.LogInformation("Jellystream added the {Title} shelf to the books library", title);
        return shelf;
    }

    // A row becomes a Book stub the same way a search hit does: enough metadata to browse and to
    // open, and no bytes — a shelf lists what could be read, and Read is what downloads it. The
    // item carries no path for the same reason its folder does, so a scan leaves it alone.
    private async Task AddAsync(Folder shelf, EbookRecord row, CancellationToken ct)
    {
        var itemId = library.GetNewItemId(row.Id + shelf.Id + "jellystreamshelf", typeof(Book));
        var existing = library.GetItemById(itemId) as Book;
        var item = existing ?? new Book { Id = itemId, DateCreated = DateTime.UtcNow };

        item.ExternalId = row.Id;
        item.ParentId = shelf.Id;
        item.Name = row.Title;
        item.Overview = row.Description;
        item.ProductionYear = row.Year;
        item.Tags = ["Jellystream"];
        item.PresentationUniqueKey = "jellystream-shelf-" + shelf.Id + "-" + row.Id;
        if (row.Image is not null && !item.HasImage(ImageType.Primary))
        {
            item.SetImagePath(ImageType.Primary, row.Image);
        }

        item.OnMetadataChanged();
        if (existing is null) library.CreateItem(item, shelf);
        else await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct);
    }
}
