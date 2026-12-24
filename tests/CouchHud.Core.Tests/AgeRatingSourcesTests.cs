using CouchHud.Core.Config;
using CouchHud.Core.Library;
using CouchHud.Core.Parental;
using CouchHud.Sdk;

namespace CouchHud.Core.Tests;

/// <summary>
/// The age rating with more than one source (the parental controls go by it): a known rating only gets stricter, and only the Microsoft
/// Store for an Xbox package may make an unknown one known.
/// </summary>
public sealed class AgeRatingSourcesTests
{
    private const int Bad = AgeRatings.Malformed;

    private static Dictionary<string, int> Ratings(params (string System, int Age)[] ratings) => ratings.ToDictionary(r => r.System, r => r.Age);

    private static StoreInfo Steam(Dictionary<string, int> ratings, int? requiredAge = null) => new(null, [], [], null, [])
    {
        Ratings = ratings,
        SteamRequiredAge = requiredAge,
        RequiredAge = AgeRatings.StrictestAge(ratings, requiredAge),
        RatingKnown = true
    };

    private static ExtraRating Microsoft(params (string System, int Age)[] ratings) => new("ms", Ratings(ratings), true);

    private static ExtraRating Gog(params (string System, int Age)[] ratings) => new("gog", Ratings(ratings), false);

    private static int? Age(StoreInfo info, string system = "usk") => AgeRatings.Effective(info, system)?.Age;

    private static StoreInfo With(StoreInfo info, params ExtraRating[] extras) => info with { ExtraRatings = extras };

    /// <summary>What the parents' rules make of it, the way the host puts the rating and the bound together.</summary>
    private static string? Code(StoreInfo info, int limit, bool blockUnknown, string system = "usk")
    {
        var item = TestWeb.Game("gog:1", "Game");
        var age = AgeRatings.VerdictAgeWithBounds([(system,AgeRatings.Effective(info, system)?.Age, AgeRatings.AtLeast(info, system))], limit, blockUnknown);
        var rules = new ParentalConfig { Enabled = true, MaxAge = limit, BlockUnknownAge = blockUnknown };
        return ParentalService.CodeReason(rules, item with { Launch = new LaunchTarget(LaunchKind.Exe, @"C:\g\g.exe"), InstallDir = @"C:\g" }, [], age);
    }

    // 4.1: each source on its own, never one merged list.
    [Fact]
    public void Steams_pegi_16_is_not_lowered_by_microsofts_usk_12()
    {
        var info = With(Steam(Ratings(("pegi", 16))), Microsoft(("usk", 12)));
        Assert.Equal(16, Age(info, "usk"));
        Assert.Equal(16, Age(info, "pegi"));
    }

    // 4.2: a known base takes the strictest of all.
    [Fact]
    public void A_known_rating_takes_the_strictest_source()
    {
        Assert.Equal(16, Age(With(Steam(Ratings(("usk", 6))), Microsoft(("usk", 16)), Gog(("usk", 12)))));
        Assert.Equal(18, Age(With(Steam(Ratings(("usk", 6))), Gog(("usk", 18)))));
        Assert.Equal(16, Age(With(Steam(Ratings(("usk", 16))), Microsoft(("usk", 6)))));
        Assert.Equal(12, Age(With(Steam([], requiredAge: 12), Gog(("usk", 6)))));
    }

    // 4.3: unknown and Steam says nothing at all: the Microsoft Store (by package) makes it known, with the strictest of every source.
    [Fact]
    public void Only_a_source_that_may_establish_makes_an_unknown_rating_known()
    {
        Assert.Equal(12, Age(With(Steam([]), Microsoft(("usk", 12)))));
        Assert.Equal(16, Age(With(Steam([]), Microsoft(("usk", 12)), Gog(("usk", 16)))));
        Assert.Null(Age(With(Steam([]), Microsoft())));
    }

