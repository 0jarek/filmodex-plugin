using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;

namespace Jellyfin.Plugin.Filmodex.Links;

/// <summary>Pozycja do wysłania i stan do zapamiętania po jej przyjęciu. Null w <see cref="After"/> usuwa wpis.</summary>
public sealed record HistoryChange(string CopyId, HistoryItem Item, SentState? After);

/// <summary>Zasady historii oglądania: co wysłać o jednej kopii. Bez dostępu do sieci i dysku.</summary>
public static class WatchComparer
{
    public const string Played = "played";
    public const string Marked = "marked";
    public const string Unknown = "unknown";

    /// <param name="state">Stan w Jellyfinie albo null, gdy pozycji nie ma lub nikt jej nie ruszał.</param>
    /// <param name="sent">Stan przyjęty przez portal albo null.</param>
    /// <returns>Null, gdy nie ma czego wysyłać.</returns>
    public static HistoryChange? Compare(string copyId, WatchEvent change, WatchState? state, SentState? sent)
    {
        var portalWatched = sent?.PortalHasWatched ?? false;
        var watched = state?.Played ?? false;
        var progress = state is null ? null : Percent(state);
        var progressAt = progress is null ? null : Seconds(state!.LastPlayed);

        // Jedyne miejsce, z którego wychodzi false: użytkownik sam odznaczył coś, co portal ma jako obejrzane.
        if (!watched && change.Kind == WatchEventKind.Cleared && portalWatched)
        {
            var rest = progress is null ? null : new SentState { Progress = progress, ProgressAt = progressAt };
            return new HistoryChange(copyId, new HistoryItem(copyId, false, null, null, progress, progressAt), rest);
        }

        if (!watched && progress is null)
        {
            // Brak danych cofa postęp tylko po zdarzeniu. Porównanie mogło trafić na odtworzoną bazę.
            if (change.Kind == WatchEventKind.Compare || sent is not { Progress: not null, Unknown: false })
            {
                return null;
            }

            var after = sent with { Progress = null, ProgressAt = null, Resend = false, ClearPending = false };
            return new HistoryChange(copyId, ToItem(copyId, after), after.Watched ? after : null);
        }

        // Odznaczone przy wyłączonym pluginie: portal dalej ma „obejrzane” i sami tego nie cofamy.
        var next = new SentState { Progress = progress, ProgressAt = progressAt };
        if (watched)
        {
            var (date, kind) = WatchedDate(change, state!, sent, progress is not null);
            next = next with { Watched = true, WatchedAt = date, DateKind = kind };
        }
        else if (portalWatched)
        {
            next = next with { Watched = true, WatchedAt = sent!.WatchedAt, DateKind = sent.DateKind };
        }

        return sent is { Unknown: false, Resend: false } && next.SameContent(sent) ? null : new HistoryChange(copyId, ToItem(copyId, next), next);
    }

    private static (DateTimeOffset? Date, string Kind) WatchedDate(WatchEvent change, WatchState state, SentState? sent, bool inProgress)
    {
        var last = Seconds(state.LastPlayed);
        var known = sent is { Watched: true };
        if (Seconds(change.CompletedAt) is { } completed)
        {
            // Jellyfin uznaje film za obejrzany po 90%, a datę przesuwa do końca napisów. To wciąż jedno obejrzenie.
            var sameSession = known && sent!.DateKind == Played && sent.WatchedAt is { } before && (completed - before).Duration() < state.Runtime;
            return sameSession ? (sent!.WatchedAt, Played) : (completed, Played);
        }

        if (known)
        {
            // Ręczne oznaczenie zmienia datę tylko wtedy, gdy podał ją użytkownik lub inny program.
            var newDate = change.Kind == WatchEventKind.Marked && last is not null && (sent!.WatchedAt is not { } old || (last.Value - old).Duration() >= state.Runtime);

            // Porównanie zdążyło wysłać ten sam stan jako „unknown”, zanim Jellyfin zgłosił oznaczenie.
            var justMarked = sent!.DateKind == Unknown && last is not null && last == sent.WatchedAt && change.At is { } at && (at - last.Value).Duration() < TimeSpan.FromMinutes(1);
            return newDate || justMarked ? (last, Marked) : (sent!.WatchedAt, sent.DateKind ?? Unknown);
        }

        // Przy rozpoczętym ponownym oglądaniu data dotyczy tego nowego oglądania, a nie obejrzenia.
        return (inProgress ? null : last, change.Kind == WatchEventKind.Marked ? Marked : Unknown);
    }

    private static HistoryItem ToItem(string copyId, SentState s)
        => new(copyId, s.Watched ? true : null, s.WatchedAt, s.Watched ? s.DateKind : null, s.Progress, s.ProgressAt);

    private static int? Percent(WatchState state)
        => state.Position <= TimeSpan.Zero || state.Runtime <= TimeSpan.Zero
            ? null
            : Math.Clamp((int)Math.Round(100.0 * state.Position.Ticks / state.Runtime.Ticks), 1, 99);

    private static DateTimeOffset? Seconds(DateTimeOffset? value)
        => value is { } v ? DateTimeOffset.FromUnixTimeSeconds(v.ToUnixTimeSeconds()) : null;
}
