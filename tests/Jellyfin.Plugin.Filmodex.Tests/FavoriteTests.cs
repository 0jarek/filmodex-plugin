using System.Diagnostics;
using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Links;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Ulubione w obie strony.</summary>
public sealed class FavoriteTests
{
    private sealed class Home(Rig rig, LibraryInfo library, MovieRef movie, Guid user) : IAsyncDisposable
    {
        public Rig Rig => rig;

        public LibraryInfo Library => library;

        public Guid Movie => movie.VersionId;

        public Guid User => user;

        public string Copy => rig.CopyId(library, movie);

        public string LinkId => rig.Links.Linked[user];

        public FakeLink Link => rig.Portal.Links.Links[LinkId];

        public Dictionary<string, bool> Portal => Link.Favorites;

        public List<Recorded> Sent => rig.Sent("/favorites");

        public Task Tick() => rig.Favorites.TickAsync(default);

        public async Task<string?> Ask(bool favorite, double age = 0, params string[] copies)
        {
            var id = rig.Portal.Links.Wish(LinkId, favorite, age, copies.Length == 0 ? [Copy] : copies);
            await rig.Favorites.ListenAsync(default);
            return rig.Portal.Links.Wishes[id].Result;
        }

        public ValueTask DisposeAsync() => rig.DisposeAsync();
    }

    private static async Task<Home> CreateAsync(bool favorites = true, bool series = false)
    {
        var rig = await Rig.CreateAsync();
        rig.Portal.WaitSeconds = 0;
        (rig.Portal.Links.Enabled, rig.Portal.Links.FavoritesEnabled) = (true, favorites);
        rig.Portal.ItemTypes = series ? ["movie", "series", "episode"] : null;
        var (library, movie) = await rig.SyncedAsync();
        var user = rig.Watch.Add("Jellyfinowicz");
        rig.Portal.Links.Accounts["a0000000-0000-4000-8000-000000000001"] = "Portalowicz";
        await rig.Links.ConnectAsync(user, "a0000000-0000-4000-8000-000000000001", default);
        await rig.Engine.CheckStatusAsync(default);
        return new Home(rig, library, movie, user);
    }

    // ---------- Jellyfin → portal ----------

    [Fact]
    public async Task ExistingFavoritesAndLaterChangesArrive()
    {
        await using var home = await CreateAsync();
        home.Rig.Hearts.Set(home.User, home.Movie, true);
        await home.Tick();
        Assert.True(home.Portal[home.Copy]);
        Assert.Equal(["items", "revision"], Rig.Json(home.Sent[0]).AsObject().Select(p => p.Key).Order());
        await home.Tick();
        Assert.Single(home.Sent);

        home.Rig.Hearts.Set(home.User, home.Movie, false);
        await home.Tick();
        Assert.False(home.Portal[home.Copy]);

        // Obejrzenie, ocena i postęp nie mówią nic o ulubionych.
        home.Rig.Hearts.Set(home.User, home.Movie, false, UserDataSaveReason.PlaybackProgress, new PlaybackState(true, 5, 1, null));
        home.Rig.Hearts.Set(home.User, home.Movie, false);
        await home.Tick();
        Assert.Equal(2, home.Sent.Count);
    }

    [Fact]
    public async Task NotLinkedPeopleAndUnselectedLibrariesAreNeverSent()
    {
        await using var home = await CreateAsync();
        home.Rig.Hearts.Set(home.Rig.Watch.Add("Obca"), home.Movie, true);
        home.Rig.Hearts.Set(home.User, Guid.NewGuid(), true);
        await home.Tick();
        Assert.Empty(home.Sent);
    }

    [Fact]
    public async Task MissingDataNeverClears()
    {
        await using var home = await CreateAsync();
        home.Rig.Hearts.Set(home.User, home.Movie, true);
        await home.Tick();

        // Utrata dostępu, znikający plik i restart.
        home.Rig.Hearts.Hidden.Add(home.Movie);
        home.Rig.Hearts.States.Clear();
        home.Rig.Start();
        await home.Rig.Engine.CheckStatusAsync(default);
        await home.Tick();
        await home.Tick();
        Assert.True(home.Portal[home.Copy]);
        Assert.Single(home.Sent);
    }

    [Fact]
    public async Task RemovedWhilePluginWasOffNeedsTwoReads()
    {
        await using var home = await CreateAsync();
        home.Rig.Hearts.Set(home.User, home.Movie, true);
        await home.Tick();
        home.Rig.Hearts.States.Clear();
        home.Rig.FavoriteOptions = home.Rig.FavoriteOptions with { Confirm = TimeSpan.FromMilliseconds(300) };
        home.Rig.Start();
        await home.Rig.Engine.CheckStatusAsync(default);
        await home.Tick();
        await home.Tick();
        Assert.True(home.Portal[home.Copy]);
        await Task.Delay(350);
        await home.Tick();
        Assert.False(home.Portal[home.Copy]);
    }

