using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Links;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Zapis ulubionego cofnął nowszy stan przy ostatniej próbie.</summary>
public sealed class FavoriteRestoreTests
{
    private const string Account = "a0000000-0000-4000-8000-000000000001";

    private sealed class Home(Rig rig, Guid user, Guid movie, string copy) : IAsyncDisposable
    {
        public Rig Rig => rig;

        public Guid User => user;

        public Guid Movie => movie;

        public string Copy => copy;

        public FakeFavorites Hearts => rig.Hearts;

        public FavoriteState State => rig.Hearts.Get(user, movie);

        /// <summary>Pozycja z ostatniego zapisu odtwarzacza.</summary>
        public int Position { get; private set; } = 900;

        public Task Step() => rig.Favorites.RestoreAsync(default);

        public async Task<string?> Ask(bool favorite)
        {
            var id = rig.Portal.Links.Wish(rig.Links.Linked[user], favorite, 0, [copy]);
            await rig.Favorites.ListenAsync(default);
            return rig.Portal.Links.Wishes[id].Result;
        }

        /// <summary>Zapis z innego wątku, jak od odtwarzacza.</summary>
        public void Other(Action action)
        {
            var thread = new Thread(() => action());
            thread.Start();
            thread.Join();
        }

        public void Play(PlaybackState state, UserDataSaveReason reason = UserDataSaveReason.PlaybackProgress)
            => Other(() => Hearts.Set(user, movie, State.Favorite, reason, state));

        /// <summary>Konflikt przy zapisach o numerach od pierwszego do ostatniego, licząc od teraz.</summary>
        public void Collide(int first, int last)
        {
            var start = Hearts.Writes.Count;
            Hearts.BeforeSave = () =>
            {
                var n = Hearts.Writes.Count - start;
                if (n >= first && n <= last)
                {
                    Play(new PlaybackState(false, ++Position, 1, DateTime.UtcNow));
                }
            };
        }

        public int LogLines(string text) => rig.Log.Lines.Count(l => l.Contains(text, StringComparison.Ordinal));

        public ValueTask DisposeAsync() => rig.DisposeAsync();
    }

