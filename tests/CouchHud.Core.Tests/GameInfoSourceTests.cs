using System.Text.Json;
using CouchHud.Core.Library;
using CouchHud.Core.Parental;

namespace CouchHud.Core.Tests;

/// <summary>The sources next to Steam: what is read from a real (shortened) answer, and what is refused.</summary>
public sealed class GameInfoSourceTests
{
    private const string Forza = "Microsoft.624F8B84B80_8wekyb3d8bbwe";

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    // ----- Microsoft -----

    [Fact]
    public void Microsoft_reads_a_package_answer()
    {
        var info = MicrosoftStore.ParsePackage(Json(TestWeb.Fixture("ms-package")), Forza, "de")!;
        Assert.StartsWith("Ihr ultimatives Horizon-Abenteuer", info.Description);
        Assert.Equal(["Playground Games"], info.Developers!);
        Assert.Equal(["Xbox Game Studios"], info.Publishers!);
        Assert.Equal("9. Nov. 2021", info.ReleaseDate);
        Assert.Equal(["Rennen & Fliegen"], info.Genres!);
        Assert.StartsWith("https://store-images.s-microsoft.com/image/apps.12298.", Assert.Single(info.Screenshots!));
        Assert.Equal("9NNX1VVR3KNQ", info.StoreId);
        Assert.Equal(
            new Dictionary<string, int> { ["cero"] = 12, ["esrb"] = 6, ["usk"] = 6, ["dejus"] = 0, ["pegi"] = 3 },
            info.Ratings!);
    }

    [Fact]
    public void Microsoft_reads_a_product_answer_and_keeps_english_categories()
    {
        var info = MicrosoftStore.ParseProduct(Json(TestWeb.Fixture("ms-product")), "9PP5G1F0C2B6", "en")!;
        Assert.Equal(["Shooter"], info.Genres!);
        Assert.Equal("Nov 15, 2021", info.ReleaseDate);
        Assert.Equal(16, info.Ratings!["usk"]);
        Assert.Equal(13, info.Ratings["esrb"]);
        Assert.Equal(17, info.Ratings["cero"]);
        Assert.Equal(14, info.Ratings["dejus"]);
        Assert.DoesNotContain("\n", info.Description);
        Assert.Null(MicrosoftStore.ParseProduct(Json(TestWeb.Fixture("ms-product")), "9NNX1VVR3KNQ", "en"));
    }

    [Fact]
    public void A_product_that_does_not_name_the_asked_package_is_no_hit()
    {
        var root = Json(TestWeb.Fixture("ms-package"));
        Assert.Null(MicrosoftStore.ParsePackage(root, "Microsoft.254428597CFE2_8wekyb3d8bbwe", "de"));
        Assert.NotNull(MicrosoftStore.ParsePackage(root, Forza.ToUpperInvariant(), "de"));
        // The reduced answer (without fieldsTemplate=details) names no package at all.
        Assert.Null(MicrosoftStore.ParsePackage(Json("""{ "Products": [ { "ProductId": "9NNX1VVR3KNQ" } ] }"""), Forza, "de"));
        Assert.Throws<JsonException>(() => MicrosoftStore.ParsePackage(Json("""{ "error": "x" }"""), Forza, "de"));
    }

