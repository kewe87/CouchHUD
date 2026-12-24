using System.Text.Json;
using CouchHud.Core.Config;
using CouchHud.Core.Library;
using CouchHud.Sdk;

namespace CouchHud.Core.Tests;

/// <summary>Cover and banner from the Microsoft Store and GOG: what is parsed, which host is trusted, who comes first, and the switches.</summary>
public sealed class ArtworkStoreTests : IDisposable
{
    private const string Pfn = "Microsoft.624F8B84B80_8wekyb3d8bbwe";
    private const string MsCover = "https://store-images.s-microsoft.com/image/cover?w=600&h=900";
    private const string MsBanner = "https://store-images.s-microsoft.com/image/banner?w=1920&h=1080";
    private const string PickedCover = "https://images.gog-statics.com/picked.jpg";
    private const string GogBanner = "https://images.gog-statics.com/banner.jpg";
    private static readonly LibraryItem Xbox =TestWeb.Game("xbox:" + Pfn, "Forza Horizon 5");

    private readonly string _dir = Directory.CreateTempSubdirectory("couchhud-storeart-").FullName;
    private readonly TestWeb _web = new TestWeb()
        .Json("storesearch", """{ "items": [ { "id": 1551360, "name": "Forza Horizon 5" } ] }""")
        .Json("GetItems", """{ "response": {} }""");
    private readonly Dictionary<string, string> _matches = [];
    private readonly Dictionary<string, string> _pins = [];
    private readonly List<string> _asked = [];
    private readonly HashSet<string> _off = [];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ArtworkResolver Resolver(bool stores = true, ArtworkCache? images = null)
    {
        var resolver = new ArtworkResolver(_web.Client(), Path.Combine(_dir, "art.json"), null, images)
        {
            StoreMatchOf = id => _matches.GetValueOrDefault(id),
            ArtworkMatchOf = id => _pins.GetValueOrDefault(id),
            StoreAllowed = source => !_off.Contains(source)
        };
        if (stores)
            resolver.StorePicturesOf = (item, _) =>
            {
                _asked.Add(item.Id);
                return Task.FromResult<StorePictures?>(_matches.GetValueOrDefault(item.Id) == "gog:1"
                    ? new StorePictures(PickedCover, null)
                    : item.Source == "gog" && !_matches.ContainsKey(item.Id) ? new StorePictures(PickedCover, GogBanner)
                    : new StorePictures(MsCover, MsBanner));
            };
        return resolver;
    }

    private static async Task<LibraryItem> Resolve(ArtworkResolver resolver, LibraryItem item) =>
        (await resolver.ResolveAsync([item]))?[0] ?? resolver.ApplyCached([item])[0];

    // ----- parsing -----

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void Microsoft_gives_the_poster_and_the_hero_scaled_and_with_https()
    {
        var info = MicrosoftStore.ParseProduct(Json(TestWeb.Fixture("ms-product")), "9PP5G1F0C2B6", "de")!;
        Assert.StartsWith("https://store-images.s-microsoft.com/image/apps.3823.", info.Cover);
        Assert.EndsWith("?w=600&h=900", info.Cover);
        Assert.StartsWith("https://store-images.s-microsoft.com/image/apps.47030.", info.Banner);
        Assert.EndsWith("?w=1920&h=1080", info.Banner);
        Assert.Null(info.Logo);

        // Without a SuperHeroArt the titled one is the banner.
        var package = MicrosoftStore.ParsePackage(Json(TestWeb.Fixture("ms-package")), Pfn, "de")!;
        Assert.Equal("https://store-images.s-microsoft.com/image/test-forza-titled?w=1920&h=1080", package.Banner);
    }

    [Fact]
    public void Gog_gives_the_box_art_the_wide_picture_and_the_logo()
    {
        var info = GogStore.Parse(Json(TestWeb.Fixture("gog-game")), "1423049311", "de")!;
        Assert.Contains("/ec255c6d", info.Cover);
        Assert.Contains("/5cd6b49e", info.Banner);
        Assert.Contains("/7bb8dc6f", info.Logo);
    }

    [Fact]
    public void A_picture_on_another_host_is_dropped()
    {
        var ms = TestWeb.Fixture("ms-product").Replace("//store-images.s-microsoft.com/", "//store-images.s-microsoft.com.example.org/");
        var product = MicrosoftStore.ParseProduct(Json(ms), "9PP5G1F0C2B6", "de")!;
        Assert.Null(product.Cover);
        Assert.Null(product.Banner);

        var gog = TestWeb.Fixture("gog-game").Replace("https://images.gog-statics.com/", "https://evil.gog-statics.com/");
        var game = GogStore.Parse(Json(gog), "1423049311", "de")!;
        Assert.Null(game.Cover);
        Assert.Null(game.Banner);
        Assert.Null(game.Logo);
    }