    // 4.4: a base that cannot be read stays unknown.
    [Fact]
    public void An_unreadable_steam_rating_stays_unknown()
    {
        Assert.Null(Age(With(Steam(Ratings(("usk", Bad))), Microsoft(("usk", 6)))));
        Assert.Null(Age(With(Steam(Ratings(("pegi", Bad))), Microsoft(("usk", 6)))));
        // Its bound still blocks what the other source rates above the limit, also where unknown is allowed.
        Assert.Equal("age", Code(With(Steam(Ratings(("usk", Bad))), Microsoft(("usk", 18))), 12, blockUnknown: false));
    }

    // 4.5: GOG alone makes nothing known; its age is a lower bound.
    [Fact]
    public void A_gog_rating_alone_stays_unknown_and_counts_as_a_lower_bound()
    {
        var info = With(Steam([]), Gog(("usk", 6)));
        Assert.Null(Age(info));
        Assert.Equal(6, AgeRatings.AtLeast(info, "usk"));
        Assert.Equal("unknown-age", Code(info, 12, blockUnknown: true));
        Assert.Null(Code(info, 12, blockUnknown: false));

        var strict = With(Steam([]), Gog(("usk", 16)));
        Assert.Equal("age", Code(strict, 12, blockUnknown: false));
        Assert.Equal("age", Code(strict, 12, blockUnknown: true));
        Assert.Equal("unknown-age", Code(strict, 18, blockUnknown: true));
        Assert.Null(Code(strict, 18, blockUnknown: false));
        // A known rating needs no bound.
        Assert.Null(AgeRatings.AtLeast(With(Steam(Ratings(("usk", 6))), Gog(("usk", 16))), "usk"));
    }

    [Fact]
    public void A_bound_counts_above_a_floor_that_is_lower()
    {
        // A pending floor of 6 (known) and a bound of 16: the bound still blocks.
        Assert.Equal(16, AgeRatings.VerdictAgeWithBounds([("usk", 6, 16)], 12, blockUnknown: true));
        Assert.Equal(6, AgeRatings.VerdictAgeWithBounds([("usk", 6, null)], 12, blockUnknown: true));
        Assert.Null(AgeRatings.VerdictAgeWithBounds([("usk", null, 6)], 12, blockUnknown: true));
    }

    // 4.6: an unreadable extra rating makes nothing known and loosens nothing.
    [Fact]
    public void An_unreadable_extra_rating_makes_nothing_known_and_loosens_nothing()
    {
        Assert.Null(Age(With(Steam([]), Microsoft(("usk", Bad)))));
        Assert.Null(Age(With(Steam([]), Microsoft(("usk", 6)), Gog(("usk", Bad)))));
        Assert.Equal(16, Age(With(Steam(Ratings(("usk", 16))), Microsoft(("usk", Bad)))));
        Assert.Equal(18, AgeRatings.AtLeast(With(Steam([]), Gog(("usk", Bad), ("pegi", 18))), "usk"));
    }

    private static IEnumerable<(string Name, Dictionary<string, int> Ratings, int? RequiredAge)> Statements()
    {
        yield return ("none", [], null);
        foreach (var system in new[] { "usk", "pegi", "esrb" })
            foreach (var age in new[] { Bad, 0, 6, 12, 16, 18 })
                yield return ($"{system} {age}", Ratings((system, age)), null);
        foreach (var age in new[] { 12, 18 }) yield return ($"required {age}", [], age);
        yield return ("pegi 16, usk bad", Ratings(("pegi", 16), ("usk", Bad)), null);
        yield return ("usk 6, pegi 18", Ratings(("usk", 6), ("pegi", 18)), null);
    }

