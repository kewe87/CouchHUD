using System.Text.Json;
using CouchHud.Core.Localization;
using CouchHud.Core.Net;
using CouchHud.Core.Parental;
using CouchHud.Sdk;
using static CouchHud.Core.Library.SourceText;

namespace CouchHud.Core.Library;

/// <summary>
/// Game info from every source: Steam (<see cref="StoreInfoService"/>, unchanged) plus the Microsoft Store, GOG and Wikipedia. Which
/// source is asked for an entry goes by what identifies it (a Steam app id, an Xbox package, a GOG id, the user's pick), never by a name
/// outside Steam. Texts are combined field by field; age ratings only ever make a known rating stricter, and only the Microsoft Store, for
/// an Xbox package, may make an unknown one known (<see cref="AgeRatings.Effective(StoreInfo, string)"/>).
/// <para>
/// The other sources' answers are cached by source, store id and language. A cached rating counts for as long as it is there, whether or
/// not the source can be asked any more.
/// </para>
/// </summary>
public sealed class GameInfoService
{
    public const string CacheFileName = "game-info-cache.json";
    internal const int MaxEntries = 5000;
    private const int MaxItemsPerEntry = 50;
    private const string Wikipedia = "wikipedia";
    private const string Wiki = "wiki";
    private static readonly TimeSpan HitTtl = TimeSpan.FromDays(30);
    private static readonly TimeSpan MissTtl = TimeSpan.FromDays(7);
    private static readonly string[] Languages = ["de", "en"];
    private static readonly string[] Systems = [AgeRatings.Usk, AgeRatings.Pegi, AgeRatings.Esrb, AgeRatings.Strictest];
    private static readonly IReadOnlyDictionary<string, int> NoRatings = new Dictionary<string, int>();

    /// <param name="Items">The entries that read this answer: each of them gets the floor when its rating gets milder.</param>
    internal sealed record CacheEntry(SourceInfo? Info, DateTimeOffset Checked, List<string>? Items = null);

    /// <summary>One answer to ask for: "ms" by "pfn" or "id", "gog" by "id", "wiki" by "steam" or "ms" id.</summary>
    private sealed record Target(string Source, string Kind, string Id, bool MayEstablish = false)
    {
        public string Key(string language) => $"{Source}|{Kind}:{Id}|{language}";
    }

    /// <param name="Chosen">The user's "ms:"/"gog:" pick: that source alone (and Wikipedia).</param>
    /// <param name="ManualSteam">A Steam entry the user picked: its texts come first.</param>
    private sealed record Plan(bool Chosen, bool ManualSteam, Target? Store);

    private sealed record Texts(string Source, string? Description, IReadOnlyList<string> Developers, IReadOnlyList<string> Publishers,
        string? ReleaseDate, IReadOnlyList<string> Genres, IReadOnlyList<string> Screenshots, string? Url = null);

    private enum Kept { AsFloor, InCache, NotAtAll }

    private readonly StoreInfoService _steam;
    private readonly MicrosoftStore _microsoft;
    private readonly GogStore _gog;
    private readonly WikiSource _wiki;
    private readonly string _cacheFile;
    private readonly Func<string> _language;
    private readonly object _lock = new();
    private readonly Dictionary<string, CacheEntry> _cache;
    private readonly HashSet<string> _switchedOff = [];
    private readonly Dictionary<string, SemaphoreSlim> _gates = new()
    {
        [StoreMatches.Microsoft] = new(1, 1),
        [StoreMatches.Gog] = new(1, 1),
        [Wiki] = new(1, 1)
    };
    private Action<LibraryItem, int>? _ratingDropped;

    /// <param name="language">"de" or "en", the same as <paramref name="steam"/>'s; German when not given.</param>
    public GameInfoService(StoreInfoService steam, MicrosoftStore microsoft, GogStore gog, WikiSource wiki, string cacheFile,
        Func<string>? language = null)
    {
        _steam = steam;
        _microsoft = microsoft;
        _gog = gog;
        _wiki = wiki;
        _cacheFile = cacheFile;
        _language = language ?? (() => "de");
        _cache = LoadCache(cacheFile);
    }