    [Theory]
    [InlineData("store-images.s-microsoft.com", true)]
    [InlineData("images.gog-statics.com", true)]
    [InlineData("images-1.gog-statics.com", true)]
    [InlineData("images-4.gog-statics.com", true)]
    [InlineData("images-5.gog-statics.com", false)]
    [InlineData("gog-statics.com", false)]
    [InlineData("evil.gog-statics.com", false)]
    [InlineData("a.images.gog-statics.com", false)]
    [InlineData("microsoft.com", false)]
    [InlineData("s-microsoft.com", false)]
    [InlineData("a.store-images.s-microsoft.com", false)]
    [InlineData("store-images.s-microsoft.com.example.org", false)]
    public void Only_the_named_picture_hosts_of_the_stores_are_allowed(string host, bool allowed) =>
        Assert.Equal(allowed, ArtworkSources.IsAllowed($"https://{host}/a.jpg"));

    // ----- order -----

    [Fact]
    public async Task Store_pictures_come_before_steams_match_by_name()
    {
        var art = (await Resolve(Resolver(), Xbox)).Art;
        Assert.Equal(MsCover, art.Cover[0]);
        Assert.Equal(MsBanner, art.Hero[0]);
        Assert.Contains("1551360", art.Cover[^1]);
        // Steam has a logo, the store gave none.
        Assert.Contains("1551360", art.Logo[0]);
    }

    [Fact]
    public async Task Local_and_own_pictures_stay_in_front()
    {
        var gog = TestWeb.Game("gog:1423049311", "Cyberpunk 2077") with { Art = new Artwork { Cover = ["file:///C:/cover.png"] } };
        var found = await Resolve(Resolver(), gog);
        Assert.Equal(["file:///C:/cover.png"], found.Art.Cover);
        Assert.Equal(GogBanner, found.Art.Hero[0]);

        var own = ArtworkOverrides.Apply(found.Art, new ItemOverride { Hero = "file:///C:/mine.png" });
        Assert.Equal("file:///C:/mine.png", own.Hero[0]);
    }

    // ----- an Xbox package's own pictures -----

    private const string Tile = "file:///C:/XboxGames/Forza/tile.png";
    private const string Splash = "file:///C:/XboxGames/Forza/splash.png";
    private static readonly LibraryItem Package = Xbox with { Art = new Artwork { Cover = [Tile], Hero = [Splash] } };

    [Fact]
    public async Task The_stores_pictures_come_before_the_packages_which_stay_behind()
    {
        var resolver = Resolver();
        var art = (await Resolve(resolver, Package)).Art;
        Assert.Equal([MsCover, Tile], art.Cover);
        Assert.Equal([MsBanner, Splash], art.Hero);
        // Nothing else changes: no logo appears, and nobody but the store is asked.
        Assert.Empty(art.Logo);
        Assert.Equal(0, _web.Count("storesearch"));
        var next = Resolver().ApplyCached([Package])[0];
        Assert.Equal([MsCover, Tile], next.Art.Cover);
        Assert.Equal([MsCover, Tile], (await Resolve(Resolver(), next)).Art.Cover);
        Assert.Single(_asked);
    }

    [Fact]
    public async Task Own_pictures_still_win_over_the_store_and_a_pin()
    {
        var mine = new ItemOverride { Cover = "file:///C:/mine.png" };
        var found = await Resolve(Resolver(), Package);
        Assert.Equal("file:///C:/mine.png", ArtworkOverrides.Apply(found.Art, mine).Cover[0]);

        _pins[Xbox.Id] = "steam:620";
        var pinned = await Resolve(Resolver(), Package);
        Assert.Equal("file:///C:/mine.png", ArtworkOverrides.Apply(pinned.Art, mine).Cover[0]);
    }

    [Fact]
    public async Task A_pinned_games_pictures_come_before_the_packages_which_stay_behind()
    {
        _pins[Xbox.Id] = "steam:620";
        var resolver = Resolver();
        var art = (await Resolve(resolver, Package)).Art;
        Assert.Contains("/620/", art.Cover[0]);
        Assert.Equal(Tile, art.Cover[^1]);
        Assert.Contains("/620/", art.Hero[0]);
        Assert.Equal(Splash, art.Hero[^1]);
        Assert.Empty(_asked);
        // The next start (cache only) shows the same.
        Assert.Equal(art.Cover, Resolver().ApplyCached([Package])[0].Art.Cover);
    }

    [Fact]
    public async Task Offline_a_pinned_picture_that_never_arrived_does_not_go_in_front()
    {
        _pins[Xbox.Id] = "steam:620";
        var images = new ArtworkCache(Path.Combine(_dir, "images"));
        await Resolve(Resolver(images: images), Package);
        var offline = Resolver(images: images);
        offline.Online = false;
        Assert.Equal([Tile], offline.ApplyCached([Package])[0].Art.Cover);
    }

