using System.Globalization;
using System.Text.Json;
using static CouchHud.Core.Library.SourceText;

namespace CouchHud.Core.Library;

/// <summary>
/// Wikidata (developer, publisher, date, genres) and the summary of the Wikipedia article in the active language. The game is found by a
/// store id Wikidata knows, never by name. Age ratings are not read here.
/// </summary>
public sealed class WikiSource(HttpClient http)
{
    /// <summary>Wikidata's property "Steam application ID".</summary>
    internal const string SteamProperty = "P1733";

    /// <summary>Wikidata's property "Microsoft Store product ID" (lower case there).</summary>
    internal const string MicrosoftProperty = "P5885";

    private const string Api = "https://www.wikidata.org/w/api.php";
    private static readonly string[] Hosts = ["www.wikidata.org", "de.wikipedia.org", "en.wikipedia.org"];

    private sealed record Entity(IReadOnlyList<string> Developers, IReadOnlyList<string> Publishers, IReadOnlyList<string> Genres,
        string? ReleaseDate, string? Title);

    /// <summary>Null when Wikidata knows no game, or more than one, with that id.</summary>
    internal async Task<SourceInfo?> LookupAsync(string property, string value, string language, CancellationToken ct)
    {
        var wiki = language == "en" ? "en" : "de";
        string? id;
        using (var search = await GetAsync($"{Api}?action=query&list=search&srsearch=haswbstatement:{property}={Uri.EscapeDataString(value)}&format=json&srlimit=2", SteamStore.MaxSearchBytes, ct))
        {
            id = ParseSearch(search!.RootElement);
        }
        if (id is null) return null;

        Entity entity;
        using (var doc = await GetAsync($"{Api}?action=wbgetentities&ids={id}&props=claims|sitelinks|labels&languages=de|en&format=json", SourceHttp.MaxBytes, ct))
        {
            entity = ParseEntity(doc!.RootElement, id, wiki);
        }

        IReadOnlyDictionary<string, string> labels = new Dictionary<string, string>();
        var named = entity.Developers.Concat(entity.Publishers).Concat(entity.Genres).Distinct().ToList();
        if (named.Count > 0)
        {
            using var doc = await GetAsync($"{Api}?action=wbgetentities&ids={string.Join('|', named)}&props=labels&languages=de|en&format=json", SourceHttp.MaxBytes, ct);
            labels = ParseLabels(doc!.RootElement, wiki);
        }

        string? description = null, article = null;
        if (entity.Title is { } title)
        {
            var url = $"https://{wiki}.wikipedia.org/api/rest_v1/page/summary/{Uri.EscapeDataString(title.Replace(' ', '_'))}";
            using var doc = await SourceHttp.GetJsonAsync(http, url, Hosts, SourceHttp.MaxBytes, ct, missingIsNull: true);
            if (doc is not null) (description, article) = ParseSummary(doc.RootElement, wiki);
        }

        IReadOnlyList<string> Named(IReadOnlyList<string> ids) => List(ids.Select(i => labels.GetValueOrDefault(i)));
        return new SourceInfo(description, Named(entity.Developers), Named(entity.Publishers), entity.ReleaseDate, Named(entity.Genres), [])
        {
            Url = article
        };
    }

    private Task<JsonDocument?> GetAsync(string url, int maxBytes, CancellationToken ct) => SourceHttp.GetJsonAsync(http, url, Hosts, maxBytes, ct);

    private static bool IsItemId(string? text) => text is { Length: > 1 and <= 20 } && text[0] == 'Q' && text.Skip(1).All(char.IsAsciiDigit);

    /// <summary>The one item of the search; null when there is none or more than one (which game would it be).</summary>
    internal static string? ParseSearch(JsonElement root)
    {
        if (Get(Get(root, "query"), "search") is not { ValueKind: JsonValueKind.Array } hits) throw new JsonException("no search result");
        if (hits.GetArrayLength() != 1) return null;
        var id = Str(hits[0], "title");
        return IsItemId(id) ? id : null;
    }

    private static Entity ParseEntity(JsonElement root, string id, string wiki)
    {
        if (Get(Get(root, "entities"), id) is not { ValueKind: JsonValueKind.Object } entity) throw new JsonException("no entity in the answer");
        var claims = Get(entity, "claims");

        // Deprecated statements never; where a preferred one is marked, only it.
        IReadOnlyList<JsonElement?> Values(string property)
        {
            var all = Items(claims, property).Where(c => Str(c, "rank") != "deprecated").ToList();
            var preferred = all.Where(c => Str(c, "rank") == "preferred").ToList();
            return (preferred.Count > 0 ? preferred : all)
                .Select(c => Get(Get(Get(c, "mainsnak"), "datavalue"), "value")).Where(v => v is not null).ToList();
        }
        IReadOnlyList<string> Referenced(string property) =>
            Values(property).Select(v => Str(v, "id")).Where(IsItemId).Select(v => v!).Take(InfoOverrides.MaxListEntries).ToList();

        var dates = new List<(DateOnly Date, int Precision)>();
        foreach (var value in Values("P577"))
        {
            // "+2020-09-17T00:00:00Z", precision 11 day, 10 month, 9 year (month and day are then 00).
            var time = Str(value, "time");
            if (time is not { Length: >= 11 } || time[0] != '+') continue;
            if (Get(value, "precision") is not { ValueKind: JsonValueKind.Number } p || !p.TryGetInt32(out var precision) || precision < 9) continue;
            var day = time.Substring(1, 10).Replace("-00", "-01", StringComparison.Ordinal);
            if (DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) dates.Add((date, precision));
        }
        var release = dates.OrderBy(d => d.Date).Select(d => Date(d.Date, wiki, d.Precision)).FirstOrDefault(d => d is not null);

        var title = Str(Get(Get(entity, "sitelinks"), wiki + "wiki"), "title");
        return new Entity(Referenced("P178"), Referenced("P123"), Referenced("P136"), release,
            string.IsNullOrWhiteSpace(title) || title.Length > 300 ? null : title);
    }

    private static IReadOnlyDictionary<string, string> ParseLabels(JsonElement root, string wiki)
    {
        if (Get(root, "entities") is not { ValueKind: JsonValueKind.Object } entities) throw new JsonException("no labels in the answer");
        var result = new Dictionary<string, string>();
        foreach (var entity in entities.EnumerateObject())
        {
            var labels = Get(entity.Value, "labels");
            var label = Str(Get(labels, wiki), "value") ?? Str(Get(labels, wiki == "de" ? "en" : "de"), "value");
            if (label is not null) result[entity.Name] = label;
        }
        return result;
    }

    /// <summary>The article's summary with its address (CC BY-SA asks for it); nothing for a disambiguation page or a foreign address.</summary>
    internal static (string? Description, string? Url) ParseSummary(JsonElement root, string wiki)
    {
        if (Str(root, "type") != "standard") return (null, null);
        var text = Sentences(Plain(Str(root, "extract")), InfoOverrides.MaxDescription);
        var url = Str(Get(Get(root, "content_urls"), "desktop"), "page");
        return text is not null && url is { Length: <= 500 } && InfoOverrides.IsPlain(url)
               && url.StartsWith($"https://{wiki}.wikipedia.org/", StringComparison.Ordinal)
            ? (text, url)
            : (null, null);
    }
}
