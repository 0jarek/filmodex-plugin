using System.Net;
using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Sync;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Łączenie kont i historia oglądania.</summary>
public sealed class LinkTests
{
    private static readonly DateTimeOffset Monday = new(2026, 5, 4, 20, 0, 0, TimeSpan.Zero);

    private sealed class Home(Rig rig, LibraryInfo library, MovieRef movie, Guid user) : IAsyncDisposable
    {
        public Rig Rig => rig;

        public LibraryInfo Library => library;

        public MovieRef Movie => movie;

        public Guid User => user;

        public string Account { get; } = Guid.NewGuid().ToString();

        public string Copy => rig.CopyId(library, movie);

        public FakeLink Link => rig.Portal.Links.Links.Values.Single(l => l.State == "active");

        public HistoryRow? Row => Link.History.GetValueOrDefault(Copy);

        public List<Recorded> Sent => rig.Sent("/history");

        public Task Tick() => rig.Links.TickAsync(default);

        public void Save(UserDataSaveReason reason, bool played, int minutes = 0, DateTimeOffset? at = null)
        {
            rig.Watch.Set(user, movie.VersionId, played, minutes, at);
            rig.Links.Saved(user, movie.VersionId, reason, played, TimeSpan.FromMinutes(minutes).Ticks);
        }

        public async Task<string> LinkAsync()
        {
            rig.Portal.Links.Accounts[Account] = "Portalowicz";
            await rig.Links.ConnectAsync(user, Account, default);
            await Tick();
            return rig.LinkStore.File.Links.Single(l => l.UserId == user).LinkId;
        }

        public async Task Poll()
        {
            await rig.Engine.CheckStatusAsync(default);
            await Tick();
        }

        public ValueTask DisposeAsync() => rig.DisposeAsync();
    }

    private static async Task<Home> CreateAsync(bool history = true)
    {
        var rig = await Rig.CreateAsync();
        rig.Portal.Links.Enabled = history;
        var (library, movie) = await rig.SyncedAsync();
        var home = new Home(rig, library, movie, rig.Watch.Add("Jellyfinowicz"));
        await home.Tick();
        return home;
    }

    private static async Task<PortalException> Fails(Task task, string code)
    {
        var error = await Assert.ThrowsAsync<PortalException>(() => task);
        Assert.Equal(code, error.Code);
        return error;
    }

    // ---------- łączenie ----------

    [Fact]
    public async Task CodeLinksTheAccount()
    {
        await using var home = await CreateAsync();
        home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        home.Rig.Portal.Links.Accounts[home.Account] = "Portalowicz";
        var code = await home.Rig.Links.CreateCodeAsync(home.User, default);
        Assert.Matches("^[2-9A-Z]{5}-[2-9A-Z]{5}$", code.Code);
        Assert.Equal("waiting", (await home.Rig.Links.CheckCodeAsync(code.Ticket, default)).State);
        Assert.Empty(home.Rig.Links.View().Links);

        home.Rig.Portal.Links.Enter(code.Code, home.Account);
        var state = await home.Rig.Links.CheckCodeAsync(code.Ticket, default);
        Assert.Equal(("active", "Portalowicz"), (state.State, state.AccountName));
        await home.Tick();
        Assert.Equal((true, "unknown"), (home.Row!.Watched, home.Row.DateKind));
        Assert.True(home.Rig.Links.Own(home.User).Linked);
        await Fails(home.Rig.Links.CreateCodeAsync(home.User, default), "already_linked");
        Assert.Equal("expired", (await home.Rig.Links.CheckCodeAsync("zgadywany", default)).State);
    }

    [Fact]
    public async Task CodeWorksWhenThePageIsClosedAndAfterRestart()
    {
        await using var home = await CreateAsync();
        var code = await home.Rig.Links.CreateCodeAsync(home.User, default);
        home.Rig.Start();
        home.Rig.Portal.Links.Enter(code.Code, home.Account);
        await home.Rig.PollAsync();
        await home.Tick();
        Assert.Single(home.Rig.Links.View().Links);
    }

