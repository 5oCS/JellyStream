using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Channels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellystream;

public sealed class ServiceRegistration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<SafeHttp>();
        services.AddSingleton<AniListCatalog>();
        services.AddSingleton<TmdbCatalog>();
        services.AddSingleton<FlixSource>();
        services.AddSingleton<EmbedSources>();
        services.AddSingleton<DispatcharrSource>();
        services.AddSingleton<MusicMetadataStore>();
        services.AddSingleton(provider => new MonochromeHealth(provider.GetService<Microsoft.Extensions.Logging.ILogger<MonochromeHealth>>()));
        services.AddSingleton<VideoHealth>();
        services.AddSingleton<VideoChecks>();
        services.AddSingleton<VideoProbe>();
        services.AddHostedService(provider => provider.GetRequiredService<VideoProbe>());
        services.AddSingleton<MonochromeProbe>();
        services.AddHostedService(provider => provider.GetRequiredService<MonochromeProbe>());
        services.AddSingleton<MusicCatalog>();
        services.AddSingleton<MusicLyrics>();
        services.AddSingleton<MusicRadio>();
        services.AddSingleton<MusicMix>();
        services.AddSingleton<MusicCache>();
        services.AddSingleton<YtDlp>();
        services.AddSingleton<MusicAudio>();
        services.AddSingleton<LibriVoxCatalog>();
        services.AddSingleton<InternetArchiveCatalog>();
        // The registry decides which catalog an id belongs to; both sources answer it, and a third
        // is one more line here rather than four more ternaries in AudiobookChannel.
        services.AddSingleton<IAudioBookCatalog>(provider => provider.GetRequiredService<LibriVoxCatalog>());
        services.AddSingleton<IAudioBookCatalog>(provider => provider.GetRequiredService<InternetArchiveCatalog>());
        services.AddSingleton<AudioBookRegistry>();
        services.AddSingleton<OpenLibraryCatalog>();
        services.AddSingleton<PodcastCatalog>();
        services.AddSingleton<PodcastDiscovery>();
        services.AddSingleton<MusicPrefetch>();
        services.AddSingleton<MusicArtCache>();
        services.AddSingleton<SubsonicAuth>();
        services.AddSingleton(_ => new MusicLibraryStore());
        services.AddSingleton<MusicSaver>();
        services.AddSingleton<BookSaver>();
        services.AddSingleton<OpdsCatalog>();
        // BookCatalog holds the search and shelf rules rather than the controller: the global
        // search provider and the Books channel both need them and neither can call a controller.
        services.AddSingleton<BookCatalog>();
        services.AddHostedService(provider => provider.GetRequiredService<MusicSaver>());
        services.AddSingleton<IAnimeSource, HiAnimeSource>();
        services.AddSingleton<IAnimeSource, AnimeGgSource>();
        services.AddSingleton<IAnimeSource, AnimeHeavenSource>();
        services.AddSingleton<SourceRegistry>();
        services.AddSingleton<StreamRelay>();
        services.AddSingleton<IChannel, AnimeChannel>();
        services.AddSingleton<IChannel, FilmChannel>();
        services.AddSingleton<IChannel, MusicChannel>();
        services.AddSingleton<IChannel, AudiobookChannel>();
        services.AddSingleton<IChannel, PodcastChannel>();
        services.AddSingleton<IChannel, BookChannel>();
        services.AddSingleton<SearchHistory>();
        services.AddSingleton<MediaBrowser.Controller.Library.ISearchProvider, OnlineSearch>();
        services.AddSingleton<MediaBrowser.Controller.Library.ISearchProvider, FilmSearch>();
        services.AddSingleton<MediaBrowser.Controller.Library.ISearchProvider, MusicSearch>();
        services.AddSingleton<MediaBrowser.Controller.Library.ISearchProvider, BookSearch>();
        services.AddSingleton<MediaBrowser.Controller.Library.ISearchProvider, PodcastSearch>();
        // The first provider that answers for BaseItemKind.Book — this is what puts books in
        // Jellyfin's own search box instead of only behind the settings page.
        services.AddSingleton<MediaBrowser.Controller.Library.ISearchProvider, EbookSearch>();

        // The shelves the channel browses also live in the books library, refreshed at start and
        // then on the metadata-cache clock rather than only when somebody opens the channel.
        services.AddSingleton<BookShelves>();
        services.AddHostedService(provider => provider.GetRequiredService<BookShelves>());
        services.AddScoped<ContentAccess>();
        services.AddScoped<ChannelAccessFilter>();
        services.AddScoped<ArtworkAccess>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<ChannelAccessFilter>());
    }
}
