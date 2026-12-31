using Xunit;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;

namespace Jellyfin.Plugin.Filmodex.Tests;

public class MappingTests
{
    private static readonly MovieRef Movie = new(Guid.NewGuid(), Guid.Empty, ["lib"], "Diuna", 2021, new ProviderIdsPayload("tt1160419", "438631", null));

    private static readonly MovieDetails Details = new()
    {
        OriginalTitle = "Dune",
        Language = "pl",
        Width = 3840,
        Height = 2160,
        VideoRange = "HDR10",
        VideoCodec = "hevc",
        Audio = [new("pol", "eac3", 6)],
        Subtitles = [new("pol", "subrip")],
        Overview = "Opis",
        Genres = ["Sci-Fi"],
        Countries = ["United States"],
        People = [new("Reżyser", "director", null), new("Aktor", "actor", "Rola")],
        RuntimeTicks = TimeSpan.FromMinutes(155).Ticks,
        AgeRating = "PL-12",
        CommunityRating = 7.782f
    };

    private static JsonNode Map(MovieRef movie, MovieDetails details, string? cover = null, params string[] fields)
        => JsonNode.Parse(Encoding.UTF8.GetString(Wire.Bytes(ItemMapper.Map(movie, details, "copy", "library", cover, fields))))!;

    [Fact]
    public void Film_kompletny_ma_dokladnie_postac_z_protokolu()
    {
        var expected = JsonNode.Parse("""
            {"copyId":"copy","libraryId":"library","type":"movie","title":"Diuna","originalTitle":"Dune","metadataLanguage":"pl","year":2021,
             "providerIds":{"imdb":"tt1160419","tmdb":"438631","tvdb":null},"coverSha256":"abc",
             "technical":{"width":3840,"height":2160,"videoRange":"HDR10","videoCodec":"hevc","audio":[{"language":"pol","codec":"eac3","channels":6}],
               "subtitles":[{"language":"pol","codec":"subrip"}],"edition":null,
               "file":{"sizeBytes":null,"durationSeconds":null,"bitrate":null,"container":null,"videoBitrate":null,"frameRate":null,"bitDepth":null,"hasVideo":null}},
             "extended":{"overview":"Opis","genres":["Sci-Fi"],"countries":["United States"],
               "people":[{"name":"Reżyser","role":"director","character":null},{"name":"Aktor","role":"actor","character":"Rola"}],
               "runtimeMinutes":155,"ageRating":"PL-12","communityRating":7.782}}
            """);
        var actual = Map(Movie, Details, "abc", [.. ItemMapper.KnownFields]);
        Assert.True(JsonNode.DeepEquals(expected, actual), actual.ToJsonString());
    }

    [Fact]
    public void Film_bez_id_i_okladki_ma_puste_pola()
    {
        var actual = Map(Movie with { ProviderIds = new(null, null, null), Year = null }, new MovieDetails());
        Assert.Equal("Diuna", actual["title"]!.GetValue<string>());
        Assert.Null(actual["coverSha256"]);
        Assert.Null(actual["year"]);
        Assert.Null(actual["providerIds"]!["imdb"]);
        Assert.Empty(actual["technical"]!["audio"]!.AsArray());
    }

