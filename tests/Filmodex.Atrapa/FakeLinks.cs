using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Filmodex.Atrapa;

/// <summary>Stan jednej kopii u jednej osoby, tak jak go zna portal.</summary>
public sealed class HistoryRow
{
    public long Revision { get; set; }

    public bool Watched { get; set; }

    public string? WatchedAt { get; set; }

    public string? DateKind { get; set; }

    public int? Progress { get; set; }

    public string? ProgressAt { get; set; }
}

public sealed class FakeLink
{
    public string State { get; set; } = "waiting";

    public string? Code { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public string? Account { get; set; }

    public long LastRevision { get; set; }

    public Dictionary<string, HistoryRow> History { get; } = [];

    public long FavoriteRevision { get; set; }

    /// <summary>Ulubione według kopii, razem z rewizją ostatniej zmiany.</summary>
    public Dictionary<string, (bool Favorite, long Revision)> FavoriteRows { get; } = [];

    /// <summary>To samo w postaci czytelnej dla testów całości.</summary>
    public Dictionary<string, bool> Favorites => FavoriteRows.ToDictionary(f => f.Key, f => f.Value.Favorite);
}

/// <summary>Prośba użytkownika portalu o zmianę ulubionych.</summary>
public sealed class FakeWish
{
    public required string LinkId { get; init; }

    public required string[] CopyIds { get; init; }

    public required bool Favorite { get; init; }

    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? DoneAt { get; set; }

    public string? Result { get; set; }
}

/// <summary>Powiązania kont i historia. Wołane pod blokadą atrapy.</summary>
public sealed class FakeLinks
{
    private const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    /// <summary>False: portal sprzed historii, bez pola history i ze ścieżkami odpowiadającymi 404.</summary>
    public bool Enabled { get; set; }

    /// <summary>Portal zna historię, ale nie mógł ustalić listy, więc pomija pole.</summary>
    public bool HideList { get; set; }

    public int MaxItems { get; set; } = 1000;

    /// <summary>False: starszy portal, bez ulubionych.</summary>
    public bool FavoritesEnabled { get; set; }

    /// <summary>Portal podaje favorites w /status, ale nie ma jeszcze ścieżek z prośbami.</summary>
    public bool NoRequests { get; set; }

    public Dictionary<string, FakeWish> Wishes { get; } = [];

    public string Wish(string linkId, bool favorite, double ageSeconds, params string[] copyIds)
    {
        var id = Guid.NewGuid().ToString();
        Wishes[id] = new FakeWish { LinkId = linkId, Favorite = favorite, CopyIds = copyIds, At = DateTimeOffset.UtcNow.AddSeconds(-ageSeconds) };
        return id;
    }

    public bool HasWishes => Wishes.Values.Any(w => w.Result is null);

    public object Requests() => new
    {
        requests = Wishes.Where(w => w.Value.Result is null).Take(100)
            .Select(w => new { requestId = w.Key, linkId = w.Value.LinkId, copyIds = w.Value.CopyIds, favorite = w.Value.Favorite, ageSeconds = (int)(DateTimeOffset.UtcNow - w.Value.At).TotalSeconds }).ToArray()
    };

    public JsonNode? FavoritesStatus() => Status() is null || !FavoritesEnabled ? null : new JsonObject
    {
        ["links"] = new JsonArray([.. Links.Where(l => l.Value.State == "active").Select(l => (JsonNode)new JsonObject { ["linkId"] = l.Key, ["lastRevision"] = l.Value.FavoriteRevision })])
    };

    public Dictionary<string, FakeLink> Links { get; } = [];

    /// <summary>accountRef i nazwa kont przypisanych do instancji.</summary>
    public Dictionary<string, string> Accounts { get; } = [];

    public JsonNode? Status() => !Enabled || HideList ? null : new JsonObject
    {
        ["links"] = new JsonArray([.. Links.Where(l => l.Value.State == "active").Select(l => (JsonNode)new JsonObject { ["linkId"] = l.Key, ["lastRevision"] = l.Value.LastRevision })])
    };

    /// <summary>Użytkownik portalu wpisuje kod.</summary>
    public string? Enter(string code, string accountRef)
    {
        var (id, link) = Links.FirstOrDefault(l => l.Value.State == "waiting" && l.Value.Code == code.ToUpperInvariant() && l.Value.ExpiresAt > DateTimeOffset.UtcNow);
        if (link is null)
        {
            return null;
        }

        (link.State, link.Account, link.Code) = ("active", accountRef, null);
        return id;
    }

