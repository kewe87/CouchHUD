using System.Text.Json;
using System.Text.RegularExpressions;
using CouchHud.Core.Parental;
using static CouchHud.Core.Library.SourceText;

namespace CouchHud.Core.Library;

/// <summary>
/// The Microsoft Store's catalog (public, not documented for other programs): by package family name (an installed Xbox game), by product
/// id, and its search. The German market answers German, the US market English; each answer carries the age ratings of many systems.
/// </summary>
public sealed partial class MicrosoftStore(HttpClient http)
{
    private const string Host = "displaycatalog.mp.microsoft.com";
    private static readonly string[] Hosts = [Host];

    public static bool IsProductId(string? text) => text is { Length: 12 } && text.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c));

    public static bool IsPackageFamilyName(string? text) => text is not null && PackageFamilyName().IsMatch(text);

    private static string Market(string language) => language == "en" ? "market=US&languages=en-US" : "market=DE&languages=de-DE";

    internal async Task<SourceInfo?> ByPackageAsync(string pfn, string language, CancellationToken ct)
    {
        if (!IsPackageFamilyName(pfn)) return null;
        // Without fieldsTemplate=details the lookup names neither the package nor a rating.
        var url = $"https://{Host}/v7.0/products/lookup?alternateId=PackageFamilyName&value={Uri.EscapeDataString(pfn)}&{Market(language)}&fieldsTemplate=details";
        using var doc = await SourceHttp.GetJsonAsync(http, url, Hosts, SourceHttp.MaxBytes, ct);
        return ParsePackage(doc!.RootElement, pfn, language);
    }

    internal async Task<SourceInfo?> ByIdAsync(string productId, string language, CancellationToken ct)
    {
        if (!IsProductId(productId)) return null;
        var url = $"https://{Host}/v7.0/products?bigIds={productId}&{Market(language)}&fieldsTemplate=details";
        using var doc = await SourceHttp.GetJsonAsync(http, url, Hosts, SourceHttp.MaxBytes, ct);
        return ParseProduct(doc!.RootElement, productId, language);
    }

    /// <summary>The store's search over games, for "choose a store entry".</summary>
    public async Task<IReadOnlyList<StoreCandidate>> SearchAsync(string query, CancellationToken ct = default)
    {
        var url = $"https://{Host}/v7.0/productFamilies/autosuggest?market=DE&languages=de-DE&query={Uri.EscapeDataString(StoreMatches.CheckQuery(query))}&productFamilyNames=Games";
        using var doc = await SourceHttp.GetJsonAsync(http, url, Hosts, SteamStore.MaxSearchBytes, ct);
        var result = new List<StoreCandidate>();
        foreach (var product in Items(doc!.RootElement, "Results").SelectMany(f => Items(f, "Products")))
        {
            var id = Str(product, "ProductId");
            var name = InfoOverrides.Clip(Plain(Str(product, "Title")), StoreMatches.MaxQueryLength);
            if (Str(product, "Type") != "Game" || !IsProductId(id) || name is null || result.Any(c => c.AppId == id)) continue;
            var icon = Absolute(Str(product, "Icon"));
            result.Add(new StoreCandidate(id!, name, icon is not null && ArtworkSources.IsAllowed(icon) ? icon : null, StoreMatches.Microsoft));
            if (result.Count == StoreMatches.MaxResults) break;
        }
        return result;
    }

    /// <summary>Only products that name the asked package themselves count (null when none does).</summary>
    internal static SourceInfo? ParsePackage(JsonElement root, string pfn, string language) =>
        Parse(root, language, p => string.Equals(Str(Get(p, "Properties"), "PackageFamilyName"), pfn, StringComparison.OrdinalIgnoreCase));

    internal static SourceInfo? ParseProduct(JsonElement root, string productId, string language) =>
        Parse(root, language, p => string.Equals(Str(p, "ProductId"), productId, StringComparison.OrdinalIgnoreCase));

    private static SourceInfo? Parse(JsonElement root, string language, Func<JsonElement, bool> isIt)
    {
        if (Get(root, "Products") is not { ValueKind: JsonValueKind.Array } products) throw new JsonException("no product list");
        var matching = products.EnumerateArray().Where(isIt).ToList();
        if (matching.Count == 0) return null;
        // Texts of the first game; of the ratings the strictest of every matching product.
        var product = matching.Where(p => Str(p, "ProductKind") == "Game").DefaultIfEmpty(matching[0]).First();
        var ratings = matching.Select(Ratings).Aggregate(AgeRatings.Stricter);

        var texts = Items(product, "LocalizedProperties").FirstOrDefault();
        JsonElement? localized = texts.ValueKind == JsonValueKind.Object ? texts : null;
        var categories = Items(Get(product, "Properties"), "Categories").Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString());
        return new SourceInfo(
            Description(Str(localized, "ProductDescription")) ?? Description(Str(localized, "ShortDescription")),
            List([Str(localized, "DeveloperName")]),
            List([Str(localized, "PublisherName")]),
            Items(product, "MarketProperties").Select(m => Date(Str(m, "OriginalReleaseDate"), language)).FirstOrDefault(d => d is not null),
            List(language == "en" ? categories : categories.Select(c => c is not null && German.TryGetValue(c, out var de) ? de : null)),
            Pictures(Items(localized, "Images").Where(i => Str(i, "ImagePurpose") == "Screenshot").Select(i => Absolute(Str(i, "Uri"))),
                h => h.Equals("store-images.s-microsoft.com", StringComparison.OrdinalIgnoreCase)))
        {
            Ratings = ratings,
            StoreId = IsProductId(Str(product, "ProductId")) ? Str(product, "ProductId") : null,
            // The store scales by parameter; the originals are far larger than a tile or a banner needs (3840x2160).
            Cover = Picture(localized, "Poster", 600, 900),
            Banner = Picture(localized, "SuperHeroArt", 1920, 1080) ?? Picture(localized, "TitledHeroArt", 1920, 1080)
        };
    }

    /// <summary>The first picture of a purpose on the store's picture host, asked for in the given size.</summary>
    private static string? Picture(JsonElement? localized, string purpose, int width, int height) =>
        Pictures(Items(localized, "Images").Where(i => Str(i, "ImagePurpose") == purpose).Select(i => Absolute(Str(i, "Uri"))),
                h => ArtworkSources.StoreOfHost(h) == StoreMatches.Microsoft)
            .Select(u => $"{u}{(u.Contains('?') ? '&' : '?')}w={width}&h={height}")
            .FirstOrDefault();

    /// <summary>Picture addresses come without a scheme ("//store-images…").</summary>
    private static string? Absolute(string? url) => url is not null && url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;

    /// <summary>"MarketProperties[].ContentRatings[]": { "RatingSystem": "USK", "RatingId": "USK:16" }; of one system the strictest.</summary>
    internal static IReadOnlyDictionary<string, int> Ratings(JsonElement product)
    {
        var result = new Dictionary<string, int>();
        foreach (var entry in Items(product, "MarketProperties").SelectMany(m => Items(m, "ContentRatings")))
        {
            var name = Str(entry, "RatingSystem")?.ToUpperInvariant();
            var system = name switch
            {
                "USK" => AgeRatings.Usk,
                "PEGI" => AgeRatings.Pegi,
                "ESRB" => AgeRatings.Esrb,
                "CERO" => AgeRatings.Cero,
                "DJCTQ" => AgeRatings.ClassInd,
                _ => null
            };
            if (system is null) continue;
            var id = Str(entry, "RatingId");
            int? age = AgeRatings.Malformed;
            if (id is not null && id.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
            {
                var code = id[(name!.Length + 1)..];
                if (system == AgeRatings.Esrb && code.Equals("E10Plus", StringComparison.OrdinalIgnoreCase)) code = "E10";
                age = AgeRatings.ParseText(system, code);
            }
            if (age is not { } a) continue;
            result[system] = result.TryGetValue(system, out var before)
                ? before == AgeRatings.Malformed || a == AgeRatings.Malformed ? AgeRatings.Malformed : Math.Max(before, a)
                : a;
        }
        return result;
    }

    /// <summary>The store's category names are English in every market; a category without a translation is left out in German.</summary>
    private static readonly Dictionary<string, string> German = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Action & adventure"] = "Action & Abenteuer",
        ["Card & board"] = "Karten- und Brettspiele",
        ["Card + board"] = "Karten- und Brettspiele",
        ["Casino"] = "Casino",
        ["Classics"] = "Klassiker",
        ["Educational"] = "Lernspiele",
        ["Family & kids"] = "Familie & Kinder",
        ["Fighting"] = "Kampfspiele",
        ["Music"] = "Musik",
        ["Platformer"] = "Jump 'n' Run",
        ["Puzzle & trivia"] = "Rätsel & Quiz",
        ["Racing & flying"] = "Rennen & Fliegen",
        ["Role playing"] = "Rollenspiel",
        ["Shooter"] = "Shooter",
        ["Simulation"] = "Simulation",
        ["Sports"] = "Sport",
        ["Strategy"] = "Strategie",
        ["Word"] = "Wortspiele"
    };

    [GeneratedRegex(@"\A[A-Za-z0-9.-]{1,50}_[a-z0-9]{13}\z")]
    private static partial Regex PackageFamilyName();
}
