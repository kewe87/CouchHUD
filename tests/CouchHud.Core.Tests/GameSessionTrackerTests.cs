using CouchHud.Core.Library;
using CouchHud.Sdk;

namespace CouchHud.Core.Tests;

public class GameSessionTrackerTests
{
    private static readonly string Games = Path.Combine(Path.GetTempPath(), "couchhud-tracker", "Games");

    private sealed class FakeProbe : IProcessProbe
    {
        public List<(int, string?)> Processes { get; } = [];
        public int SteamApp { get; set; }

        public IReadOnlyList<(int Pid, string? Path)> Snapshot() => Processes;

        public int SteamRunningAppId() => SteamApp;
    }

    private static LibraryItem Game(string id, string? dir) => new()
    {
        Id = id,
        Source = id.Split(':')[0],
        Name = id,
        InstallDir = dir,
        Launch = new LaunchTarget(LaunchKind.Url, "x://")
    };

    [Fact]
    public void Tracks_a_game_by_its_install_folder_and_reports_minutes()
    {
        var probe = new FakeProbe();
        var tracker = new GameSessionTracker(probe);
        var started = new List<GameSession>();
        var ended = new List<double>();
        tracker.Started += started.Add;
        tracker.Ended += (_, minutes) => ended.Add(minutes);

        var t0 = DateTimeOffset.Parse("2026-10-17T20:00:00Z");
        var hades = Game("custom:hades", Path.Combine(Games, "Hades"));
        tracker.Launched(hades, t0);
        tracker.Tick(t0.AddSeconds(5));
        Assert.Null(tracker.Current);

        probe.Processes.Add((42, Path.Combine(Games, "Hades", "Hades.exe")));
        probe.Processes.Add((43, Path.Combine(Games, "Hades2", "Hades2.exe"))); // similar name, other folder
        tracker.Tick(t0.AddSeconds(10));
        Assert.Equal(new[] { 42 }, tracker.Current!.Pids);
        Assert.Single(started);

        probe.Processes.Clear();
        tracker.Tick(t0.AddMinutes(30).AddSeconds(10));
        Assert.Null(tracker.Current);
        Assert.Equal(30, Assert.Single(ended), precision: 3);
    }

    [Fact]
    public void Steam_games_count_as_running_when_steam_says_so()
    {
        var probe = new FakeProbe { SteamApp = 1245620 };
        // The value only counts while Steam itself runs (it is stale after a crash or a power cut).
        probe.Processes.Add((4, Path.Combine(Games, "..", "Steam", "steam.exe")));
        var tracker = new GameSessionTracker(probe);
        var t0 = DateTimeOffset.UtcNow;

        tracker.Launched(Game("steam:1245620", Path.Combine(Games, "ELDEN RING")), t0);
        tracker.Tick(t0.AddSeconds(5));
        Assert.NotNull(tracker.Current);

        probe.SteamApp = 0;
        tracker.Tick(t0.AddMinutes(1));
        Assert.Null(tracker.Current);
    }

    private static readonly LibraryItem EldenRing = Game("steam:1245620", Path.Combine(Games, "ELDEN RING"));

    /// <summary>A session that rests on Steam's word alone: steam.exe runs and names the app, no process of the game is seen.</summary>
    private static (GameSessionTracker Tracker, FakeProbe Probe, List<double> Ended) SteamOnly(DateTimeOffset t0, Func<bool>? enforced = null)
    {
        var probe = new FakeProbe { SteamApp = 1245620 };
        probe.Processes.Add((4, Path.Combine(Games, "..", "Steam", "steam.exe")));
        // The library is looked through as with parental controls switched on: what Steam names would be taken up again.
        var tracker = new GameSessionTracker(probe) { Library = () => [EldenRing], RulesEnforced = enforced };
        var ended = new List<double>();
        tracker.Ended += (_, minutes) => ended.Add(minutes);
        tracker.Launched(EldenRing, t0);
        tracker.Tick(t0.AddSeconds(5));
        Assert.Equal([0], tracker.Current!.Pids);
        return (tracker, probe, ended);
    }

    [Fact]
    public void A_steam_session_without_a_process_can_be_given_up_and_stays_away_while_steam_names_it()
    {
        var t0 = DateTimeOffset.UtcNow;
        var (tracker, probe, ended) = SteamOnly(t0, () => false);

        Assert.True(tracker.GiveUpWithoutProcess());
        Assert.Null(tracker.Current);
        // Nothing is counted as played: nobody knows how long Steam's value was stale.
        Assert.Equal(0, Assert.Single(ended));

        tracker.Tick(t0.AddMinutes(10));
        Assert.Null(tracker.Current);
        Assert.Empty(tracker.Others);

        // Steam lets go of the app and names it again: that is a new run of the game.
        probe.SteamApp = 0;
        tracker.Tick(t0.AddMinutes(11));
        probe.SteamApp = 1245620;
        tracker.Tick(t0.AddMinutes(12));
        Assert.Equal(EldenRing.Id, tracker.Current!.Item.Id);
    }

