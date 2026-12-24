using System.Text.RegularExpressions;

namespace CouchHud.Core.Tests;

/// <summary>
/// The shell is not referenced by the tests, so its source is pinned: the store pictures of the Microsoft Store and GOG are wired up,
/// every question goes to the privacy settings of the moment, and switching a store on starts the look for missing pictures.
/// </summary>
public sealed class StorePicturesWiringContractTests
{
    private static string Shell(string file)
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "src", "CouchHud.Shell", file))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        var code = File.ReadAllText(Path.Combine(root!, "src", "CouchHud.Shell", file)).Replace("\r\n", "\n");
        // Comments out: only code counts.
        return Regex.Replace(code, @"(?m)^\s*//.*$", "");
    }

    [Fact]
    public void The_resolver_gets_the_store_pictures_from_the_game_info_service()
    {
        var app = Shell("App.xaml.cs");
        Assert.Contains("artwork.StorePicturesOf = storeInfo.PicturesAsync;", app);
        var allowed = Regex.Match(app, @"artwork\.StoreAllowed = source => source switch\s*\{(?<arms>[^}]*)\};").Groups["arms"].Value;
        Assert.Matches(@"StoreMatches\.Microsoft => net\.Allows\(CouchHud\.Core\.Net\.NetService\.MicrosoftStore\)", allowed);
        Assert.Matches(@"StoreMatches\.Gog => net\.Allows\(CouchHud\.Core\.Net\.NetService\.Gog\)", allowed);
        Assert.Matches(@"_ => false", allowed);
    }

    [Fact]
    public void Switching_a_store_on_looks_for_the_missing_pictures()
    {
        var hud = Shell("Hud.cs");
        var apply = Regex.Match(hud, @"(?s)private void ApplyNetPolicy\(\)\n    \{(?<body>.*?)\n    \}").Groups["body"].Value;
        Assert.Contains("var stores = StorePictureSwitches();", apply);
        Assert.Matches(@"if \(\(art && !was\) \|\| stores\.Microsoft && !_storesSeen\.Microsoft \|\| stores\.Gog && !_storesSeen\.Gog \|\| offline != _offlineSeen\) RescanLibraryInBackground\(\);", apply);
        Assert.Contains("_storesSeen = stores;", apply);
        // Seen from the start, so the first change of anything else is no switching on.
        Assert.Contains("_storesSeen = (net.Allows(CouchHud.Core.Net.NetService.MicrosoftStore), net.Allows(CouchHud.Core.Net.NetService.Gog));", hud);
    }
}
