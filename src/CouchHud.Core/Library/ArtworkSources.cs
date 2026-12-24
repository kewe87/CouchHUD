namespace CouchHud.Core.Library;

/// <summary>
/// Where artwork may be downloaded from: the hosts of Steam, Epic and SteamGridDB (and their CDNs), and the picture hosts of the
/// Microsoft Store and GOG.
/// Addresses come from catalog files of other programs and from web services, so the host is checked before
/// anything is requested and again for every redirect. Other https addresses (typed in by the user) are not
/// downloaded; the UI loads those directly.
/// </summary>
public static class ArtworkSources
{
    private static readonly string[] Suffixes =
    [
        "steamstatic.com", "steampowered.com", "akamaihd.net",   // Steam and its CDN
        "steamgriddb.com",                                       // cdn2.steamgriddb.com and friends
        "epicgames.com", "unrealengine.com", "akamaized.net"     // Epic's image CDNs
    ];

    /// <summary>
    /// The picture hosts of the Microsoft Store and GOG: these names exactly, no subdomains. Each one belongs to a source whose own
    /// switch also has to be on for a download (<see cref="ArtworkResolver.StoreAllowed"/>).
    /// </summary>
    private static readonly Dictionary<string, string> StoreHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["store-images.s-microsoft.com"] = StoreMatches.Microsoft,
        ["images.gog-statics.com"] = StoreMatches.Gog,
        ["images-1.gog-statics.com"] = StoreMatches.Gog,
        ["images-2.gog-statics.com"] = StoreMatches.Gog,
        ["images-3.gog-statics.com"] = StoreMatches.Gog,
        ["images-4.gog-statics.com"] = StoreMatches.Gog
    };

    /// <summary>"ms" or "gog" for a picture host of that store, else null.</summary>
    public static string? StoreOfHost(string host) => StoreHosts.GetValueOrDefault(host);

    public static bool IsAllowedHost(string host) =>
        StoreHosts.ContainsKey(host) || Suffixes.Any(s => host.Equals(s, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + s, StringComparison.OrdinalIgnoreCase));

    /// <summary>https, default port, no credentials, on an allowed host.</summary>
    public static bool IsAllowed(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && IsAllowedHost(uri.IdnHost);

    public static bool IsAllowed(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsAllowed(uri);

    /// <summary>
    /// The address the UI should use for an artwork URL: the cache host for downloadable sources, null for
    /// everything else (local files, the cache host itself, other websites), which the UI handles as before.
    /// </summary>
    public static string? CacheUrl(string url) =>
        IsAllowed(url) ? ArtworkCache.UrlFor(url) : null;
}