    [Fact]
    public void An_unreadable_field_does_not_drop_the_sources_readable_stricter_rating()
    {
        var info = With(Steam(Ratings(("usk", 6))), Microsoft(("pegi", 18), ("esrb", Bad)));
        Assert.Equal(18, Age(info));
        Assert.Equal("age", Code(info, 12, blockUnknown: false));
        // It still makes nothing known.
        Assert.Null(Age(With(Steam([]), Microsoft(("pegi", 18), ("esrb", Bad)))));
    }

    /// <summary>What one source can say with one readable and one unreadable field.</summary>
    private static IEnumerable<(string Name, Dictionary<string, int> Ratings, int? RequiredAge)> Mixed()
    {
        foreach (var readable in new[] { "usk", "pegi", "esrb" })
            foreach (var unreadable in new[] { "usk", "pegi", "esrb" }.Where(s => s != readable))
                foreach (var age in new[] { 6, 18 })
                    yield return ($"{readable} {age}, {unreadable} bad", Ratings((readable, age), (unreadable, Bad)), null);
    }

    [Fact]
    public void No_combination_is_milder_than_without_the_extra_source_except_a_package_match_on_a_silent_steam()
    {
        var checkedCases = 0;
        var established = 0;
        foreach (var steam in Statements())
            foreach (var extra in Statements().Where(s => s.RequiredAge is null).Concat(Mixed()))
                foreach (var mayEstablish in new[] { false, true })
                    foreach (var system in new[] { "usk", "pegi", "esrb", "strictest" })
                    {
                        var before = Steam(steam.Ratings, steam.RequiredAge);
                        var after = With(before, new ExtraRating("ms", extra.Ratings, mayEstablish));
                        var label = $"steam {steam.Name} + {extra.Name} (establish {mayEstablish}), {system}";
                        var without = Age(before, system);
                        var with = Age(after, system);
                        var exception = steam.Name == "none" && mayEstablish && AgeRatings.Effective(extra.Ratings, null, system) is not null;
                        checkedCases++;

                        if (without is { } known)
                        {
                            Assert.True(with >= known, $"{label}: {known} became {with?.ToString() ?? "unknown"}");
                            // What the source names readably counts on a known rating, whatever else it says.
                            var named = AgeRatings.Bound(extra.Ratings, system);
                            Assert.True(named is null || with >= named, $"{label}: {named} was dropped, {with} counts");
                        }
                        else if (with is not null)
                        {
                            Assert.True(exception, $"{label}: unknown became {with}");
                            established++;
                        }

                        foreach (var limit in AgeRatings.Steps(system))
                            foreach (var blockUnknown in new[] { false, true })
                                if (Code(before, limit, blockUnknown, system) is not null && !exception)
                                    Assert.True(Code(after, limit, blockUnknown, system) is not null, $"{label}: limit {limit}, block unknown {blockUnknown}: freed");
                    }
        Assert.Equal(23 * (21 + 12) * 2 * 4, checkedCases); // Steam statements × extra statements × may establish × systems
        Assert.True(established > 0);
    }

    [Fact]
    public void Two_lists_as_one_are_in_no_system_milder()
    {
        foreach (var a in Statements())
            foreach (var b in Statements())
            {
                var both = AgeRatings.Stricter(a.Ratings, b.Ratings);
                foreach (var system in new[] { "usk", "pegi", "esrb", "strictest" })
                    foreach (var input in new[] { a.Ratings, b.Ratings })
                        if (AgeRatings.Effective(input, null, system) is { } one && AgeRatings.Effective(both, null, system) is { } merged)
                            Assert.True(merged.Age >= one.Age, $"{a.Name} + {b.Name}, {system}: {one.Age} became {merged.Age}");
            }
    }

    // ----- the floor when the match changes -----

    [Fact]
    public void The_kept_age_includes_microsoft()
    {
        Assert.Equal(16, AgeRatings.KeptAge(With(Steam([]), Microsoft(("usk", 16))), null));
        Assert.Equal(16, AgeRatings.KeptAge(With(Steam(Ratings(("usk", 6))), Microsoft(("usk", 16))), 12));
        Assert.Equal(18, AgeRatings.KeptAge(With(Steam(Ratings(("usk", 6))), Microsoft(("usk", 16))), 18));
    }

