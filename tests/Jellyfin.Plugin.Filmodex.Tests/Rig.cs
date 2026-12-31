using Xunit;
using System.Text.Json.Nodes;
using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Links;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Storage;
using Jellyfin.Plugin.Filmodex.Sync;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Biblioteka filmów w pamięci, z prawdziwymi folderami na dysku.</summary>
public sealed class FakeCatalog : ICatalog
{
    public List<LibraryInfo> Libraries { get; } = [];

    public List<MovieRef> Movies { get; } = [];

    public Dictionary<Guid, MovieDetails> Details { get; } = [];

    public List<SeriesRef> Series { get; } = [];

    public List<EpisodeRef> Episodes { get; } = [];

    public Dictionary<Guid, SeriesDetails> SeriesDetails { get; } = [];

    public Dictionary<Guid, EpisodeDetails> EpisodeDetails { get; } = [];

    /// <summary>Ile razy silnik czytał listy i szczegóły.</summary>
    public int MovieLists { get; set; }

    public int SeriesLists { get; set; }

    public int EpisodeReads { get; set; }

    public int SeriesReads { get; set; }

    public HashSet<Guid> MissingFiles { get; } = [];

    public HashSet<Guid> Unreadable { get; } = [];

    public Action<MovieRef>? OnRead { get; set; }

    /// <summary>Czy przy ostatnim odczycie wolno było zapytać dysk.</summary>
    public Dictionary<string, bool> DiskAsked { get; } = [];

    public bool IsScanRunning { get; set; }

    public IReadOnlyList<LibraryInfo> GetLibraries() => [.. Libraries];

    public IReadOnlyList<MovieRef> ListMovies()
    {
        MovieLists++;
        return [.. Movies];
    }

    public IReadOnlyList<SeriesRef> ListSeries()
    {
        SeriesLists++;
        return [.. Series];
    }

    public SeriesRef? FindSeries(Guid id) => Series.FirstOrDefault(s => s.Id == id);

    public IReadOnlyList<EpisodeRef> ListEpisodes() => [.. Episodes];

    public EpisodeRef? FindEpisode(Guid id) => Episodes.FirstOrDefault(e => e.VersionId == id);

    public bool FileExists(EpisodeRef episode) => File.Exists(episode.Path);

    public SeriesDetails Read(SeriesRef series)
    {
        SeriesReads++;
        return SeriesDetails.GetValueOrDefault(series.Id) ?? new SeriesDetails { Title = series.Title };
    }

    public EpisodeDetails Read(EpisodeRef episode, bool disk)
    {
        EpisodeReads++;
        return Unreadable.Contains(episode.VersionId)
            ? throw new IOException("/tajna/sciezka.mkv")
            : (EpisodeDetails.GetValueOrDefault(episode.VersionId) ?? new EpisodeDetails()) with { SeriesTitle = episode.SeriesTitle };
    }

    public LibraryStats Count(LibraryInfo info) => new(Movies.Count, Series.Count, Episodes.Count, 0, 0);

    public bool FileExists(MovieRef movie) => !MissingFiles.Contains(movie.VersionId);

    public MovieDetails Read(MovieRef movie, bool disk)
    {
        OnRead?.Invoke(movie);
        DiskAsked[movie.Title] = disk;
        return Unreadable.Contains(movie.VersionId) ? throw new IOException("/tajna/sciezka.mkv") : Details.GetValueOrDefault(movie.VersionId) ?? new MovieDetails();
    }
}

/// <summary>Konta i stan obejrzenia w pamięci. Zapamiętuje, o kogo plugin pytał.</summary>
public sealed class FakeWatch : IWatchSource
{
    public Dictionary<Guid, string> Accounts { get; } = [];

    public HashSet<Guid> Disabled { get; } = [];

    public Dictionary<(Guid User, Guid Version), WatchState> States { get; } = [];

    public HashSet<Guid> Asked { get; } = [];

    public int FullReads { get; private set; }

    public Guid Add(string name)
    {
        var id = Guid.NewGuid();
        Accounts[id] = name;
        return id;
    }

    public void Set(Guid user, Guid version, bool played, int minutes = 0, DateTimeOffset? at = null)
        => States[(user, version)] = new WatchState(version, played, TimeSpan.FromMinutes(minutes), TimeSpan.FromMinutes(100), at);

    public bool? UserExists(Guid userId) => Accounts.ContainsKey(userId) ? true : Accounts.Count > 0 ? false : null;

    public bool CanSignIn(Guid userId) => Accounts.ContainsKey(userId) && !Disabled.Contains(userId);

