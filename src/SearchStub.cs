using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellystream;

// The library stub behind a search hit. Jellyfin ships no podcast kind and no audiobook kind, so a
// hit from either provider is stored as a MusicAlbum - which is also exactly why they were turning
// up in music searches. Both providers used to write this annotation out separately, so fixing one
// would have left the other still presenting its results as albums by an artist. One builder is
// what stops that drifting.
internal static class SearchStub
{
    public static async Task<Guid> CreateAsync(ILibraryManager library, Folder parent,
        ChannelItemInfo info, string channelName, IReadOnlyList<string> extraTags, CancellationToken ct)
    {
        var key = info.Id + channelName + "16";
        var id = library.GetNewItemId(key, typeof(MusicAlbum));
        var existing = library.GetItemById(id) as MusicAlbum;
        var item = existing ?? new MusicAlbum { Id = id, DateCreated = DateTime.UtcNow };
        item.ExternalId = info.Id;
        item.ChannelId = parent.ChannelId;
        item.ParentId = parent.Id;
        item.Name = info.Name;
        item.Overview = info.Overview;
        item.ProductionYear = info.ProductionYear;
        // No Artists, no AlbumArtists, on purpose. These are not albums by an artist, and filling
        // them in was what scored podcast and audiobook hits against artist queries and dropped
        // them into an artist's result group. The MusicAlbum type stays because it is the only one
        // Jellyfin will accept for a channel stub; the annotation is what made it read as music.
        item.Tags = item.Tags.Where(tag => tag != SearchHistory.HiddenTag)
            .Append("Jellystream").Concat(extraTags).Distinct().ToArray();
        item.ProviderIds = info.ProviderIds;
        // Generic search groups by this key; a shared NULL would collapse unrelated results.
        item.PresentationUniqueKey = "jellystream-search-" + info.Id;
        if (info.ImageUrl is not null && !item.HasImage(ImageType.Primary)) item.SetImagePath(ImageType.Primary, info.ImageUrl);
        item.OnMetadataChanged();
        if (existing is null) library.CreateItem(item, parent);
        else await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct);
        return id;
    }
}
