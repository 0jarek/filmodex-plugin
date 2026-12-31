namespace Jellyfin.Plugin.Filmodex.Portal;

/// <summary>
/// Przerwa po błędzie portalu. Wyliczoną po jego niedostępności kończy udany kontakt.
/// Retry-After i przerwy po odmowie trwają zawsze do końca.
/// </summary>
internal sealed class PortalPause
{
    private DateTimeOffset _failedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _outageUntil = DateTimeOffset.MinValue;

    /// <summary>Koniec przerwy, której nic nie skraca.</summary>
    private DateTimeOffset _firmUntil = DateTimeOffset.MinValue;

    public DateTimeOffset Until => _firmUntil > _outageUntil ? _firmUntil : _outageUntil;

    /// <param name="answeredAt">Kiedy wyszło ostatnie udane pytanie o /status.</param>
    public bool Active(DateTimeOffset answeredAt)
    {
        var now = DateTimeOffset.UtcNow;
        return now < _firmUntil || (now < _outageUntil && answeredAt <= _failedAt);
    }

    public void Fail(PortalException ex, TimeSpan wait)
    {
        var now = DateTimeOffset.UtcNow;
        if (ex.IsTransient)
        {
            (_failedAt, _outageUntil) = (now, now + wait);
        }
        else
        {
            Hold(now + wait);
        }

        if (ex.RetryAfter is { } asked)
        {
            Hold(now + asked);
        }
    }

    public void Hold(DateTimeOffset until) => _firmUntil = until > _firmUntil ? until : _firmUntil;

    public void Clear() => _firmUntil = _outageUntil = DateTimeOffset.MinValue;
}