    [Theory]
    [InlineData("""{ "RatingSystem": "ESRB", "RatingId": "ESRB:E10" }""", "esrb", 10)]
    [InlineData("""{ "RatingSystem": "ESRB", "RatingId": "ESRB:E10+" }""", "esrb", 10)]
    [InlineData("""{ "RatingSystem": "ESRB", "RatingId": "ESRB:E10Plus" }""", "esrb", 10)]
    [InlineData("""{ "RatingSystem": "ESRB", "RatingId": "ESRB:Everyone" }""", "esrb", AgeRatings.Malformed)]
    [InlineData("""{ "RatingSystem": "USK", "RatingId": "PEGI:12" }""", "usk", AgeRatings.Malformed)]
    [InlineData("""{ "RatingSystem": "USK", "RatingId": "16" }""", "usk", AgeRatings.Malformed)]
    [InlineData("""{ "RatingSystem": "PEGI" }""", "pegi", AgeRatings.Malformed)]
    [InlineData("""{ "RatingSystem": "USK", "RatingId": "USK:12" }, { "RatingSystem": "USK", "RatingId": "USK:16" }, { "RatingSystem": "USK", "RatingId": "USK:6" }""", "usk", 16)]
    [InlineData("""{ "RatingSystem": "USK", "RatingId": "USK:12" }, { "RatingSystem": "USK", "RatingId": "USK:soon" }""", "usk", AgeRatings.Malformed)]
    public void Microsoft_ratings_are_read_strictly(string entries, string system, int age)
    {
        var ratings = MicrosoftStore.Ratings(Json($$"""{ "MarketProperties": [ { "ContentRatings": [ {{entries}} ] } ] }"""));
        Assert.Equal(new Dictionary<string, int> { [system] = age }, ratings);
    }

    [Fact]
    public void Pending_ratings_and_unknown_systems_say_nothing()
    {
        var ratings = MicrosoftStore.Ratings(Json("""
            { "MarketProperties": [ { "ContentRatings": [ { "RatingSystem": "ESRB", "RatingId": "ESRB:RP" }, { "RatingSystem": "IARC", "RatingId": "IARC:18" } ] } ] }
            """));
        Assert.Empty(ratings);
    }

    [Fact]
    public void Several_products_of_one_package_give_the_first_games_texts_and_the_strictest_rating()
    {
        var info = MicrosoftStore.ParsePackage(Json($$"""
            { "Products": [
              { "ProductId": "AAAAAAAAAAAA", "ProductKind": "Application", "Properties": { "PackageFamilyName": "{{Forza}}" },
                "LocalizedProperties": [ { "ProductDescription": "App" } ],
                "MarketProperties": [ { "ContentRatings": [ { "RatingSystem": "USK", "RatingId": "USK:12" } ] } ] },
              { "ProductId": "BBBBBBBBBBBB", "ProductKind": "Game", "Properties": { "PackageFamilyName": "{{Forza}}" },
                "LocalizedProperties": [ { "ProductDescription": "Game" } ],
                "MarketProperties": [ { "ContentRatings": [ { "RatingSystem": "PEGI", "RatingId": "PEGI:16" } ] } ] },
              { "ProductId": "CCCCCCCCCCCC", "ProductKind": "Game", "Properties": { "PackageFamilyName": "Other.Package_8wekyb3d8bbwe" },
                "MarketProperties": [ { "ContentRatings": [ { "RatingSystem": "USK", "RatingId": "USK:18" } ] } ] } ] }
            """), Forza, "de")!;
        Assert.Equal("Game", info.Description);
        Assert.Equal("BBBBBBBBBBBB", info.StoreId);
        // USK 12 of one product must not let the other one's PEGI 16 count as 12.
        Assert.Equal(16, AgeRatings.Effective(info.Ratings!, null, "usk")!.Age);
        Assert.Equal(16, AgeRatings.Effective(info.Ratings!, null, "pegi")!.Age);
    }

    [Fact]
    public async Task A_long_description_is_cut_at_a_sentence_and_texts_and_pictures_are_bounded()
    {
        var sentence = "Am 17. September beginnt z. B. das Abenteuer. ";
        var web = new TestWeb().Json("products?bigIds=", $$"""
            { "Products": [ { "ProductId": "9PP5G1F0C2B6",
              "Properties": { "Categories": [ "Shooter", "Something new" ] },
              "LocalizedProperties": [ { "ProductDescription": "<b>{{string.Concat(Enumerable.Repeat(sentence, 40))}}</b>",
                "DeveloperName": "{{new string('d', 200)}}\u202E", "PublisherName": "A\u0007B",
                "Images": [ { "ImagePurpose": "Screenshot", "Uri": "//evil.example/x.png" },
                            { "ImagePurpose": "Screenshot", "Uri": "http://store-images.s-microsoft.com/x.png" },
                            { "ImagePurpose": "Screenshot", "Uri": "//store-images.s-microsoft.com.evil.example/x.png" } ] } ] } ] }
            """);
        var info = (await new MicrosoftStore(web.Client()).ByIdAsync("9PP5G1F0C2B6", "de", default))!;
        Assert.True(info.Description!.Length <= InfoOverrides.MaxDescription);
        Assert.EndsWith("das Abenteuer.…", info.Description);
        Assert.Equal(InfoOverrides.MaxListEntry, Assert.Single(info.Developers!).Length);
        Assert.Equal(["AB"], info.Publishers!);
        Assert.Equal(["Shooter"], info.Genres!); // an untranslated category is left out in German
        Assert.Empty(info.Screenshots!);
    }

