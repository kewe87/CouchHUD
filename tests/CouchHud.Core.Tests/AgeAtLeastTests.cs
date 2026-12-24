using CouchHud.Core.Config;
using CouchHud.Core.Files;
using CouchHud.Core.Library;
using CouchHud.Core.Parental;
using CouchHud.Sdk;

namespace CouchHud.Core.Tests;

/// <summary>
/// The lower bound of the age check: what another source names for a rating that stays unknown, and what an earlier match named, kept
/// through a change the parents did not confirm (<see cref="ItemOverride.StoreAgeAtLeast"/>). It only ever blocks; it makes nothing known.
/// </summary>
public sealed class AgeAtLeastTests : IDisposable
{
    private const int Bad = AgeRatings.Malformed;
    private static readonly string[] Usk = [AgeRatings.Usk];

    private readonly string _dir = Directory.CreateTempSubdirectory("couchhud-atleast-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Dictionary<string, int> Ratings(params (string System, int Age)[] ratings) => ratings.ToDictionary(r => r.System, r => r.Age);

    private static StoreInfo Steam(params (string System, int Age)[] ratings) => new(null, [], [], null, [])
    {
        Ratings = Ratings(ratings),
        RequiredAge = AgeRatings.StrictestAge(Ratings(ratings), null),
        RatingKnown = true
    };

    private static StoreInfo WithGog(StoreInfo info, params (string System, int Age)[] ratings) =>
        info with { ExtraRatings = [new ExtraRating("gog", Ratings(ratings), false)] };

    /// <summary>What the parents' rules make of the age the check gets.</summary>
    private static string? Code(int? age, int limit, bool blockUnknown)
    {
        var item = TestWeb.Game("gog:1", "Game") with { Launch = new LaunchTarget(LaunchKind.Exe, @"C:\g\g.exe"), InstallDir = @"C:\g" };
        var rules = new ParentalConfig { Enabled = true, MaxAge = limit, BlockUnknownAge = blockUnknown };
        return ParentalService.CodeReason(rules, item, [], age);
    }

    private static string? Check(StoreInfo? info, ItemOverride? o, int limit, bool blockUnknown) =>
        Code(AgeRatings.VerdictFor(info, Usk, o?.StoreAgeFloor, o?.StoreAgeAtLeast, limit, blockUnknown), limit, blockUnknown);

    [Theory]
    // Unknown ages blocked: the code, below the named age and above it.
    [InlineData(12, true, true)]
    [InlineData(18, true, true)]
    // Unknown ages allowed: blocked from the named age up, free below the limit that lies above it.
    [InlineData(12, false, true)]
    [InlineData(16, false, true)]
    [InlineData(18, false, false)]
    public void A_bound_blocks_and_makes_nothing_known(int limit, bool blockUnknown, bool code)
    {
        var info = WithGog(Steam(), ("usk", 16));
        Assert.Equal(code, Check(info, null, limit, blockUnknown) is not null);
        Assert.Null(AgeRatings.WithFloor(info, AgeRatings.Usk, null));
        // The same from a bound kept from an earlier match, with and without a cached answer.
        var kept = new ItemOverride { StoreAgeAtLeast = 16 };
        Assert.Equal(code, Check(Steam(), kept, limit, blockUnknown) is not null);
        Assert.Equal(code, Check(null, kept, limit, blockUnknown) is not null);
    }

    [Fact]
    public void A_kept_bound_below_the_limit_does_not_free_an_unknown_game()
    {
        // The bound is 6, the limit 16, unknown ages blocked: written as a floor it would read "6" and start.
        var o = new ItemOverride();
        StoreMatches.Apply(o, "none", null, previousAge: null, confirmed: false, previousAtLeast: 6);
        Assert.NotNull(Check(null, o, 16, blockUnknown: true));
        Assert.NotNull(Check(Steam(), o, 16, blockUnknown: true));
        Assert.Null(o.StoreAgeFloor);
    }

    [Fact]
    public void A_bound_counts_next_to_a_known_rating_and_in_every_judged_system()
    {
        var info = Steam(("usk", 6));
        var o = new ItemOverride { StoreAgeAtLeast = 16 };
        Assert.NotNull(Check(info, o, 12, blockUnknown: false));
        Assert.Null(Check(info, o, 18, blockUnknown: false));
        // PEGI knows 7, USK only the bound of the other source: the stricter verdict wins.
        var mixed = WithGog(Steam(("usk", Bad), ("pegi", 7)), ("usk", 16));
        var age = AgeRatings.VerdictFor(mixed, [AgeRatings.Pegi, AgeRatings.Usk], null, null, 12, blockUnknown: false);
        Assert.NotNull(Code(age, 12, false));
    }

    [Theory]
    [InlineData(AgeRatings.Usk, AgeRatings.Pegi)]
    [InlineData(AgeRatings.Pegi, AgeRatings.Usk)]
    public void Of_two_judged_systems_the_one_over_the_limit_blocks_in_any_order(string first, string second)
    {
        // USK says 16, PEGI 7, the limit is 12: only USK is over it.
        var info = Steam(("usk", 16), ("pegi", 7));
        Assert.Null(Code(AgeRatings.VerdictFor(info, [AgeRatings.Pegi], null, null, 12, blockUnknown: false), 12, false));
        var age = AgeRatings.VerdictFor(info, [first, second], null, null, 12, blockUnknown: false);
        Assert.NotNull(Code(age, 12, false));
    }

    [Fact]
    public void A_floor_and_a_rating_still_count_as_before()
    {
        var info = Steam(("usk", 6));
        Assert.Equal(new AgeRatings.Rating(16, null), AgeRatings.WithFloor(info, AgeRatings.Usk, 16));
        Assert.Equal(new AgeRatings.Rating(6, "usk"), AgeRatings.WithFloor(info, AgeRatings.Usk, null));
        // Not read yet: a floor alone is no rating (the host looks it up), but the check still counts it.
        Assert.Null(AgeRatings.WithFloor(null, AgeRatings.Usk, 16));
        Assert.Equal(16, AgeRatings.VerdictFor(null, Usk, 16, null, 12, blockUnknown: true));
    }

    [Fact]
    public void What_a_change_keeps_is_the_strictest_age_named_over_all_systems()
    {
        Assert.Equal(16, AgeRatings.KeptAtLeast(WithGog(Steam(), ("usk", 16))));
        // Unreadable in USK: PEGI's 16 of another source and Steam's 7 are known nowhere a floor would keep them.
        Assert.Equal(16, AgeRatings.KeptAtLeast(WithGog(Steam(("usk", Bad), ("pegi", 7)), ("pegi", 16), ("usk", 12))));
        Assert.Equal(16, AgeRatings.KeptAtLeast(Steam(("usk", Bad), ("pegi", 16))));
        // Known everywhere: the floor keeps it, no bound.
        Assert.Null(AgeRatings.KeptAtLeast(Steam(("usk", 16))));
        // Nothing named, or nothing read.
        Assert.Null(AgeRatings.KeptAtLeast(Steam()));
        Assert.Null(AgeRatings.KeptAtLeast(Steam(("usk", 16)) with { RatingKnown = false }));
        Assert.Null(AgeRatings.KeptAtLeast(null));
    }

    [Fact]
    public void Unconfirmed_it_stays_the_stricter_one_confirmed_it_goes()
    {
        var epic = TestWeb.Game("epic:hades", "Hades");
        var o = new ItemOverride();
        StoreMatches.Apply(o, "none", null, previousAge: null, confirmed: false, previousAtLeast: 16);
        StoreMatches.Apply(o, "10", "Hades", previousAge: null, confirmed: false, previousAtLeast: 12);
        StoreMatches.Apply(o, null, null, previousAge: null, confirmed: false);
        Assert.Equal(16, o.StoreAgeAtLeast);
        Assert.True(o.HasStore);
        Assert.False(o.IsEmpty);
        Assert.Equal(16, StoreMatches.View(epic, o).AgeAtLeast);
        Assert.Null(StoreMatches.View(epic, o).AgeFloor);

        StoreMatches.Apply(o, null, null, previousAge: 18, confirmed: true, previousAtLeast: 18);
        Assert.Null(o.StoreAgeAtLeast);
        Assert.Null(o.StoreAgeFloor);
        Assert.True(o.IsEmpty);
    }

    [Fact]
    public async Task It_survives_the_library_a_restart_the_settings_file_and_a_move_of_the_id()
    {
        const string oldExe = @"D:\Games\Foo\launcher.exe", newExe = @"D:\Games\Foo\bin\foo.exe";
        var oldId = FolderGamesProvider.IdOf(oldExe);
        var item = TestWeb.Game(oldId, "Foo") with { Source = "folder" };
        var config = new ConfigStore(_dir);
        var library = new LibraryService(config, new ArtworkResolver(new TestWeb().Client(), Path.Combine(_dir, "art.json"), null) { Online = false },
            [new Fixed(item)]);
        await library.ScanAsync();
        library.SetStoreMatch(oldId, "none", null, previousAge: null, confirmed: false, previousAtLeast: 16);
        Assert.Equal(16, library.GetItemInfo(oldId, null).Store.AgeAtLeast);

        // A restart reads it again from the file, which is also what a copy of the settings (export, backup) carries.
        Assert.Equal(16, new ConfigStore(_dir).Current.Overrides[oldId].StoreAgeAtLeast);
        var file = File.ReadAllText(config.FilePath);
        Assert.Equal(16, ConfigStore.Parse(file)!.Overrides[oldId].StoreAgeAtLeast);

        var moves = FolderIdMigration.MovesFor([new ExeCandidate("Foo", newExe, 10, [oldExe, newExe])], FolderGamesProvider.IdOf);
        Assert.Equal(1, FolderIdMigration.Apply(config, moves));
        Assert.Equal(16, new ConfigStore(_dir).Current.Overrides[FolderGamesProvider.IdOf(newExe)].StoreAgeAtLeast);
    }

    private sealed class Fixed(params LibraryItem[] items) : ILibraryProvider
    {
        public string Name => "fixed";
        public Task<IReadOnlyList<LibraryItem>> GetItemsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<LibraryItem>>(items);
    }
}
