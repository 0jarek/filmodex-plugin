namespace Jellyfin.Plugin.Filmodex.Catalog;

/// <summary>Stan jednej wersji pliku u jednej osoby. Liczby obejrzeń i ocen nie wysyłamy, a ulubione ma <see cref="IFavoriteSource"/>.</summary>
public sealed record WatchState(Guid VersionId, bool Played, TimeSpan Position, TimeSpan Runtime, DateTimeOffset? LastPlayed);

/// <summary>Jedyne miejsce, przez które historia widzi użytkowników Jellyfina. Tylko odczyt i tylko wskazane osoby.</summary>
public interface IWatchSource
{
    /// <summary>Null, gdy Jellyfin nie podaje jeszcze żadnych kont, więc brak osoby niczego nie znaczy.</summary>
    bool? UserExists(Guid userId);

    /// <summary>Konto istnieje i nie jest wyłączone.</summary>
    bool CanSignIn(Guid userId);

    /// <summary>Nazwy kont dla administratora i samego użytkownika. Nie wolno ich zapisywać ani wysyłać.</summary>
    IReadOnlyList<(Guid Id, string Name)> Users();

    /// <summary>Wszystko, co wskazane osoby zaczęły lub obejrzały. Jedno zapytanie dla wszystkich.</summary>
    IReadOnlyDictionary<Guid, IReadOnlyList<WatchState>> ReadAll(IReadOnlyCollection<Guid> userIds);

    /// <summary>Stan wskazanych pozycji. Nieistniejących nie ma w wyniku.</summary>
    IReadOnlyList<WatchState> Read(Guid userId, IReadOnlyCollection<Guid> versionIds);
}