    /// <summary>Raz, tuż przed odczytem całości: udaje zdarzenie w tej samej chwili.</summary>
    public Action? OnReadAll;

    public IReadOnlyList<(Guid Id, string Name)> Users() => [.. Accounts.Select(a => (a.Key, a.Value))];

    public IReadOnlyDictionary<Guid, IReadOnlyList<WatchState>> ReadAll(IReadOnlyCollection<Guid> userIds)
    {
        FullReads++;
        Interlocked.Exchange(ref OnReadAll, null)?.Invoke();
        Asked.UnionWith(userIds);
        return userIds.ToDictionary(id => id, id => (IReadOnlyList<WatchState>)[.. States.Where(s => s.Key.User == id && (s.Value.Played || s.Value.Position > TimeSpan.Zero)).Select(s => s.Value)]);
    }

    public IReadOnlyList<WatchState> Read(Guid userId, IReadOnlyCollection<Guid> versionIds)
    {
        Asked.Add(userId);
        return [.. versionIds.Where(v => States.ContainsKey((userId, v))).Select(v => States[(userId, v)])];
    }
}

/// <summary>Ulubione w pamięci. Zapis zgłasza zdarzenie w tym samym wątku, jak Jellyfin.</summary>
public sealed class FakeFavorites : IFavoriteSource
{
    public Dictionary<(Guid User, Guid Id), FavoriteState> States { get; } = [];

    /// <summary>Pozycje, których nie ma albo do których nikt nie ma dostępu.</summary>
    public HashSet<Guid> Hidden { get; } = [];

    public List<Guid[]> Groups { get; } = [];

    public List<(Guid User, Guid Id, bool Favorite)> Writes { get; } = [];

    public Action<Guid, Guid, UserDataSaveReason, FavoriteState>? Saved { get; set; }

    /// <summary>Między odczytem a zapisem pluginu. Ustawiony tu stan plugin zaraz nadpisze, a zdarzenie o nim już przyszło.</summary>
    public Action? BeforeSave { get; set; }

    /// <summary>Wołane po zapisie pluginu, np. żeby udać równoczesny zapis Jellyfina.</summary>
    public Action<Guid, Guid>? OnWrite { get; set; }

    public static PlaybackState Nothing { get; } = new(false, 0, 0, null);

    public FavoriteState Get(Guid user, Guid id) => States.GetValueOrDefault((user, id)) ?? new FavoriteState(id, false, Nothing);

    public void Set(Guid user, Guid id, bool favorite, UserDataSaveReason reason = UserDataSaveReason.UpdateUserRating, PlaybackState? playback = null)
    {
        var state = new FavoriteState(id, favorite, playback ?? Get(user, id).Playback);
        States[(user, id)] = state;
        Saved?.Invoke(user, id, reason, state);
    }

    public IReadOnlySet<Guid> Favorites(Guid userId) => States.Where(s => s.Key.User == userId && s.Value.Favorite && !Hidden.Contains(s.Key.Id)).Select(s => s.Key.Id).ToHashSet();

    public IReadOnlyList<FavoriteState> Read(Guid userId, IReadOnlyCollection<Guid> ids) => [.. ids.Where(i => !Hidden.Contains(i)).Select(i => Get(userId, i))];

    public IReadOnlyList<Guid> Versions(Guid id) => Groups.FirstOrDefault(g => g.Contains(id)) ?? [id];

    public void Write(Guid userId, Guid id, bool? favorite, PlaybackState? playback, PlaybackState? expected)
    {
        // Jak w Jellyfinie: najpierw świeży odczyt, potem zapis całego wiersza.
        var now = Get(userId, id);
        var restore = playback is not null && expected?.Same(now.Playback) == true;
        if (favorite is null && !restore)
        {
            return;
        }

        Writes.Add((userId, id, favorite ?? now.Favorite));
        BeforeSave?.Invoke();
        Set(userId, id, favorite ?? now.Favorite, playback: restore ? playback : now.Playback);

        // Cudzy zapis zawsze przychodzi z innego wątku.
        var thread = new Thread(() => OnWrite?.Invoke(userId, id));
        thread.Start();
        thread.Join();
    }
}

public sealed class LogSink : ILoggerProvider, ILogger
{
    public List<string> Lines { get; } = [];

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Lines)
        {
            Lines.Add(formatter(state, exception) + exception);
        }
    }

    public void Dispose()
    {
    }
}

public sealed class FakeConverter : ICoverConverter
{
    public byte[] Output { get; set; } = [0xFF, 0xD8, 0xFF, 1, 2, 3];

    public bool Fails { get; set; }