    [Fact]
    public void Pola_rozszerzone_tylko_te_o_ktore_prosi_portal()
    {
        Assert.Null(Map(Movie, Details)["extended"]);
        Assert.Equal(["genres"], Map(Movie, Details, null, "genres")["extended"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public void Jezyk_biblioteki_przechodzi_bez_zmian()
        => Assert.Equal("en", Map(Movie, Details with { Language = "en" })["metadataLanguage"]!.GetValue<string>());

    [Theory]
    [InlineData("Unknown")]
    [InlineData("CosNowego")]
    [InlineData(null)]
    public void Nieznany_zakres_obrazu_to_null(string? range) => Assert.Null(Map(Movie, Details with { VideoRange = range })["technical"]!["videoRange"]);

    [Fact]
    public void Z_identyfikatorow_przechodza_tylko_poprawne_z_trzech_zrodel()
    {
        var ids = ItemMapper.ProviderIds(new Dictionary<string, string> { ["Imdb"] = "/media/film.mkv", ["tmdb"] = " 808 ", ["Tvdb"] = "12a", ["TmdbCollection"] = "2150" });
        Assert.Equal(new ProviderIdsPayload(null, "808", null), ids);
        Assert.False(ItemMapper.ProviderIds(null).HasAny);
    }

    [Fact]
    public void Pusty_tytul_nie_blokuje_partii() => Assert.Equal("(brak tytułu)", Map(Movie with { Title = " " }, Details)["title"]!.GetValue<string>());

    [Fact]
    public void AddedAt_ma_pelne_sekundy_UTC_a_brak_i_przyszlosc_znikaja()
    {
        var added = new DateTime(2026, 12, 24, 18, 30, 5, 678, DateTimeKind.Utc);
        Assert.Equal("2026-12-24T18:30:05+00:00", Map(Movie, new MovieDetails { Added = added })["addedAt"]!.GetValue<string>());
        Assert.Equal(ItemMapper.AddedAt(added), ItemMapper.AddedAt(added.ToLocalTime()));
        Assert.Equal(ItemMapper.AddedAt(added), ItemMapper.AddedAt(DateTime.SpecifyKind(added, DateTimeKind.Unspecified)));
        foreach (var none in new DateTime?[] { null, DateTime.MinValue, DateTime.UnixEpoch, DateTime.UtcNow.AddDays(1) })
        {
            Assert.False(Map(Movie, new MovieDetails { Added = none }).AsObject().ContainsKey("addedAt"));
        }
    }

    private static readonly FileFacts Facts = new()
    {
        Size = 4_831_838_208, SizeOnDisk = 4_831_838_208, RuntimeTicks = TimeSpan.FromSeconds(9312.4).Ticks, Bitrate = 4_150_854, Container = "mkv",
        VideoBitrate = 3_800_000, FrameRate = 23.976025f, BitDepth = 10, HasVideo = true
    };

    private static readonly FilePayload OnlySize = FilePayload.Unknown with { SizeBytes = 4_831_838_208 };

    [Fact]
    public void Dane_o_pliku_maja_dokladnie_postac_z_protokolu()
    {
        var actual = Map(Movie, new MovieDetails { File = Facts })["technical"]!["file"];
        var expected = JsonNode.Parse("""{"sizeBytes":4831838208,"durationSeconds":9312,"bitrate":4150854,"container":"mkv","videoBitrate":3800000,"frameRate":23.976,"bitDepth":10,"hasVideo":true}""");
        Assert.True(JsonNode.DeepEquals(expected, actual), actual?.ToJsonString());
        Assert.Equal(8, Map(Movie, new MovieDetails())["technical"]!["file"]!.AsObject().Count(p => p.Value is null));
    }

    [Fact]
    public void Dane_poprzedniego_pliku_nie_wychodza()
    {
        // Jellyfin nie odczytał podmienionego pliku: rozmiar jest nowy, a czas i strumienie stare.
        Assert.Equal(FilePayload.Unknown with { SizeBytes = 200_000 }, ItemMapper.File(Facts with { Size = 200_000, SizeOnDisk = 200_000 }));

        // Plik rośnie albo zmienił się po ostatnim skanie.
        Assert.Equal(FilePayload.Unknown, ItemMapper.File(Facts with { SizeOnDisk = 9_000_000_000 }));
    }

    [Fact]
    public void Nieznane_dane_o_pliku_to_null()
    {
        Assert.Equal(FilePayload.Unknown, ItemMapper.File(null));
        Assert.Equal(FilePayload.Unknown, ItemMapper.File(Facts with { IsLink = true }));
        Assert.Equal(FilePayload.Unknown with { SizeBytes = 0 }, ItemMapper.File(new FileFacts { Size = 0, SizeOnDisk = 0 }));
        Assert.Equal(OnlySize, ItemMapper.File(Facts with { RuntimeTicks = null }));
        Assert.Equal(OnlySize, ItemMapper.File(Facts with { Bitrate = null }));
        Assert.Equal(ItemMapper.File(Facts), ItemMapper.File(Facts with { SizeOnDisk = null }));
        Assert.Equal(ItemMapper.File(Facts), ItemMapper.File(Facts with { Size = null }));
        Assert.Null(ItemMapper.File(Facts with { FrameRate = 90000 }).FrameRate);
    }

    [Fact]
    public void Brak_obrazu_tylko_po_udanym_odczycie()
    {
        Assert.False(ItemMapper.File(Facts with { HasVideo = false }).HasVideo);
        Assert.Null(ItemMapper.File(Facts with { HasVideo = false, Container = null }).HasVideo);
        Assert.Null(ItemMapper.File(Facts with { HasVideo = false, Bitrate = 1 }).HasVideo);
    }

    [Fact]
    public void Z_folderu_plyty_wychodzi_tylko_to_co_pewne()
        => Assert.Equal(new(null, null, null, "mpeg", null, 23.976m, 10, true), ItemMapper.File(Facts with { IsDisc = true, Container = "mpeg" }));

    [Theory]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "mp4")]
    [InlineData("ts", "ts")]
    [InlineData("Film (2020).mkv", null)]
    [InlineData("", null)]
    public void Kontener_nie_przepuszcza_przypadkowego_tekstu(string value, string? expected) => Assert.Equal(expected, ItemMapper.File(Facts with { Container = value }).Container);
}
