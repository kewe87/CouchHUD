using System.Globalization;
using System.Text.Json;
using CouchHud.Core.Parental;
using static CouchHud.Core.Library.SourceText;

namespace CouchHud.Core.Library;

/// <summary>GOG's public catalog (not documented for other programs): a game by its id and the search.</summary>
public sealed class GogStore(HttpClient http)
{
    private static readonly string[] Hosts = ["api.gog.com", "catalog.gog.com"];

    /// <summary>A GOG product id: digits, no leading zero, fits a long.</summary>
    public static bool IsId(string? text) =>
        text is { Length: > 0 and <= 19 } && text[0] != '0' && text.All(char.IsAsciiDigit)
        && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    internal async Task<SourceInfo?> ByIdAsync(string id, string language, CancellationToken ct)
    {
        if (!IsId(id)) return null;
        var url = $"https://api.gog.com/v2/games/{id}?locale={(language == "en" ? "en-US" : "de-DE")}";
        using var doc = await SourceHttp.GetJsonAsync(http, url, Hosts, SourceHttp.MaxBytes, ct, missingIsNull: true);
        return doc is null ? null : Parse(doc.RootElement, id, language);
    }

    /// <summary>GOG's search, for "choose a store entry": games and packs that are really sold.</summary>
    public async Task<IReadOnlyList<StoreCandidate>> SearchAsync(string query, CancellationToken ct = default)
    {
        var url = $"https://catalog.gog.com/v1/catalog?query=like:{Uri.EscapeDataString(StoreMatches.CheckQuery(query))}&countryCode=DE&locale=de-DE";
        using var doc = await SourceHttp.GetJsonAsync(http, url, Hosts, SteamStore.MaxSearchBytes, ct);
        var result = new List<StoreCandidate>();
        foreach (var product in Items(doc!.RootElement, "products"))
        {
            var id = Str(product, "id");
            var name = InfoOverrides.Clip(Plain(Str(product, "title")), StoreMatches.MaxQueryLength);
            // Entries without a real GOG page: made-up 17 digit ids and no date they came to the store.
            if (!IsId(id) || id!.Length >= 17 || string.IsNullOrWhiteSpace(Str(product, "storeReleaseDate")) || name is null) continue;
            if (Str(product, "productType") is not ("game" or "pack") || result.Any(c => c.AppId == id)) continue;
            var thumb = Str(product, "coverHorizontal");
            result.Add(new StoreCandidate(id, name, thumb is not null && ArtworkSources.IsAllowed(thumb) ? thumb : null, StoreMatches.Gog));
            if (result.Count == StoreMatches.MaxResults) break;
        }
        return result;
    }

    /// <summary>Null when the answer is for another game.</summary>
    internal static SourceInfo? Parse(JsonElement root, string id, string language)
    {
        var embedded = Get(root, "_embedded");
        if (Get(Get(embedded, "product"), "id") is not { } answered) throw new JsonException("no product in the answer");
        if (answered.GetRawText().Trim('"') != id) return null;

        var product = Get(embedded, "product");
        static IEnumerable<string?> Names(JsonElement? e, string list) => Items(e, list).Select(x => Str(x, "name"));
        var links = Get(root, "_links");
        string? Picture(string name) => Pictures([Str(Get(links, name), "href")], h => ArtworkSources.StoreOfHost(h) == StoreMatches.Gog).FirstOrDefault();
        return new SourceInfo(
            Description(Str(root, "description")),
            List(Names(embedded, "developers")),
            List(Names(embedded, "publishers")),
            Date(Str(product, "globalReleaseDate") ?? Str(product, "gogReleaseDate"), language),
            List(Names(embedded, "tags")),
            Pictures(Items(embedded, "screenshots").Select(s => Str(Get(Get(s, "_links"), "self"), "href")?.Replace("{formatter}", "1600", StringComparison.Ordinal)),
                h => h.EndsWith(".gog-statics.com", StringComparison.OrdinalIgnoreCase)))
        {
            Ratings = Ratings(embedded),
            StoreId = id,
            // Measured: boxArtImage is the upright cover (342x482), galaxyBackgroundImage the wide one (2560x683).
            Cover = Picture("boxArtImage"),
            Banner = Picture("galaxyBackgroundImage") ?? Picture("backgroundImage"),
            Logo = Picture("logo")
        };
    }

    /// <summary>"uskRating": { "ageRating": 18 }: GOG gives every system's rating as an age in years (ESRB M is 17).</summary>
    private static IReadOnlyDictionary<string, int> Ratings(JsonElement? embedded)
    {
        var result = new Dictionary<string, int>();
        foreach (var (key, system) in new[] { ("uskRating", AgeRatings.Usk), ("pegiRating", AgeRatings.Pegi), ("esrbRating", AgeRatings.Esrb), ("brRating", AgeRatings.ClassInd) })
        {
            if (Get(embedded, key) is not { } entry || entry.ValueKind == JsonValueKind.Null) continue;
            var age = Get(entry, "ageRating");
            result[system] = age is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var years) && years >= 0
                ? Math.Min(years, AgeRatings.MaxAge)
                : AgeRatings.Malformed;
        }
        return result;
    }
}