    /// <summary>What an entry's look-up goes by (<see cref="LibraryService.StoreLookupOf"/>); <see cref="StoreInfoService.Lookup"/>.</summary>
    public Func<LibraryItem, StoreLookup> Lookup
    {
        get => _steam.Lookup;
        set => _steam.Lookup = value;
    }

    /// <summary>
    /// The library's entries: who else uses a cached answer. An entry that read an answer and is not among them keeps the older, stricter
    /// rating in the cache instead.
    /// </summary>
    public Func<IReadOnlyList<LibraryItem>> Items { get; set; } = () => [];

    /// <summary>A rating got milder or went away: the host keeps the old one as the floor (<see cref="LibraryService.KeepAgeFloor"/>).</summary>
    public Action<LibraryItem, int>? RatingDropped
    {
        get => _ratingDropped;
        set => _ratingDropped = _steam.RatingDropped = value;
    }

    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>All sources together for one entry.</summary>
    internal TimeSpan TimeLimit { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>What is cached already, without asking anyone (null when nothing is known).</summary>
    public StoreInfo? Cached(LibraryItem item)
    {
        var info = Combine(item);
        if (PlanOf(item, Lookup(item)) is { Store: { } target }) Remember(item.Id, target);
        return info;
    }

    /// <summary>Every source asked for the entry answered, in the active language (or is switched off).</summary>
    public bool HasAnswer(LibraryItem item)
    {
        var lookup = Lookup(item);
        if (PlanOf(item, lookup) is not { } plan) return _steam.HasAnswer(item);
        if (!plan.Chosen && !_steam.HasAnswer(item)) return false;
        var language = _language();
        lock (_lock)
        {
            bool Answered(Target? t) => t is null || _cache.ContainsKey(t.Key(language)) || _switchedOff.Contains(t.Key(language));
            return Answered(plan.Store) && Answered(WikiOf(plan, lookup));
        }
    }

    /// <summary>
    /// The base of the rating answered for the entry's match as it is now: Steam (a read rating or "not found"), or the store the user
    /// picked. Only then may a start go by what is cached or by the floor without a look-up; another source's missing answer does not count.
    /// </summary>
    public bool HasBaseAnswer(LibraryItem item)
    {
        if (PlanOf(item, Lookup(item)) is not { } plan) return true; // "none": there is nobody to ask
        if (!plan.Chosen) return _steam.Cached(item) is { RatingKnown: true } || _steam.NotFound(item);
        lock (_lock) return Languages.Any(l => _cache.ContainsKey(plan.Store!.Key(l)));
    }

    public async Task<StoreInfo?> GetAsync(LibraryItem item, CancellationToken ct = default)
    {
        var lookup = Lookup(item);
        if (PlanOf(item, lookup) is not { } plan)
        {
            await _steam.GetAsync(item, ct); // "none": nothing is asked, the answer is remembered
            return null;
        }
        var language = _language();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeLimit);

        var steam = plan.Chosen ? Task.CompletedTask : Guard("steam", item, () => _steam.GetAsync(item, limit.Token), ct);
        var store = plan.Store is { } target
            ? Guard(target.Source, item, () => RefreshAsync(item, target, language, limit.Token), ct)
            : Task.CompletedTask;
        // The id Wikidata is asked with comes from the store's answer (Xbox) or from Steam's match by name.
        var wiki = Guard(Wikipedia, item, async () =>
        {
            await (plan.Store?.Source == StoreMatches.Microsoft && !plan.ManualSteam ? store : steam);
            Target? article;
            var current = Lookup(item);
            lock (_lock) article = WikiOf(plan, current);
            if (article is not null) await RefreshAsync(item, article, language, limit.Token);
        }, ct);
        await Task.WhenAll(steam, store, wiki);
        return Cached(item);
    }

