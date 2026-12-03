using System.Net;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellystream;

// Path A's other half: a resolved book becomes a file in the Books library folder. The filename is
// the contract — Jellyfin's BookFileNameParser reads `Title (Year)` off it, so the server names the
// item from the name alone, and the EPUB's own metadata, cover and reading position are Jellyfin's
// to look after from there. Nothing else about a book needs writing here.
public static class BookPaths
{
    // The Internet Archive's readable formats mapped to an extension BookResolver recognises.
    // Anything outside this table would be written as a file no Books library can resolve.
    private static readonly IReadOnlyDictionary<string, string> Extensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["EPUB"] = ".epub",
        ["PDF"] = ".pdf",
        ["Text PDF"] = ".pdf",
    };

    public static string? Extension(EbookFile file) => Extensions.TryGetValue(file.Format, out var extension) ? extension : null;

    // Catalog text becoming one path segment on the operator's disk, by the music channel's rule.
    public static string Part(string text) => MusicPaths.Part(text);

    // `Title (Year).ext` — BookFileNameParser's fourth pattern, which yields name and year. Without
    // a year the last-resort pattern still takes the whole string as the name, so a book with no
    // year is named correctly too, it simply carries none.
    public static string Name(EbookRecord book, string extension)
    {
        var title = Part(string.IsNullOrWhiteSpace(book.Title) ? book.Id : book.Title);
        return book.Year is { } year ? $"{title} ({year}){extension}" : title + extension;
    }

    // Where the book is written, or null when the folder is unset or not absolute, or the format is
    // one no Books library would resolve. The catalog chose this name, so it has to be proven to
    // stay inside the folder — the rule the music save folder follows too.
    public static string? File(string? folder, EbookRecord book, EbookFile file)
    {
        if (LocalFolderCatalog.Root(folder) is not { } root || Extension(file) is not { } extension) return null;
        var path = Path.GetFullPath(Path.Combine(root, Name(book, extension)));
        return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : null;
    }
}

// The download half of Path A: an Archive book lands in the Books library folder whole or not at
// all, so Jellyfin never scans half a file, and a book already there is left exactly as it is.
public sealed class BookSaver(SafeHttp http, ILogger<BookSaver> logger)
{
    // The catalog already refuses anything past this when it lists files; it is checked again here
    // because the bound is the difference between a book and a scan of a shelf.
    public const long MaxBookBytes = 500L * 1024 * 1024;

    public static string? Folder => LocalFolderCatalog.Root(Plugin.Instance?.Configuration.BookFolder);

    // The address comes from a catalog response and this writes a file the operator's library will
    // then trust, so only the Archive's own hosts are fetched — never whatever a response names.
    public static bool ArchiveHost(Uri uri) => uri.Scheme == Uri.UriSchemeHttps
        && (uri.IdnHost == "archive.org" || uri.IdnHost.EndsWith(".archive.org", StringComparison.OrdinalIgnoreCase));

    public async Task<string> SaveAsync(EbookRecord book, EbookFile file, string folder, CancellationToken ct) =>
        await WriteAsync(book, file, folder, ArchiveHost, ct);