    [Fact]
    public async Task NewCodeReplacesTheOldOneAndTheHourlyLimitHolds()
    {
        await using var home = await CreateAsync();
        var codes = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            codes.Add((await home.Rig.Links.CreateCodeAsync(home.User, default)).Code);
        }

        var error = await Fails(home.Rig.Links.CreateCodeAsync(home.User, default), "too_many_codes");
        Assert.Equal(HttpStatusCode.TooManyRequests, error.Status);
        await home.Tick();
        Assert.Null(home.Rig.Portal.Links.Enter(codes[0], home.Account));
        Assert.NotNull(home.Rig.Portal.Links.Enter(codes[4], home.Account));

        // Limit jest osobny dla każdej osoby.
        await home.Rig.Links.CreateCodeAsync(home.Rig.Watch.Add("Druga"), default);
    }

    [Fact]
    public async Task TwoPeopleAtOnceGetTheirOwnLinks()
    {
        await using var home = await CreateAsync();
        var (rig, second) = (home.Rig, home.Rig.Watch.Add("Druga"));
        rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        rig.Watch.Set(second, home.Movie.VersionId, false, 40, Monday);
        rig.Portal.Links.Accounts["a"] = "A";
        rig.Portal.Links.Accounts["b"] = "B";
        var codes = await Task.WhenAll(rig.Links.CreateCodeAsync(home.User, default), rig.Links.CreateCodeAsync(second, default));
        rig.Portal.Links.Enter(codes[0].Code, "a");
        rig.Portal.Links.Enter(codes[1].Code, "b");
        await home.Tick();
        FakeLink Of(string account) => rig.Portal.Links.Links.Values.Single(l => l.Account == account);
        Assert.True(Of("a").History[home.Copy].Watched);
        Assert.Equal((false, 40), (Of("b").History[home.Copy].Watched, Of("b").History[home.Copy].Progress));
    }

    [Fact]
    public async Task LostCodeResponseIsNotRepeated()
    {
        await using var home = await CreateAsync();
        home.Rig.Portal.Faults.Add(new Fault("POST", "/links/codes", "drop_after"));
        await Fails(home.Rig.Links.CreateCodeAsync(home.User, default), "unreachable");
        Assert.Single(home.Rig.Sent("/links/codes"));
        Assert.NotNull((await home.Rig.Links.CreateCodeAsync(home.User, default)).Code);
    }

    [Fact]
    public async Task AdministratorLinksAndUnlinks()
    {
        await using var home = await CreateAsync();
        var id = await home.LinkAsync();
        await home.Rig.Links.RefreshNamesAsync(default);
        var link = Assert.Single(home.Rig.Links.View().Links);
        Assert.Equal(("Jellyfinowicz", "Portalowicz"), (link.UserName, link.AccountName));
        Assert.True(Assert.Single(await home.Rig.Links.AccountsAsync(default)).Linked);
        Assert.Empty(home.Rig.Links.View().Users);

        await home.Rig.Links.DisconnectAsync(id, default);
        Assert.Equal("ended", home.Rig.Portal.Links.Links[id].State);
        Assert.Empty(home.Rig.LinkStore.File.Links);
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.Empty(home.Sent);
    }

    [Fact]
    public async Task LinkMadeBeforeTheFirstStepStays()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Portal.Links.Enabled = true;
        await rig.SyncedAsync();
        rig.Portal.Links.Accounts["11111111-1111-4111-8111-111111111111"] = "Portalowicz";
        await rig.Links.ConnectAsync(rig.Watch.Add("Szybka"), "11111111-1111-4111-8111-111111111111", default);
        await rig.Links.TickAsync(default);
        Assert.Single(rig.Links.View().Links);
    }

    [Fact]
    public async Task UncertainLinkingIsRolledBack()
    {
        await using var home = await CreateAsync();
        home.Rig.Portal.Links.Accounts[home.Account] = "Portalowicz";
        home.Rig.Portal.Faults.Add(new Fault("PUT", "/links/", "drop_after", Times: 3));
        await Fails(home.Rig.Links.ConnectAsync(home.User, home.Account, default), "unreachable");
        await home.Rig.Links.ConnectAsync(home.User, home.Account, default);
        Assert.Single(home.Rig.Portal.Links.Links.Values, l => l.State == "active");
        Assert.Single(home.Rig.LinkStore.File.Links);

        await Fails(home.Rig.Links.ConnectAsync(home.Rig.Watch.Add("Druga"), home.Account, default), "already_linked");
        await Fails(home.Rig.Links.ConnectAsync(home.Rig.Watch.Add("Trzecia"), Guid.NewGuid().ToString(), default), "unknown_account");
        Assert.Single(home.Rig.LinkStore.File.Links);
    }

    [Fact]
    public async Task UnlinkingStopsSendingEvenWhenThePortalIsDown()
    {
        await using var home = await CreateAsync();
        var id = await home.LinkAsync();
        home.Rig.Portal.Faults.Add(new Fault("DELETE", "/links/", "status", 503));
        await home.Rig.Links.DisconnectAsync(id, default);
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        Assert.Equal("active", home.Rig.Portal.Links.Links[id].State);
        home.Rig.Start();
        await home.Rig.PollAsync();
        await home.Tick();
        Assert.Equal("ended", home.Rig.Portal.Links.Links[id].State);
        Assert.Empty(home.Sent);
        Assert.Empty(home.Rig.LinkStore.File.Links);
    }

    [Fact]
    public async Task DeletedJellyfinAccountEndsTheLink()
    {
        await using var home = await CreateAsync();
        var id = await home.LinkAsync();
        home.Rig.Watch.Accounts.Remove(home.User);
        var sameName = home.Rig.Watch.Add("Jellyfinowicz");
        home.Rig.Links.UserDeleted(home.User);
        await home.Tick();
        Assert.Equal("ended", home.Rig.Portal.Links.Links[id].State);
        Assert.False(home.Rig.Links.Own(sameName).Linked);
    }

    [Fact]
    public async Task AccountDeletedWhilePluginWasOffEndsTheLink()
    {
        await using var home = await CreateAsync();
        var id = await home.LinkAsync();

        // Jellyfin, który nie podał jeszcze żadnych kont, niczego nie dowodzi.
        var name = home.Rig.Watch.Accounts[home.User];
        home.Rig.Watch.Accounts.Clear();
        await home.Poll();
        Assert.Equal("active", home.Rig.Portal.Links.Links[id].State);

        home.Rig.Watch.Add(name);
        home.Rig.Start();
        await home.Poll();
        Assert.Equal("ended", home.Rig.Portal.Links.Links[id].State);
        Assert.Empty(home.Rig.LinkStore.File.Links);
    }

    // ---------- /status ----------

    [Fact]
    public async Task OldPortalChangesNothing()
    {
        await using var home = await CreateAsync(history: false);
        var before = home.Rig.Portal.Requests.Count;
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.False(home.Rig.Links.View().Enabled);
        Assert.False(home.Rig.Links.Own(home.User).Available);
        await Fails(home.Rig.Links.CreateCodeAsync(home.User, default), "links_unavailable");
        Assert.Equal(before, home.Rig.Portal.Requests.Count);
        Assert.Empty(home.Rig.Watch.Asked);
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("blocked")]
    [InlineData("old")]
    public async Task MissingListUnlinksNothingAndSendingResumes(string how)
    {
        await using var home = await CreateAsync();
        var id = await home.LinkAsync();
        var portal = home.Rig.Portal;
        (portal.Links.HideList, portal.Status, portal.Links.Enabled) = (how == "hidden", how == "blocked" ? "blocked" : "active", how != "old");
        await home.Poll();
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.Empty(home.Sent);
        Assert.Equal(id, Assert.Single(home.Rig.LinkStore.File.Links).LinkId);

        (portal.Links.HideList, portal.Status, portal.Links.Enabled) = (false, "active", true);
        await home.Poll();
        Assert.True(home.Row!.Watched);
    }

    [Fact]
    public async Task LinkEndedInPortalDisappears()
    {
        await using var home = await CreateAsync();
        var id = await home.LinkAsync();
        home.Rig.Portal.Links.Links[id].State = "ended";
        await home.Poll();
        Assert.Empty(home.Rig.LinkStore.File.Links);
        Assert.Empty(Directory.GetFiles(Path.Combine(home.Rig.DataFolder, "historia")));
    }

    [Fact]
    public async Task LinkYoungerThanStatusStays()
    {
        await using var home = await CreateAsync();
        home.Rig.Portal.Faults.Add(new Fault("GET", "/status", "delay_ms", 300));
        var poll = home.Rig.Engine.CheckStatusAsync(default);
        await Task.Delay(50);
        var id = await home.LinkAsync();

        // Lista w odpowiedzi jest starsza niż powiązanie, więc go jeszcze nie ma.
        home.Rig.Portal.Links.Links[id].State = "waiting";
        await poll;
        await home.Tick();
        Assert.Equal(id, Assert.Single(home.Rig.Links.View().Links).LinkId);
        await home.Poll();
        Assert.Empty(home.Rig.LinkStore.File.Links);
    }

    [Theory]
    [InlineData(410, "link_ended", false)]
    [InlineData(404, "unknown_link", true)]
    public async Task HistoryErrorsNeverForceLibrarySync(int status, string code, bool stays)
    {
        await using var home = await CreateAsync();
        await home.LinkAsync();
        var fulls = home.Rig.Sent("/complete").Count;
        home.Rig.Portal.Faults.Add(new Fault("POST", "/history", "status", status, Code: code));
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.Equal(stays, home.Rig.LinkStore.File.Links.Count == 1);
        await home.Rig.TickAsync();
        Assert.False(home.Rig.Store.State.FullSyncNeeded);
        Assert.Equal(0, home.Rig.FullRequests);
        Assert.Equal(fulls, home.Rig.Sent("/complete").Count);
        if (stays)
        {
            await home.Tick();
            Assert.True(home.Row!.Watched);
        }
    }

    [Fact]
    public async Task LostStateFileAsksToLinkAgain()
    {
        await using var home = await CreateAsync();
        var id = await home.LinkAsync();
        File.Delete(Path.Combine(home.Rig.DataFolder, "powiazania.json"));
        home.Rig.Start();
        await home.Poll();
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.Empty(home.Sent);
        await home.Rig.Links.RefreshNamesAsync(default);
        Assert.Equal((id, "Portalowicz"), Assert.Single(home.Rig.Links.View().Orphans.Select(o => (o.LinkId, o.AccountName))));

        await home.Rig.Links.DisconnectAsync(id, default);
        Assert.Empty(home.Rig.Links.View().Orphans);
        await home.LinkAsync();
        Assert.True(home.Row!.Watched);
        await Fails(home.Rig.Links.DisconnectAsync(Guid.NewGuid().ToString(), default), "unknown_link");
    }

    [Fact]
    public async Task DisconnectingTheServerForgetsLinks()
    {
        await using var home = await CreateAsync();
        await home.LinkAsync();
        await home.Rig.Engine.DisconnectAsync(default);
        await home.Tick();
        Assert.Empty(home.Rig.LinkStore.File.Links);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task FilesAreReadableOnlyByJellyfin()
    {
        await using var home = await CreateAsync();
        home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        var id = await home.LinkAsync();
        const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(Owner, File.GetUnixFileMode(Path.Combine(home.Rig.DataFolder, "powiazania.json")));
        Assert.Equal(Owner, File.GetUnixFileMode(Path.Combine(home.Rig.DataFolder, "historia", id + ".json")));
        Assert.Equal(Owner | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(home.Rig.DataFolder, "historia")));
    }

    // ---------- skąd brać historię ----------

    [Fact]
    public async Task WholeMovieTakesFewRequestsAndHasOneDate()
    {
        await using var home = await CreateAsync();
        await home.LinkAsync();
        home.Save(UserDataSaveReason.PlaybackStart, false);
        for (var minute = 1; minute <= 90; minute++)
        {
            home.Save(UserDataSaveReason.PlaybackProgress, false, minute, DateTimeOffset.UtcNow);
            await home.Tick();
        }

        Assert.Empty(home.Sent);
        for (var i = 0; i < 10; i++)
        {
            // Po 90% Jellyfin zeruje pozycję i zapisuje dalej.
            home.Save(UserDataSaveReason.PlaybackProgress, true, 0, DateTimeOffset.UtcNow);
            await home.Tick();
        }

        Assert.Single(home.Sent);
        Assert.Equal((true, "played", (int?)null), (home.Row!.Watched, home.Row.DateKind, home.Row.Progress));
        var date = home.Row.WatchedAt;
        home.Save(UserDataSaveReason.PlaybackFinished, true, 0, DateTimeOffset.UtcNow);
        home.Rig.Links.Completed(home.User, home.Movie.VersionId);
        await home.Tick();
        Assert.Single(home.Sent);
        Assert.Equal(date, home.Row.WatchedAt);
    }

    [Fact]
    public async Task StopSendsProgressAndCompletionClearsIt()
    {
        await using var home = await CreateAsync();
        await home.LinkAsync();
        home.Save(UserDataSaveReason.PlaybackFinished, false, 40, Monday);
        await home.Tick();
        Assert.Equal((false, 40, "2026-05-04T20:00:00+00:00"), (home.Row!.Watched, home.Row.Progress, home.Row.ProgressAt));
        Assert.DoesNotContain("watched\"", home.Sent[^1].BodyText, StringComparison.Ordinal);

        home.Save(UserDataSaveReason.PlaybackFinished, true, 0, DateTimeOffset.UtcNow);
        home.Rig.Links.Completed(home.User, home.Movie.VersionId);
        await home.Tick();
        Assert.Equal((true, "played", (int?)null), (home.Row.Watched, home.Row.DateKind, home.Row.Progress));
    }

    [Fact]
    public async Task RewatchKeepsTheOldDateUntilItEnds()
    {
        await using var home = await CreateAsync();
        home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        await home.LinkAsync();
        home.Save(UserDataSaveReason.PlaybackStart, true, 0, Monday.AddDays(3));

        // Początek ponownego oglądania: pozycja jeszcze zero, a „obejrzane” zostało z poprzedniego razu.
        home.Save(UserDataSaveReason.PlaybackProgress, true, 0, Monday.AddDays(3));
        await home.Tick();
        Assert.Single(home.Sent);
        home.Save(UserDataSaveReason.PlaybackFinished, true, 0, Monday.AddDays(3));
        await home.Tick();
        Assert.Single(home.Sent);

        home.Save(UserDataSaveReason.PlaybackFinished, true, 30, Monday.AddDays(3));
        await home.Tick();
        Assert.Equal((true, "2026-05-04T20:00:00+00:00", 30), (home.Row!.Watched, home.Row.WatchedAt, home.Row.Progress));
        home.Save(UserDataSaveReason.PlaybackFinished, true, 0, DateTimeOffset.UtcNow);
        home.Rig.Links.Completed(home.User, home.Movie.VersionId);
        await home.Tick();
        Assert.Equal("played", home.Row.DateKind);
        Assert.NotEqual("2026-05-04T20:00:00+00:00", home.Row.WatchedAt);
    }

    [Fact]
    public async Task ManualMarkAndUnmark()
    {
        await using var home = await CreateAsync();
        await home.LinkAsync();
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.Equal((true, "marked"), (home.Row!.Watched, home.Row.DateKind));

        home.Save(UserDataSaveReason.TogglePlayed, false);
        await home.Tick();
        Assert.False(home.Row.Watched);
        Assert.Contains("\"watched\":false", home.Sent[^1].BodyText, StringComparison.Ordinal);

        // Drugie odznaczenie nie ma już czego cofać.
        home.Save(UserDataSaveReason.UpdateUserData, false);
        await home.Tick();
        Assert.Equal(2, home.Sent.Count);
    }

    [Fact]
    public async Task VersionsAndTwoLibrariesAreSeparateCopies()
    {
        await using var home = await CreateAsync();
        var rig = home.Rig;
        var second = rig.AddLibrary("Druga");
        rig.Replace(home.Movie, home.Movie with { LibraryKeys = [home.Library.Key!, second.Key!] });
        var version = rig.AddMovie("Pierwszy", home.Library, group: home.Movie.VersionId);
        await rig.SelectAllAsync();
        await rig.FullAsync();
        await home.LinkAsync();
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.Equal(new[] { home.Copy, rig.CopyId(second, home.Movie) }.Order(), home.Link.History.Keys.Order());
        Assert.False(home.Link.History.ContainsKey(rig.CopyId(home.Library, version)));
    }

    [Fact]
    public async Task EpisodesAreSentButSeriesAreNot()
    {
        await using var home = await CreateAsync();
        var rig = home.Rig;
        rig.Portal.ItemTypes = ["movie", "series", "episode"];
        var shows = rig.AddLibrary("Seriale", LibraryKind.Shows);
        var (series, episodes) = rig.AddSeries("Serial", shows);
        await rig.Engine.CheckStatusAsync(default);
        await rig.SelectAllAsync();
        await rig.FullAsync();
        rig.Watch.Set(home.User, episodes[1].VersionId, true, at: Monday);
        rig.Watch.Set(home.User, series.Id, true, at: Monday);
        await home.LinkAsync();
        Assert.Equal(rig.CopyId(shows, episodes[1].VersionId), Assert.Single(home.Link.History).Key);
    }

    // ---------- zniknięcia: brak danych niczego nie kasuje ----------

    public static TheoryData<string> Disappearances => ["file", "restored", "import", "library", "user-data", "rating", "progress"];

    [Theory]
    [MemberData(nameof(Disappearances))]
    public async Task MissingDataNeverSendsFalse(string what)
    {
        await using var home = await CreateAsync();
        var rig = home.Rig;
        rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        await home.LinkAsync();
        Assert.True(home.Row!.Watched);

        rig.Watch.States.Clear();
        switch (what)
        {
            case "file":
                rig.Catalog.Movies.Clear();
                rig.Engine.RequestFullDiff();
                await rig.TickAsync();
                break;
            case "library":
                await rig.Engine.SelectLibrariesAsync([], default);
                await rig.TickAsync();
                break;
            case "import":
                rig.Links.Saved(home.User, home.Movie.VersionId, UserDataSaveReason.Import, false, 0);
                break;
            case "rating":
                rig.Links.Saved(home.User, home.Movie.VersionId, UserDataSaveReason.UpdateUserRating, false, 0);
                break;
            case "progress":
                rig.Links.Saved(home.User, home.Movie.VersionId, UserDataSaveReason.PlaybackStart, false, 0);
                rig.Links.Saved(home.User, home.Movie.VersionId, UserDataSaveReason.PlaybackFinished, false, 0);
                break;
            case "restored":
                rig.Watch.Set(home.User, home.Movie.VersionId, false, 20, Monday);
                break;
        }

        rig.Start();
        await home.Poll();
        await rig.TickAsync();
        await home.Tick();
        Assert.DoesNotContain(home.Sent, r => r.BodyText.Contains("\"watched\":false", StringComparison.Ordinal));
        Assert.True(home.Row.Watched);
    }

    [Fact]
    public async Task CopyThatReturnsGetsItsStateWithoutAnEvent()
    {
        await using var home = await CreateAsync();
        await home.LinkAsync();
        var added = home.Rig.AddMovie("Wrócił", home.Library, "2");
        home.Rig.Watch.Set(home.User, added.VersionId, true, at: Monday);
        await home.Tick();
        Assert.Empty(home.Sent);
        home.Rig.Engine.RequestFullDiff();
        await home.Rig.TickAsync();
        await home.Tick();
        Assert.Equal(home.Rig.CopyId(home.Library, added), Assert.Single(home.Link.History).Key);
    }

    [Fact]
    public async Task UnknownCopiesAreRetriedAfterLibrarySyncOnly()
    {
        await using var home = await CreateAsync();
        home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        home.Rig.Portal.ForgottenCopies.Add(home.Copy);
        await home.LinkAsync();
        await home.Poll();
        await home.Tick();
        Assert.Single(home.Sent);

        home.Rig.Portal.ForgottenCopies.Clear();
        await home.Rig.FullAsync();
        await home.Tick();
        Assert.Equal(2, home.Sent.Count);
        Assert.True(home.Row!.Watched);
        await home.Rig.FullAsync();
        await home.Tick();
        Assert.Equal(2, home.Sent.Count);
    }

    // ---------- awarie i rewizje ----------

    [Theory]
    [InlineData("status")]
    [InlineData("drop_before")]
    [InlineData("drop_after")]
    public async Task PortalFailureLosesNothing(string action)
    {
        await using var home = await CreateAsync();
        await home.LinkAsync();
        home.Rig.Portal.Faults.Add(new Fault("POST", "/history", action, 503));
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.NotNull(home.Rig.Links.View().Error);
        await home.Tick();
        Assert.Equal((true, "marked"), (home.Row!.Watched, home.Row.DateKind));
        Assert.Null(home.Rig.Links.View().Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnmarkSurvivesOutageAndRestart(bool attempted)
    {
        await using var home = await CreateAsync();
        home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        await home.LinkAsync();
        home.Save(UserDataSaveReason.TogglePlayed, false);
        if (attempted)
        {
            home.Rig.Portal.Faults.Add(new Fault("POST", "/history", "drop_before"));
            await home.Tick();
        }
        else
        {
            home.Rig.Links.KeepCleared();
        }

        Assert.True(home.Row!.Watched);
        home.Rig.Start();
        await home.Poll();
        Assert.False(home.Row.Watched);
        await home.Tick();
        var count = home.Sent.Count;
        home.Rig.Start();
        await home.Poll();
        Assert.Equal(count, home.Sent.Count);
    }

    [Fact]
    public async Task UnmarkTakenBackBeforeSendingIsNotSent()
    {
        await using var home = await CreateAsync();
        home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        await home.LinkAsync();
        home.Save(UserDataSaveReason.TogglePlayed, false);
        home.Rig.Links.KeepCleared();
        home.Rig.Start();
        home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        await home.Poll();
        home.Rig.Watch.States.Clear();
        home.Rig.Start();
        await home.Poll();
        Assert.True(home.Row!.Watched);
        Assert.Single(home.Sent);
    }

    [Fact]
    public async Task OlderStateFileSendsEverythingAgain()
    {
        await using var home = await CreateAsync();
        home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, at: Monday);
        await home.LinkAsync();
        home.Link.LastRevision = 41;
        home.Row!.Revision = 41;
        home.Row.Watched = false;
        await home.Poll();
        Assert.True(home.Row.Watched);
        Assert.Equal(42, home.Row.Revision);
    }

    [Fact]
    public async Task FirstDownloadIsSplitAndNotRepeated()
    {
        await using var home = await CreateAsync();
        for (var i = 0; i < 2500; i++)
        {
            home.Rig.Watch.Set(home.User, home.Rig.AddMovie("Film " + i, home.Library, i.ToString()).VersionId, i % 5 > 0, i % 5 > 0 ? 0 : 50, Monday.AddMinutes(i));
        }

        await home.Rig.FullAsync();
        home.Rig.Portal.Links.MaxItems = 600;
        home.Rig.Portal.Faults.Add(new Fault("POST", "/history", "drop_before", Skip: 3));
        await home.LinkAsync();
        await home.Tick();
        Assert.Equal(2500, home.Link.History.Count);
        Assert.Equal(1, home.Rig.Watch.FullReads - 1);

        // Po awarii idzie tylko reszta, a po restarcie nic.
        Assert.Equal(2500, home.Sent.Where(r => r.Status == 200).Sum(r => Rig.Json(r)["items"]!.AsArray().Count));
        var count = home.Sent.Count;
        home.Rig.Start();
        await home.Poll();
        Assert.Equal(count, home.Sent.Count);
    }

    [Fact]
    public async Task BusySecondsAreCollectedIntoOneRequest()
    {
        await using var home = await CreateAsync();
        home.Rig.LinkOptions = home.Rig.LinkOptions with { Quiet = TimeSpan.FromMilliseconds(300) };
        home.Rig.Start();
        await home.Poll();
        await home.LinkAsync();
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.Empty(home.Sent);
        home.Save(UserDataSaveReason.TogglePlayed, false);
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await Task.Delay(350);
        await home.Tick();
        Assert.Single(home.Sent);
    }

    // ---------- prywatność ----------

    [Fact]
    public async Task NothingAboutPeopleLeavesJellyfin()
    {
        await using var home = await CreateAsync();
        var stranger = home.Rig.Watch.Add("Niepołączona");
        home.Rig.Watch.Set(stranger, home.Movie.VersionId, true, at: Monday);
        await home.LinkAsync();
        home.Rig.Links.Saved(stranger, home.Movie.VersionId, UserDataSaveReason.TogglePlayed, true, 0);
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        home.Save(UserDataSaveReason.TogglePlayed, false);
        home.Rig.Portal.Faults.Add(new Fault("POST", "/history", "status", 503));
        await home.Tick();
        await home.Tick();

        Assert.Equal([home.User], home.Rig.Watch.Asked);
        var everything = string.Join('\n', home.Rig.Portal.Requests.Select(r => r.Path + r.BodyText + string.Join(' ', r.Headers.Values)).Concat(home.Rig.Log.Lines));
        foreach (var secret in new[] { "Jellyfinowicz", "Niepołączona", "Portalowicz", home.User.ToString("D"), home.User.ToString("N"), stranger.ToString("D"), stranger.ToString("N"), home.Movie.VersionId.ToString("D"), home.Movie.VersionId.ToString("N") })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.OrdinalIgnoreCase);
        }

        var stored = string.Join('\n', Directory.GetFiles(home.Rig.DataFolder, "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".json", StringComparison.Ordinal)).Select(File.ReadAllText));
        Assert.DoesNotContain("Portalowicz", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("Jellyfinowicz", stored, StringComparison.Ordinal);
        Assert.DoesNotContain(stranger.ToString(), stored, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Oznaczenie w chwili pierwszego porównania: ani ono, ani jego rodzaj nie może zginąć.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task MarkingDuringTheFirstCompareStaysMarked(bool eventLater, bool oldDate)
    {
        await using var home = await CreateAsync();
        var at = oldDate ? Monday : DateTimeOffset.UtcNow;
        home.Rig.Watch.OnReadAll = () =>
        {
            home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, 0, at);
            if (!eventLater)
            {
                home.Rig.Links.Saved(home.User, home.Movie.VersionId, UserDataSaveReason.TogglePlayed, true, 0);
            }
        };
        await home.LinkAsync();
        if (eventLater)
        {
            // Jellyfin najpierw zapisuje bazę, a zdarzenie zgłasza chwilę potem.
            Assert.Equal("unknown", home.Row?.DateKind);
            home.Rig.Links.Saved(home.User, home.Movie.VersionId, UserDataSaveReason.TogglePlayed, true, 0);
        }

        await home.Tick();
        Assert.Equal((true, "marked"), (home.Row!.Watched, home.Row.DateKind));
        var sent = home.Sent.Count;
        await home.Tick();
        Assert.Equal(sent, home.Sent.Count);
    }

    /// <summary>Ponowne oznaczenie dawno obejrzanego filmu nie zmienia jego starej daty w „oznaczone teraz”.</summary>
    [Fact]
    public async Task MarkingAgainKeepsAnOldUnknownDate()
    {
        await using var home = await CreateAsync();
        home.Rig.Watch.Set(home.User, home.Movie.VersionId, true, 0, Monday);
        await home.LinkAsync();
        home.Save(UserDataSaveReason.TogglePlayed, true, at: Monday);
        await home.Tick();
        Assert.Equal("unknown", home.Row!.DateKind);
        Assert.Single(home.Sent);
    }
}