    [Fact]
    public async Task FileThatComesBackWithoutMarkForAMomentIsNotCleared()
    {
        await using var home = await CreateAsync();
        home.Rig.Hearts.Set(home.User, home.Movie, true);
        await home.Tick();
        home.Rig.Hearts.States.Clear();
        home.Rig.FavoriteOptions = home.Rig.FavoriteOptions with { Confirm = TimeSpan.FromMilliseconds(200) };
        home.Rig.Start();
        await home.Rig.Engine.CheckStatusAsync(default);
        await home.Tick();
        home.Rig.Hearts.States[(home.User, home.Movie)] = new FavoriteState(home.Movie, true, FakeFavorites.Nothing);
        await Task.Delay(250);
        await home.Tick();
        Assert.Single(home.Sent);
    }

    [Fact]
    public async Task OldPortalSeesNoDifference()
    {
        await using var home = await CreateAsync(favorites: false);
        home.Rig.Hearts.Set(home.User, home.Movie, true);
        await home.Tick();
        await home.Rig.Favorites.ListenAsync(default);
        Assert.DoesNotContain(home.Rig.Portal.Requests, r => r.Path.Contains("favorites", StringComparison.Ordinal));

        home.Rig.Portal.Links.FavoritesEnabled = true;
        await home.Rig.Engine.CheckStatusAsync(default);
        await home.Tick();
        Assert.True(home.Portal[home.Copy]);

        // Brak pola niczego nie kasuje.
        home.Rig.Portal.Links.FavoritesEnabled = false;
        await home.Rig.Engine.CheckStatusAsync(default);
        await home.Tick();
        Assert.True(home.Portal[home.Copy]);
    }

    [Fact]
    public async Task ErrorKeepsTheChangeAndOlderFileIsResent()
    {
        await using var home = await CreateAsync();
        home.Rig.Portal.Faults.Add(new Fault("POST", "/favorites", "status", 503));
        home.Rig.Hearts.Set(home.User, home.Movie, true);
        await home.Tick();
        Assert.Equal("fault_503", home.Rig.Favorites.Error?.Code);
        await home.Tick();
        Assert.True(home.Portal[home.Copy]);
        Assert.Null(home.Rig.Favorites.Error);

        home.Link.FavoriteRevision = 100;
        home.Link.FavoriteRows.Clear();
        await home.Rig.Engine.CheckStatusAsync(default);
        await home.Tick();
        Assert.True(home.Portal[home.Copy]);
        Assert.Equal(101, home.Link.FavoriteRevision);
    }

    [Fact]
    public async Task NewLinkDoesNotWaitForTheOrdinaryStatus()
    {
        await using var home = await CreateAsync();
        var second = home.Rig.Watch.Add("Druga");
        home.Rig.Portal.Links.Accounts["a0000000-0000-4000-8000-000000000002"] = "Drugi";
        await home.Rig.Links.ConnectAsync(second, "a0000000-0000-4000-8000-000000000002", default);
        home.Rig.Hearts.Set(second, home.Movie, true);

        // Prośba tej osoby może przyjść, zanim plugin odświeży /status.
        var wish = home.Rig.Portal.Links.Wish(home.Rig.Links.Linked[second], true, 0, home.Copy);
        await home.Rig.Favorites.ListenAsync(default);
        Assert.Equal("done", home.Rig.Portal.Links.Wishes[wish].Result);
        await home.Tick();
        await home.Rig.TickAsync();
        await home.Tick();
        Assert.True(home.Rig.Portal.Links.Links[home.Rig.Links.Linked[second]].Favorites[home.Copy]);
        var asked = home.Rig.Sent("/status", "GET").Count;
        await home.Tick();
        await home.Rig.TickAsync();
        Assert.Equal(asked, home.Rig.Sent("/status", "GET").Count);
    }

    // ---------- portal → Jellyfin ----------

    [Fact]
    public async Task RequestChangesJellyfinAndComesBackAsState()
    {
        await using var home = await CreateAsync();
        Assert.Equal("done", await home.Ask(true));
        Assert.True(home.Rig.Hearts.Get(home.User, home.Movie).Favorite);
        await home.Tick();
        Assert.True(home.Portal[home.Copy]);

        // Powtórzenie nic nie zapisuje.
        Assert.Equal("done", await home.Ask(true));
        Assert.Single(home.Rig.Hearts.Writes);
        Assert.Equal("done", await home.Ask(false));
        await home.Tick();
        Assert.False(home.Portal[home.Copy]);
    }

