using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using CouchHud.Core.Net;

namespace CouchHud.Core.Library;

/// <summary>
/// What one of the sources next to Steam (Microsoft Store, GOG, Wikipedia) says about a game, as it is cached. Texts are already cleaned
/// and bounded; a field a source does not have is null or empty.
/// </summary>
public sealed record SourceInfo(
    string? Description,
    IReadOnlyList<string>? Developers,
    IReadOnlyList<string>? Publishers,
    string? ReleaseDate,
    IReadOnlyList<string>? Genres,
    IReadOnlyList<string>? Screenshots)
{
    /// <summary>Age ratings by system as in <see cref="CouchHud.Core.Parental.AgeRatings"/> (-1 unreadable); null or empty: none given.</summary>
    public IReadOnlyDictionary<string, int>? Ratings { get; init; }

    /// <summary>The store's id of the entry (Microsoft's product id: what Wikidata is asked with).</summary>
    public string? StoreId { get; init; }

    /// <summary>The article the description comes from (Wikipedia only).</summary>
    public string? Url { get; init; }

    /// <summary>The store's pictures (addresses on its own picture hosts): the upright cover, the wide banner, a clear logo.</summary>
    public string? Cover { get; init; }

    public string? Banner { get; init; }

    public string? Logo { get; init; }
}

/// <summary>The pictures a store has for an entry (<see cref="ArtworkResolver.StorePicturesOf"/>).</summary>
public sealed record StorePictures(string? Cover, string? Banner, string? Logo = null);

/// <summary>The clients of the sources next to Steam.</summary>
public static class GameSources
{
    /// <summary>
    /// A client for <see cref="NetService.MicrosoftStore"/>, <see cref="NetService.Gog"/> or <see cref="NetService.Wikipedia"/>: through the
    /// gate, to public addresses only (<see cref="SafeNet"/>), polite on its own (a pause at one source never slows another) and without
    /// following redirects, which the source does itself and only within its own hosts.
    /// </summary>
    public static HttpClient CreateClient(NetService service, NetPolicy policy) =>
        NetGate.CreateClient(service, policy, TimeSpan.FromSeconds(10), SafeNet.CreateHandler(), polite: true, followRedirects: false);
}

internal static class SourceHttp
{
    public const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxRedirects = 3;

    /// <summary>
    /// GET of a JSON answer read up to <paramref name="maxBytes"/>, over https and only from <paramref name="hosts"/> (redirects too).
    /// Null only for a 404 with <paramref name="missingIsNull"/>.
    /// </summary>
    public static async Task<JsonDocument?> GetJsonAsync(HttpClient http, string url, IReadOnlyList<string> hosts, int maxBytes,
        CancellationToken ct, bool missingIsNull = false)
    {
        var uri = new Uri(url);
        for (var hop = 0; ; hop++)
        {
            Check(uri, hosts);
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            // A client that follows redirects by itself must not have left the source either.
            if (response.RequestMessage?.RequestUri is { } answered) Check(answered, hosts);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                && response.Headers.Location is { } location && hop < MaxRedirects)
            {
                uri = new Uri(uri, location);
                continue;
            }
            if (missingIsNull && response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            return await SteamStore.ReadJsonAsync(response, maxBytes, ct);
        }
    }

    private static void Check(Uri uri, IReadOnlyList<string> hosts)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
            throw new HttpRequestException($"{uri.Host} is not this source's address");
    }
}

/// <summary>Cleaning and bounding of what a source says, and small JSON reading helpers that never throw on another shape.</summary>
internal static class SourceText
{
    public static JsonElement? Get(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) ? v : null;

    public static string? Str(JsonElement? e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static IReadOnlyList<JsonElement> Items(JsonElement? e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToList() : [];

    /// <summary>No control, direction or invisible formatting characters; line breaks and runs of spaces become one space.</summary>
    public static string? Plain(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var result = new StringBuilder(text.Length);
        var space = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                space = result.Length > 0;
                continue;
            }
            if (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format) continue;
            if (space) result.Append(' ');
            space = false;
            result.Append(rune.ToString());
        }
        return result.Length == 0 ? null : result.ToString();
    }

    /// <summary>A store's description: tags and entities out, cut at a sentence or a word when too long.</summary>
    public static string? Description(string? html) => Shorten(Plain(StoreInfoService.CleanText(html)), InfoOverrides.MaxDescription);

    public static string? Shorten(string? text, int max)
    {
        if (text is null || text.Length <= max) return text;
        var room = max - 1; // for the ellipsis
        var end = SentenceEnd(text, room);
        if (end < max / 2) end = text.LastIndexOf(' ', room);
        if (end <= 0) end = char.IsHighSurrogate(text[room - 1]) ? room - 1 : room;
        return text[..end].TrimEnd() + "…";
    }

    /// <summary>Wikipedia's text (CC BY-SA): as it is, or cut at the end of a sentence; with no sentence that fits, not at all.</summary>
    public static string? Sentences(string? text, int max)
    {
        if (text is null || text.Length <= max) return text;
        var end = SentenceEnd(text, max);
        return end > 0 ? text[..end] : null;
    }

    /// <summary>The length of the longest run of whole sentences within <paramref name="max"/>, 0 when there is none.</summary>
    private static int SentenceEnd(string text, int max)
    {
        for (var i = Math.Min(max, text.Length) - 1; i > 1; i--)
        {
            if (text[i] is not ('.' or '!' or '?')) continue;
            if (i + 2 < text.Length && !(text[i + 1] == ' ' && char.IsUpper(text[i + 2]))) continue;
            // Not the dot of a date ("17. September") or of an abbreviated word ("z. B. Äpfel").
            if (text[i] == '.' && (char.IsDigit(text[i - 1]) || text[i - 2] is ' ' or '.')) continue;
            return i + 1;
        }
        return 0;
    }

    public static IReadOnlyList<string> List(IEnumerable<string?> values) =>
        values.Select(v => InfoOverrides.Clip(Plain(v), InfoOverrides.MaxListEntry)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(InfoOverrides.MaxListEntries).ToList();

    /// <summary>A date as the detail page shows it ("9. Nov. 2021" / "Nov 9, 2021"); null for placeholders such as the year 9998.</summary>
    public static string? Date(DateOnly date, string language, int precision = 11)
    {
        if (date.Year is < 1970 or > 2099) return null;
        var culture = CultureInfo.GetCultureInfo(language == "en" ? "en-US" : "de-DE");
        var format = precision switch
        {
            <= 9 => "yyyy",
            10 => "MMM yyyy",
            _ => language == "en" ? "MMM d, yyyy" : "d. MMM yyyy"
        };
        return date.ToString(format, culture);
    }

    /// <summary>The date of an ISO time ("2021-11-09T00:00:00Z"), in the language's form.</summary>
    public static string? Date(string? iso, string language) =>
        iso is { Length: >= 10 } && DateOnly.TryParseExact(iso[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? Date(date, language)
            : null;

    /// <summary>Picture addresses: https, on the source's picture hosts, at most 8.</summary>
    public static IReadOnlyList<string> Pictures(IEnumerable<string?> urls, Func<string, bool> host) =>
        urls.Where(u => u is { Length: <= 2048 } && Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                && uri.IsDefaultPort && uri.UserInfo.Length == 0 && host(uri.Host))
            .Select(u => new Uri(u!).AbsoluteUri).Distinct().Take(8).ToList();
}