    // A direct file link from a catalog the operator configured themselves. The configured address
    // is what makes a host trustworthy — a feed may name any URL it likes, including one inside the
    // network — so the link is only followed while it stays on that address's own host, and that is
    // re-checked against the address it lands on after a redirect. Everything past the host check is
    // the Archive path, because the size bound, the magic-byte check and the name are all about the
    // bytes, which have no idea where they came from.
    public async Task<string> SaveUrlAsync(EbookRecord book, EbookFile file, string folder, string origin, CancellationToken ct)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var feed))
            throw new ProviderException("That book does not say which catalog it came from.");
        if (!SafeHttp.Trusted(file.Url, feed))
            throw new ProviderException("That file is not on the catalog's own address.");
        return await WriteAsync(book, file, folder, uri => SafeHttp.Trusted(uri, feed), ct);
    }

    private async Task<string> WriteAsync(EbookRecord book, EbookFile file, string folder, Func<Uri, bool> trusted, CancellationToken ct)
    {
        if (BookPaths.File(folder, book, file) is not { } target)
            throw new ProviderException("That book is in a format or folder no Books library would read.");
        // Checked before anything else, including the "already saved" shortcut: returning a path for
        // an address we would never have fetched hides the refusal behind a plausible answer.
        if (!trusted(file.Url)) throw new ProviderException("That book is not offered by the Archive.");
        if (file.Size is > MaxBookBytes) throw new ProviderException("That book is too large to save.");
        // Already there: whoever put it there owns it, and the library already has the item.
        if (File.Exists(target)) return target;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var part = target + ".part";
        try
        {
            await FetchAsync(file.Url, part, BookPaths.Extension(file)!, trusted, ct);
            // Never replace a file that is already there, whoever put it there.
            if (!File.Exists(target)) File.Move(part, target, overwrite: false);
            logger.LogInformation("Jellystream saved {Book} to the books folder", Path.GetFileName(target));
            return target;
        }
        finally
        {
            try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // Moved into place only when it is the file it claims to be, so an error page never becomes a
    // book the library offers to read.
    private async Task FetchAsync(Uri url, string part, string extension, Func<Uri, bool> trusted, CancellationToken ct)
    {
        using var response = await http.OpenAsync(url, false, ct, open: true);
        // A redirect may leave the address that named the file, and the final address is the one
        // being read from — so it is the final address that has to still be a host we trust.
        var final = response.RequestMessage?.RequestUri ?? url;
        if (!trusted(final)) throw new ProviderException("That book is not offered by the Archive.");
        if (response.StatusCode != HttpStatusCode.OK)
            throw new ProviderException("The Archive answered " + (int)response.StatusCode + " for that book.");
        if (response.Content.Headers.ContentLength is > MaxBookBytes) throw new ProviderException("That book is too large to save.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            var buffer = new byte[1 << 16];
            for (var written = 0L; ; )
            {
                var read = await input.ReadAsync(buffer, ct);
                if (read == 0) break;
                if ((written += read) > MaxBookBytes) throw new ProviderException("That book is too large to save.");
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        if (!await MatchesAsync(part, extension, ct)) throw new ProviderException("That book did not arrive as a readable file.");
    }

    // A zip header for an EPUB, a PDF header for a PDF: the bytes that say the download is the
    // document it claims to be rather than a login page or a rate-limit notice.
    private static async Task<bool> MatchesAsync(string part, string extension, CancellationToken ct)
    {
        byte[] magic = extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "%PDF"u8.ToArray() : [0x50, 0x4B];
        var head = new byte[magic.Length];
        await using var check = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await check.ReadAsync(head, ct) == magic.Length && head.AsSpan().SequenceEqual(magic);
    }
}

public sealed record EbookSaveResponse(string File, string Format, long Bytes, int Available);

// What a Read produced: the file as it always reported, plus the library item it became. The item
// is the point — a download alone leaves the reader with a filename it cannot open, and an item id
// is the only thing the web client can navigate to. Both item fields are nullable because the scan
// runs on Jellyfin's own schedule: a file that has not been picked up yet is a real outcome, not a
// failure, and the caller is told so rather than handed an id that does not exist.
public sealed record EbookReadResponse(string? ItemId, string? ItemTitle, string File, string Format, long Bytes, int Available);

// Saving a book by its Archive identifier. The catalog supplies the title and year, so the name on
// disk never comes from whoever asked for it, and a scan is queued so the Books library picks it up.
[ApiController]
// Signed in, not necessarily elevated: which of these routes may stay open to every account is
// decided one at a time below, because a non-admin who can see a book stub has to be able to ask
// for its bytes (#43). What must not open is anything where the caller supplies the address the
// bytes come from — those keep the administrator policy explicitly.
[Authorize]
[Route("StreamFin/Ebooks")]
public sealed class EbooksController(BookSaver saver, BookCatalog catalog, InternetArchiveCatalog archive, ILibraryManager library, ILogger<EbooksController> logger) : ControllerBase
{
    // Search the configured book sources in order, so the settings' source list decides which
    // catalogues are asked and in what order. A source that fails is left out rather than failing
    // the search — the rule the podcast shelf follows, because one broken API must not empty it.
    // Every row keeps its own Source, so a result from Open Library and one from the Archive are
    // told apart without a second round trip.
    //
    // The interleave rule itself lives in BookCatalog: the global search provider and the Books
    // channel need exactly this answer and neither can call a controller, and three copies of the
    // rule would be three chances for them to disagree about what "every configured catalogue"
    // means. This action is the settings page's view of it, and nothing else.
    //
    // Administrator only: it is the settings page's view, and the library's own search provider
    // already calls the catalogues directly precisely because this route was never meant to be the
    // non-admin path (EbookSearch says so in as many words).
    [Authorize(Policy = Policies.RequiresElevation)]
    [HttpGet("Search")]
    public async Task<ActionResult<IReadOnlyList<EbookRecord>>> Search([FromQuery] string q, CancellationToken ct, [FromQuery] int limit = 24)
    {
        if (string.IsNullOrWhiteSpace(q)) return BadRequest("A search term is required.");
        return Ok(await catalog.SearchAsync(q, limit, ct));
    }

    // What a save produced, kept apart from what the settings page has always been shown: the
    // response travels unchanged, while the full path stays here because it is the only thing a
    // library lookup can be made with — a filename is not enough to ask Jellyfin where the item
    // became.
    private sealed record SavedBook(EbookSaveResponse Response, string FullPath);

    // The Archive route, behind one name so Save and Read cannot drift apart. The catalog decides
    // the title and year, so neither ever comes from whoever asked, and a scan is queued the moment
    // the bytes land.
    private async Task<(string? Error, SavedBook? Saved)> SaveArchiveAsync(string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id)) return ("An Archive identifier is required.", null);
        if (BookSaver.Folder is not { } folder) return ("No ebook folder is set.", null);
        try
        {
            var (book, files) = await archive.BookAsync(id.Trim(), ct);
            if (book is null) return ("The Archive has no readable copy of that item.", null);
            if (files.Count == 0) return ("That item has no file a Books library could read.", null);
            var path = await saver.SaveAsync(book, files[0], folder, ct);
            if (!library.IsScanRunning) library.QueueLibraryScan();
            return (null, new SavedBook(
                new EbookSaveResponse(Path.GetFileName(path), files[0].Format, new FileInfo(path).Length, files.Count),
                path));
        }
        catch (ProviderException ex) { return (ex.Message, null); }
    }

    // Saving a book whose bytes sit on the catalog's own address instead of the Archive. The origin
    // travels with the request because it is what makes a host trustworthy: it is the address the
    // operator wrote into the settings, and the file is only followed while it stays on that
    // address's own host — a feed cannot name somewhere else and have us fetch it. The name comes
    // from the title the catalog reported, run through the same path rule as every other book.
    private async Task<(string? Error, SavedBook? Saved)> SaveOriginAsync(string url, string origin, string title, int? year, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(origin))
            return ("A file address and the catalog it came from are required.", null);
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var target)) return ("That is not a file address.", null);
        if (!Uri.TryCreate(origin, UriKind.Absolute, out _)) return ("That catalog address is not a URL.", null);
        var format = Path.GetExtension(target.AbsolutePath).ToLowerInvariant() switch
        {
            ".epub" => "EPUB",
            ".pdf" => "PDF",
            _ => null,
        };
        if (format is null) return ("That link is not a book file a Books library could read.", null);
        if (BookSaver.Folder is not { } folder) return ("No ebook folder is set.", null);

        // The record exists only to name the file. The bytes come from the address, never the
        // caller, and the caller cannot choose where they land.
        var book = new EbookRecord(Id: target.ToString(), Source: OpdsCatalog.SourceId,
            Title: string.IsNullOrWhiteSpace(title) ? "Book" : title, Authors: [], Image: null,
            Description: null, Year: year, ArchiveIds: [], Files: [], Origin: origin);
        try
        {
            var path = await saver.SaveUrlAsync(book, new EbookFile(format, target, null), folder, origin, ct);
            if (!library.IsScanRunning) library.QueueLibraryScan();
            return (null, new SavedBook(new EbookSaveResponse(Path.GetFileName(path), format, new FileInfo(path).Length, 1), path));
        }
        catch (ProviderException ex) { return (ex.Message, null); }
    }

    // Open to any signed-in account: the identifier is resolved against the Archive by this
    // server, so the caller picks a catalogue entry and never an address, a path or a file. That
    // is the whole of the narrower policy #43 asks for, and it is why this one carries no
    // administrator attribute while SaveUrl still does. Rate-limited because it writes bytes and
    // queues a scan on the caller's behalf.
    [HttpPost("Save")]
    public async Task<ActionResult<EbookSaveResponse>> Save([FromQuery] string id, CancellationToken ct)
    {
        if (!TryEnter(out var wait)) return TooManyRequests(wait);
        var (error, saved) = await SaveArchiveAsync(id, ct);
        if (error is not null) return BadRequest(error);
        return Ok(saved!.Response);
    }

    // The origin-carrying route, kept for the settings page and for anything that already posts
    // query parameters; Read is the one that takes a whole row.
    //
    // Administrator only: here the caller supplies the address, and that is exactly the shape the
    // narrower policy must not open up (#43). The host rule inside SaveOriginAsync still applies
    // on top of this for administrators.
    [Authorize(Policy = Policies.RequiresElevation)]
    [HttpPost("SaveUrl")]
    public async Task<ActionResult<EbookSaveResponse>> SaveUrl([FromQuery] string url, [FromQuery] string origin, [FromQuery] string title, [FromQuery] int? year, CancellationToken ct)
    {
        var (error, saved) = await SaveOriginAsync(url, origin, title, year, ct);
        if (error is not null) return BadRequest(error);
        return Ok(saved!.Response);
    }

    // Reading a book rather than merely saving it: the download, then the item the scan turns it
    // into. A reader needs a book in the library, and a file on disk is not that until Jellyfin has
    // seen it, so returning the filename alone — which is all Save has ever done — leaves the caller
    // holding something it cannot open.
    //
    // The record arrives whole and the server picks the route. That is the point: the settings page
    // used to choose between Save and SaveUrl, and every client that copied it would have to learn
    // the same rule. A row with an Archive identifier has its bytes on the Archive and is fetched
    // from there; a row with a file and the catalog it came from is fetched from that catalog's own
    // address under the host rule SaveUrl has always applied. Neither route trusts a name from the
    // caller — both re-derive it, so a crafted row cannot choose where the bytes land.
    [HttpPost("Read")]
    public async Task<ActionResult<EbookReadResponse>> Read([FromBody] EbookRecord? book, CancellationToken ct)
    {
        if (book is null) return BadRequest("A book record is required.");

        // An Archive row is a catalogue entry this server resolves itself, so any signed-in
        // account may ask for it. A row whose bytes sit on a catalog's own address is the SaveUrl
        // shape — the caller chose the address — and stays administrator-only. That distinction is
        // the whole of the narrower policy in #43, stated where the two routes meet.
        if (RouteFor(book) == ReadRoute.Origin && !IsAdmin) return Forbid();

        if (!TryEnter(out var wait)) return TooManyRequests(wait);

        (string? Error, SavedBook? Saved) outcome;
        switch (RouteFor(book))
        {
            case ReadRoute.Archive:
                outcome = await SaveArchiveAsync(book.ArchiveIds[0], ct);
                break;
            case ReadRoute.Origin:
                outcome = await SaveOriginAsync(book.Files[0].Url.ToString(), book.Origin!, book.Title, book.Year, ct);
                break;
            default:
                outcome = ("That row carries no copy this server can download.", null);
                break;
        }

        if (outcome.Error is not null || outcome.Saved is null) return BadRequest(outcome.Error);

        var (itemId, itemTitle) = await WaitForItemAsync(outcome.Saved.FullPath, ct);
        var response = outcome.Saved.Response;
        return Ok(new EbookReadResponse(itemId, itemTitle, response.File, response.Format, response.Bytes, response.Available));
    }

    // #43's other half: an item id rather than a row, so the caller supplies nothing the server
    // has to trust. The item must be one of ours — our tag, our external id — and the record is
    // rebuilt from that identifier against the Archive, so a crafted request cannot name a path,
    // an address or a file. This is the route an in-library "Download to library" action calls,
    // and it is open to any signed-in account for the same reason Save is.
    [HttpPost("ReadItem/{itemId:guid}")]
    public async Task<ActionResult<EbookReadResponse>> ReadItem([FromRoute] Guid itemId, CancellationToken ct)
    {
        var item = library.GetItemById(itemId);
        if (item is null || item.Tags is not { } tags || !tags.Contains("Jellystream"))
            return NotFound("That is not a book this plugin put in the library.");

        // Already on disk: nothing to fetch, and the identifier a reader needs is the item's own.
        if (!string.IsNullOrEmpty(item.Path))
        {
            var bytes = System.IO.File.Exists(item.Path) ? new FileInfo(item.Path).Length : 0;
            var format = Path.GetExtension(item.Path).TrimStart('.').ToUpperInvariant();
            return Ok(new EbookReadResponse(item.Id.ToString(), item.Name, Path.GetFileName(item.Path), format, bytes, 1));
        }

        if (string.IsNullOrWhiteSpace(item.ExternalId))
            return BadRequest("That row carries no copy this server can download.");

        if (!TryEnter(out var wait)) return TooManyRequests(wait);

        var (error, saved) = await SaveArchiveAsync(item.ExternalId, ct);
        if (error is not null || saved is null) return BadRequest(error);

        var (foundId, title) = await WaitForItemAsync(saved.FullPath, ct);
        var response = saved.Response;
        return Ok(new EbookReadResponse(foundId, title, response.File, response.Format, response.Bytes, response.Available));
    }

    // #43's distinction, stated once: a signed-in account may ask this server to fetch a catalogue
    // entry it resolves itself; only an administrator may ask it to fetch an address the caller
    // chose. "Administrator" is the role Jellyfin's RequiresElevation policy checks, named here
    // because this decision is made per request rather than per route.
    private bool IsAdmin => HttpContext?.User?.IsInRole("Administrator") == true;

    // Rate limit for the routes that write bytes. The shelves refresh on a timer and search runs
    // per keystroke, so without a gap a client could queue downloads faster than the Archive
    // answers. No HTTP context means a unit test, and a unit test has no session to limit — the
    // limit belongs to real requests.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> LastTrigger = new();

    private static readonly TimeSpan TriggerGap = TimeSpan.FromSeconds(5);

    private bool TryEnter(out TimeSpan wait)
    {
        wait = TimeSpan.Zero;
        if (HttpContext is null) return true;
        var who = HttpContext.User?.Identity?.Name ?? string.Empty;
        var now = DateTimeOffset.UtcNow;
        var taken = LastTrigger.AddOrUpdate(who, now, (_, previous) =>
            previous != DateTimeOffset.MinValue && now - previous < TriggerGap ? previous : now);
        if (taken == now) return true;
        wait = TriggerGap - (now - taken);
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        return false;
    }

    private ActionResult TooManyRequests(TimeSpan wait) =>
        StatusCode(429, $"That account just asked for a book; wait {Math.Ceiling(wait.TotalSeconds)} seconds and try again.");

    // Which download route a row takes. The server picks it and the caller never does, so the rule
    // lives in one place that can be stated and pinned down instead of being implied twice in a
    // chain of conditions: an Archive identifier always wins, because those bytes are on the Archive
    // regardless of what else the row carries; a file only counts when the catalog it came from
    // travels with it, since the origin is what makes the host trustworthy. A row with neither has
    // no copy with bytes, and says so rather than downloading something it cannot vouch for.
    public enum ReadRoute { Archive, Origin, None }

    public static ReadRoute RouteFor(EbookRecord book)
    {
        if (book.ArchiveIds.Count > 0) return ReadRoute.Archive;
        if (book.Files.Count > 0 && !string.IsNullOrWhiteSpace(book.Origin)) return ReadRoute.Origin;
        return ReadRoute.None;
    }

    // A file on disk is not an item until Jellyfin has looked at the folder it landed in, and
    // writing it does not queue that look. The scan runs on Jellyfin's own schedule — minutes or
    // hours away for a library — while this request waits thirty seconds, so polling FindByPath
    // alone was asking a database that had no reason to change, and the caller got back a null id
    // and a reader that could not open. Asking the containing folder to validate itself does the
    // same work the scheduled scan would, scoped to one directory instead of the whole library,
    // and only then does the poll below have something to find.
    //
    // The folder lookup is part of the answer rather than a precondition: an ebook folder that is
    // not in any library has nothing to validate and never will, so the poll is still allowed to
    // run and fail — that is what the caller's "not indexed yet" message is for — instead of this
    // turning a book that was saved correctly into an error.
    private async Task<(string? Id, string? Title)> WaitForItemAsync(string path, CancellationToken ct)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory &&
            library.FindByPath(directory, isFolder: true) is MediaBrowser.Controller.Entities.Folder folder)
        {
            try
            {
                await folder.ValidateChildren(new Progress<double>(), ct);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Jellystream could not refresh {Folder} after saving a book", directory);
            }
        }

        return await WaitForItemAsync(path, p => library.FindByPath(p, isFolder: false), ct);
    }

    // The bytes are on disk the moment Save returns, but the item is not — a reader needs an item
    // id, not a path, and Jellyfin only has the id after it has looked at the folder. Polling
    // FindByPath is the only thing that answers "has Jellyfin seen this file": a fixed sleep would
    // burn the same seconds even when the library monitor had the file at once, and a short one
    // would give up before a busy library got round to it. Half a minute is generous for one file
    // and still short enough that a library which will never index it fails the request instead of
    // leaving a reader waiting on an id that is not coming.
    // The loop itself is public and takes the lookup as an argument so it can be exercised without a
    // library behind it: what needs proving is that it stops — a book Jellyfin will never index must
    // not leave a reader waiting on an id that is not coming — and that it returns the moment the
    // item does exist, rather than always spending the full wait.
    public static async Task<(string? Id, string? Title)> WaitForItemAsync(
        string path, Func<string, MediaBrowser.Controller.Entities.BaseItem?> lookup, CancellationToken ct,
        int attempts = 60, int delayMs = 500)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (ct.IsCancellationRequested) break;
            if (lookup(path) is { } item && item.Id != Guid.Empty)
                return (item.Id.ToString(), item.Name);
            if (attempt == attempts - 1) break;
            try { await Task.Delay(delayMs, ct); }
            catch (OperationCanceledException) { break; }
        }
        return (null, null);
    }
}
