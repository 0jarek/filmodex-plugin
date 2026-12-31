using System.Net;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Sync;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Links;

/// <summary>Historia: zdarzenia z Jellyfina, porównanie ze stanem przyjętym przez portal i wysyłanie partii.</summary>
public sealed partial class LinkEngine
{
    private DateTimeOffset _nextCompare;
    private CopyIndex? _seenCopies;

    // ---------- sygnały z Jellyfina, wywoływane w trakcie zapisu ----------

    public void Saved(Guid userId, Guid versionId, UserDataSaveReason reason, bool played, long positionTicks)
    {
        if (!_linked.TryGetValue(userId, out var linkId))
        {
            return;
        }

        lock (_lock)
        {
            if (!_runtime.TryGetValue(linkId, out var link))
            {
                return;
            }

            switch (reason)
            {
                case UserDataSaveReason.PlaybackStart:
                    link.Playing.Remove(versionId);
                    break;
                case UserDataSaveReason.PlaybackProgress when positionTicks > 0:
                    link.Playing.Add(versionId);
                    break;
                case UserDataSaveReason.PlaybackProgress when played && link.Playing.Remove(versionId):
                    // Pozycja właśnie wróciła do zera: Jellyfin uznał film za obejrzany, choć napisy jeszcze trwają.
                    link.Add(versionId, new WatchEvent(WatchEventKind.Played, Now));
                    break;
                case UserDataSaveReason.PlaybackFinished:
                    link.Playing.Remove(versionId);
                    link.Add(versionId, new WatchEvent(WatchEventKind.Played));
                    break;
                case UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserData:
                    link.Add(versionId, played ? new WatchEvent(WatchEventKind.Marked, At: Now) : new WatchEvent(WatchEventKind.Cleared));
                    break;
                case UserDataSaveReason.Import:
                    link.Add(versionId, new WatchEvent(WatchEventKind.Compare));
                    break;
            }
        }
    }

    /// <summary>Plugin odtworzył stan, który sam cofnął. Historia mogła w tym czasie odczytać ten cofnięty.</summary>
    public void Restored(Guid userId, Guid versionId, bool unmarked)
    {
        if (_linked.TryGetValue(userId, out var linkId))
        {
            lock (_lock)
            {
                _runtime.GetValueOrDefault(linkId)?.Add(versionId, new WatchEvent(unmarked ? WatchEventKind.Cleared : WatchEventKind.Compare));
            }
        }
    }

    /// <summary>Koniec odtwarzania uznany przez Jellyfina za obejrzenie całości.</summary>
    public void Completed(Guid userId, Guid versionId)
    {
        if (_linked.TryGetValue(userId, out var linkId))
        {
            lock (_lock)
            {
                _runtime.GetValueOrDefault(linkId)?.Add(versionId, new WatchEvent(WatchEventKind.Played, Now));
            }
        }
    }

    /// <summary>
    /// Odznaczenia nie da się później odtworzyć z bazy, więc trafia do pliku przy zamykaniu Jellyfina
    /// i zawsze wtedy, gdy wysyłka stoi: import, blokada albo portal bez listy powiązań.
    /// </summary>
    public void KeepCleared()
    {
        lock (_lock)
        {
            foreach (var (linkId, link) in _runtime)
            {
                var changed = false;
                foreach (var copyId in link.Pending.Where(p => p.Value.Kind == WatchEventKind.Cleared).SelectMany(p => _sync.Copies.Of(p.Key)))
                {
                    if (Sent(linkId).GetValueOrDefault(copyId) is { PortalHasWatched: true, ClearPending: false } sent)
                    {
                        link.Sent![copyId] = sent with { ClearPending = true };
                        changed = true;
                    }
                }

                if (changed)
                {
                    _store.SaveHistory(linkId, link.Sent!);
                }
            }
        }
    }

    // ---------- wysyłanie ----------

    private sealed record Work(LinkEntry Entry, Runtime Link, Dictionary<Guid, WatchEvent> Events, bool Compare, bool RetryUnknown);