    private static async Task<Home> CreateAsync(bool favorite = false)
    {
        var rig = await Rig.CreateAsync();
        rig.Portal.WaitSeconds = 0;
        (rig.Portal.Links.Enabled, rig.Portal.Links.FavoritesEnabled) = (true, true);
        var (library, movie) = await rig.SyncedAsync();
        var user = rig.Watch.Add("Jellyfinowicz");
        rig.Portal.Links.Accounts[Account] = "Portalowicz";
        await rig.Links.ConnectAsync(user, Account, default);
        await rig.Engine.CheckStatusAsync(default);
        var home = new Home(rig, user, movie.VersionId, rig.CopyId(library, movie));
        rig.Hearts.States[(user, movie.VersionId)] = new FavoriteState(movie.VersionId, favorite, new PlaybackState(false, 100, 1, DateTime.UtcNow));
        await rig.Favorites.TickAsync(default);
        await Task.Delay(20);
        return home;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictOnTheLastAttemptIsRestoredSeparately(bool favorite)
    {
        await using var home = await CreateAsync(!favorite);
        home.Collide(1, 3);
        Assert.Equal("done", await home.Ask(favorite));
        Assert.Equal((favorite, 902L), (home.State.Favorite, home.State.Playback.PositionTicks));
        await home.Step();
        Assert.Equal((favorite, 903L), (home.State.Favorite, home.State.Playback.PositionTicks));
        await home.Step();
        await home.Step();
        Assert.Equal(4, home.Hearts.Writes.Count);
        Assert.Equal(1, home.LogLines("Restored the playback state"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictsWhileRestoringEndWithTheNewestState(bool favorite)
    {
        await using var home = await CreateAsync(!favorite);
        home.Collide(1, 6);
        Assert.Equal("done", await home.Ask(favorite));
        for (var i = 0; i < 6; i++)
        {
            await home.Step();
        }

        Assert.Equal((favorite, 906L), (home.State.Favorite, home.State.Playback.PositionTicks));
    }

    [Fact]
    public async Task EndlessConflictsStopAfterFiveTriesAndAreLoggedWithoutTheTitle()
    {
        await using var home = await CreateAsync();
        home.Collide(1, int.MaxValue);
        Assert.Equal("done", await home.Ask(true));
        for (var i = 0; i < 10; i++)
        {
            await home.Step();
        }

        Assert.Equal(3 + 5, home.Hearts.Writes.Count);
        Assert.True(home.State.Favorite);
        Assert.Equal(1, home.LogLines("Could not restore the playback state"));
        Assert.Equal(0, home.LogLines("Pierwszy") + home.LogLines("Jellyfinowicz"));
    }

    [Theory]
    [InlineData(UserDataSaveReason.PlaybackProgress, false, 5000)]
    [InlineData(UserDataSaveReason.TogglePlayed, true, 0)]
    [InlineData(UserDataSaveReason.PlaybackFinished, false, 5000)]
    public async Task LaterChangeBeforeRestoringIsLeftAlone(UserDataSaveReason reason, bool played, long position)
    {
        await using var home = await CreateAsync();
        home.Collide(1, 3);
        await home.Ask(true);
        var later = new PlaybackState(played, position, 2, DateTime.UtcNow);
        home.Play(later, reason);
        await home.Step();
        await home.Step();
        Assert.Equal(later, home.State.Playback);
        Assert.Equal(3, home.Hearts.Writes.Count);
    }

    [Fact]
    public async Task SeekOverwrittenByTheRestoringItselfComesBack()
    {
        await using var home = await CreateAsync();
        home.Collide(1, 3);
        await home.Ask(true);
        var seek = new PlaybackState(false, 7000, 1, DateTime.UtcNow);
        var once = true;
        home.Hearts.BeforeSave = () =>
        {
            if (once)
            {
                once = false;
                home.Play(seek);
            }
        };
        await home.Step();
        Assert.Equal(903, home.State.Playback.PositionTicks);
        await home.Step();
        Assert.Equal(seek, home.State.Playback);
    }

    [Fact]
    public async Task StateNewerThanOurWriteIsNotTouchedEvenWithoutItsEvent()
    {
        // Zdarzenia dwóch zapisów mogą przyjść w odwrotnej kolejności. Rozstrzyga baza.
        await using var home = await CreateAsync();
        home.Collide(1, 3);
        await home.Ask(true);
        var newer = home.State with { Playback = new PlaybackState(false, 8000, 1, DateTime.UtcNow) };
        home.Hearts.States[(home.User, home.Movie)] = newer;
        await home.Step();
        await home.Step();
        Assert.Equal(newer, home.State);
    }

    [Fact]
    public async Task FavoriteChangedByTheUserAndOverwrittenComesBack()
    {
        await using var home = await CreateAsync(favorite: true);
        home.Hearts.BeforeSave = () =>
        {
            home.Hearts.BeforeSave = null;
            home.Play(new PlaybackState(false, 500, 1, DateTime.UtcNow));
        };
        Assert.Equal("done", await home.Ask(false));

        // Ta osoba usunęła film z ulubionych dokładnie wtedy, gdy plugin odtwarzał jej pozycję.
        home.Collide(1, 3);
        Assert.Equal("done", await home.Ask(true));
        home.Hearts.BeforeSave = () =>
        {
            home.Hearts.BeforeSave = null;
            home.Other(() => home.Hearts.Set(home.User, home.Movie, false));
            home.Hearts.States[(home.User, home.Movie)] = home.State with { Playback = new PlaybackState(false, 904, 1, DateTime.UtcNow) };
        };
        await home.Step();
        Assert.True(home.State.Favorite);
        await home.Step();
        Assert.False(home.State.Favorite);
        await home.Rig.Favorites.TickAsync(default);
        Assert.False(home.Rig.Portal.Links.Links[home.Rig.Links.Linked[home.User]].Favorites.GetValueOrDefault(home.Copy));
    }

    [Fact]
    public async Task NextRequestTakesOverTheRestoring()
    {
        await using var home = await CreateAsync();
        home.Collide(1, 3);
        Assert.Equal("done", await home.Ask(true));
        await Task.Delay(20);
        Assert.Equal("done", await home.Ask(false));
        await home.Step();
        Assert.Equal((false, 903L), (home.State.Favorite, home.State.Playback.PositionTicks));
    }

    [Fact]
    public async Task StoppingInTheMiddleRestoresAtOnce()
    {
        await using var home = await CreateAsync();
        home.Rig.FavoriteOptions = home.Rig.FavoriteOptions with { Settle = TimeSpan.FromSeconds(30) };
        home.Rig.Start();
        await home.Rig.Engine.CheckStatusAsync(default);
        home.Collide(1, 1);
        home.Rig.Portal.Links.Wish(home.Rig.Links.Linked[home.User], true, 0, [home.Copy]);
        using var stop = new CancellationTokenSource();
        var listening = home.Rig.Favorites.ListenAsync(stop.Token);
        while (home.Hearts.Writes.Count == 0 || home.State.Playback.PositionTicks != 100)
        {
            await Task.Delay(5);
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listening);
        home.Rig.Favorites.RestoreNow();
        Assert.Equal((true, 901L), (home.State.Favorite, home.State.Playback.PositionTicks));

        // Po starcie portal podaje prośbę jeszcze raz.
        home.Rig.FavoriteOptions = home.Rig.FavoriteOptions with { Settle = TimeSpan.Zero };
        home.Rig.Start();
        await home.Rig.Engine.CheckStatusAsync(default);
        await home.Rig.Favorites.ListenAsync(default);
        Assert.Equal("done", home.Rig.Portal.Links.Wishes.Values.Single().Result);
        Assert.Equal(901, home.State.Playback.PositionTicks);
    }

    [Fact]
    public async Task RestoringWorksWithFavoritesSwitchedOffAndStopsAfterUnlinking()
    {
        await using var home = await CreateAsync();
        home.Collide(1, 3);
        await home.Ask(true);
        home.Rig.Portal.Links.FavoritesEnabled = false;
        await home.Rig.Engine.CheckStatusAsync(default);
        await home.Step();
        Assert.Equal(903, home.State.Playback.PositionTicks);

        home.Rig.Portal.Links.FavoritesEnabled = true;
        await home.Rig.Engine.CheckStatusAsync(default);
        await home.Step();
        home.Collide(1, 3);
        await home.Ask(false);
        await home.Rig.Links.DisconnectAsync(home.Rig.Links.Linked[home.User], default);
        var writes = home.Hearts.Writes.Count;
        await home.Step();
        Assert.Equal(writes, home.Hearts.Writes.Count);
    }

    [Fact]
    public async Task RestoringDoesNotHoldUpTheLongRequest()
    {
        await using var home = await CreateAsync();
        home.Collide(1, 3);
        await home.Ask(true);
        home.Rig.Portal.WaitSeconds = 45;
        using var stop = new CancellationTokenSource();
        var listening = home.Rig.Favorites.ListenAsync(stop.Token);
        await Task.Delay(100);
        await home.Step();
        Assert.False(listening.IsCompleted);
        Assert.Equal(903, home.State.Playback.PositionTicks);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listening);
    }
}