    /// <summary>
    /// The store's pictures for an entry matched by its id (Xbox, GOG) or picked by hand ("ms:", "gog:"), null for every other one; the
    /// store is asked when what is cached is old. For <see cref="ArtworkResolver.StorePicturesOf"/>. Throws when the store cannot be
    /// asked and nothing is cached.
    /// </summary>
    public async Task<StorePictures?> PicturesAsync(LibraryItem item, CancellationToken ct = default)
    {
        if (PlanOf(item, Lookup(item)) is not { Store: { } target }) return null;
        var language = _language();
        try
        {
            await RefreshAsync(item, target, language, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested
                                   && PicturesIn(target, language) is not null)
        {
            Console.Error.WriteLine($"[{target.Source}] {item.Name}: {ex.Message}");
        }
        Remember(item.Id, target);
        return PicturesIn(target, language);
    }

    /// <summary>The cached pictures, checked again (the file could have been edited): only the source's own picture hosts.</summary>
    private StorePictures? PicturesIn(Target target, string language)
    {
        SourceInfo? info;
        lock (_lock) info = Best(target, language);
        string? Own(string? url) =>
            url is not null && ArtworkSources.IsAllowed(url) && ArtworkSources.StoreOfHost(new Uri(url).IdnHost) == target.Source ? url : null;
        var pictures = new StorePictures(Own(info?.Cover), Own(info?.Banner), Own(info?.Logo));
        return pictures is { Cover: null, Banner: null, Logo: null } ? null : pictures;
    }

    /// <summary>The search of one source ("steam", "ms", "gog") for "choose a store entry".</summary>
    public Task<IReadOnlyList<StoreCandidate>> SearchAsync(string source, string query, CancellationToken ct = default) => source switch
    {
        StoreMatches.Steam => _steam.SearchAsync(query, ct),
        StoreMatches.Microsoft => _microsoft.SearchAsync(query, ct),
        StoreMatches.Gog => _gog.SearchAsync(query, ct),
        _ => throw new ArgumentException(Strings.Get("store.matchInvalid"))
    };

    // ----- which sources -----

    /// <summary>Null for "none". Prefix and source of an entry's id must both fit for a store to be asked by id.</summary>
    private static Plan? PlanOf(LibraryItem item, StoreLookup lookup)
    {
        if (lookup.Chosen is { } chosen)
        {
            return StoreMatches.TryStoreEntry(chosen, out var source, out var picked)
                ? new Plan(true, false, new Target(source, "id", picked))
                : null;
        }
        if (lookup.AppId is null && lookup.Name is null) return null;

        string? IdAfter(string prefix) =>
            item.Source == prefix && item.Id.StartsWith(prefix + ":", StringComparison.Ordinal) ? item.Id[(prefix.Length + 1)..] : null;
        var store = IdAfter("xbox") is { } pfn && MicrosoftStore.IsPackageFamilyName(pfn)
            ? new Target(StoreMatches.Microsoft, "pfn", pfn, MayEstablish: true)
            : IdAfter("gog") is { } gog && GogStore.IsId(gog)
                ? new Target(StoreMatches.Gog, "id", gog)
                : null;
        return new Plan(false, lookup.AppId is not null && SteamStore.AppIdOf(item) is null, store);
    }

    /// <summary>Under the lock. Microsoft's product id for an Xbox game, else Steam's app id; none for GOG.</summary>
    private Target? WikiOf(Plan plan, StoreLookup lookup)
    {
        if (plan.Store is { } store && !plan.ManualSteam)
        {
            if (store.Source != StoreMatches.Microsoft) return null;
            var product = store.Kind == "id"
                ? store.Id
                : Languages.Select(l => _cache.GetValueOrDefault(store.Key(l))?.Info?.StoreId).FirstOrDefault(i => i is not null);
            return MicrosoftStore.IsProductId(product) ? new Target(Wiki, "ms", product!) : null;
        }
        return _steam.KnownAppId(lookup) is { } app && StoreMatches.IsAppId(app) ? new Target(Wiki, "steam", app) : null;
    }

    // ----- combining -----

    private StoreInfo? Combine(LibraryItem item)
    {
        var lookup = Lookup(item);
        if (PlanOf(item, lookup) is not { } plan) return null;
        var language = _language();
        var steam = plan.Chosen ? null : _steam.Cached(item);
        SourceInfo? store = null, wiki;
        var ratings = NoRatings;
        lock (_lock)
        {
            if (plan.Store is { } target)
            {
                store = Best(target, language);
                ratings = Merged(target);
            }
            wiki = WikiOf(plan, lookup) is { } article ? Best(article, language) : null;
        }
        if (steam is null && store is null && wiki is null) return null;

        var empty = new StoreInfo(null, [], [], null, []) { Ratings = NoRatings };
        StoreInfo rated;
        if (plan.Chosen)
        {
            // The user's pick is the base, as a picked Steam entry is.
            rated = empty with { Ratings = ratings, RequiredAge = AgeRatings.StrictestAge(ratings, null), RatingKnown = store is not null };
        }
        else
        {
            var read = steam is { RatingKnown: true };
            rated = steam is null ? empty : read ? steam : steam with { RequiredAge = null, Ratings = null, SteamRequiredAge = null };
            if (ratings.Count > 0)
            {
                // Microsoft may only make a rating known once Steam has answered: a Steam that was not reached might have had one.
                var mayEstablish = plan.Store!.MayEstablish && (steam is null ? _steam.NotFound(item) : read);
                rated = rated with { ExtraRatings = [new ExtraRating(plan.Store.Source, ratings, mayEstablish)], RatingKnown = true };
            }
        }

        Texts? own = store is null ? null : Cleaned(plan.Store!.Source, store);
        // "?? []": an edited cache file can hold null where the store gives a list.
        Texts? fromSteam = steam is null ? null : new Texts(StoreMatches.Steam, Plain(steam.Description), List(steam.Developers ?? []),
            List(steam.Publishers ?? []), InfoOverrides.Clip(Plain(steam.ReleaseDate), InfoOverrides.MaxDate), List(steam.Genres ?? []),
            steam.Screenshots ?? []);
        Texts? fromArticle = wiki is null ? null : Cleaned(Wikipedia, wiki);
        var order = (plan.ManualSteam ? new[] { fromSteam, own, fromArticle } : [own, fromSteam, fromArticle]).OfType<Texts>().ToList();

        IReadOnlyList<string> FirstList(Func<Texts, IReadOnlyList<string>> field) => order.Select(field).FirstOrDefault(l => l.Count > 0) ?? [];
        var described = order.FirstOrDefault(t => !string.IsNullOrEmpty(t.Description));
        return rated with
        {
            Description = InfoOverrides.Clip(described?.Description, InfoOverrides.MaxDescription),
            DescriptionSource = described?.Source,
            DescriptionUrl = described?.Url,
            Developers = FirstList(t => t.Developers),
            Publishers = FirstList(t => t.Publishers),
            ReleaseDate = order.Select(t => t.ReleaseDate).FirstOrDefault(d => !string.IsNullOrEmpty(d)),
            Genres = FirstList(t => t.Genres),
            Screenshots = FirstList(t => t.Screenshots),
            Trailers = steam?.Trailers ?? []
        };
    }

    /// <summary>A cached answer, bounded again (the file could have been edited).</summary>
    private static Texts Cleaned(string source, SourceInfo info)
    {
        var article = source == Wikipedia;
        var url = article && info.Url is { } u && InfoOverrides.IsPlain(u)
                  && Languages.Any(l => u.StartsWith($"https://{l}.wikipedia.org/", StringComparison.Ordinal)) ? u : null;
        // Without the address Wikipedia's text is not shown (CC BY-SA asks for it).
        var description = !article ? Shorten(Plain(info.Description), InfoOverrides.MaxDescription)
            : url is null ? null : Sentences(Plain(info.Description), InfoOverrides.MaxDescription);
        return new Texts(source, description, List(info.Developers ?? []), List(info.Publishers ?? []),
            InfoOverrides.Clip(Plain(info.ReleaseDate), InfoOverrides.MaxDate), List(info.Genres ?? []),
            (info.Screenshots ?? []).Take(8).ToList(), description is null ? null : url);
    }

    /// <summary>Under the lock: the answer in the active language, else the other one.</summary>
    private SourceInfo? Best(Target target, string language) =>
        _cache.GetValueOrDefault(target.Key(language))?.Info
        ?? _cache.GetValueOrDefault(target.Key(language == "en" ? "de" : "en"))?.Info;

    /// <summary>
    /// Under the lock: the ratings of both markets that are cached, the stricter ones; <paramref name="key"/> as it would be with
    /// <paramref name="instead"/>.
    /// </summary>
    private IReadOnlyDictionary<string, int> Merged(Target target, string? key = null, IReadOnlyDictionary<string, int>? instead = null)
    {
        var result = NoRatings;
        foreach (var language in Languages)
        {
            var k = target.Key(language);
            var ratings = k == key ? instead : _cache.GetValueOrDefault(k)?.Info?.Ratings;
            if (ratings is { Count: > 0 }) result = result.Count == 0 ? ratings : AgeRatings.Stricter(result, ratings);
        }
        return result;
    }

    // ----- asking -----

    private static async Task Guard(string source, LibraryItem item, Func<Task> work, CancellationToken caller)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (!caller.IsCancellationRequested)
        {
            // Offline, a rate limit, a broken answer, the time limit: what is cached stays, the other sources go on.
            Console.Error.WriteLine($"[{source}] {item.Name}: {ex.Message}");
        }
    }