    private async Task SendHistoryAsync(CancellationToken ct)
    {
        var copies = _sync.Copies;
        List<Work> work;
        lock (_lock)
        {
            ScheduleCompare(copies);
            work = [];
            foreach (var entry in Links.Where(l => l.State == LinkState.Active))
            {
                var link = _runtime[entry.LinkId];
                if (Now >= link.NotBefore && (link.Compare || link.Ready(_options)))
                {
                    work.Add(new Work(entry, link, new(link.Pending), link.Compare, link.RetryUnknown));
                    link.Compare = link.RetryUnknown = false;
                }
            }
        }

        var done = 0;
        try
        {
            var comparing = work.Where(w => w.Compare).Select(w => w.Entry.UserId).ToList();
            var all = comparing.Count > 0 ? _source.ReadAll(comparing) : null;
            foreach (var item in work)
            {
                await SendLinkAsync(item, item.Compare ? all![item.Entry.UserId] : [], copies, ct).ConfigureAwait(false);
                done++;
            }
        }
        finally
        {
            // Nieskończone porównania wracają do kolejki; zdarzenia z niej nie wyszły.
            if (done < work.Count)
            {
                lock (_lock)
                {
                    foreach (var item in work.Skip(done))
                    {
                        item.Link.Compare |= item.Compare;
                        item.Link.RetryUnknown |= item.RetryUnknown;
                    }
                }
            }
        }

        if (done > 0)
        {
            _failures = 0;
            _error = null;
        }
    }

    /// <summary>Porównanie całości: po starcie i połączeniu, raz dziennie i gdy w portalu są nowe kopie.</summary>
    private void ScheduleCompare(CopyIndex copies)
    {
        var daily = Now >= _nextCompare;
        if (daily)
        {
            _nextCompare = Now + _options.CompareInterval;
        }

        var synced = false;
        var added = false;
        if (!ReferenceEquals(copies, _seenCopies) && !copies.Processing)
        {
            synced = _seenCopies is not null && copies.Synced != _seenCopies.Synced;
            added = _seenCopies is not null && copies.HasMoreThan(_seenCopies);
            _seenCopies = copies;
        }

        foreach (var link in _runtime.Values)
        {
            if (daily || (synced && link.RetryAfterSync))
            {
                link.Compare = link.RetryUnknown = true;
                link.RetryAfterSync = false;
            }

            link.Compare |= added;
        }
    }

    private async Task SendLinkAsync(Work work, IReadOnlyList<WatchState> all, CopyIndex copies, CancellationToken ct)
    {
        var states = all.ToDictionary(s => s.VersionId);
        var missing = work.Events.Keys.Where(id => !states.ContainsKey(id) && copies.Of(id).Count > 0).ToList();
        foreach (var state in missing.Count > 0 ? _source.Read(work.Entry.UserId, missing) : [])
        {
            states[state.VersionId] = state;
        }

        var changes = Changes(work, states, copies);
        var size = _options.MaxItems;
        for (var start = 0; start < changes.Count;)
        {
            var batch = changes.GetRange(start, Math.Min(size, changes.Count - start));
            long revision;
            lock (_lock)
            {
                if (!Links.Contains(work.Entry) || work.Entry.State != LinkState.Active)
                {
                    // Rozłączone w trakcie: reszta nie wychodzi.
                    return;
                }

                // Rewizja na dysku, zanim cokolwiek wyjdzie.
                revision = ++work.Entry.Revision;
                _store.Save();
            }

            try
            {
                var body = Wire.Bytes(new HistoryPayload(revision, [.. batch.Select(c => c.Item)]));
                var result = await CallAsync<HistoryResult>(HttpMethod.Post, $"/links/{work.Entry.LinkId}/history", body, 1, ct).ConfigureAwait(false);
                Accepted(work, batch, result);
                start += batch.Count;
            }
            catch (PortalException ex) when (ex.Status == HttpStatusCode.RequestEntityTooLarge && batch.Count > 1)
            {
                size = batch.Count / 2;
            }
            catch (PortalException ex) when (ex.Status == HttpStatusCode.Gone)
            {
                lock (_lock)
                {
                    Remove(work.Entry);
                }

                _log.LogInformation("An account link was ended in the portal");
                return;
            }
            catch (PortalException ex) when (ex.Status == HttpStatusCode.NotFound)
            {
                // O tym, czy powiązanie istnieje, rozstrzyga tylko /status.
                lock (_lock)
                {
                    work.Link.NotBefore = Now + Backoff(work.Link.Failures++);
                    work.Link.Compare |= work.Compare;
                    work.Link.RetryUnknown |= work.RetryUnknown;
                }

                _sync.RequestStatus();
                return;
            }
        }

        lock (_lock)
        {
            work.Link.Failures = 0;
            foreach (var (id, change) in work.Events)
            {
                if (ReferenceEquals(work.Link.Pending.GetValueOrDefault(id), change))
                {
                    work.Link.Pending.Remove(id);
                }
            }
        }
    }