    /// <summary>Wymiary oryginału; przerobiony obraz ma ConvertedSize.</summary>
    public (int Width, int Height) Size { get; set; } = (1000, 1500);

    public (int Width, int Height) ConvertedSize { get; set; } = (1000, 1500);

    public (int Width, int Height) GetSize(string path) => path.EndsWith("tymczasowa.jpg", StringComparison.Ordinal) ? ConvertedSize : Size;

    public int Calls { get; private set; }

    public bool ToJpeg(CoverSource source, string outputPath, int maxWidth, int maxHeight, int quality)
    {
        Calls++;
        if (Fails)
        {
            throw new InvalidDataException("/tajna/okladka.png");
        }

        File.WriteAllBytes(outputPath, Output);
        return true;
    }
}

/// <summary>Silnik pluginu połączony po prawdziwym HTTP z atrapą portalu.</summary>
public sealed class Rig : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly PortalClient _client;

    private Rig(WebApplication app, string url, SyncOptions options)
    {
        _app = app;
        Url = url;
        Options = options;
        Folder = Directory.CreateTempSubdirectory("filmodex-test-").FullName;
        _client = new PortalClient(new PortalClientOptions { RetryBase = TimeSpan.FromMilliseconds(5), Attempts = 3 }, "12.4.0");
        Start();
    }

    public FakePortal Portal { get; private init; } = null!;

    public FakeCatalog Catalog { get; } = new();

    public FakeConverter Converter { get; } = new();

    public LogSink Log { get; } = new();

    public SyncOptions Options { get; }

    public string Url { get; }

    public string Folder { get; }

    public string DataFolder => Path.Combine(Folder, "dane");

    public PluginStore Store { get; private set; } = null!;

    public SyncEngine Engine { get; private set; } = null!;

    public int FullRequests { get; private set; }

    public FakeWatch Watch { get; } = new();

    public LinkEngine Links { get; private set; } = null!;

    public FakeFavorites Hearts { get; } = new();

    public FavoriteEngine Favorites { get; private set; } = null!;

    public FavoriteOptions FavoriteOptions { get; set; } = new()
    {
        Quiet = TimeSpan.Zero, BackoffBase = TimeSpan.Zero, Confirm = TimeSpan.Zero, Pause = TimeSpan.Zero, Settle = TimeSpan.Zero, ListenBackoff = [TimeSpan.Zero]
    };

    public LinkStore LinkStore { get; private set; } = null!;

    public LinkOptions LinkOptions { get; set; } = new()
    {
        Quiet = TimeSpan.Zero, BackoffBase = TimeSpan.Zero, WaitingInterval = TimeSpan.Zero, TicketInterval = TimeSpan.Zero
    };

    public static async Task<Rig> CreateAsync(SyncOptions? options = null, bool connect = true, FakePortal? portal = null)
    {
        portal ??= new FakePortal();
        portal.CheckImages = false;
        var app = portal.Build("http://127.0.0.1:0");
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var rig = new Rig(app, url, options ?? new SyncOptions
        {
            Quiet = TimeSpan.Zero,
            BackoffBase = TimeSpan.Zero,
            FolderCheckInterval = TimeSpan.Zero,
            JobPoll = TimeSpan.FromMilliseconds(5)
        })
        { Portal = portal };
        if (connect)
        {
            await rig.Engine.RegisterAsync(url, "KOD-1", "Test", "12.4.0", default);
        }

        return rig;
    }

    /// <summary>Nowy silnik na tych samych plikach, jak po restarcie Jellyfina.</summary>
    public void Start()
    {
        Engine?.Dispose();
        Store = new PluginStore(DataFolder);
        var logs = new LoggerFactory([Log]);
        Engine = new SyncEngine(Store, Catalog, _client, new CoverService(Store, Converter, logs.CreateLogger<CoverService>()), logs.CreateLogger<SyncEngine>(), Options)
        {
            FullSyncRequested = () => FullRequests++
        };
        LinkStore = new LinkStore(DataFolder);
        Links = new LinkEngine(LinkStore, Engine, Watch, _client, logs.CreateLogger<LinkEngine>(), LinkOptions);
        Favorites = new FavoriteEngine(new FavoriteStore(DataFolder), Engine, Links, Watch, Hearts, logs.CreateLogger<FavoriteEngine>(), FavoriteOptions);
        Hearts.Saved = (user, id, reason, state) => Favorites.Saved(user, id, reason, state.Favorite, state.Playback);
    }

    /// <summary>Film z okładką na dysku, już po pełnej synchronizacji. Zwraca film, ścieżkę i skrót okładki.</summary>
    public async Task<(MovieRef Movie, string Path, string Sha)> WithCoverAsync(params Fault[] faults)
    {
        var movie = AddMovie("Film", AddLibrary("Filmy"));
        var path = System.IO.Path.Combine(Folder, "okladka.jpg");
        byte[] image = [0xFF, 0xD8, 0xFF, 1, 2, 3];
        File.WriteAllBytes(path, image);
        Catalog.Details[movie.VersionId] = new MovieDetails { Cover = new CoverSource(path, DateTime.UtcNow) };
        Portal.Faults.AddRange(faults);
        await SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await FullAsync());
        return (movie, path, RequestSigner.Hash(image));
    }

    /// <summary>Portal znów podaje listę brakujących okładek, a plugin na nią reaguje.</summary>
    public async Task PollAsync()
    {
        await Engine.CheckStatusAsync(default);
        await TickAsync();
        await TickAsync();
    }

    public LibraryInfo AddLibrary(string name, LibraryKind kind = LibraryKind.Movies)
    {
        var folder = Path.Combine(Folder, "media", name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plik"), "x");
        var library = new LibraryInfo(Guid.NewGuid().ToString("N"), name, [folder], kind);
        Catalog.Libraries.Add(library);
        return library;
    }

    public MovieRef AddMovie(string title, LibraryInfo library, string? tmdb = "1", Guid? group = null)
    {
        var id = Guid.NewGuid();
        var movie = new MovieRef(id, group ?? id, [library.Key!], title, 2020, new ProviderIdsPayload(null, tmdb, null));
        Catalog.Movies.Add(movie);
        return movie;
    }

    /// <summary>Serial z odcinkami jako prawdziwe pliki w folderze „Sezon 1”.</summary>
    public (SeriesRef Series, List<EpisodeRef> Episodes) AddSeries(string title, LibraryInfo library, int episodes = 3)
    {
        var folder = Path.Combine(library.Locations[0], title);
        Directory.CreateDirectory(Path.Combine(folder, "Sezon 1"));
        var series = new SeriesRef(Guid.NewGuid(), [library.Key!], title, folder);
        Catalog.Series.Add(series);
        return (series, [.. Enumerable.Range(1, episodes).Select(i => AddEpisode(series, i))]);
    }

    public EpisodeRef AddEpisode(SeriesRef series, int number)
    {
        var path = Path.Combine(series.Folder!, "Sezon 1", $"S01E{number:00}.mkv");
        File.WriteAllText(path, "x");
        var episode = new EpisodeRef(Guid.NewGuid(), series.Id, path, DateTime.UtcNow.Ticks);
        Catalog.Episodes.Add(episode);
        Catalog.EpisodeDetails[episode.VersionId] = new EpisodeDetails { Title = "Odcinek " + number, Path = path, SeriesTitle = series.Title, Season = 1, Number = number };
        return episode;
    }

    public string CopyId(LibraryInfo library, Guid id) => Store.CopyId(Store.State.Libraries.Single(l => l.Value.Key == library.Key).Key, id);

    public void Replace(MovieRef old, MovieRef updated) => Catalog.Movies[Catalog.Movies.IndexOf(old)] = updated;

    public async Task SelectAllAsync()
    {
        await Engine.RefreshLibrariesAsync(default);
        await Engine.SelectLibrariesAsync([.. Engine.View.Libraries.Select(l => l.Id)], default);
    }

    public async Task<(LibraryInfo Library, MovieRef Movie)> SyncedAsync()
    {
        var library = AddLibrary("Filmy");
        var movie = AddMovie("Pierwszy", library);
        await SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await FullAsync());
        return (library, movie);
    }

    public Task<FullSyncResult> FullAsync() => Engine.RunFullSyncAsync(new Progress<double>(), default);

    public Task TickAsync() => Engine.TickAsync(default);

    public string CopyId(LibraryInfo library, MovieRef movie) => Store.CopyId(Store.State.Libraries.Single(l => l.Value.Key == library.Key).Key, movie.VersionId);

    public List<string> Titles() => [.. Portal.Copies.Values.Select(c => c.Item["title"]!.GetValue<string>()).Order()];

    public List<Recorded> Sent(string pathPart, string method = "POST") => [.. Portal.Requests.Where(r => r.Method == method && r.Path.Contains(pathPart, StringComparison.Ordinal))];

    public static JsonNode Json(Recorded request) => JsonNode.Parse(request.BodyText)!;

    public async ValueTask DisposeAsync()
    {
        Engine.Dispose();
        _client.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(Folder, recursive: true);
    }
}
