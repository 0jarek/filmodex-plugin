using System.Text.Json.Nodes;
using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Sync;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Pierwszy import: do potwierdzenia portalu wychodzą tylko biblioteki, pełny przebieg i okładki.</summary>
public class ImportTests
{
    private static async Task<Rig> CreateAsync(string? initialization = "importing", SyncOptions? options = null)
        => await Rig.CreateAsync(options, portal: new FakePortal { Initialization = initialization });

    /// <summary>Przebieg jest przetworzony, ale portal jeszcze nie potwierdził wszystkich okładek.</summary>
    private static async Task<(MovieRef Movie, LibraryInfo Library)> WaitingForCoverAsync(Rig rig)
    {
        rig.Portal.HoldImport = true;
        var (movie, _, _) = await rig.WithCoverAsync();
        Assert.Equal("covers", rig.Engine.View.Import?.Stage);
        return (movie, rig.Catalog.Libraries[0]);
    }

    private static async Task FinishAsync(Rig rig)
    {
        rig.Portal.HoldImport = false;
        rig.Portal.JobsStuck = false;
        await rig.PollAsync();
        await rig.PollAsync();
        await rig.PollAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesWaitAndNoneIsLost(bool restart)
    {
        await using var rig = await CreateAsync();
        var library = rig.AddLibrary("Filmy");
        var (removed, changed) = (rig.AddMovie("Usuwany", library), rig.AddMovie("Stary tytuł", library));
        await WaitingForCoverAsync(rig);
        rig.AddMovie("Nowy", library);
        rig.Catalog.Movies.Remove(removed);
        rig.Replace(changed, changed with { Title = "Nowy tytuł" });
        rig.Engine.MarkDirty(changed.VersionId);
        rig.Engine.RequestFullDiff();
        if (restart)
        {
            rig.Start();
        }

        await rig.PollAsync();
        await rig.PollAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
        Assert.Equal(["Film", "Stary tytuł", "Usuwany"], rig.Titles());

        await FinishAsync(rig);
        Assert.Equal(["Film", "Nowy", "Nowy tytuł"], rig.Titles());
        Assert.Empty(rig.Portal.TooEarly);
        Assert.Null(rig.Engine.View.Import);
        Assert.NotNull(rig.Engine.View.ImportedAt);
        Assert.Single(rig.Sent("/complete"));
        var date = rig.Engine.View.ImportedAt;
        rig.Start();
        await rig.PollAsync();
        Assert.Equal(date, rig.Engine.View.ImportedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("importing")]
    public async Task ChangesWaitForFirstRunJobs(string? initialization)
    {
        await using var rig = await CreateAsync(initialization, new SyncOptions { Quiet = TimeSpan.Zero, BackoffBase = TimeSpan.Zero, JobPoll = TimeSpan.FromMilliseconds(5), JobWait = TimeSpan.Zero, RunCheckInterval = TimeSpan.Zero });
        var library = rig.AddLibrary("Filmy");
        var first = rig.AddMovie("Pierwszy", library);
        rig.Portal.JobsStuck = true;
        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Processing, await rig.FullAsync());
        Assert.Equal(("processing", initialization is not null), (rig.Engine.View.Import!.Stage, rig.Engine.View.Import.Confirms));
        rig.AddMovie("Drugi", library);
        rig.Engine.RequestFullDiff();
        rig.Portal.RefreshCopies.Add(rig.CopyId(library, first));
        await rig.PollAsync();
        Assert.Empty(rig.Sent("/sync/changes"));

        await FinishAsync(rig);
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
        Assert.Empty(rig.Portal.TooEarly);
        Assert.Equal(initialization is not null, rig.Engine.View.ImportedAt is not null);
    }

    [Fact]
    public async Task OldPortalGetsChangesWhenFirstRunCouldNotFinish()
    {
        await using var rig = await CreateAsync(null);
        var library = rig.AddLibrary("Filmy");
        rig.AddMovie("Pierwszy", library);
        var broken = rig.AddMovie("Nieczytelny", library);
        rig.Catalog.Unreadable.Add(broken.VersionId);
        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        rig.AddMovie("Drugi", library);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
    }

    [Fact]
    public async Task NothingStartsBeforeLibrariesAreChosen()
    {
        await using var rig = await CreateAsync();
        rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        await rig.TickAsync();
        Assert.Equal(FullSyncResult.NotActive, await rig.FullAsync());
        Assert.Equal(0, rig.FullRequests);
        Assert.Equal("libraries", rig.Engine.View.Import?.Stage);
        Assert.DoesNotContain(rig.Portal.Requests, r => r.Path.Contains("/sync/", StringComparison.Ordinal) || r.Path.EndsWith("/libraries", StringComparison.Ordinal));

        await rig.SelectAllAsync();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        await rig.FullAsync();
        await rig.PollAsync();
        Assert.Equal(["Film"], rig.Titles());
        Assert.NotNull(rig.Engine.View.ImportedAt);
    }

    [Fact]
    public async Task NewLibraryChoiceDuringImportStartsNewRun()
    {
        await using var rig = await CreateAsync();
        var (_, library) = await WaitingForCoverAsync(rig);
        rig.AddMovie("Drugi", rig.AddLibrary("Inne"));
        await rig.Engine.RefreshLibrariesAsync(default);
        var ids = rig.Engine.View.Libraries.ToDictionary(l => l.Name, l => l.Id);

        // Ten sam wybór niczego nie zaczyna od nowa.
        await rig.Engine.SelectLibrariesAsync([ids[library.Name]], default);
        Assert.False(rig.Store.State.FullSyncNeeded);
        await rig.Engine.SelectLibrariesAsync([ids["Inne"]], default);
        await rig.TickAsync();
        Assert.True(rig.FullRequests > 0);
        await rig.FullAsync();
        Assert.Equal(["Drugi"], rig.Titles());
        Assert.Empty(rig.Sent("/sync/changes"));
        await FinishAsync(rig);
        Assert.NotNull(rig.Engine.View.ImportedAt);
    }

    [Fact]
    public async Task ManyChangesDuringImportDoNotStartSecondRun()
    {
        await using var rig = await CreateAsync(options: new SyncOptions { Quiet = TimeSpan.Zero, BackoffBase = TimeSpan.Zero, JobPoll = TimeSpan.FromMilliseconds(5), MaxDirty = 3 });
        var (_, library) = await WaitingForCoverAsync(rig);
        for (var i = 0; i < 10; i++)
        {
            rig.Engine.MarkDirty(rig.AddMovie("Nowy " + i, library).VersionId);
        }

        await rig.PollAsync();
        Assert.False(rig.Store.State.FullSyncNeeded);
        await FinishAsync(rig);
        if (rig.Store.State.FullSyncNeeded)
        {
            await rig.FullAsync();
        }

        Assert.Equal(11, rig.Titles().Count);
        Assert.Empty(rig.Portal.TooEarly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("complete")]
    public async Task WorkingInstanceDoesNotStartOver(string? initialization)
    {
        await using var rig = await CreateAsync(null);
        var (library, _) = await rig.SyncedAsync();
        rig.Portal.Initialization = initialization;
        rig.Start();
        rig.AddMovie("Drugi", library);
        await rig.PollAsync();
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
        Assert.Single(rig.Sent("/complete"));
        Assert.Equal(0, rig.FullRequests);
        Assert.Null(rig.Engine.View.Import);
        Assert.Null(rig.Engine.View.ImportedAt);
    }

    [Fact]
    public async Task NewInstanceStartsImportAgain()
    {
        await using var rig = await CreateAsync();
        await rig.SyncedAsync();
        await rig.PollAsync();
        Assert.NotNull(rig.Engine.View.ImportedAt);
        rig.Portal.AddCode("KOD-2");
        rig.Portal.InstanceId = Guid.NewGuid().ToString();
        await rig.Engine.RegisterAsync(rig.Url, "KOD-2", "Test", "12.4.0", default);
        Assert.Null(rig.Engine.View.ImportedAt);
        Assert.Equal("libraries", rig.Engine.View.Import?.Stage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryWaitsAndUnmarkSurvivesRestart(bool restart)
    {
        await using var rig = await CreateAsync(null);
        rig.Portal.Links.Enabled = true;
        var (library, movie) = await rig.SyncedAsync();
        var second = rig.AddMovie("Drugi", library);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        var user = rig.Watch.Add("ktos");
        rig.Watch.Set(user, movie.VersionId, true);
        var account = Guid.NewGuid().ToString();
        rig.Portal.Links.Accounts[account] = "Konto";
        await rig.Links.TickAsync(default);
        await rig.Links.ConnectAsync(user, account, default);
        await rig.Links.TickAsync(default);
        var link = rig.Portal.Links.Links.Values.Single();
        Assert.True(link.History[rig.CopyId(library, movie)].Watched);
        var before = rig.Sent("/history").Count;

        rig.Portal.Initialization = "importing";
        rig.Portal.JobsStuck = true;
        await rig.Engine.CheckStatusAsync(default);
        rig.Watch.Set(user, movie.VersionId, false);
        rig.Links.Saved(user, movie.VersionId, UserDataSaveReason.TogglePlayed, false, 0);
        rig.Watch.Set(user, second.VersionId, true);
        rig.Links.Saved(user, second.VersionId, UserDataSaveReason.TogglePlayed, true, 0);
        await rig.Links.TickAsync(default);
        if (restart)
        {
            // Bez KeepCleared przy zamykaniu, jak po nagłym wyłączeniu.
            rig.Start();
            await rig.Engine.CheckStatusAsync(default);
            await rig.Links.TickAsync(default);
        }

        Assert.Equal(before, rig.Sent("/history").Count);
        Assert.False(rig.Links.View().Enabled);
        Assert.Single(rig.LinkStore.File.Links);

        rig.Portal.JobsStuck = false;
        await rig.PollAsync();
        await rig.Links.TickAsync(default);
        Assert.False(link.History[rig.CopyId(library, movie)].Watched);
        Assert.True(link.History[rig.CopyId(library, second)].Watched);
        Assert.Empty(rig.Portal.TooEarly);
    }

    // ---------- przebieg niepełny (partial) ----------

    private static async Task<(LibraryInfo Good, LibraryInfo Bad, string Hidden)> UnreadableAsync(Rig rig)
    {
        var (good, bad) = (rig.AddLibrary("Dobra"), rig.AddLibrary("Odłączona"));
        rig.AddMovie("Widoczny", good);
        var hidden = bad.Locations[0] + "-poza";
        Directory.Move(bad.Locations[0], hidden);
        await rig.SelectAllAsync();
        return (good, bad, hidden);
    }

    [Fact]
    public async Task UnreadableFolderEndsTheImportAndIsRepairedLater()
    {
        await using var rig = await CreateAsync();
        var (good, bad, hidden) = await UnreadableAsync(rig);
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.True(Rig.Json(Assert.Single(rig.Sent("/complete")))["partial"]!.GetValue<bool>());

        // Odłączony dysk mógłby zawiesić odczyt, więc plugin go nie pyta.
        Assert.True(rig.Catalog.DiskAsked["Widoczny"]);
        Assert.False(rig.Catalog.DiskAsked.GetValueOrDefault("Z dysku"));

        // Import skończony, ale ostrzeżenie zostaje.
        await rig.PollAsync();
        Assert.Null(rig.Engine.View.Import);
        Assert.NotNull(rig.Engine.View.ImportedAt);
        Assert.Null(rig.Engine.View.LastFullSync);
        Assert.Equal("folders_blocked", rig.Engine.View.SyncError?.Code);
        rig.Start();
        await rig.PollAsync();
        Assert.Equal("folders_blocked", rig.Engine.View.SyncError?.Code);
        Assert.True(rig.Engine.View.ImportedPartly);
        rig.AddMovie("Nowy", good);
        rig.Engine.RequestFullDiff();
        await rig.PollAsync();
        Assert.Equal(["Nowy", "Widoczny"], rig.Titles());
        Assert.Equal(0, rig.FullRequests);

        Directory.Move(hidden, bad.Locations[0]);
        rig.AddMovie("Z dysku", bad);
        await rig.PollAsync();
        Assert.True(rig.FullRequests > 0);
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Null(Rig.Json(rig.Sent("/complete")[^1])["partial"]);
        Assert.Equal(["Nowy", "Widoczny", "Z dysku"], rig.Titles());
        Assert.Null(rig.Engine.View.SyncError);
        Assert.NotNull(rig.Engine.View.LastFullSync);
    }

    /// <summary>Ponowny przebieg po końcu importu nie wysyła już „partial”, ale danych nadal brakuje.</summary>
    [Fact]
    public async Task SecondIncompleteRunStillSaysThatDataIsMissing()
    {
        await using var rig = await CreateAsync();
        await UnreadableAsync(rig);
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        await rig.PollAsync();
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.Single(rig.Sent("/complete"));
        Assert.NotNull(rig.Engine.View.ImportedAt);
        Assert.True(rig.Engine.View.ImportedPartly);
        rig.Start();
        Assert.True(rig.Engine.View.ImportedPartly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("complete")]
    public async Task PartialIsSentOnlyDuringTheFirstImport(string? initialization)
    {
        await using var rig = await CreateAsync(initialization);
        await UnreadableAsync(rig);
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.Empty(rig.Sent("/complete"));
    }

    [Fact]
    public async Task PortalWithoutPartialRemovesNothing()
    {
        await using var rig = await CreateAsync();
        rig.Portal.KnowsPartial = false;
        var (good, bad) = (rig.AddLibrary("Dobra"), rig.AddLibrary("Odłączana"));
        rig.AddMovie("Widoczny", good);
        var lost = rig.AddMovie("Z dysku", bad);
        rig.Portal.HoldImport = true;
        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Directory.Move(bad.Locations[0], bad.Locations[0] + "-poza");
        rig.Catalog.Movies.Remove(lost);
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.Single(rig.Sent("/complete"));
        Assert.Equal(["Widoczny", "Z dysku"], rig.Titles());
    }

    // ---------- data dodania ----------

    [Fact]
    public async Task DateAddedAloneSendsNothingUntilTheFullSync()
    {
        await using var rig = await CreateAsync(null);
        var (library, movie) = await rig.SyncedAsync();
        var hash = rig.Store.State.Copies[rig.CopyId(library, movie)].Hash;
        rig.Catalog.Details[movie.VersionId] = new MovieDetails { Added = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) };
        rig.Engine.RequestFullDiff();
        await rig.PollAsync();
        await rig.PollAsync();
        Assert.Empty(rig.Sent("/sync/changes"));

        await rig.FullAsync();
        Assert.Equal("2026-12-01T00:00:00+00:00", Rig.Json(rig.Sent("/batches")[^1])["items"]![0]!["addedAt"]!.GetValue<string>());
        Assert.Equal(hash, rig.Store.State.Copies[rig.CopyId(library, movie)].Hash);

        // Prawdziwa zmiana wychodzi razem z datą.
        rig.Catalog.Details[movie.VersionId] = rig.Catalog.Details[movie.VersionId] with { OriginalTitle = "Nowy" };
        rig.Engine.RequestFullDiff();
        await rig.PollAsync();
        Assert.NotNull(Rig.Json(Assert.Single(rig.Sent("/sync/changes")))["upserts"]![0]!["addedAt"]);
    }

    [Fact]
    public async Task FileDataFromAnOlderVersionWaitsForTheFullSyncAndLaterChangesGoOutOnce()
    {
        await using var rig = await CreateAsync(null);
        var (library, movie) = await rig.SyncedAsync();
        var entry = rig.Store.State.Copies[rig.CopyId(library, movie)];
        var hash = entry.Hash;
        FileFacts File(long size) => new() { Size = size, SizeOnDisk = size, RuntimeTicks = TimeSpan.FromSeconds(100).Ticks, Bitrate = (int)(size * 8 / 100), Container = "mkv", HasVideo = true };
        async Task<JsonNode?> CompareAsync(FileFacts file)
        {
            var before = rig.Sent("/sync/changes").Count;
            rig.Catalog.Details[movie.VersionId] = new MovieDetails { File = file };
            rig.Engine.RequestFullDiff();
            await rig.PollAsync();
            rig.Engine.RequestFullDiff();
            await rig.PollAsync();
            var sent = rig.Sent("/sync/changes").Skip(before).ToList();
            return sent.Count == 0 ? null : Rig.Json(Assert.Single(sent))["upserts"]![0]!["technical"]!["file"];
        }

        // Tak wygląda wpis zapisany przez 0.6.0.
        entry.FileHash = null;
        Assert.Null(await CompareAsync(File(1_000_000)));
        await rig.FullAsync();
        Assert.Equal(1_000_000, Rig.Json(rig.Sent("/batches")[^1])["items"]![0]!["technical"]!["file"]!["sizeBytes"]!.GetValue<long>());
        Assert.Equal(hash, rig.Store.State.Copies[rig.CopyId(library, movie)].Hash);

        // Kopiowanie na miejsce starego pliku: raz „nie wiadomo”, potem raz gotowe dane.
        Assert.Null((await CompareAsync(File(2_000_000) with { SizeOnDisk = 2_500_000 }))!["sizeBytes"]);
        Assert.Null(await CompareAsync(File(3_000_000) with { SizeOnDisk = 3_500_000 }));
        Assert.Null(await CompareAsync(File(4_000_000) with { SizeOnDisk = 4_500_000 }));
        Assert.Equal(5_000_000, (await CompareAsync(File(5_000_000)))!["sizeBytes"]!.GetValue<long>());
    }
}
