using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Jellystream;

// Discovery past the shelf. The podcast search walked only the feeds this server follows, so with
// the shipped defaults a fresh server answered for five shows and nothing else, while every other
// provider in this plugin can return something the server has never seen. Podcasts were the one
// search with no reach beyond local configuration.
//
// An index is queried rather than RSS: fetching a feed per result would blow the rate window, which
// is the whole reason search returns stubs. So a hit carries a title, a description and artwork only
// - one fetch away behind the stub, exactly as the existing design intends.
public sealed class PodcastDiscovery(SafeHttp http) : IDisposable
{
    public static readonly Uri SearchEndpoint = new("https://itunes.apple.com/search");
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(12);
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 500 });

    public async Task<IReadOnlyList<PodcastFeed>> SearchAsync(string term, int limit, CancellationToken ct)
    {
        term = term.Trim();
        if (term.Length == 0) return [];
        limit = Math.Clamp(limit, 1, 25);
        var key = "discovery/" + term.ToLowerInvariant() + "/" + limit;
        if (cache.TryGetValue(key, out IReadOnlyList<PodcastFeed>? cached) && cached is not null) return cached;
        var uri = new Uri(SearchEndpoint, "?term=" + Uri.EscapeDataString(term) + "&media=podcast&limit=" + limit);
        using var document = JsonDocument.Parse(await http.TextAsync(uri, ct, open: true));
        var found = new List<PodcastFeed>();
        var root = document.RootElement;
        if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            foreach (var entry in results.EnumerateArray())
                if (Feed(entry) is { } feed) found.Add(feed);
        var answer = found.ToArray();
        cache.Set(key, answer, new MemoryCacheEntryOptions { Size = answer.Length, AbsoluteExpirationRelativeToNow = Fresh });
        return answer;
    }

    // The index hands back the feed address directly, which is the one thing a show-id lookup could
    // not do for a show that was never configured. The address is kept verbatim: the id is a hash of
    // it, so any rewriting here would make the stub's id and the shelf's id disagree.
    // Public so the record shape can be checked without a network call: this is the one thing the
    // integration depends on and the only part of it that a unit test can reach.
    public static PodcastFeed? Feed(JsonElement entry)
    {
        if (!entry.TryGetProperty("feedUrl", out var address) || address.GetString() is not { Length: > 0 } url
            || !Uri.TryCreate(url, UriKind.Absolute, out _)) return null;
        var title = entry.TryGetProperty("trackName", out var name) ? name.GetString() ?? "" : "";
        if (title.Length == 0) return null;
        return new PodcastFeed(PodcastCatalog.ShowId(url), url, title, Description(entry),
            entry.TryGetProperty("artworkUrl600", out var art) ? art.GetString() : null,
            entry.TryGetProperty("artistName", out var author) ? author.GetString() : null, []);
    }

    // The index puts a summary in `description` on some records and `shortDescription` on others and
    // guarantees neither - a live check found both absent - so neither is required for a stub.
    private static string? Description(JsonElement entry)
        => entry.TryGetProperty("description", out var about) && about.GetString() is { Length: > 0 } text ? text
            : entry.TryGetProperty("shortDescription", out var brief) ? brief.GetString() : null;

    public void Dispose() => cache.Dispose();
}