    [Fact]
    public async Task LastChangeWinsAlsoAfterRestart()
    {
        await using var home = await CreateAsync();
        home.Rig.Hearts.Set(home.User, home.Movie, true);
        await home.Tick();
        Assert.Equal("superseded", await home.Ask(false, age: 60));
        Assert.True(home.Rig.Hearts.Get(home.User, home.Movie).Favorite);
        home.Rig.Start();
        await home.Rig.Engine.CheckStatusAsync(default);
        Assert.Equal("superseded", await home.Ask(false, age: 60));
        Assert.Equal("done", await home.Ask(false));

        // Zapis na prośbę portalu nie jest zmianą użytkownika, więc nie wygrywa z następną prośbą.
        Assert.Equal("done", await home.Ask(true, age: 0.5));
    }

    [Fact]
    public async Task OnlyOwnLinkedAccessibleSelectedTitlesCanBeChanged()
    {
        await using var home = await CreateAsync(series: true);
        var (rig, hearts) = (home.Rig, home.Rig.Hearts);
        var shows = rig.AddLibrary("Seriale", LibraryKind.Shows);
        var (series, episodes) = rig.AddSeries("Serial", shows);
        await rig.SelectAllAsync();
        await rig.FullAsync();
        Assert.Equal("done", await home.Ask(true, 0, rig.CopyId(shows, series.Id)));
        Assert.Equal("not_available", await home.Ask(true, 0, rig.CopyId(shows, episodes[0].VersionId)));
        Assert.Equal("not_available", await home.Ask(true, 0, new string('a', 64)));
        Assert.Equal("not_available", await home.Ask(true, 0, [.. Enumerable.Repeat(home.Copy, 51)]));
        Assert.Equal("not_available", await home.Ask(true, 0, home.Movie.ToString()));

        hearts.Hidden.Add(home.Movie);
        Assert.Equal("not_available", await home.Ask(true));
        hearts.Hidden.Clear();
        rig.Watch.Disabled.Add(home.User);
        Assert.Equal("not_available", await home.Ask(true));
        rig.Watch.Disabled.Clear();

        var foreign = rig.Portal.Links.Wish(Guid.NewGuid().ToString(), true, 0, home.Copy);
        await rig.Favorites.ListenAsync(default);
        Assert.Equal("not_available", rig.Portal.Links.Wishes[foreign].Result);
        Assert.Equal([(home.User, series.Id, true)], hearts.Writes);

        // Biblioteka odznaczona: kopia jest jeszcze w starej prośbie, ale nie wolno jej ruszyć.
        await rig.Engine.SelectLibrariesAsync([.. rig.Engine.View.Libraries.Where(l => l.Name == "Seriale").Select(l => l.Id)], default);
        Assert.Equal("not_available", await home.Ask(true));
        Assert.Single(hearts.Writes);
    }

    [Fact]
    public async Task VersionsAddToPrimaryAndRemoveEverywhere()
    {
        await using var home = await CreateAsync();
        var (rig, hearts) = (home.Rig, home.Rig.Hearts);
        var other = rig.AddMovie("Pierwszy", home.Library, group: home.Movie);
        await rig.FullAsync();
        hearts.Groups.Add([home.Movie, other.VersionId]);
        var copy = rig.CopyId(home.Library, other);
        Assert.Equal("done", await home.Ask(true, 0, copy));
        Assert.Equal((true, false), (hearts.Get(home.User, home.Movie).Favorite, hearts.Get(home.User, other.VersionId).Favorite));
        hearts.Set(home.User, other.VersionId, true);
        await Task.Delay(20);
        Assert.Equal("done", await home.Ask(false, 0, copy));
        Assert.Empty(hearts.Favorites(home.User));
    }

    [Fact]
    public async Task LostWriteIsRepeatedAndPlaybackIsNotUndone()
    {
        await using var home = await CreateAsync();
        var hearts = home.Rig.Hearts;
        var newest = new PlaybackState(false, 700, 1, DateTime.UtcNow);
        var once = true;
        hearts.OnWrite = (user, id) =>
        {
            if (once)
            {
                // Jellyfin zapisał postęp razem ze starym ulubionym.
                once = false;
                hearts.Set(user, id, false, UserDataSaveReason.PlaybackProgress, newest);
            }
        };
        Assert.Equal("done", await home.Ask(true));
        Assert.Equal((true, newest), (hearts.Get(home.User, home.Movie).Favorite, hearts.Get(home.User, home.Movie).Playback));

        // Odwrotnie: nasz zapis nadpisał postęp, o którym właśnie przyszło zdarzenie.
        var later = newest with { PositionTicks = 900, Played = true };
        once = true;
        hearts.OnWrite = (user, id) =>
        {
            if (once)
            {
                once = false;
                home.Rig.Favorites.Saved(user, id, UserDataSaveReason.PlaybackProgress, false, later);
            }
        };
        Assert.Equal("done", await home.Ask(false));
        Assert.Equal((false, later), (hearts.Get(home.User, home.Movie).Favorite, hearts.Get(home.User, home.Movie).Playback));
    }

