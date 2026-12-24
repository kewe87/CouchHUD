using System.Text.Json;
using CouchHud.Core.Config;
using CouchHud.Core.Library;
using CouchHud.Core.Net;
using CouchHud.Core.Parental;
using CouchHud.Sdk;

namespace CouchHud.Core.Tests;

/// <summary>All sources together: which one is asked, what comes out, what stays cached, and that a rating never gets looser.</summary>
public sealed class GameInfoServiceTests : IDisposable
{
    private const string Pfn = "Microsoft.624F8B84B80_8wekyb3d8bbwe";
    private static readonly LibraryItem Xbox = TestWeb.Game("xbox:" + Pfn, "Forza Horizon 5");
    private static readonly LibraryItem Gog = TestWeb.Game("gog:1423049311", "Cyberpunk 2077");

    private readonly string _dir = Directory.CreateTempSubdirectory("couchhud-gameinfo-").FullName;
    private readonly TestWeb _web = new TestWeb().Json("storesearch", """{ "items": [] }""");
    private readonly Dictionary<string, ItemOverride> _overrides = [];
    private readonly List<(string Id, int Age)> _dropped = [];
    private List<LibraryItem> _items = [];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string CacheFile => Path.Combine(_dir, GameInfoService.CacheFileName);

    private GameInfoService Service()
    {
        var steam = new StoreInfoService(_web.Client(), Path.Combine(_dir, "store.json"));
        return new GameInfoService(steam, new MicrosoftStore(_web.Client()), new GogStore(_web.Client()), new WikiSource(_web.Client()), CacheFile)
        {
            Lookup = i => StoreMatches.Of(i, _overrides.GetValueOrDefault(i.Id), i.Name),
            Items = () => _items,
            RatingDropped = (i, a) => _dropped.Add((i.Id, a))
        };
    }

    private static GameInfoService Later(GameInfoService service)
    {
        service.Now = () => DateTimeOffset.UtcNow.AddDays(31);
        return service;
    }

    private static string Product(int usk, string pfn = Pfn, string id = "9NNX1VVR3KNQ") => $$"""
        { "Products": [ { "ProductId": "{{id}}", "ProductKind": "Game", "Properties": { "PackageFamilyName": "{{pfn}}" },
          "LocalizedProperties": [ { "ProductDescription": "From Microsoft." } ],
          "MarketProperties": [ { "ContentRatings": [ { "RatingSystem": "USK", "RatingId": "USK:{{usk}}" } ] } ] } ] }
        """;

    private static string GogGame(int usk) => $$"""
        { "description": "From GOG.", "_embedded": { "product": { "id": 1423049311 }, "uskRating": { "ageRating": {{usk}} } } }
        """;

    private static int? Usk(StoreInfo? info) => info is null ? null : AgeRatings.Effective(info, "usk")?.Age;

    // ----- which source, and combining -----

    [Fact]
    public async Task An_xbox_game_is_matched_by_its_package_and_wikidata_by_microsofts_id()
    {
        _web.Json("products/lookup?", TestWeb.Fixture("ms-package")).Json("list=search", """{ "query": { "search": [] } }""");
        var service = Service();
        var info = (await service.GetAsync(Xbox))!;
        Assert.Equal("ms", info.DescriptionSource);
        Assert.Null(info.DescriptionUrl);
        Assert.Equal(["Playground Games"], info.Developers);
        Assert.Equal(6, Usk(info));
        Assert.True(info.RatingKnown);
        // Steam's values stay Steam's: it says nothing here.
        Assert.Empty(info.Ratings!);
        Assert.Null(info.RequiredAge);
        Assert.Equal("ms", Assert.Single(info.ExtraRatings).Source);
        Assert.Equal(1, _web.Count("haswbstatement:P5885=9nnx1vvr3knq"));
        Assert.Equal(1, _web.Count("storesearch"));
        Assert.True(service.HasAnswer(Xbox));

        // Cached by source, store id and language: a new start asks nobody.
        var before = _web.Requests.Count;
        Assert.Equal(6, Usk(await Service().GetAsync(Xbox)));
        Assert.Equal(before, _web.Requests.Count);
        Assert.Contains($"ms|pfn:{Pfn}|de", File.ReadAllText(CacheFile));
    }