    [Fact]
    public async Task Only_a_well_formed_package_name_or_id_is_ever_asked()
    {
        var web = new TestWeb();
        var store = new MicrosoftStore(web.Client());
        foreach (var bad in new[] { "x", "a_b", "Name_8WEKYB3D8BBWE", "a&b=c_8wekyb3d8bbwe", new string('a', 51) + "_8wekyb3d8bbwe", Forza + "\n" })
            Assert.Null(await store.ByPackageAsync(bad, "de", default));
        Assert.Null(await store.ByIdAsync("9pp5g1f0c2b6", "de", default));
        Assert.Empty(web.Requests);

        web.Json("products/lookup?", TestWeb.Fixture("ms-package"));
        Assert.NotNull(await store.ByPackageAsync(Forza, "en", default));
        var url = Assert.Single(web.Requests);
        Assert.StartsWith("https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?alternateId=PackageFamilyName&value=" + Forza, url);
        Assert.Contains("market=US&languages=en-US&fieldsTemplate=details", url);
    }

    [Fact]
    public async Task The_microsoft_search_lists_games()
    {
        var web = new TestWeb().Json("autosuggest", TestWeb.Fixture("ms-search"));
        var hits = await new MicrosoftStore(web.Client()).SearchAsync("Halo");
        Assert.Equal(["9NP1P1WFS0LB", "9PP5G1F0C2B6", "9NTM9HXNLSZX"], hits.Select(h => h.AppId));
        Assert.All(hits, h => Assert.Equal("ms", h.Source));
        Assert.Equal("ms:9NP1P1WFS0LB", hits[0].Match);
        await Assert.ThrowsAsync<ArgumentException>(() => new MicrosoftStore(web.Client()).SearchAsync("a\nb"));
        Assert.Single(web.Requests);
    }

    // ----- GOG -----

    [Fact]
    public void Gog_reads_a_game_and_a_pack()
    {
        var game = GogStore.Parse(Json(TestWeb.Fixture("gog-game")), "1423049311", "de")!;
        Assert.StartsWith("Cyberpunk 2077 ist ein Open-World", game.Description);
        Assert.Equal(["CD PROJEKT RED"], game.Developers!);
        Assert.Equal("7. Dez. 2020", game.ReleaseDate);
        Assert.Empty(game.Genres!);
        Assert.Equal(new Dictionary<string, int> { ["dejus"] = 18 }, game.Ratings!);
        Assert.Equal(2, game.Screenshots!.Count);
        Assert.EndsWith("_1600.jpg", game.Screenshots[0]);

        var pack = GogStore.Parse(Json(TestWeb.Fixture("gog-pack")), "2093619782", "de")!;
        Assert.Equal(["Rollenspiel", "Action", "Science-Fiction"], pack.Genres!);
        // ESRB as an age in years, GOG's own rating is no system.
        Assert.Equal(new Dictionary<string, int> { ["usk"] = 18, ["pegi"] = 18, ["esrb"] = 17, ["dejus"] = 18 }, pack.Ratings!);
        Assert.Null(GogStore.Parse(Json(TestWeb.Fixture("gog-pack")), "1423049311", "de"));
        Assert.Throws<JsonException>(() => GogStore.Parse(Json("""{ "message": "x" }"""), "1", "de"));
    }