    [Fact]
    public void A_game_that_was_given_up_is_tracked_again_when_it_is_started_again()
    {
        var t0 = DateTimeOffset.UtcNow;
        var (tracker, _, _) = SteamOnly(t0);
        Assert.True(tracker.GiveUpWithoutProcess());

        tracker.Launched(EldenRing, t0.AddMinutes(1));
        tracker.Tick(t0.AddMinutes(1).AddSeconds(5));

        Assert.False(tracker.Current!.External);
    }

    [Fact]
    public void Enforced_parental_rules_keep_a_session_without_a_process_and_its_time()
    {
        var t0 = DateTimeOffset.UtcNow;
        var (tracker, _, ended) = SteamOnly(t0, () => true);

        Assert.False(tracker.GiveUpWithoutProcess());
        tracker.Tick(t0.AddMinutes(30));

        Assert.Equal(30, tracker.Current!.Minutes(t0.AddMinutes(30).AddSeconds(5)), precision: 3);
        Assert.Empty(ended);
    }

    [Fact]
    public void A_given_up_game_counts_again_as_soon_as_the_parental_rules_are_enforced()
    {
        var t0 = DateTimeOffset.UtcNow;
        var enforced = false;
        var (tracker, _, _) = SteamOnly(t0, () => enforced);
        Assert.True(tracker.GiveUpWithoutProcess());
        tracker.Tick(t0.AddMinutes(1));
        Assert.Null(tracker.Current);

        enforced = true;
        tracker.Tick(t0.AddMinutes(2));

        Assert.Equal(EldenRing.Id, tracker.Current!.Item.Id);
    }

    [Fact]
    public void A_session_that_showed_a_process_is_not_given_up()
    {
        var t0 = DateTimeOffset.UtcNow;
        var (tracker, probe, ended) = SteamOnly(t0);
        probe.Processes.Add((42, Path.Combine(Games, "ELDEN RING", "eldenring.exe")));
        tracker.Tick(t0.AddSeconds(10));

        Assert.False(tracker.GiveUpWithoutProcess());

        // Its processes are gone and only Steam is left: it ends by itself after the grace time, with its minutes.
        probe.Processes.RemoveAt(1);
        tracker.Tick(t0.AddSeconds(20));
        Assert.False(tracker.GiveUpWithoutProcess());
        Assert.NotNull(tracker.Current);
        Assert.Empty(ended);
    }

    [Fact]
    public void A_launch_without_process_is_given_up()
    {
        var probe = new FakeProbe();
        var tracker = new GameSessionTracker(probe) { StartGrace = TimeSpan.FromMinutes(1) };
        var t0 = DateTimeOffset.UtcNow;
        tracker.Launched(Game("custom:x", Path.Combine(Games, "X")), t0);
        tracker.Tick(t0.AddMinutes(2));

        // Appearing later no longer counts as this launch.
        probe.Processes.Add((1, Path.Combine(Games, "X", "x.exe")));
        tracker.Tick(t0.AddMinutes(3));
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void Drive_roots_are_never_game_folders()
    {
        var probe = new FakeProbe();
        probe.Processes.Add((7, Path.Combine(Path.GetPathRoot(Games)!, "anything.exe")));
        var tracker = new GameSessionTracker(probe);
        var t0 = DateTimeOffset.UtcNow;
        tracker.Launched(Game("custom:root", Path.GetPathRoot(Games)), t0);
        tracker.Tick(t0.AddSeconds(5));
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void Adopts_a_library_game_that_runs_without_a_launch_and_lists_the_others()
    {
        var probe = new FakeProbe();
        var hades = Game("custom:hades", Path.Combine(Games, "Hades"));
        var celeste = Game("custom:celeste", Path.Combine(Games, "Celeste"));
        var tracker = new GameSessionTracker(probe) { Library = () => [hades, celeste] };
        var t0 = DateTimeOffset.Parse("2026-10-17T20:00:00Z");
        tracker.Tick(t0);
        Assert.Null(tracker.Current);

        probe.Processes.Add((1, Path.Combine(Games, "Hades", "Hades.exe")));
        probe.Processes.Add((2, Path.Combine(Games, "Celeste", "Celeste.exe")));
        tracker.Tick(t0.AddSeconds(3));
        Assert.Equal("custom:hades", tracker.Current!.Item.Id);
        Assert.Equal(["custom:celeste"], tracker.Others.Select(o => o.Item.Id));

        probe.Processes.RemoveAt(0);
        tracker.Tick(t0.AddSeconds(6)); // the other one takes over
        Assert.Equal("custom:celeste", tracker.Current!.Item.Id);
    }

    [Fact]
    public void A_second_entry_of_the_same_folder_is_not_a_foreign_game()
    {
        var probe = new FakeProbe();
        var a = Game("custom:a", Path.Combine(Games, "Foo"));
        var b = Game("custom:b", Path.Combine(Games, "Foo"));
        var tracker = new GameSessionTracker(probe) { Library = () => [a, b] };
        probe.Processes.Add((1, Path.Combine(Games, "Foo", "foo.exe")));
        tracker.Tick(DateTimeOffset.Parse("2026-10-17T20:00:00Z"));
        Assert.NotNull(tracker.Current);
        Assert.Empty(tracker.Others);
    }
}