    [Fact]
    public async Task ThreeLostWritesFailAndUserWinsDuringTheWrite()
    {
        await using var home = await CreateAsync();
        var hearts = home.Rig.Hearts;
        hearts.OnWrite = (user, id) => hearts.Set(user, id, false, UserDataSaveReason.PlaybackProgress);
        Assert.Equal("failed", await home.Ask(true));
        Assert.Equal(3, hearts.Writes.Count);
        hearts.OnWrite = (user, id) => hearts.Set(user, id, false);
        Assert.Equal("superseded", await home.Ask(true));
        Assert.Equal(4, hearts.Writes.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewerOfTwoRequestsForTheSameTitleWins(bool olderFirst)
    {
        await using var home = await CreateAsync();
        var links = home.Rig.Portal.Links;
        var (add, remove) = (string.Empty, string.Empty);
        foreach (var favorite in new[] { olderFirst, !olderFirst })
        {
            _ = favorite ? add = links.Wish(home.LinkId, true, 30, home.Copy) : remove = links.Wish(home.LinkId, false, 5, home.Copy);
        }

        await home.Rig.Favorites.ListenAsync(default);
        Assert.Equal(("superseded", "done"), (links.Wishes[add].Result, links.Wishes[remove].Result));
        Assert.Empty(home.Rig.Hearts.Favorites(home.User));
    }

    [Fact]
    public async Task LimitLeavesTheRestForLater()
    {
        await using var home = await CreateAsync();
        home.Rig.FavoriteOptions = home.Rig.FavoriteOptions with { WritesPerMinute = 2 };
        home.Rig.Start();
        await home.Rig.Engine.CheckStatusAsync(default);
        Assert.Equal("done", await home.Ask(true));
        Assert.Equal("done", await home.Ask(false));
        Assert.Null(await home.Ask(true));
        Assert.False(home.Rig.Hearts.Get(home.User, home.Movie).Favorite);
    }

    [Fact]
    public async Task ResultLostOnTheWayIsAnsweredAgain()
    {
        await using var home = await CreateAsync();
        home.Rig.Portal.Faults.Add(new Fault("POST", "/favorites/results", "drop_before", Times: 3));
        Assert.Null(await home.Ask(true));
        await home.Rig.Favorites.ListenAsync(default);
        Assert.Equal("done", home.Rig.Portal.Links.Wishes.Values.Single().Result);
        Assert.Single(home.Rig.Hearts.Writes);
    }

    [Fact]
    public async Task PortalWithoutRequestsIsAskedAgainOnlyAfterStatus()
    {
        await using var home = await CreateAsync();
        home.Rig.Portal.Links.NoRequests = true;
        for (var i = 0; i < 3; i++)
        {
            await home.Rig.Favorites.ListenAsync(default);
        }

        Assert.Single(home.Rig.Sent("/favorites/requests", "GET"));
        home.Rig.Portal.Links.NoRequests = false;
        await home.Rig.Engine.CheckStatusAsync(default);
        Assert.Equal("done", await home.Ask(true));
    }

    [Fact]
    public async Task StoppingDoesNotWaitForTheLongRequest()
    {
        await using var home = await CreateAsync();
        home.Rig.Portal.WaitSeconds = 45;
        using var stop = new CancellationTokenSource();
        var listening = home.Rig.Favorites.ListenAsync(stop.Token);
        await Task.Delay(200);
        Assert.False(listening.IsCompleted);
        var clock = Stopwatch.StartNew();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listening);
        Assert.True(clock.ElapsedMilliseconds < 1000);
    }

    [Fact]
    public async Task UnlinkingRemovesTheFileAndLogsStayAnonymous()
    {
        await using var home = await CreateAsync();
        home.Rig.Hearts.Set(home.User, home.Movie, true);
        await home.Tick();
        var file = Path.Combine(home.Rig.DataFolder, "ulubione", home.LinkId + ".json");
        Assert.True(File.Exists(file));
        await home.Ask(false);
        await home.Rig.Links.DisconnectAsync(home.LinkId, default);
        await home.Tick();
        Assert.False(File.Exists(file));
        var log = string.Join('\n', home.Rig.Log.Lines);
        Assert.DoesNotContain("Jellyfinowicz", log, StringComparison.Ordinal);
        Assert.DoesNotContain("Pierwszy", log, StringComparison.Ordinal);
    }
}