    private async Task RefreshAsync(LibraryItem item, Target target, string language, CancellationToken ct)
    {
        var gate = _gates[target.Source];
        await gate.WaitAsync(ct);
        try
        {
            var key = target.Key(language);
            lock (_lock)
            {
                if (_cache.TryGetValue(key, out var cached) && Now() - cached.Checked < (cached.Info is null ? MissTtl : HitTtl)) return;
            }
            SourceInfo? info;
            try
            {
                info = target.Source switch
                {
                    StoreMatches.Microsoft when target.Kind == "pfn" => await _microsoft.ByPackageAsync(target.Id, language, ct),
                    StoreMatches.Microsoft => await _microsoft.ByIdAsync(target.Id, language, ct),
                    StoreMatches.Gog => await _gog.ByIdAsync(target.Id, language, ct),
                    _ when target.Kind == "ms" => await _wiki.LookupAsync(WikiSource.MicrosoftProperty, target.Id.ToLowerInvariant(), language, ct),
                    _ => await _wiki.LookupAsync(WikiSource.SteamProperty, target.Id, language, ct)
                };
            }
            catch (NetBlockedException ex) when (!ex.Offline)
            {
                lock (_lock) _switchedOff.Add(key);
                return;
            }
            Replace(item, target, key, info);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A fresh answer replaces the cached one; a rating that would get milder is kept first.</summary>
    private void Replace(LibraryItem item, Target target, string key, SourceInfo? info)
    {
        CacheEntry? old;
        IReadOnlyDictionary<string, int> before, after;
        HashSet<string> readers;
        lock (_lock)
        {
            old = _cache.GetValueOrDefault(key);
            before = Merged(target);
            after = Merged(target, key, info?.Ratings);
            readers = Languages.SelectMany(l => _cache.GetValueOrDefault(target.Key(l))?.Items ?? []).ToHashSet();
        }

        if (Lost(before, after) is { } floor)
        {
            switch (Keep(item, target, readers, floor))
            {
                case Kept.NotAtAll:
                    return; // the old answer stays and counts
                case Kept.InCache:
                    var readable = (info?.Ratings ?? NoRatings)
                        .Where(r => r.Value >= 0 || !before.TryGetValue(r.Key, out var was) || was < 0)
                        .ToDictionary(r => r.Key, r => r.Value);
                    info = (info ?? old?.Info ?? new SourceInfo(null, null, null, null, null, null)) with
                    {
                        Ratings = AgeRatings.Stricter(before, readable)
                    };
                    break;
            }
        }

        lock (_lock)
        {
            var items = (_cache.GetValueOrDefault(key)?.Items ?? []).Append(item.Id).Distinct().Take(MaxItemsPerEntry).ToList();
            Put(key, new CacheEntry(info, Now(), items));
        }
    }

    /// <summary>The age to keep when a rating of some system would get milder or go away, else null.</summary>
    private static int? Lost(IReadOnlyDictionary<string, int> before, IReadOnlyDictionary<string, int> after)
    {
        int? floor = null;
        foreach (var system in Systems)
        {
            if (AgeRatings.Bound(before, system) is not { } was) continue;
            var lost = AgeRatings.Bound(after, system) is not { } now || now < was
                       || AgeRatings.Effective(before, null, system) is not null && AgeRatings.Effective(after, null, system) is null;
            if (lost) floor = Math.Max(floor ?? 0, was);
        }
        return floor;
    }

    /// <summary>
    /// Hands the old age to every entry that uses the answer. A floor counts as a known rating, so it can only stand for one: where an
    /// entry's rating was unknown (a GOG age on a game Steam says nothing about), and where a reader of the answer is not in the library,
    /// the cache keeps the stricter rating instead.
    /// </summary>
    private Kept Keep(LibraryItem current, Target target, HashSet<string> readers, int floor)
    {
        if (RatingDropped is not { } dropped) return Kept.InCache;
        var library = new Dictionary<string, LibraryItem>();
        foreach (var entry in Items()) library[entry.Id] = entry;
        library[current.Id] = current;
        if (readers.Any(id => !library.ContainsKey(id))) return Kept.InCache;

        var affected = library.Values.Where(i => PlanOf(i, Lookup(i))?.Store == target).ToList();
        if (affected.Any(i => Combine(i) is not { } now || Systems.Any(s => AgeRatings.Effective(now, s) is null))) return Kept.InCache;
        try
        {
            foreach (var entry in affected) dropped(entry, floor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
        {
            Console.Error.WriteLine($"[{target.Source}] {current.Name}: rating floor not kept: {ex.Message}");
            return Kept.NotAtAll;
        }
        return Kept.AsFloor;
    }

    // ----- the cache -----

    private void Remember(string itemId, Target target)
    {
        lock (_lock)
        {
            foreach (var language in Languages)
            {
                var key = target.Key(language);
                if (!_cache.TryGetValue(key, out var entry) || entry.Items?.Contains(itemId) == true) continue;
                if (entry.Items is null) _cache[key] = entry with { Items = [itemId] };
                else if (entry.Items.Count < MaxItemsPerEntry) entry.Items.Add(itemId);
            }
        }
    }

    /// <summary>
    /// Under the lock. Over the limit the oldest go first, but those without a rating before those with one: a rating that drops out of
    /// the cache would be a looser limit.
    /// </summary>
    private void Put(string key, CacheEntry entry)
    {
        _cache[key] = entry;
        if (_cache.Count > MaxEntries)
        {
            var surplus = _cache.Where(e => e.Key != key)
                .OrderBy(e => e.Value.Info?.Ratings is { Count: > 0 }).ThenBy(e => e.Value.Checked)
                .Take(_cache.Count - MaxEntries).Select(e => e.Key).ToList();
            foreach (var old in surplus) _cache.Remove(old);
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_cacheFile))!);
            File.WriteAllText(_cacheFile + ".tmp", JsonSerializer.Serialize(_cache));
            File.Move(_cacheFile + ".tmp", _cacheFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[game info] could not write cache: {ex.Message}");
        }
    }

    private static Dictionary<string, CacheEntry> LoadCache(string file)
    {
        try
        {
            var read = JsonSerializer.Deserialize<Dictionary<string, CacheEntry?>>(File.ReadAllText(file));
            return read?.Where(e => e.Value is not null).ToDictionary(e => e.Key, e => e.Value!) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }
}