    [Fact]
    public void A_bound_below_the_highest_step_is_never_kept_as_a_known_floor()
    {
        // As a floor, GOG's 6 would free a game that needs the code as unknown; 18 blocks under every limit.
        Assert.Null(AgeRatings.KeptAge(With(Steam([]), Gog(("usk", 6))), null));
        Assert.Equal(18, AgeRatings.KeptAge(With(Steam([]), Gog(("usk", 18))), null));
    }

    // ----- the match values -----

    [Theory]
    [InlineData("ms:9PP5G1F0C2B6", "ms:9PP5G1F0C2B6")]
    [InlineData(" ms:9pp5g1f0c2b6 ", "ms:9PP5G1F0C2B6")]
    [InlineData("gog:1423049311", "gog:1423049311")]
    [InlineData("gog:9223372036854775807", "gog:9223372036854775807")]
    public void Picks_in_other_stores_are_accepted(string match, string stored) => Assert.Equal(stored, StoreMatches.Validate(match));

    [Theory]
    [InlineData("ms:")]
    [InlineData("ms:9PP5G1F0C2B")]
    [InlineData("ms:9PP5G1F0C2B67")]
    [InlineData("ms:9PP5G1F0C2B!")]
    [InlineData("ms:9PP5G1F0C2Bſ")]
    [InlineData("MS:9PP5G1F0C2B6")]
    [InlineData("gog:")]
    [InlineData("gog:0")]
    [InlineData("gog:0123")]
    [InlineData("gog:12a")]
    [InlineData("gog:-1")]
    [InlineData("gog:9223372036854775808")]
    [InlineData("gog:１２")]
    [InlineData("epic:hades")]
    [InlineData("ms:9PP5G1F0C2B6/../x")]
    public void Nonsense_is_refused(string match) => Assert.Throws<ArgumentException>(() => StoreMatches.Validate(match));

    [Fact]
    public void A_pick_in_another_store_is_looked_up_shown_and_kept()
    {
        var epic = TestWeb.Game("epic:hades", "Hades");
        var o = new ItemOverride();
        StoreMatches.Apply(o, "ms:9pp5g1f0c2b6", "Halo Infinite", previousAge: 16, confirmed: false);
        Assert.Equal("ms:9PP5G1F0C2B6", o.StoreMatch);
        Assert.Equal("Halo Infinite", o.StoreMatchName);
        Assert.Equal(16, o.StoreAgeFloor);
        var lookup = StoreMatches.Of(epic, o, "Hades");
        Assert.Equal(new StoreLookup(null, null) { Chosen = "ms:9PP5G1F0C2B6" }, lookup);
        Assert.Equal("ms:9PP5G1F0C2B6", lookup.Key);
        Assert.Equal(new StoreMatchView("manual", "9PP5G1F0C2B6", "Halo Infinite", 16, "ms"), StoreMatches.View(epic, o));

        o.StoreMatch = "gog:5";
        Assert.Equal("gog", StoreMatches.View(epic, o).Source);
        // Steam's own entries keep their app id whatever a hand-edited config says.
        Assert.Equal(new StoreLookup("10", null), StoreMatches.Of(TestWeb.Game("steam:10", "CS"), o, "CS"));
        o.StoreMatch = "gog:nonsense";
        Assert.Equal(new StoreLookup(null, "Hades"), StoreMatches.Of(epic, o, "Hades"));
    }

    [Fact]
    public void The_keys_of_old_matches_are_byte_for_byte_as_before()
    {
        Assert.Equal("app:1145360", new StoreLookup("1145360", null).Key);
        Assert.Equal("name:hades", new StoreLookup(null, "Hades").Key);
        Assert.Equal("none", new StoreLookup(null, null).Key);
    }
}