    [Fact]
    public void Gog_keeps_an_unreadable_rating_as_unreadable()
    {
        var info = GogStore.Parse(Json("""{ "_embedded": { "product": { "id": 5 }, "uskRating": { "ageRating": "soon" }, "pegiRating": {}, "brRating": null } }"""), "5", "de")!;
        Assert.Equal(new Dictionary<string, int> { ["usk"] = AgeRatings.Malformed, ["pegi"] = AgeRatings.Malformed }, info.Ratings!);
    }

    [Fact]
    public async Task Gog_asks_by_id_and_a_404_is_no_game()
    {
        var web = new TestWeb();
        var store = new GogStore(web.Client());
        Assert.Null(await store.ByIdAsync("1423049311", "en", default));
        Assert.Equal("https://api.gog.com/v2/games/1423049311?locale=en-US", Assert.Single(web.Requests));
        Assert.Null(await store.ByIdAsync("../x", "de", default));
        Assert.Null(await store.ByIdAsync("0123", "de", default));
        Assert.Single(web.Requests);
    }

    [Fact]
    public async Task The_gog_search_drops_add_ons_and_entries_that_are_not_really_sold()
    {
        var web = new TestWeb().Json("catalog.gog.com/v1/catalog", TestWeb.Fixture("gog-search"));
        var hits = await new GogStore(web.Client()).SearchAsync("Cyberpunk");
        Assert.Equal(["2093619782", "1207658995"], hits.Select(h => h.AppId));
        Assert.Equal("gog:2093619782", hits[0].Match);
        Assert.Contains("query=like:Cyberpunk&countryCode=DE&locale=de-DE", web.Requests[0]);

        web.Json("catalog.gog.com/v1/catalog", """{ "products": [ { "id": "12345678901234567", "title": "Fake", "productType": "game", "storeReleaseDate": "2020.01.01" } ] }""");
        Assert.Empty(await new GogStore(web.Client()).SearchAsync("Fake"));
    }

    // ----- Wikidata and Wikipedia -----

    private static TestWeb WikiWeb() => new TestWeb()
        .Json("list=search", TestWeb.Fixture("wikidata-search"))
        .Json("ids=Q59756366&", TestWeb.Fixture("wikidata-entity"))
        .Json("props=labels&", TestWeb.Fixture("wikidata-labels"))
        .Json("de.wikipedia.org/api/rest_v1/page/summary/", TestWeb.Fixture("wikipedia-summary"));

    [Fact]
    public async Task Wikidata_and_wikipedia_are_read_by_the_stores_id()
    {
        var web = WikiWeb();
        var info = (await new WikiSource(web.Client()).LookupAsync(WikiSource.SteamProperty, "1145360", "de", default))!;
        Assert.StartsWith("Hades ist ein Computerspiel", info.Description);
        Assert.Equal("https://de.wikipedia.org/wiki/Hades_(Computerspiel)", info.Url);
        Assert.Equal(["Supergiant Games"], info.Developers!);
        Assert.Equal("17. Sept. 2020", info.ReleaseDate); // the preferred statement
        Assert.Equal(["Action-Rollenspiel", "roguelite", "Rogue-like"], info.Genres!);
        Assert.Null(info.Ratings);
        Assert.Contains("haswbstatement:P1733=1145360", web.Requests[0]);
    }

    [Theory]
    [InlineData("""{ "query": { "search": [ { "title": "Q1" }, { "title": "Q2" } ] } }""")]
    [InlineData("""{ "query": { "search": [] } }""")]
    [InlineData("""{ "query": { "search": [ { "title": "Property:P1" } ] } }""")]
    public async Task An_ambiguous_or_missing_wikidata_hit_is_no_hit(string search)
    {
        var web = WikiWeb().Json("list=search", search);
        Assert.Null(await new WikiSource(web.Client()).LookupAsync(WikiSource.SteamProperty, "1145360", "de", default));
        Assert.Single(web.Requests);
    }

