using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Filmodex.Portal;

/// <summary>Ustawienia JSON wspólne dla całej komunikacji.</summary>
public static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static byte[] Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);
}

public sealed record RegisterRequest(string RegistrationCode, string Name, string JellyfinVersion, string PluginVersion, int ContractVersion);

public sealed record RegisterResponse(string InstanceId, string Secret, string Status);

public sealed record RotateResponse(string Secret);

public sealed record PortalStatus(string Status, int ContractVersion, long LastRevision, IReadOnlyList<string>? Fields, IReadOnlyList<string>? MissingCovers, IReadOnlyList<string>? RefreshCopies = null, IReadOnlyList<string>? ItemTypes = null, HistoryStatus? History = null, string? Initialization = null, FavoritesStatus? Favorites = null, bool? Compare = null, string? FullSync = null);

/// <summary>Brak pola niczego nie rozłącza.</summary>
public sealed record HistoryStatus(IReadOnlyList<LinkStatus>? Links);

/// <summary>Brak pola wyłącza ulubione i niczego nie kasuje.</summary>
public sealed record FavoritesStatus(IReadOnlyList<LinkStatus>? Links);

public sealed record LinkStatus(string LinkId, long LastRevision);

public sealed record LinkCodeResponse(string LinkId, string Code, DateTimeOffset ExpiresAt);

public sealed record LinkStateResponse(string State, string? AccountName);

public sealed record AccountsResponse(IReadOnlyList<PortalAccount>? Accounts);

public sealed record PortalAccount(string AccountRef, string Name, bool Linked);

public sealed record LinkAccountPayload(string AccountRef);

// Jawna lista pól historii. Nie wolno tu dodawać niczego o użytkowniku ani urządzeniu.
public sealed record HistoryItem(
    string CopyId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Watched,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? WatchedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DateKind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ProgressPercent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ProgressAt);

public sealed record HistoryPayload(long Revision, IReadOnlyList<HistoryItem> Items);

public sealed record HistoryResult(int Applied, int Outdated, IReadOnlyList<string>? UnknownCopyIds);

// Ulubione. Prośba nie ma pola na czynność, użytkownika ani adres, a nieznane pola są ignorowane.
public sealed record FavoritePayload(string CopyId, bool Favorite);

public sealed record FavoritesPayload(long Revision, IReadOnlyList<FavoritePayload> Items);

public sealed record FavoriteRequestsResponse(IReadOnlyList<FavoriteRequest>? Requests);

public sealed record FavoriteRequest(string? RequestId, string? LinkId, IReadOnlyList<string>? CopyIds, bool? Favorite, double AgeSeconds);

public sealed record FavoriteResult(string RequestId, string Result);

public sealed record FavoriteResultsPayload(IReadOnlyList<FavoriteResult> Results);

public sealed record JobAccepted(string JobId);

public sealed record JobStatus(string Status, string? Error, JobCounts? Counts);

public sealed record JobCounts(bool RemovalSkipped, IReadOnlyDictionary<string, int>? Skipped);

public sealed record LibraryPayload(string LibraryId, string Name);

public sealed record LibrariesPayload(long Revision, IReadOnlyList<LibraryPayload> Libraries);

/// <param name="Partial">Części bibliotek nie dało się sprawdzić: portal odpowiada, ale niczego nie potwierdza.</param>
public sealed record ComparePayload(long Revision, int Count, string Total, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Partial = null);

public sealed record CompareResponse(bool? Same, IReadOnlyList<string>? Groups);

public sealed record CompareItemsPayload(long Revision, IReadOnlyList<string> Groups);

public sealed record CompareItemsResponse(IReadOnlyList<CompareItem>? Items);

public sealed record CompareItem(string? CopyId, string? Check);

public sealed record RunStartPayload(string RunId, long Revision);

/// <param name="Partial">Część folderów była nieczytelna: portal kończy przebieg, ale niczego nie usuwa.</param>
public sealed record RunCompletePayload(int BatchCount, int ItemCount, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Partial = null);

// Jawna lista pól wysyłanych do portalu. Nie wolno tu serializować obiektów Jellyfina.
public sealed record ImportItem(
    string CopyId,
    string LibraryId,
    string Type,
    string Title,
    string? OriginalTitle,
    string? MetadataLanguage,
    int? Year,
    ProviderIdsPayload ProviderIds,
    string? CoverSha256,
    TechnicalPayload Technical,
    Dictionary<string, object?>? Extended,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? AddedAt = null);

/// <summary>Serial: wpis z opisem i okładką, bez pliku.</summary>
public sealed record SeriesItem(
    string CopyId,
    string LibraryId,
    string Type,
    string Title,
    string? OriginalTitle,
    string? MetadataLanguage,
    int? Year,
    int? EndYear,
    string? Status,
    string? DisplayOrder,
    ProviderIdsPayload ProviderIds,
    string? CoverSha256,
    Dictionary<string, object?>? Extended);

/// <summary>Odcinek: jeden plik pod serialem.</summary>
public sealed record EpisodeItem(
    string CopyId,
    string LibraryId,
    string Type,
    string SeriesCopyId,
    int? SeasonNumber,
    int? EpisodeNumber,
    int? EpisodeNumberEnd,
    string? AirDate,
    string? Title,
    ProviderIdsPayload ProviderIds,
    TechnicalPayload Technical,
    Dictionary<string, object?>? Extended,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? AddedAt = null);

public sealed record ProviderIdsPayload(string? Imdb, string? Tmdb, string? Tvdb)
{
    [JsonIgnore]
    public bool HasAny => Imdb is not null || Tmdb is not null || Tvdb is not null;
}

public sealed record TechnicalPayload(
    int? Width,
    int? Height,
    string? VideoRange,
    string? VideoCodec,
    IReadOnlyList<AudioPayload> Audio,
    IReadOnlyList<SubtitlePayload> Subtitles,
    string? Edition,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FilePayload? File = null);

/// <summary>Dane o samym pliku. Null w polu oznacza „nie wiadomo”.</summary>
public sealed record FilePayload(
    long? SizeBytes,
    long? DurationSeconds,
    int? Bitrate,
    string? Container,
    int? VideoBitrate,
    decimal? FrameRate,
    int? BitDepth,
    bool? HasVideo)
{
    public static readonly FilePayload Unknown = new(null, null, null, null, null, null, null, null);
}

public sealed record AudioPayload(string? Language, string? Codec, int? Channels);

public sealed record SubtitlePayload(string? Language, string? Codec);

public sealed record PersonPayload(string Name, string Role, string? Character);
