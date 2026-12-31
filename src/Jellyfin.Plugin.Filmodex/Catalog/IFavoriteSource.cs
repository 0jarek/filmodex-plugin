namespace Jellyfin.Plugin.Filmodex.Catalog;

/// <summary>Stan oglądania, którego zapis ulubionego nie może cofnąć. Jellyfin zapisuje zawsze cały wiersz.</summary>
public sealed record PlaybackState(bool Played, long PositionTicks, int PlayCount, DateTime? LastPlayed)
{
    /// <summary>Data przechodzi przez bazę, więc porównujemy ją z dokładnością do sekundy.</summary>
    public bool Same(PlaybackState other)
        => (Played, PositionTicks, PlayCount) == (other.Played, other.PositionTicks, other.PlayCount)
            && LastPlayed.HasValue == other.LastPlayed.HasValue && ((LastPlayed ?? default) - (other.LastPlayed ?? default)).Duration() < TimeSpan.FromSeconds(1);
}

public sealed record FavoriteState(Guid Id, bool Favorite, PlaybackState Playback);

/// <summary>
/// Ulubione filmów i seriali u wskazanej osoby. Jedyne miejsce, w którym plugin cokolwiek zapisuje w Jellyfinie.
/// Każda metoda pomija pozycje, których nie ma albo do których ta osoba nie ma dostępu.
/// </summary>
public interface IFavoriteSource
{
    IReadOnlySet<Guid> Favorites(Guid userId);

    IReadOnlyList<FavoriteState> Read(Guid userId, IReadOnlyCollection<Guid> ids);

    /// <summary>Wszystkie wersje tego samego filmu, najpierw główna. Dla serialu sam serial.</summary>
    IReadOnlyList<Guid> Versions(Guid id);

    /// <param name="favorite">Null: zostaje takie, jakie jest w bazie.</param>
    /// <param name="playback">Stan oglądania do odtworzenia albo null: zostaje taki, jaki jest w bazie.</param>
    /// <param name="expected">Stan oglądania odtwarzamy tylko wtedy, gdy w bazie jest wciąż ten. Inny jest nowszy.</param>
    void Write(Guid userId, Guid id, bool? favorite, PlaybackState? playback = null, PlaybackState? expected = null);
}
