using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Filmodex.Atrapa;

public sealed record Recorded(string Method, string Path, string BodyText, int Status, Dictionary<string, string> Headers);

/// <summary>Zaplanowana awaria. Action: "status", "drop_before" (zerwij bez zapisu), "drop_after" (zapisz i zerwij), "delay_ms".</summary>
public sealed record Fault(string Method, string PathContains, string Action, int Value = 0, int Times = 1, int? RetryAfter = null, int Skip = 0, string? Code = null);

public sealed class CopyRow
{
    public required string LibraryId { get; set; }

    public required long Revision { get; set; }

    public required JsonObject Item { get; set; }

    /// <summary>Suma od pluginu. Null: portal nie zapisał treści albo chce ją odczytać ponownie.</summary>
    public string? Check { get; set; }
}

/// <summary>Zachowuje się jak portal: podpis, nonce, powtórzenia, rewizje, usuwanie tylko po complete.</summary>
public sealed class FakePortal
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _nonces = [];
    private readonly Dictionary<string, (string Hash, string JobId)> _operations = [];
    private readonly Dictionary<string, Job> _jobs = [];
    private readonly HashSet<string> _closedRuns = [];
    private readonly Dictionary<string, long> _tombstones = [];
    private readonly HashSet<string> _covers = [];
    private readonly HashSet<string> _codes = ["KOD-1"];
    private byte[]? _secret;
    private byte[]? _pendingSecret;
    private Run? _run;

    public string InstanceId { get; set; } = Guid.NewGuid().ToString();

    public string Status { get; set; } = "active";

    public string InitialStatus { get; set; } = "active";

    public long LastRevision { get; set; }

    public List<string> Fields { get; set; } = [];

    /// <summary>Typy pozycji. Null: portal sprzed seriali, bez pola itemTypes.</summary>
    public List<string>? ItemTypes { get; set; }

    /// <summary>Odcinki przyjęte bez serialu. Zostaje największa liczba z całej próby.</summary>
    public int WaitingForSeries { get; private set; }

    /// <summary>Kopie, o których ponowne przysłanie prosi portal.</summary>
    public HashSet<string> RefreshCopies { get; } = [];

    /// <summary>Portal nie zdejmuje próśb, jakby nie mógł przetworzyć danych.</summary>
    public bool KeepRefresh { get; set; }

    /// <summary>Łączenie kont i historia. Domyślnie wyłączone, jak w starszym portalu.</summary>
    public FakeLinks Links { get; } = new();

    /// <summary>Kopie, których portal nie zna mimo synchronizacji, np. po własnym odtworzeniu z kopii.</summary>
    public HashSet<string> ForgottenCopies { get; } = [];

    /// <summary>Pole initialization. Null: starszy portal bez tego pola.</summary>
    public string? Initialization { get; set; }

    /// <summary>Żądania, które przyszły w trakcie „importing”, choć powinny czekać.</summary>
    public List<string> TooEarly { get; } = [];

    /// <summary>Portal jeszcze nie potwierdza importu, jakby czekał na okładki.</summary>
    public bool HoldImport { get; set; }

    /// <summary>False: portal sprzed pola partial, który bierze niepełny przebieg za zwykły.</summary>
    public bool KnowsPartial { get; set; } = true;

    /// <summary>Porównanie sumami. False: starszy portal, bez pola compare, z 404 na jego adresach.</summary>
    public bool Compare { get; set; }

    /// <summary>Prośba o pełną listę. Znika po zwykłym complete przebiegu rozpoczętego po niej.</summary>
    public string? FullSync { get; set; }

    private string? _fullSyncAtStart;

    /// <summary>Ile razy zgodne porównanie bez partial potwierdziło całą listę.</summary>
    public int Confirmed { get; private set; }

    /// <summary>Zwykłe complete, czyli pełna lista zastąpiła poprzednią.</summary>
    public int Replaced { get; private set; }

    private bool _firstRunDone;

    public bool FailRuns { get; set; }

    /// <summary>Zadania zostają w stanie „processing”, jak przy zajętym workerze.</summary>
    public bool JobsStuck { get; set; }

    /// <summary>False: jak starszy portal, który na /sync/changes i /covers odpowiada 404.</summary>
    public bool Stage3 { get; set; } = true;

    /// <summary>True: portal nie ma gdzie zapisać okładek, więc o nie nie prosi i odpowiada 503.</summary>
    public bool PicturesDown { get; set; }

    /// <summary>Sprawdza typ i wymiary okładek. Wyłączane tam, gdzie test używa atrap obrazów.</summary>
    public bool CheckImages { get; set; } = true;

    /// <summary>Tytuł, który portal pominie jako błędną pozycję. „copyId”: pominie i wstrzyma usuwanie.</summary>
    public (string Title, string Reason)? Skip { get; set; }

    public Dictionary<string, string> Libraries { get; private set; } = [];

    public Dictionary<string, CopyRow> Copies { get; } = [];

    public ConcurrentQueue<Recorded> Requests { get; } = new();

    public List<Fault> Faults { get; } = [];

    /// <summary>Wywoływane przy odebraniu okładki, przed odpowiedzią.</summary>
    public Action? OnCover { get; set; }

    public string SecretBase64 => Convert.ToBase64String(_secret!);

    public void AddCode(string code) => _codes.Add(code);

    public WebApplication Build(string url, Action<WebApplicationBuilder>? configure = null)
    {
        // Bez śledzenia plików: każda atrapa zajmowałaby inotify, a system pozwala na 128 na użytkownika.
        var builder = WebApplication.CreateSlimBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(url);
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 20 * 1024 * 1024);
        configure?.Invoke(builder);
        var app = builder.Build();
        app.Run(Handle);
        return app;
    }

    private async Task Handle(HttpContext http)
    {
        using var memory = new MemoryStream();
        await http.Request.Body.CopyToAsync(memory);
        var body = memory.ToArray();
        var path = http.Request.Path.Value!;
        if (path.StartsWith("/_test/", StringComparison.Ordinal))
        {
            await Control(http, path["/_test/".Length..], body);
            return;
        }

        if (path.Contains("/covers/", StringComparison.Ordinal))
        {
            OnCover?.Invoke();
        }

        Fault? fault;
        lock (_lock)
        {
            fault = Faults.FirstOrDefault(f => f.Method == http.Request.Method && path.Contains(f.PathContains, StringComparison.Ordinal));
            if (fault is not null)
            {
                Faults.Remove(fault);
                if (fault.Skip > 0)
                {
                    Faults.Insert(0, fault with { Skip = fault.Skip - 1 });
                    fault = null;
                }
                else if (fault.Times > 1)
                {
                    Faults.Insert(0, fault with { Times = fault.Times - 1 });
                }
            }
        }

        (int Status, object? Body) result;
        if (fault?.Action == "status")
        {
            result = (fault.Value, Error(fault.Code ?? "fault_" + fault.Value));
            if (fault.RetryAfter is { } wait)
            {
                http.Response.Headers.RetryAfter = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (fault.Value is >= 300 and < 400)
            {
                http.Response.Headers.Location = "http://127.0.0.1:1/gdzie-indziej";
            }
        }
        else if (fault?.Action == "drop_before")
        {
            result = (0, null);
        }
        else
        {
            if (fault?.Action == "delay_ms")
            {
                await Task.Delay(fault.Value);
            }

            lock (_lock)
            {
                result = Process(http.Request, path, body);
            }

            // Długie oczekiwanie: podpis już sprawdzony, a blokada zwolniona.
            for (var end = DateTimeOffset.UtcNow.AddSeconds(Wait(http.Request)); ReferenceEquals(result.Body, Waiting);)
            {
                lock (_lock)
                {
                    result = Links.HasWishes || DateTimeOffset.UtcNow >= end ? (200, Links.Requests()) : result;
                }

                if (ReferenceEquals(result.Body, Waiting))
                {
                    WaitingNow = DateTimeOffset.UtcNow;
                    if (http.RequestAborted.IsCancellationRequested)
                    {
                        return;
                    }

                    await Task.Delay(50);
                }
            }
        }

        Requests.Enqueue(new Recorded(
            http.Request.Method, path + http.Request.QueryString, path.Contains("/covers/", StringComparison.Ordinal) ? Convert.ToHexStringLower(SHA256.HashData(body)) : Encoding.UTF8.GetString(body),
            result.Status, http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString())));
        if (fault?.Action is "drop_before" or "drop_after")
        {
            http.Abort();
            return;
        }

        http.Response.StatusCode = result.Status;
        if (result.Body is not null)
        {
            await http.Response.WriteAsJsonAsync(result.Body);
        }
    }

    private static readonly object Waiting = new();

    /// <summary>Kiedy ostatnio jakieś żądanie czekało na prośby.</summary>
    private DateTimeOffset WaitingNow { get; set; }

    /// <summary>Krótsze czekanie w testach jednostkowych.</summary>
    public double? WaitSeconds { get; set; }

    private double Wait(HttpRequest request) => WaitSeconds ?? Math.Min(45, int.TryParse(request.Query["wait"], out var seconds) ? seconds : 0);

    private static object Error(string code) => new { error = new { code, message = "test", details = Array.Empty<string>() } };

    private (int Status, object? Body) Process(HttpRequest request, string path, byte[] body)
    {
        const string Base = "/api/plugin/v1";
        if (!path.StartsWith(Base, StringComparison.Ordinal))
        {
            return (404, Error("not_found"));
        }

        var route = $"{request.Method} {path[Base.Length..]}";
        if (route == "POST /register")
        {
            var code = JsonNode.Parse(body)!["registrationCode"]!.GetValue<string>();
            if (!_codes.Remove(code))
            {
                return (422, Error("invalid_registration_code"));
            }

            _secret = RandomNumberGenerator.GetBytes(32);
            _pendingSecret = null;
            Status = InitialStatus;
            return (201, new { instanceId = InstanceId, secret = SecretBase64, status = Status });
        }

        if (!Verify(request, body))
        {
            return (401, Error("invalid_signature"));
        }

        if (route == "GET /status")
        {
            var missing = Status == "active" && !PicturesDown ? RequestedCovers().OrderBy(_ => Random.Shared.Next()).Take(100).ToArray() : [];
            var answer = JsonSerializer.SerializeToNode(new { status = Status, contractVersion = 1, serverTime = DateTimeOffset.UtcNow, lastRevision = LastRevision, fields = Fields, missingCovers = missing, refreshCopies = RefreshCopies.Take(100).ToArray() })!;
            if (ItemTypes is not null)
            {
                answer["itemTypes"] = JsonSerializer.SerializeToNode(ItemTypes);
            }

            if (Status == "active" && Links.Status() is { } history)
            {
                answer["history"] = history;
            }

            if (Status == "active" && Links.FavoritesStatus() is { } favorites)
            {
                answer["favorites"] = favorites;
            }

            if (Status == "active" && Initialization is not null)
            {
                if (Initialization == "importing" && _firstRunDone && !HoldImport && !JobsStuck && !RequestedCovers().Any())
                {
                    Initialization = "complete";
                }

                answer["initialization"] = Initialization;
                if (Initialization == "importing")
                {
                    answer.AsObject().Remove("history");
                    answer.AsObject().Remove("favorites");
                    answer.AsObject().Remove("refreshCopies");
                }
            }

            if (Compare)
            {
                answer["compare"] = true;
            }

            if (FullSync is not null && Initialization != "importing")
            {
                answer["fullSync"] = FullSync;
            }

            return (200, answer);
        }

        if (Initialization == "importing" && (route == "POST /sync/changes" || route.Contains(" /links", StringComparison.Ordinal) || route.Contains(" /accounts", StringComparison.Ordinal) || route.Contains(" /favorites", StringComparison.Ordinal)))
        {
            TooEarly.Add(route);
        }

        if (Status != "active")
        {
            return (403, Error("instance_" + Status));
        }

        if (route == "POST /secret/rotate")
        {
            _pendingSecret = RandomNumberGenerator.GetBytes(32);
            return (200, new { secret = Convert.ToBase64String(_pendingSecret) });
        }

        if (!Stage3 && (route.StartsWith("PUT /covers/", StringComparison.Ordinal) || route == "POST /sync/changes"))
        {
            return (404, Error("not_found"));
        }

        if (route.StartsWith("PUT /covers/", StringComparison.Ordinal))
        {
            if (PicturesDown)
            {
                return (503, Error("pictures_unavailable"));
            }

            var sha = route["PUT /covers/".Length..];
            if (body.Length > 5 * 1024 * 1024)
            {
                return (413, Error("payload_too_large"));
            }

            if (sha != Convert.ToHexStringLower(SHA256.HashData(body)))
            {
                return (422, Error("cover_hash_mismatch"));
            }

            if (_covers.Contains(sha))
            {
                return (204, null);
            }

            if (!RequestedCovers().Contains(sha))
            {
                return (422, Error("cover_not_requested"));
            }

            if (CheckImages && !ImageSize.IsAllowed(body))
            {
                return (422, Error("invalid_cover"));
            }

            _covers.Add(sha);
            return (204, null);
        }

        if (route.StartsWith("GET /sync/jobs/", StringComparison.Ordinal))
        {
            return _jobs.TryGetValue(route["GET /sync/jobs/".Length..], out var job) ? (200, Describe(route["GET /sync/jobs/".Length..], job)) : (404, Error("unknown_job"));
        }

        if (body.Length > 2 * 1024 * 1024)
        {
            return (413, Error("payload_too_large"));
        }

        var json = body.Length == 0 ? null : JsonNode.Parse(body)!.AsObject();
        var parts = path[Base.Length..].Trim('/').Split('/');
        var known = Copies.Where(c => c.Value.Item["type"]!.GetValue<string>() != "series" && !ForgottenCopies.Contains(c.Key)).Select(c => c.Key).ToHashSet();
        if (route == "GET /favorites/requests" && Links is { Enabled: true, FavoritesEnabled: true, NoRequests: false })
        {
            return (200, Waiting);
        }

        var titles = Copies.Where(c => c.Value.Item["type"]!.GetValue<string>() != "episode" && !ForgottenCopies.Contains(c.Key)).Select(c => c.Key).ToHashSet();
        if (Links.ProcessFavorites(request.Method, parts, json, titles, Error) is { } favorite)
        {
            return favorite;
        }

        if (Links.Process(request.Method, parts, json, known, Error) is { } answered)
        {
            return answered;
        }

        if (json is null)
        {
            return (404, Error("not_found"));
        }

        if (Compare && parts is ["sync", "compare", ..])
        {
            return Compared(parts.Length == 3, json);
        }

        var operation = route switch
        {
            "PUT /libraries" => "lib:" + json["revision"],
            "POST /sync/runs" => "run:" + json["runId"],
            "POST /sync/changes" => "change:" + json["changeId"],
            _ when parts is ["sync", "runs", _, "batches"] => $"batch:{parts[2]}:{json["sequence"]}",
            _ when parts is ["sync", "runs", _, "complete"] => "complete:" + parts[2],
            _ => null
        };
        if (operation is null)
        {
            return (404, Error("not_found"));
        }

        var hash = Convert.ToHexString(SHA256.HashData(body));
        if (_operations.TryGetValue(operation, out var previous))
        {
            return previous.Hash == hash ? (202, new { jobId = previous.JobId }) : (409, Error("content_mismatch"));
        }

        if (parts is ["sync", "runs", _, _] && _run?.Id != parts[2])
        {
            return _closedRuns.Contains(parts[2]) ? (409, Error("run_closed")) : (404, Error("unknown_run"));
        }

        if (parts is ["sync", "runs", _, _] && _closedRuns.Contains(parts[2]))
        {
            return (409, Error("run_closed"));
        }

        if (Invalid(operation, json))
        {
            return (422, Error("invalid_data"));
        }

        if (route == "POST /sync/changes" && (json["upserts"] is not JsonArray || json["removedCopyIds"] is not JsonArray))
        {
            return (422, Error("invalid_data"));
        }

        if (json["items"]?.AsArray().Count > 200 || json["upserts"]?.AsArray().Count + json["removedCopyIds"]?.AsArray().Count > 200)
        {
            return (413, Error("too_many_items"));
        }

        var jobId = Guid.NewGuid().ToString();
        _operations[operation] = (hash, jobId);
        _jobs[jobId] = new Job();
        Apply(operation, json, _jobs[jobId]);
        return (202, new { jobId });
    }

    /// <summary>Kroki 1 i 2 porównania. Portal porównuje same teksty i niczego nie usuwa.</summary>
    private (int Status, object? Body) Compared(bool items, JsonObject json)
    {
        if (JobsStuck || json["revision"]!.GetValue<long>() < LastRevision)
        {
            return (409, Error("busy"));
        }

        var rows = Copies.OrderBy(c => c.Key, StringComparer.Ordinal).ToList();
        if (items)
        {
            var asked = json["groups"]!.AsArray().Select(g => g!.GetValue<string>()).ToHashSet();
            return asked.Count > 32 ? (422, Error("invalid_data"))
                : (200, new { items = rows.Where(r => asked.Contains(r.Key[..2])).Select(r => new { copyId = r.Key, check = r.Value.Check }).ToArray() });
        }

        string Sum(IEnumerable<KeyValuePair<string, CopyRow>> part)
            => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(part.Select(r => $"{r.Key}:{r.Value.Check}\n")))));
        if (json["count"]!.GetValue<int>() == rows.Count && json["total"]!.GetValue<string>() == Sum(rows))
        {
            Confirmed += json["partial"]?.GetValue<bool>() == true ? 0 : 1;
            return (200, new { same = true });
        }

        var groups = rows.ToLookup(r => r.Key[..2]);
        return (200, new { same = false, groups = Enumerable.Range(0, 256).Select(g => Sum(groups[g.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)])).ToArray() });
    }

    /// <summary>Okładki, o które portal prosi tę instancję.</summary>
    private IEnumerable<string> RequestedCovers()
        => Copies.Values.Select(c => c.Item["coverSha256"]?.GetValue<string>()).OfType<string>().Distinct().Where(c => !_covers.Contains(c));

    /// <summary>Struktura zgodna z protokołem portalu.</summary>
    private bool Invalid(string operation, JsonObject json)
    {
        if (operation.StartsWith("lib:", StringComparison.Ordinal))
        {
            var ids = json["libraries"]!.AsArray().Select(l => l!["libraryId"]!.GetValue<string>()).ToList();
            return ids.Count > 500 || ids.Distinct().Count() != ids.Count || ids.Any(i => !Guid.TryParse(i, out _))
                || json["libraries"]!.AsArray().Any(l => l!["name"]!.GetValue<string>().Length is 0 or > 200);
        }

        // Numery partii od zera i bez luk.
        return operation.StartsWith("batch:", StringComparison.Ordinal) && json["sequence"]!.GetValue<int>() != _run!.Batches;
    }

    private object Describe(string id, Job job) => JobsStuck
        ? new { jobId = id, status = "processing", error = (string?)null, counts = (object?)null }
        : new
        {
            jobId = id,
            status = job.Error is null ? "done" : "failed",
            error = job.Error,
            counts = (object?)new { items = job.Items, applied = job.Items - job.Skipped.Values.Sum(), pending = 0, outdated = 0, removed = job.Removed, removalSkipped = job.RemovalSkipped, skipped = job.Skipped }
        };

    /// <summary>Przyczyna pominięcia pozycji albo null.</summary>
    private string? SkipReason(JsonNode item)
    {
        var id = item["copyId"]?.GetValue<string>() ?? string.Empty;
        var title = item["title"]?.GetValue<string>();
        return Skip is { } skip && title == skip.Title ? skip.Reason
            : id.Length != 64 || !id.All(char.IsAsciiHexDigitLower) ? "invalid_copy_id"
            : !(ItemTypes ?? ["movie"]).Contains(item["type"]?.GetValue<string>() ?? string.Empty) ? "unsupported_type"
            : !Libraries.ContainsKey(item["libraryId"]!.GetValue<string>()) ? "unknown_library"
            : item["type"]!.GetValue<string>() == "episode"
                ? item["seriesCopyId"]?.GetValue<string>() is not { Length: 64 } series || (Copies.TryGetValue(series, out var row) && row.LibraryId != item["libraryId"]!.GetValue<string>()) ? "invalid_series" : null
            : string.IsNullOrWhiteSpace(title) ? "missing_title" : null;
    }

    private void Apply(string operation, JsonObject json, Job job)
    {
        if (json["revision"]?.GetValue<long>() is { } revision)
        {
            LastRevision = Math.Max(LastRevision, revision);
        }
        else
        {
            revision = _run!.Revision;
        }

        switch (operation.Split(':')[0])
        {
            case "lib":
                Libraries = json["libraries"]!.AsArray().ToDictionary(l => l!["libraryId"]!.GetValue<string>(), l => l!["name"]!.GetValue<string>());
                foreach (var id in Copies.Where(c => !Libraries.ContainsKey(c.Value.LibraryId)).Select(c => c.Key).ToList())
                {
                    Copies.Remove(id);
                }

                break;
            case "run":
                if (_run is not null)
                {
                    _closedRuns.Add(_run.Id);
                }

                _run = new Run(json["runId"]!.GetValue<string>(), revision);
                _fullSyncAtStart = FullSync;
                break;
            case "batch":
                _run!.Batches++;
                foreach (var item in json["items"]!.AsArray())
                {
                    _run.Items++;
                    job.Items++;
                    var reason = SkipReason(item!);
                    if (reason == "invalid_copy_id")
                    {
                        _run.InvalidCopyId = true;
                    }
                    else
                    {
                        _run.Seen.Add(item!["copyId"]!.GetValue<string>());
                    }

                    if (reason is not null)
                    {
                        job.Skipped[reason] = job.Skipped.GetValueOrDefault(reason) + 1;
                        Forget(item!);
                        continue;
                    }

                    Upsert(item!.AsObject(), revision);
                }

                break;
            case "complete":
                _closedRuns.Add(_run!.Id);
                job.Items = _run.Items;
                if (FailRuns || json["batchCount"]!.GetValue<int>() != _run.Batches || json["itemCount"]!.GetValue<int>() != _run.Items)
                {
                    (job.Error, job.RemovalSkipped) = ("incomplete_run", true);
                    break;
                }

                _firstRunDone = true;
                if (KnowsPartial && json["partial"]?.GetValue<bool>() == true)
                {
                    break;
                }

                Replaced++;
                if (FullSync == _fullSyncAtStart)
                {
                    FullSync = null;
                }

                if (_run.InvalidCopyId)
                {
                    job.RemovalSkipped = true;
                    break;
                }

                foreach (var id in Copies.Where(c => !_run.Seen.Contains(c.Key) && c.Value.Revision < revision).Select(c => c.Key).ToList())
                {
                    Copies.Remove(id);
                    _tombstones[id] = revision;
                    job.Removed++;
                }

                break;
            case "change":
                foreach (var item in json["upserts"]!.AsArray())
                {
                    if (SkipReason(item!) is { } reason)
                    {
                        job.Skipped[reason] = job.Skipped.GetValueOrDefault(reason) + 1;
                        Forget(item!);
                        continue;
                    }

                    Upsert(item!.AsObject(), revision);
                }

                foreach (var id in json["removedCopyIds"]!.AsArray().Select(i => i!.GetValue<string>()))
                {
                    Copies.Remove(id);
                    _tombstones[id] = revision;
                    Answered(id);
                }

                break;
        }
    }

    /// <summary>Portal ma starszą treść, a nowej nie zapisał: suma jest pusta.</summary>
    private void Forget(JsonNode item)
    {
        if (Copies.TryGetValue(item["copyId"]?.GetValue<string>() ?? string.Empty, out var row))
        {
            row.Check = null;
        }
    }

    private void Answered(string id)
    {
        if (!KeepRefresh)
        {
            RefreshCopies.Remove(id);
        }
    }

    private void Upsert(JsonObject item, long revision)
    {
        var id = item["copyId"]!.GetValue<string>();
        var library = item["libraryId"]!.GetValue<string>();
        if (_tombstones.GetValueOrDefault(id) >= revision || !Libraries.ContainsKey(library) || (Copies.TryGetValue(id, out var row) && row.Revision > revision))
        {
            return;
        }

        if (item["seriesCopyId"]?.GetValue<string>() is { } series && !Copies.ContainsKey(series))
        {
            WaitingForSeries++;
        }

        // Suma jest o treści bez pola check, więc w zapisanej treści też go nie ma.
        item = item.DeepClone().AsObject();
        var check = item["check"]?.GetValue<string>();
        item.Remove("check");

        Copies[id] = new CopyRow { LibraryId = library, Revision = revision, Item = item, Check = check };
        Answered(id);
    }

    private bool Verify(HttpRequest request, byte[] body)
    {
        string H(string name) => request.Headers[name].ToString();
        if (_secret is null || H("X-Instance-Id") != InstanceId || !long.TryParse(H("X-Timestamp"), out var time)
            || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - time) > 300 || H("X-Nonce").Length != 32 || !_nonces.Add(H("X-Nonce")))
        {
            return false;
        }

        var text = $"{request.Method}\n{request.Path}{request.QueryString}\n{H("X-Instance-Id")}\n{H("X-Timestamp")}\n{H("X-Nonce")}\n{Convert.ToHexStringLower(SHA256.HashData(body))}";
        bool Matches(byte[] key) => Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text))) == H("X-Signature");
        if (_pendingSecret is not null && Matches(_pendingSecret))
        {
            (_secret, _pendingSecret) = (_pendingSecret, null);
            return true;
        }

        return Matches(_secret);
    }

    /// <summary>Sterowanie z testów całości uruchamianych spoza procesu.</summary>
    private async Task Control(HttpContext http, string action, byte[] body)
    {
        object result;
        lock (_lock)
        {
            switch (action)
            {
                case "state":
                    result = new { status = Status, lastRevision = LastRevision, libraries = Libraries, copies = Copies.ToDictionary(c => c.Key, c => c.Value.Item), checks = Copies.ToDictionary(c => c.Key, c => c.Value.Check), confirmed = Confirmed, replaced = Replaced, fullSync = FullSync, covers = _covers, waitingForSeries = WaitingForSeries, links = Links.Links, wishes = Links.Wishes, waiting = DateTimeOffset.UtcNow - WaitingNow < TimeSpan.FromSeconds(1) ? 1 : 0, initialization = Initialization, tooEarly = TooEarly, secret = _secret is null ? null : SecretBase64, faults = Faults.Count };
                    break;
                case "wishes":
                    result = Links.Wishes;
                    break;
                case "requests":
                    result = Requests.ToArray();
                    if (http.Request.Query.ContainsKey("clear"))
                    {
                        Requests.Clear();
                    }

                    break;
                case "set":
                    var json = JsonNode.Parse(body)!;
                    Status = json["status"]?.GetValue<string>() ?? Status;
                    InitialStatus = json["initialStatus"]?.GetValue<string>() ?? InitialStatus;
                    Initialization = json["initialization"]?.GetValue<string>() ?? Initialization;
                    Compare = json["compare"]?.GetValue<bool>() ?? Compare;
                    FullSync = json["fullSync"]?.GetValue<string>() ?? FullSync;
                    foreach (var (id, check) in json["checks"]?.AsObject().ToDictionary(c => c.Key, c => c.Value?.GetValue<string>()) ?? [])
                    {
                        Copies[id].Check = check;
                    }

                    HoldImport = json["holdImport"]?.GetValue<bool>() ?? HoldImport;
                    JobsStuck = json["jobsStuck"]?.GetValue<bool>() ?? JobsStuck;
                    Stage3 = json["stage3"]?.GetValue<bool>() ?? Stage3;
                    Fields = json["fields"]?.AsArray().Select(f => f!.GetValue<string>()).ToList() ?? Fields;
                    ItemTypes = json["itemTypes"]?.AsArray().Select(f => f!.GetValue<string>()).ToList() ?? ItemTypes;
                    RefreshCopies.UnionWith(json["refreshCopies"]?.AsArray().Select(c => c!.GetValue<string>()) ?? []);
                    if (json["code"]?.GetValue<string>() is { } code)
                    {
                        _codes.Add(code);
                    }

                    if (json["fault"] is { } fault)
                    {
                        Faults.Add(fault.Deserialize<Fault>(JsonSerializerOptions.Web)!);
                    }

                    Links.Enabled = json["history"]?.GetValue<bool>() ?? Links.Enabled;
                    KnowsPartial = json["knowsPartial"]?.GetValue<bool>() ?? KnowsPartial;
                    Links.FavoritesEnabled = json["favorites"]?.GetValue<bool>() ?? Links.FavoritesEnabled;
                    if (json["wish"] is { } wish)
                    {
                        Links.Wish(wish["linkId"]!.GetValue<string>(), wish["favorite"]!.GetValue<bool>(), wish["age"]?.GetValue<double>() ?? 0, [.. wish["copyIds"]!.AsArray().Select(c => c!.GetValue<string>())]);
                    }

                    Links.HideList = json["hideLinks"]?.GetValue<bool>() ?? Links.HideList;
                    foreach (var (account, name) in json["accounts"]?.AsObject().ToDictionary(a => a.Key, a => a.Value!.GetValue<string>()) ?? [])
                    {
                        Links.Accounts[account] = name;
                    }

                    if (json["enterCode"] is { } entered)
                    {
                        Links.Enter(entered["code"]!.GetValue<string>(), entered["accountRef"]!.GetValue<string>());
                    }

                    if (json["endLink"]?.GetValue<string>() is { } endId)
                    {
                        Links.Links[endId].State = "ended";
                    }

                    if (json["clearFaults"] is not null)
                    {
                        Faults.Clear();
                    }

                    result = "ok";
                    break;
                default:
                    result = "nieznane";
                    break;
            }

            // Zamiana na JSON pod blokadą, bo żądania pluginu w tym czasie zmieniają te same zbiory.
            result = JsonSerializer.SerializeToUtf8Bytes(result, JsonSerializerOptions.Web);
        }

        http.Response.ContentType = "application/json";
        await http.Response.Body.WriteAsync((byte[])result);
    }

    private sealed class Job
    {
        public string? Error { get; set; }

        public int Items { get; set; }

        public int Removed { get; set; }

        public bool RemovalSkipped { get; set; }

        public Dictionary<string, int> Skipped { get; } = [];
    }

    private sealed class Run(string id, long revision)
    {
        public string Id { get; } = id;

        public long Revision { get; } = revision;

        public int Batches { get; set; }

        public int Items { get; set; }

        public bool InvalidCopyId { get; set; }

        public HashSet<string> Seen { get; } = [];
    }
}