    [Theory]
    [InlineData("""{ "type": "disambiguation", "extract": "x.", "content_urls": { "desktop": { "page": "https://de.wikipedia.org/wiki/X" } } }""")]
    [InlineData("""{ "type": "standard", "extract": "x.", "content_urls": { "desktop": { "page": "https://evil.example/wiki/X" } } }""")]
    [InlineData("""{ "type": "standard", "extract": "x.", "content_urls": { "desktop": { "page": "http://de.wikipedia.org/wiki/X" } } }""")]
    [InlineData("""{ "type": "standard", "extract": "x." }""")]
    public async Task A_summary_without_a_proper_article_gives_no_text(string summary)
    {
        var web = WikiWeb().Json("de.wikipedia.org/api/rest_v1/page/summary/", summary);
        var info = (await new WikiSource(web.Client()).LookupAsync(WikiSource.SteamProperty, "1145360", "de", default))!;
        Assert.Null(info.Description);
        Assert.Null(info.Url);
        Assert.Equal(["Supergiant Games"], info.Developers!);
    }

    [Fact]
    public void Wikipedias_text_is_unchanged_or_cut_at_a_sentence_end_only()
    {
        const string text = "Erster Satz am 17. September. Zweiter Satz, z. B. Kurz. Dritter Satz.";
        Assert.Equal(text, SourceText.Sentences(text, 100));
        Assert.Equal("Erster Satz am 17. September.", SourceText.Sentences(text, 40));
        Assert.Null(SourceText.Sentences(text, 20));
    }

    // ----- every source: broken, too large, elsewhere -----

    private static Task Ask(string source, TestWeb web) => source switch
    {
        "ms" => new MicrosoftStore(web.Client()).ByIdAsync("9PP5G1F0C2B6", "de", default),
        "gog" => new GogStore(web.Client()).ByIdAsync("1423049311", "de", default),
        _ => new WikiSource(web.Client()).LookupAsync(WikiSource.SteamProperty, "1145360", "de", default)
    };

    [Theory]
    [InlineData("ms")]
    [InlineData("gog")]
    [InlineData("wiki")]
    public async Task Broken_json_is_an_error(string source)
    {
        var web = new TestWeb().Json("https://", "<html>busy</html>");
        await Assert.ThrowsAnyAsync<JsonException>(() => Ask(source, web));
    }

    [Theory]
    [InlineData("ms", SourceHttp.MaxBytes)]
    [InlineData("gog", SourceHttp.MaxBytes)]
    [InlineData("wiki", SteamStore.MaxSearchBytes)]
    public async Task An_answer_that_is_too_large_is_refused(string source, int limit)
    {
        var web = new TestWeb().Json("https://", "{\"pad\":\"" + new string('x', limit) + "\"}");
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Ask(source, web));
        Assert.Contains("too large", ex.Message);
    }

    [Theory]
    [InlineData("https://evil.example/x")]
    [InlineData("http://api.gog.com/v2/games/1423049311")]
    [InlineData("https://api.gog.com:8443/x")]
    [InlineData("https://displaycatalog.mp.microsoft.com/x")]
    public async Task A_redirect_out_of_the_source_is_refused(string target)
    {
        var web = new TestWeb().Redirect("v2/games/1423049311?", target);
        await Assert.ThrowsAsync<HttpRequestException>(() => new GogStore(web.Client()).ByIdAsync("1423049311", "de", default));
        Assert.Single(web.Requests);
    }

    [Fact]
    public async Task A_redirect_inside_the_source_is_followed_a_few_times_only()
    {
        var web = new TestWeb()
            .Redirect("v2/games/1423049311?", "https://api.gog.com/v2/moved")
            .Json("v2/moved", TestWeb.Fixture("gog-game"));
        Assert.NotNull(await new GogStore(web.Client()).ByIdAsync("1423049311", "de", default));

        var loop = new TestWeb().Redirect("api.gog.com", "/again");
        await Assert.ThrowsAsync<HttpRequestException>(() => new GogStore(loop.Client()).ByIdAsync("1423049311", "de", default));
        Assert.Equal(4, loop.Requests.Count);
    }
}