    [Theory]
    [InlineData("gog:1423049311")]
    [InlineData("folder:x")]
    [InlineData("epic:x")]
    public async Task Elsewhere_local_pictures_stay_in_front(string id)
    {
        var item = TestWeb.Game(id, "Forza Horizon 5") with { Art = Package.Art };
        if (!id.StartsWith("gog", StringComparison.Ordinal)) _matches[id] = "ms:9NNX1VVR3KNQ";
        var art = (await Resolve(Resolver(), item)).Art;
        Assert.Equal([Tile], art.Cover);
        Assert.Equal([Splash], art.Hero);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("offline")]
    [InlineData("down")]
    [InlineData("unwired")]
    public async Task Without_the_store_the_package_looks_as_before(string why)
    {
        var resolver = Resolver(stores: why != "unwired");
        if (why == "switch") _off.Add("ms");
        if (why == "offline") resolver.Online = false;
        if (why == "down") resolver.StorePicturesOf = (_, _) => throw new HttpRequestException("no network");
        var art = (await Resolve(resolver, Package)).Art;
        Assert.Equal([Tile], art.Cover);
        Assert.Equal([Splash], art.Hero);
    }

    [Fact]
    public async Task A_store_with_nothing_is_remembered_as_a_miss()
    {
        var asked = 0;
        ArtworkResolver Empty()
        {
            var resolver = Resolver();
            resolver.StorePicturesOf = (_, _) =>
            {
                asked++;
                return Task.FromResult<StorePictures?>(null);
            };
            return resolver;
        }

        Assert.Equal([Tile], (await Resolve(Empty(), Package)).Art.Cover);
        Assert.Equal([Tile], (await Resolve(Empty(), Package)).Art.Cover);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task The_store_picture_is_downloaded_although_the_package_has_one_and_stays_once_on_disk()
    {
        _web.Bytes("store-images.s-microsoft.com", ArtworkCacheTests.Png());
        var images = new ArtworkCache(Path.Combine(_dir, "images"));
        var resolver = Resolver(images: images);
        var art = (await Resolve(resolver, Package)).Art;
        Assert.Equal(2, await resolver.DownloadMissingAsync([art.Cover, art.Hero]));
        _off.Add("ms");
        Assert.Equal([MsCover, Tile], resolver.ApplyCached([Package])[0].Art.Cover);
    }

    [Fact]
    public async Task With_the_switch_off_a_picture_that_never_arrived_does_not_go_in_front()
    {
        var resolver = Resolver(images: new ArtworkCache(Path.Combine(_dir, "images")));
        await Resolve(resolver, Package);
        _off.Add("ms");
        Assert.Equal([Tile], resolver.ApplyCached([Package])[0].Art.Cover);
    }

    [Fact]
    public async Task A_pinned_game_comes_before_the_store()
    {
        _pins[Xbox.Id] = "steam:620";
        var art = (await Resolve(Resolver(), Xbox)).Art;
        Assert.Contains("/620/", art.Cover[0]);
        Assert.Empty(_asked);
    }

    [Theory]
    [InlineData("gog:1")]
    [InlineData("ms:9NNX1VVR3KNQ")]
    public async Task A_picked_store_entry_never_asks_steam_by_name(string match)
    {
        var item = TestWeb.Game("folder:x", "Forza Horizon 5");
        _matches[item.Id] = match;
        var art = (await Resolve(Resolver(), item)).Art;
        Assert.Equal(match == "gog:1" ? PickedCover : MsCover, Assert.Single(art.Cover));
        await Resolver(stores: false).ReloadAsync(item);
        Assert.Equal(0, _web.Count("storesearch"));
    }

    [Fact]
    public async Task Changing_the_match_never_shows_the_old_pictures()
    {
        var resolver = Resolver();
        await Resolve(resolver, Xbox);
        _matches[Xbox.Id] = "gog:1";
        Assert.Empty(resolver.ApplyCached([Xbox])[0].Art.Cover);
        Assert.Equal(PickedCover, Assert.Single((await Resolve(resolver, Xbox)).Art.Cover));
        _matches[Xbox.Id] = StoreMatches.None;
        Assert.Empty(resolver.ApplyCached([Xbox])[0].Art.Cover);
        _matches.Remove(Xbox.Id);
        Assert.Equal(MsCover, resolver.ApplyCached([Xbox])[0].Art.Cover[0]);
    }

    [Fact]
    public async Task Without_the_function_everything_is_as_before()
    {
        var art = (await Resolve(Resolver(stores: false), Xbox)).Art;
        Assert.All(art.Cover.Concat(art.Hero), u => Assert.Contains("steam", u));
        Assert.Contains("game:v2:forza horizon 5", File.ReadAllText(Path.Combine(_dir, "art.json")));
    }

    [Fact]
    public async Task An_older_line_by_name_does_not_keep_the_store_away()
    {
        await Resolve(Resolver(stores: false), Xbox);
        var resolver = Resolver();
        Assert.Equal(MsCover, (await Resolve(resolver, resolver.ApplyCached([Xbox])[0] with { Art = Artwork.Empty })).Art.Cover[0]);
    }

    [Fact]
    public async Task A_store_that_fails_leaves_no_line_and_the_others_go_on()
    {
        var resolver = Resolver();
        resolver.StorePicturesOf = (_, _) => throw new HttpRequestException("slow down", null, System.Net.HttpStatusCode.TooManyRequests);
        var other = TestWeb.Game("folder:y", "Forza Horizon 5");
        var result = (await resolver.ResolveAsync([Xbox, other]))!;
        Assert.Empty(result[0].Art.Cover);
        Assert.NotEmpty(result[1].Art.Cover);
        Assert.DoesNotContain("v3:ms", File.ReadAllText(Path.Combine(_dir, "art.json")));
    }

    // ----- the switches -----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_switched_off_store_is_not_asked_and_nothing_of_it_is_loaded(bool storeSwitch)
    {
        _web.Bytes("store-images.s-microsoft.com", ArtworkCacheTests.Png()).Redirect("akamaihd.net/moved", MsBanner);
        var images = new ArtworkCache(Path.Combine(_dir, "images"));
        var resolver = Resolver(images: images);
        if (storeSwitch) _off.Add("ms");
        else resolver.Online = false;

        await resolver.ResolveAsync([Xbox]);
        Assert.Empty(_asked);
        Assert.Equal(0, await resolver.DownloadMissingAsync([[MsCover], ["https://a.akamaihd.net/moved"]]));
        Assert.False(await resolver.CacheNowAsync(MsCover));
        Assert.Equal(0, _web.Count("store-images.s-microsoft.com"));
        Assert.False(images.RecentlyFailed(MsCover));

        _off.Clear();
        resolver.Online = true;
        Assert.True(await resolver.CacheNowAsync(MsCover));
    }

    [Fact]
    public async Task Switching_off_keeps_what_was_found()
    {
        var resolver = Resolver();
        await Resolve(resolver, Xbox);
        _off.Add("ms");
        Assert.Equal(MsCover, resolver.ApplyCached([Xbox])[0].Art.Cover[0]);
        await resolver.ReloadAsync(Xbox);
        Assert.Equal(MsCover, resolver.ApplyCached([Xbox])[0].Art.Cover[0]);
    }

    // ----- where the pictures come from -----

    private GameInfoService Service() => new(new StoreInfoService(_web.Client(), Path.Combine(_dir, "store.json")),
        new MicrosoftStore(_web.Client()), new GogStore(_web.Client()), new WikiSource(_web.Client()), Path.Combine(_dir, GameInfoService.CacheFileName))
    {
        Lookup = i => StoreMatches.Of(i, new ItemOverride { StoreMatch = _matches.GetValueOrDefault(i.Id) }, i.Name)
    };

    [Fact]
    public async Task The_game_info_service_gives_the_pictures_of_the_entrys_store()
    {
        _web.Json("products/lookup?", TestWeb.Fixture("ms-package")).Json("v2/games/1423049311", TestWeb.Fixture("gog-game"));
        var service = Service();
        Assert.EndsWith("test-forza-poster?w=600&h=900", (await service.PicturesAsync(Xbox))!.Cover);
        Assert.Contains("/7bb8dc6f", (await service.PicturesAsync(TestWeb.Game("gog:1423049311", "Cyberpunk 2077")))!.Logo);
        Assert.Null(await service.PicturesAsync(TestWeb.Game("folder:x", "Forza Horizon 5")));
        Assert.Equal(0, _web.Count("storesearch"));
    }

    [Fact]
    public async Task A_cached_answer_without_picture_fields_stays_readable_and_an_edited_one_is_checked()
    {
        var file = Path.Combine(_dir, GameInfoService.CacheFileName);
        var now = DateTimeOffset.UtcNow.ToString("O");
        File.WriteAllText(file, $$"""
            { "ms|pfn:{{Pfn}}|de": { "Info": { "Description": "Old." }, "Checked": "{{now}}" } }
            """);
        Assert.Null(await Service().PicturesAsync(Xbox));
        Assert.Equal("Old.", Service().Cached(Xbox)!.Description);

        File.WriteAllText(file, $$"""
            { "ms|pfn:{{Pfn}}|de": { "Info": { "Cover": "https://example.org/a.jpg", "Banner": "{{PickedCover}}" }, "Checked": "{{now}}" } }
            """);
        Assert.Null(await Service().PicturesAsync(Xbox));
    }
}