    [Fact]
    public async Task Field_by_field_the_first_source_that_has_it_wins_and_own_texts_over_all()
    {
        _web.Json("appids=1145360&", """{ "1145360": { "success": true, "data": { "genres": [ { "description": "Action" } ], "required_age": 12 } } }""")
            .Json("list=search", TestWeb.Fixture("wikidata-search"))
            .Json("ids=Q59756366&", TestWeb.Fixture("wikidata-entity"))
            .Json("props=labels&", TestWeb.Fixture("wikidata-labels"))
            .Json("page/summary/", TestWeb.Fixture("wikipedia-summary"));
        var item = TestWeb.Game("steam:1145360", "Hades");
        var info = (await Service().GetAsync(item))!;
        Assert.Equal(["Action"], info.Genres); // Steam
        Assert.Equal(["Supergiant Games"], info.Developers); // Wikidata
        Assert.Equal("wikipedia", info.DescriptionSource);
        Assert.Equal("https://de.wikipedia.org/wiki/Hades_(Computerspiel)", info.DescriptionUrl);
        Assert.Equal(12, Usk(info));
        Assert.Empty(info.ExtraRatings);

        var own = InfoOverrides.Merge(info, new ItemOverride { Description = "Mine" })!;
        Assert.Equal("Mine", own.Description);
        Assert.Null(own.DescriptionSource);
        Assert.Null(own.DescriptionUrl);
    }

    [Fact]
    public async Task A_name_match_asks_wikidata_only_with_the_app_id_steam_found()
    {
        _web.Json("list=search", """{ "query": { "search": [] } }""");
        await Service().GetAsync(TestWeb.Game("epic:hades", "Hades"));
        Assert.Equal(0, _web.Count("wikidata.org"));

        _web.Json("storesearch", """{ "items": [ { "id": 1145360, "name": "Celeste", "type": "app" } ] }""");
        await Service().GetAsync(TestWeb.Game("epic:celeste", "Celeste"));
        Assert.Equal(1, _web.Count("haswbstatement:P1733=1145360"));
        // No other source by name, ever.
        Assert.Equal(0, _web.Count("microsoft.com") + _web.Count("gog.com"));
    }

    [Fact]
    public async Task The_prefix_and_the_source_must_both_fit()
    {
        await Service().GetAsync(Xbox with { Source = "epic" });
        await Service().GetAsync(Gog with { Id = "custom:1423049311", Source = "gog" });
        Assert.Equal(0, _web.Count("microsoft.com") + _web.Count("gog.com"));
    }

    [Fact]
    public async Task A_pick_in_another_store_is_asked_alone()
    {
        _web.Json("products?bigIds=", TestWeb.Fixture("ms-product")).Json("list=search", """{ "query": { "search": [] } }""");
        var item = TestWeb.Game("epic:x", "Hades");
        _overrides[item.Id] = new ItemOverride { StoreMatch = "ms:9PP5G1F0C2B6" };
        var service = Service();
        var info = (await service.GetAsync(item))!;
        Assert.Equal("ms", info.DescriptionSource);
        // The pick is the base, as a picked Steam entry is.
        Assert.Equal(16, Usk(info));
        Assert.Equal(17, info.RequiredAge); // the strictest of every system (CERO D)
        Assert.Empty(info.ExtraRatings);
        Assert.Equal(0, _web.Count("steampowered.com"));
        Assert.Equal(1, _web.Count("P5885=9pp5g1f0c2b6"));
        Assert.True(service.HasAnswer(item));

        _web.Json("v2/games/1423049311?", GogGame(12));
        _overrides[item.Id].StoreMatch = "gog:1423049311";
        var before = _web.Requests.Count;
        Assert.Equal(12, Usk(await service.GetAsync(item)));
        Assert.Equal(before + 1, _web.Requests.Count);
    }

    [Fact]
    public async Task None_asks_no_source()
    {
        _overrides[Xbox.Id] = new ItemOverride { StoreMatch = "none" };
        var service = Service();
        Assert.Null(await service.GetAsync(Xbox));
        Assert.Null(service.Cached(Xbox));
        Assert.Empty(_web.Requests);
        Assert.True(service.HasAnswer(Xbox));
    }

