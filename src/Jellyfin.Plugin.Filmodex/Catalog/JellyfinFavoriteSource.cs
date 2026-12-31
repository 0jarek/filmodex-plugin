using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Filmodex.Catalog;

public sealed class JellyfinFavoriteSource(ILibraryManager library, IUserManager users, IUserDataManager data) : IFavoriteSource
{
    public IReadOnlySet<Guid> Favorites(Guid userId)
        => users.GetUserById(userId) is { } user
            ? List([]).Where(i => data.GetUserData(user, i)?.IsFavorite == true && i.IsVisibleStandalone(user)).Select(i => i.Id).ToHashSet()
            : [];

    public IReadOnlyList<FavoriteState> Read(Guid userId, IReadOnlyCollection<Guid> ids)
        => users.GetUserById(userId) is { } user && ids.Count > 0
            ? [.. ids.Chunk(500).SelectMany(List).Where(i => i.IsVisibleStandalone(user)).Select(i => State(i.Id, data.GetUserData(user, i)))]
            : [];

    public IReadOnlyList<Guid> Versions(Guid id) => library.GetItemById(id) switch
    {
        Movie movie => [.. new[] { movie.PrimaryVersionId ?? movie.Id }.Concat(movie.GetAllVersions().Select(v => v.Id)).Append(id).Distinct()],
        Series series => [series.Id],
        _ => []
    };

    public void Write(Guid userId, Guid id, bool? favorite, PlaybackState? playback, PlaybackState? expected)
    {
        // Zapis przez wspólny obiekt z pamięci Jellyfina: z niego korzysta odtwarzacz i stary stan nadpisałby ulubione.
        // Dane bierzemy jednak świeżo z bazy.
        if (users.GetUserById(userId) is not { } user || library.GetItemById(id) is not { } item || item is not (Movie or Series)
            || List([id]) is not [var fresh, ..] || !item.IsVisibleStandalone(user) || data.GetUserData(user, fresh) is not { } state)
        {
            return;
        }

        var restore = playback is not null && expected?.Same(Playback(state)) == true;
        if (favorite is null && !restore)
        {
            return;
        }

        state.IsFavorite = favorite ?? state.IsFavorite;
        if (restore)
        {
            (state.Played, state.PlaybackPositionTicks, state.PlayCount, state.LastPlayedDate) = (playback!.Played, playback.PositionTicks, playback.PlayCount, playback.LastPlayed);
        }

        data.SaveUserData(user, item, state, UserDataSaveReason.UpdateUserRating, CancellationToken.None);
    }

    internal static PlaybackState Playback(UserItemData? d) => new(d?.Played ?? false, d?.PlaybackPositionTicks ?? 0, d?.PlayCount ?? 0, d?.LastPlayedDate);

    private static FavoriteState State(Guid id, UserItemData? d) => new(id, d?.IsFavorite ?? false, Playback(d));

    private IReadOnlyList<BaseItem> List(Guid[] ids) => library.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
        Recursive = true,
        IncludeOwnedItems = true,
        ItemIds = ids,
        DtoOptions = new DtoOptions(false) { EnableUserData = true }
    });
}
