using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Filmodex.Links;

public enum LinkState
{
    /// <summary>Kod wydany albo łączenie przez administratora bez potwierdzenia z portalu.</summary>
    Waiting,

    Active,

    /// <summary>Rozłączone tutaj. Nic już nie wychodzi, czekamy tylko na przyjęcie DELETE przez portal.</summary>
    Ending
}

/// <summary>Zawartość powiazania.json. Jedyne miejsce, które wie, czyje jest losowe linkId.</summary>
public sealed class LinkFile
{
    public string? InstanceId { get; set; }

    public List<LinkEntry> Links { get; set; } = [];
}

public sealed class LinkEntry
{
    public string LinkId { get; set; } = string.Empty;

    public Guid UserId { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<LinkState>))]
    public LinkState State { get; set; }

    /// <summary>Kiedy powiązanie powstało, a po potwierdzeniu: od kiedy jest czynne.</summary>
    public DateTimeOffset Since { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public long Revision { get; set; }

    public DateTimeOffset? LastSent { get; set; }
}

/// <summary>Ostatni stan jednej kopii przyjęty przez portal. Krótkie nazwy, bo takich wpisów są tysiące.</summary>
public sealed record SentState
{
    [JsonPropertyName("w"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Watched { get; init; }

    [JsonPropertyName("a"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? WatchedAt { get; init; }

    [JsonPropertyName("k"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DateKind { get; init; }

    [JsonPropertyName("p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Progress { get; init; }

    [JsonPropertyName("q"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ProgressAt { get; init; }

    /// <summary>Portal nie znał tej kopii, więc niczego nie zapisał.</summary>
    [JsonPropertyName("u"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unknown { get; init; }

    /// <summary>Trzeba wysłać jeszcze raz, choć nic się nie zmieniło.</summary>
    [JsonPropertyName("s"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Resend { get; init; }

    /// <summary>Użytkownik odznaczył, a portal jeszcze o tym nie wie. Zapisane, bo po restarcie nie da się tego odtworzyć.</summary>
    [JsonPropertyName("c"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClearPending { get; init; }

    /// <summary>Portal wie, że to obejrzane, więc odznaczenie ma dla niego sens.</summary>
    [JsonIgnore]
    public bool PortalHasWatched => Watched && !Unknown;

    public bool SameContent(SentState other)
        => (Watched, WatchedAt, DateKind, Progress, ProgressAt) == (other.Watched, other.WatchedAt, other.DateKind, other.Progress, other.ProgressAt);
}

/// <summary>Co się stało w Jellyfinie. Sam zapis pozycji w trakcie oglądania nie jest zdarzeniem.</summary>
public enum WatchEventKind
{
    /// <summary>Porównanie stanu: może tylko dodać wiedzę, nigdy jej nie cofa.</summary>
    Compare,

    /// <summary>Odtwarzanie się skończyło albo film został uznany za obejrzany.</summary>
    Played,

    Marked,

    Cleared
}

/// <param name="At">Chwila ręcznego oznaczenia.</param>
public sealed record WatchEvent(WatchEventKind Kind, DateTimeOffset? CompletedAt = null, DateTimeOffset? At = null)
{
    /// <summary>Nowe zdarzenie dla tej samej pozycji, zanim poprzednie zostało wysłane.</summary>
    public WatchEvent Then(WatchEvent next) => next.Kind switch
    {
        WatchEventKind.Compare => this,
        WatchEventKind.Cleared => next,
        WatchEventKind.Marked => next with { CompletedAt = CompletedAt },
        _ => new WatchEvent(Kind is WatchEventKind.Compare ? next.Kind : Kind, next.CompletedAt ?? CompletedAt, At)
    };
}