    private List<HistoryChange> Changes(Work work, Dictionary<Guid, WatchState> states, CopyIndex copies)
    {
        var changes = new List<HistoryChange>();
        lock (_lock)
        {
            var linkId = work.Entry.LinkId;
            if (!_runtime.ContainsKey(linkId))
            {
                return changes;
            }

            var sent = Sent(linkId);
            var waiting = work.Compare
                ? sent.Where(s => s.Value.ClearPending).Select(s => copies.VersionOf(s.Key)).OfType<Guid>()
                : [];
            var dirty = false;
            foreach (var version in states.Keys.Concat(work.Events.Keys).Concat(waiting).Distinct())
            {
                var state = states.GetValueOrDefault(version);

                // Oznaczenie z czasu odczytu: stan już je zawiera, a zdarzenie dopiero czeka w kolejce.
                var latest = work.Events.GetValueOrDefault(version)
                    ?? (state is { Played: true } && work.Link.Pending.GetValueOrDefault(version) is { Kind: WatchEventKind.Marked } marked ? marked : new WatchEvent(WatchEventKind.Compare));
                foreach (var copyId in copies.Of(version))
                {
                    var known = sent.GetValueOrDefault(copyId);
                    var change = latest;
                    if (known is { ClearPending: true } && state is not { Played: true })
                    {
                        change = new WatchEvent(WatchEventKind.Cleared);
                    }

                    if (known is { Unknown: true } && change.Kind == WatchEventKind.Compare && !work.RetryUnknown)
                    {
                        continue;
                    }

                    var result = WatchComparer.Compare(copyId, change, state, known);
                    if (result is not null)
                    {
                        changes.Add(result);
                    }

                    var clear = result?.Item.Watched == false;
                    if (known is not null && known.ClearPending != clear)
                    {
                        sent[copyId] = known with { ClearPending = clear };
                        dirty = true;
                    }
                }
            }

            if (dirty)
            {
                _store.SaveHistory(linkId, sent);
            }
        }

        return changes;
    }

    private void Accepted(Work work, List<HistoryChange> batch, HistoryResult result)
    {
        var unknown = (result.UnknownCopyIds ?? []).ToHashSet();
        lock (_lock)
        {
            if (!_runtime.ContainsKey(work.Entry.LinkId))
            {
                return;
            }

            var sent = Sent(work.Entry.LinkId);
            foreach (var change in batch)
            {
                if (!unknown.Contains(change.CopyId))
                {
                    if (change.After is null)
                    {
                        sent.Remove(change.CopyId);
                    }
                    else
                    {
                        sent[change.CopyId] = change.After;
                    }
                }
                else if (change.Item.Watched != false && change.After is not null)
                {
                    sent[change.CopyId] = change.After with { Unknown = true };
                }

                // Odznaczenie nieznanej kopii zostaje z ClearPending i wyjdzie jeszcze raz przy porównaniu.
            }

            work.Link.RetryAfterSync |= batch.Any(c => unknown.Contains(c.CopyId));
            work.Entry.LastSent = Now;
            _store.SaveHistory(work.Entry.LinkId, sent);
            _store.Save();
        }

        if (result.Outdated > 0)
        {
            // Portal ma wyższą rewizję niż nasza. Status poda ją i wymusi wysłanie całości.
            _sync.RequestStatus();
        }
    }

    private void ResendAll(LinkEntry entry)
    {
        var sent = Sent(entry.LinkId);
        foreach (var id in sent.Keys.ToList())
        {
            sent[id] = sent[id] with { Resend = true };
        }

        _store.SaveHistory(entry.LinkId, sent);
        var link = _runtime[entry.LinkId];
        link.Compare = link.RetryUnknown = true;
    }

    private Dictionary<string, SentState> Sent(string linkId) => _runtime[linkId].Sent ??= _store.LoadHistory(linkId);

    /// <summary>Praca jednego powiązania. Tylko w pamięci: po starcie wszystko odtwarza porównanie.</summary>
    private sealed class Runtime
    {
        private long _first;
        private long _last;

        public Dictionary<string, SentState>? Sent { get; set; }

        public Dictionary<Guid, WatchEvent> Pending { get; } = [];

        /// <summary>Trwające odtwarzania, w których Jellyfin zapisał już pozycję inną niż zero.</summary>
        public HashSet<Guid> Playing { get; } = [];

        public bool Compare { get; set; } = true;

        public bool RetryUnknown { get; set; } = true;

        public bool RetryAfterSync { get; set; }

        public DateTimeOffset NotBefore { get; set; } = DateTimeOffset.MinValue;

        public int Failures { get; set; }

        public void Add(Guid versionId, WatchEvent change)
        {
            var now = Environment.TickCount64;
            _first = Pending.Count == 0 ? now : _first;
            _last = now;
            Pending[versionId] = Pending.TryGetValue(versionId, out var before) ? before.Then(change) : change;
        }

        public bool Ready(LinkOptions options)
        {
            var now = Environment.TickCount64;
            return Pending.Count > 0 && (now - _last >= options.Quiet.TotalMilliseconds || now - _first >= options.MaxQuiet.TotalMilliseconds);
        }
    }
}