    [Fact]
    public async Task The_search_goes_to_the_chosen_source()
    {
        _web.Json("autosuggest", TestWeb.Fixture("ms-search")).Json("v1/catalog", TestWeb.Fixture("gog-search"));
        var service = Service();
        Assert.All(await service.SearchAsync("ms", "Halo"), h => Assert.Equal("ms", h.Source));
        Assert.All(await service.SearchAsync("gog", "Cyberpunk"), h => Assert.Equal("gog", h.Source));
        Assert.Empty(await service.SearchAsync("steam", "Halo"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SearchAsync("epic", "Halo"));
    }

    // ----- outages -----

    [Theory]
    [InlineData("throw")]
    [InlineData("429")]
    [InlineData("broken")]
    [InlineData("hang")]
    public async Task A_source_that_fails_does_not_stop_the_others_and_its_old_answer_stays(string failure)
    {
        _web.Json("products/lookup?", Product(16)).Json("list=search", """{ "query": { "search": [] } }""");
        Assert.Equal(16, Usk(await Service().GetAsync(Xbox)));

        _ = failure switch
        {
            "throw" => _web.Throws("products/lookup?", new HttpRequestException("down")),
            "429" => _web.Json("products/lookup?", "busy", System.Net.HttpStatusCode.TooManyRequests),
            "broken" => _web.Json("products/lookup?", "<html>"),
            _ => _web.Hangs("products/lookup?")
        };
        _web.Json("storesearch", """{ "items": [ { "id": 10, "name": "Forza Horizon 5", "type": "app" } ] }""")
            .Json("appids=10&", """{ "10": { "success": true, "data": { "short_description": "From Steam.", "release_date": { "date": "Steam date" } } } }""");
        File.Delete(Path.Combine(_dir, "store.steamids.json"));
        File.Delete(Path.Combine(_dir, "store.json"));
        var service = Later(Service());
        service.TimeLimit = TimeSpan.FromSeconds(1);
        var info = (await service.GetAsync(Xbox))!;
        Assert.Equal("From Microsoft.", info.Description);
        Assert.Equal("Steam date", info.ReleaseDate);
        Assert.Equal(16, Usk(info));
        Assert.Empty(_dropped);
    }

    [Fact]
    public async Task A_source_that_did_not_answer_is_no_answer_yet()
    {
        _web.Throws("products/lookup?", new HttpRequestException("down"));
        var service = Service();
        await service.GetAsync(Xbox);
        Assert.False(service.HasAnswer(Xbox));
        _web.Json("products/lookup?", """{ "Products": [] }""");
        await service.GetAsync(Xbox);
        Assert.True(service.HasAnswer(Xbox));
    }

    [Fact]
    public async Task Hits_are_asked_again_after_30_days_and_misses_after_7()
    {
        _web.Json("products/lookup?", """{ "Products": [] }""");
        var service = Service();
        await service.GetAsync(Xbox);
        service.Now = () => DateTimeOffset.UtcNow.AddDays(6);
        await service.GetAsync(Xbox);
        Assert.Equal(1, _web.Count("products/lookup?"));
        service.Now = () => DateTimeOffset.UtcNow.AddDays(8);
        _web.Json("products/lookup?", Product(6));
        await service.GetAsync(Xbox);
        Assert.Equal(2, _web.Count("products/lookup?"));
        service.Now = () => DateTimeOffset.UtcNow.AddDays(8 + 29);
        await service.GetAsync(Xbox);
        Assert.Equal(2, _web.Count("products/lookup?"));
    }

    // ----- the age rating -----

    [Fact]
    public async Task Microsoft_makes_a_rating_known_only_once_steam_has_answered()
    {
        _web.Json("products/lookup?", Product(6)).Throws("storesearch", new HttpRequestException("rate limit"));
        var service = Service();
        var info = (await service.GetAsync(Xbox))!;
        Assert.Null(Usk(info)); // Steam might have had a stricter one
        Assert.Equal(6, AgeRatings.AtLeast(info, "usk"));

        _web.Json("storesearch", """{ "items": [] }""");
        Assert.Equal(6, Usk(await service.GetAsync(Xbox)));
    }

    /// <summary>As the host decides before a start (Hud.AgeOf, Hud.ParentalCheckAsync): look up unless settled, then judge (limit 12).</summary>
    private static async Task<int?> AtStart(GameInfoService service, LibraryItem item, int floor)
    {
        if (AgeRatings.WithFloor(service.Cached(item), "usk", floor) is null || !service.HasBaseAnswer(item)) await service.GetAsync(item);
        return AgeRatings.VerdictFor(service.Cached(item), ["usk"], floor, null, 12, blockUnknown: true);
    }

    private void SteamRates(string name, int usk) => _web
        .Json("storesearch", $$"""{ "items": [ { "id": 10, "name": "{{name}}", "type": "app" } ] }""")
        .Json("appids=10&", $$"""{ "10": { "success": true, "data": { "ratings": { "usk": { "rating": "{{usk}}" } } } } }""");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_floor_and_a_stores_cached_answer_do_not_spare_a_start_the_question_to_steam(bool gog)
    {
        var item = gog ? Gog : Xbox;
        // The store's answer is cached, Steam has none for this match.
        _web.Json("products/lookup?", Product(6)).Json("v2/games/1423049311?", GogGame(6))
            .Throws("storesearch", new HttpRequestException("rate limit"));
        await Service().GetAsync(item);

        // Still no Steam: the floor, as without the other sources.
        Assert.Equal(6, await AtStart(Service(), item, floor: 6));

        SteamRates(item.Name, 18);
        Assert.Equal(18, await AtStart(Service(), item, floor: 6));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_answer_of_another_source_does_not_make_a_start_look_again(bool steamHasNoRating)
    {
        SteamRates(Xbox.Name, 6);
        if (steamHasNoRating) _web.Json("appids=10&", """{ "10": { "success": true, "data": {} } }""");
        _web.Throws("products/lookup?", new HttpRequestException("down"));
        await Service().GetAsync(Xbox);
        var asked = _web.Requests.Count;

        Assert.Equal(6, await AtStart(Service(), Xbox, floor: 6));
        Assert.Equal(asked, _web.Requests.Count);
    }

    [Fact]
    public async Task A_picked_store_is_the_base_and_its_answer_counts_only_for_that_pick()
    {
        var item = TestWeb.Game("epic:x", "Hades");
        _overrides[item.Id] = new ItemOverride { StoreMatch = "ms:9PP5G1F0C2B6" };
        _web.Json("products?bigIds=", Product(6, id: "9PP5G1F0C2B6"));
        var service = Service();
        Assert.False(service.HasBaseAnswer(item));
        await service.GetAsync(item);
        Assert.True(service.HasBaseAnswer(item));
        _overrides[item.Id].StoreMatch = "gog:1423049311";
        Assert.False(service.HasBaseAnswer(item));
    }

    [Fact]
    public async Task Gog_makes_nothing_known()
    {
        _web.Json("v2/games/1423049311?", GogGame(6));
        var info = (await Service().GetAsync(Gog))!;
        Assert.Equal("From GOG.", info.Description);
        Assert.Null(Usk(info));
        Assert.Equal(6, AgeRatings.AtLeast(info, "usk"));
    }

    [Fact]
    public async Task Switching_a_source_off_never_loosens_a_cached_rating()
    {
        _web.Json("products/lookup?", Product(16)).Json("list=search", """{ "query": { "search": [] } }""");
        await Service().GetAsync(Xbox);
        _web.Throws("products/lookup?", new NetBlockedException(NetService.MicrosoftStore, "displaycatalog.mp.microsoft.com", offline: false));
        var service = Later(Service());
        Assert.Equal(16, Usk(await service.GetAsync(Xbox)));
        Assert.Equal(16, Usk(service.Cached(Xbox)));
        Assert.True(service.HasAnswer(Xbox));
        Assert.Empty(_dropped);
    }

    [Theory]
    [InlineData("milder")]
    [InlineData("none")]
    [InlineData("gone")]
    public async Task A_milder_rating_on_a_refresh_leaves_the_floor(string later)
    {
        _web.Json("products/lookup?", Product(16));
        _items = [Xbox];
        await Service().GetAsync(Xbox);
        _web.Json("products/lookup?", later switch
        {
            "milder" => Product(6),
            "none" => $$"""{ "Products": [ { "ProductId": "9NNX1VVR3KNQ", "Properties": { "PackageFamilyName": "{{Pfn}}" } } ] }""",
            _ => """{ "Products": [] }"""
        });

        // Kept by the library the way the host wires it.
        var config = new ConfigStore(_dir);
        var library = new LibraryService(config, new ArtworkResolver(_web.Client(), Path.Combine(_dir, "art.json"), null) { Online = false }, []);
        var service = Later(Service());
        service.RatingDropped = (i, age) => library.KeepAgeFloor(i.Id, age);
        var info = await service.GetAsync(Xbox);
        Assert.Equal(16, config.Current.Overrides[Xbox.Id].StoreAgeFloor);
        // The cache took the new answer: the floor is what holds the old age now.
        Assert.Equal(later == "milder" ? 6 : null, Usk(info));
    }

    [Fact]
    public async Task A_floor_that_cannot_be_stored_keeps_the_old_answer()
    {
        _web.Json("products/lookup?", Product(16));
        await Service().GetAsync(Xbox);
        _web.Json("products/lookup?", Product(6));
        var service = Later(Service());
        service.RatingDropped = (_, _) => throw new IOException("disk full");
        Assert.Equal(16, Usk(await service.GetAsync(Xbox)));
        Assert.Equal(16, Usk(Service().Cached(Xbox)));
    }

    [Fact]
    public async Task Without_anyone_to_keep_a_floor_the_cache_keeps_the_rating()
    {
        _web.Json("products/lookup?", Product(16));
        await Service().GetAsync(Xbox);
        _web.Json("products/lookup?", """{ "Products": [] }""");
        var service = Later(Service());
        service.RatingDropped = null;
        Assert.Equal(16, Usk(await service.GetAsync(Xbox)));
    }

    [Fact]
    public async Task A_bound_that_would_get_lost_stays_in_the_cache_and_never_becomes_a_floor()
    {
        _web.Json("v2/games/1423049311?", GogGame(16));
        _items = [Gog];
        await Service().GetAsync(Gog);
        _web.Json("v2/games/1423049311?", GogGame(6));
        var info = (await Later(Service()).GetAsync(Gog))!;
        // A floor would count as a known 16 and free the game under a limit of 18.
        Assert.Empty(_dropped);
        Assert.Null(Usk(info));
        Assert.Equal(16, AgeRatings.AtLeast(info, "usk"));
    }

    [Fact]
    public async Task The_floor_reaches_every_entry_that_uses_the_answer()
    {
        _web.Json("products?bigIds=", Product(16, id: "9PP5G1F0C2B6"));
        var one = TestWeb.Game("epic:one", "One");
        var two = TestWeb.Game("epic:two", "Two");
        var other = TestWeb.Game("epic:other", "Other");
        _overrides[one.Id] = new ItemOverride { StoreMatch = "ms:9PP5G1F0C2B6" };
        _overrides[two.Id] = new ItemOverride { StoreMatch = "ms:9PP5G1F0C2B6" };
        _items = [one, two, other];
        await Service().GetAsync(one);
        _web.Json("products?bigIds=", Product(6, id: "9PP5G1F0C2B6"));
        await Later(Service()).GetAsync(one);
        Assert.Equal([("epic:one", 16), ("epic:two", 16)], _dropped.OrderBy(d => d.Id));
    }

    [Fact]
    public async Task A_reader_that_is_not_in_the_library_keeps_the_rating_in_the_cache()
    {
        _web.Json("products?bigIds=", Product(16, id: "9PP5G1F0C2B6"));
        var one = TestWeb.Game("epic:one", "One");
        var gone = TestWeb.Game("epic:gone", "Gone");
        _overrides[one.Id] = new ItemOverride { StoreMatch = "ms:9PP5G1F0C2B6" };
        _overrides[gone.Id] = new ItemOverride { StoreMatch = "ms:9PP5G1F0C2B6" };
        _items = [one, gone];
        var first = Service();
        await first.GetAsync(one);
        Assert.Equal(16, Usk(first.Cached(gone))); // read without asking
        await first.GetAsync(one);
        await Later(first).GetAsync(one); // saves who read it
        _items = [one];
        _web.Json("products?bigIds=", Product(6, id: "9PP5G1F0C2B6"));
        var service = Service();
        service.Now = () => DateTimeOffset.UtcNow.AddDays(62);
        Assert.Equal(16, Usk(await service.GetAsync(one)));
        Assert.Empty(_dropped);
        Assert.Equal(16, Usk(service.Cached(gone)));
    }

    [Fact]
    public async Task A_second_market_never_lowers_the_first_ones_rating()
    {
        _web.Json("products/lookup?", Product(16));
        await Service().GetAsync(Xbox);
        _web.Json("products/lookup?", $$"""
            { "Products": [ { "ProductId": "9NNX1VVR3KNQ", "Properties": { "PackageFamilyName": "{{Pfn}}" },
              "MarketProperties": [ { "ContentRatings": [ { "RatingSystem": "ESRB", "RatingId": "ESRB:E" } ] } ] } ] }
            """);
        var steam = new StoreInfoService(_web.Client(), Path.Combine(_dir, "store.json"), () => "en");
        var english = new GameInfoService(steam, new MicrosoftStore(_web.Client()), new GogStore(_web.Client()), new WikiSource(_web.Client()), CacheFile, () => "en");
        Assert.Equal(16, Usk(await english.GetAsync(Xbox)));
        Assert.Equal(1, _web.Count("market=US"));
    }

    // ----- the cache file -----

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("""{ "ms|pfn:x|de": null }""")]
    public async Task A_damaged_cache_file_starts_empty(string content)
    {
        File.WriteAllText(CacheFile, content);
        _web.Json("products/lookup?", Product(6));
        Assert.Equal(6, Usk(await Service().GetAsync(Xbox)));
    }

    [Fact]
    public async Task The_cache_is_bounded_and_rated_answers_go_last()
    {
        var old = DateTimeOffset.UtcNow.AddDays(-100);
        var info = new SourceInfo(null, null, null, null, null, null);
        var entries = Enumerable.Range(1, GameInfoService.MaxEntries - 1)
            .ToDictionary(i => $"gog|id:{i}|de", _ => new GameInfoService.CacheEntry(info, DateTimeOffset.UtcNow.AddDays(-1)));
        entries["gog|id:rated|de"] = new(info with { Ratings = new Dictionary<string, int> { ["usk"] = 18 } }, old);
        entries["gog|id:oldest|de"] = new(info, old);
        File.WriteAllText(CacheFile, JsonSerializer.Serialize(entries));

        _web.Json("products/lookup?", Product(6));
        await Service().GetAsync(Xbox);

        var after = JsonSerializer.Deserialize<Dictionary<string, GameInfoService.CacheEntry>>(File.ReadAllText(CacheFile))!;
        Assert.Equal(GameInfoService.MaxEntries, after.Count);
        Assert.Contains("gog|id:rated|de", after.Keys);
        Assert.DoesNotContain("gog|id:oldest|de", after.Keys);
    }

    [Fact]
    public void Old_steam_cache_files_are_read_as_before()
    {
        // As 0.7.4 wrote it: no extra ratings, no source of the description.
        File.WriteAllText(Path.Combine(_dir, "store.json"), """
            { "epic:hades": { "Info": { "Description": "Old", "Developers": ["D"], "Publishers": [], "ReleaseDate": null, "Genres": [], "Trailers": [],
              "Screenshots": [], "RequiredAge": 16, "Ratings": { "usk": 16 }, "SteamRequiredAge": null, "RatingKnown": true },
              "Checked": "2026-12-01T00:00:00+00:00", "Source": "name:hades" } }
            """);
        var item = TestWeb.Game("epic:hades", "Hades");
        var info = Service().Cached(item)!;
        Assert.Equal("Old", info.Description);
        Assert.Equal("steam", info.DescriptionSource);
        Assert.Equal(16, Usk(info));
        Assert.Equal(16, info.RequiredAge);
        Assert.Empty(info.ExtraRatings);
    }
}