    /// <summary>Null, gdy to nie jest ścieżka powiązań ani historii.</summary>
    public (int Status, object? Body)? Process(string method, string[] parts, JsonObject? json, HashSet<string> copies, Func<string, object> error)
    {
        if (!Enabled || parts[0] is not ("links" or "accounts"))
        {
            return null;
        }

        switch (method, parts)
        {
            case ("GET", ["accounts"]):
                return (200, new { accounts = Accounts.Select(a => new { accountRef = a.Key, name = a.Value, linked = Linked(a.Key) is not null }).ToArray() });
            case ("POST", ["links", "codes"]):
                if (json is not { Count: 0 })
                {
                    return (422, error("invalid_data"));
                }

                if (Links.Values.Count(l => l.State == "waiting" && l.ExpiresAt > DateTimeOffset.UtcNow) >= 10)
                {
                    return (429, error("too_many_codes"));
                }

                var raw = new string(RandomNumberGenerator.GetItems<char>(Alphabet, 10));
                var created = new FakeLink { Code = raw[..5] + "-" + raw[5..], ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) };
                var newId = Guid.NewGuid().ToString();
                Links[newId] = created;
                return (201, new { linkId = newId, code = created.Code, expiresAt = created.ExpiresAt });
            case ("GET", ["links", var id]):
                if (!Links.TryGetValue(id, out var shown))
                {
                    return (404, error("unknown_link"));
                }

                var state = shown.State == "waiting" && shown.ExpiresAt <= DateTimeOffset.UtcNow ? "expired" : shown.State;
                return (200, new { state, accountName = state == "active" ? Accounts.GetValueOrDefault(shown.Account!) : null });
            case ("PUT", ["links", var id]):
                var account = json!["accountRef"]!.GetValue<string>();
                if (!Accounts.ContainsKey(account))
                {
                    return (404, error("unknown_account"));
                }

                if (Linked(account) is { } other && other != id)
                {
                    return (409, error("already_linked"));
                }

                Links.TryAdd(id, new FakeLink { State = "active", Account = account });
                return (200, new { state = "active", accountName = Accounts[account] });
            case ("DELETE", ["links", var id]):
                if (Links.TryGetValue(id, out var ended))
                {
                    ended.State = "ended";
                }

                return (204, null);
            case ("POST", ["links", var id, "history"]):
                return History(id, json!, copies, error);
            default:
                return (404, error("not_found"));
        }
    }

    /// <summary>Null, gdy to nie jest ścieżka ulubionych.</summary>
    public (int Status, object? Body)? ProcessFavorites(string method, string[] parts, JsonObject? json, HashSet<string> copies, Func<string, object> error)
    {
        if (!Enabled || !FavoritesEnabled)
        {
            return null;
        }

        if ((method, parts) is ("POST", ["favorites", "results"]) && !NoRequests)
        {
            foreach (var result in json!["results"]!.AsArray())
            {
                if (result!["result"]!.GetValue<string>() is not ("done" or "superseded" or "not_available" or "failed") || result.AsObject().Count != 2)
                {
                    return (422, error("invalid_data"));
                }

                if (Wishes.TryGetValue(result["requestId"]!.GetValue<string>(), out var wish))
                {
                    (wish.Result, wish.DoneAt) = (result["result"]!.GetValue<string>(), DateTimeOffset.UtcNow);
                }
            }

            return (204, null);
        }

        if ((method, parts) is not ("POST", ["links", _, "favorites"]))
        {
            return null;
        }

        if (!Links.TryGetValue(parts[1], out var link) || link.State == "waiting")
        {
            return (404, error("unknown_link"));
        }

        var items = json!["items"]!.AsArray();
        if (items.Count > MaxItems)
        {
            return (413, error("too_many_items"));
        }

        if (json.Count != 2 || items.Count == 0 || items.Any(i => i!.AsObject().Count != 2))
        {
            return (422, error("invalid_data"));
        }

        var revision = json["revision"]!.GetValue<long>();
        var (applied, outdated, unknown) = (0, 0, new List<string>());
        foreach (var item in items)
        {
            var id = item!["copyId"]!.GetValue<string>();
            if (!copies.Contains(id))
            {
                unknown.Add(id);
            }
            else if (link.FavoriteRows.TryGetValue(id, out var row) && row.Revision >= revision)
            {
                outdated++;
            }
            else
            {
                link.FavoriteRows[id] = (item["favorite"]!.GetValue<bool>(), revision);
                applied++;
            }
        }

        link.FavoriteRevision = Math.Max(link.FavoriteRevision, revision);
        return (200, new { applied, outdated, unknownCopyIds = unknown });
    }

    private string? Linked(string account) => Links.FirstOrDefault(l => l.Value.State == "active" && l.Value.Account == account).Key;

    private (int Status, object? Body) History(string id, JsonObject json, HashSet<string> copies, Func<string, object> error)
    {
        if (!Links.TryGetValue(id, out var link) || link.State == "waiting")
        {
            return (404, error("unknown_link"));
        }

        if (link.State != "active")
        {
            return (410, error("link_ended"));
        }

        var items = json["items"]!.AsArray();
        if (items.Count > MaxItems)
        {
            return (413, error("too_many_items"));
        }

        var allowed = new[] { "copyId", "watched", "watchedAt", "dateKind", "progressPercent", "progressAt" };
        if (json.Count != 2 || items.Count == 0 || items.Any(i => i!.AsObject().Any(p => !allowed.Contains(p.Key) || p.Value is null)
            || i["progressPercent"]?.GetValue<int>() is < 1 or > 99
            || (i["watched"]?.GetValue<bool>() == true) != (i["dateKind"]?.GetValue<string>() is "played" or "marked" or "unknown")))
        {
            return (422, error("invalid_data"));
        }

        var revision = json["revision"]!.GetValue<long>();
        var (applied, outdated, unknown) = (0, 0, new List<string>());
        foreach (var item in items)
        {
            var copyId = item!["copyId"]!.GetValue<string>();
            if (!copies.Contains(copyId))
            {
                unknown.Add(copyId);
                continue;
            }

            var row = link.History.TryGetValue(copyId, out var known) ? known : link.History[copyId] = new HistoryRow();
            if (row.Revision >= revision)
            {
                outdated++;
                continue;
            }

            applied++;
            row.Revision = revision;
            if (item["watched"]?.GetValue<bool>() is { } watched)
            {
                (row.Watched, row.WatchedAt, row.DateKind) = (watched, item["watchedAt"]?.GetValue<string>(), item["dateKind"]?.GetValue<string>());
            }

            (row.Progress, row.ProgressAt) = (item["progressPercent"]?.GetValue<int>(), item["progressAt"]?.GetValue<string>());
        }

        link.LastRevision = Math.Max(link.LastRevision, revision);
        return (200, new { applied, outdated, unknownCopyIds = unknown });
    }
}
