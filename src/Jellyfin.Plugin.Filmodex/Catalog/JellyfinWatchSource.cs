using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Filmodex.Catalog;

public sealed class JellyfinWatchSource(ILibraryManager library, IUserManager users, IUserDataManager data) : IWatchSource
{
    public bool? UserExists(Guid userId) => users.GetUserById(userId) is not null ? true : users.GetUsersIds().Any() ? false : null;

    public bool CanSignIn(Guid userId) => users.GetUserById(userId) is { } user && !user.HasPermission(PermissionKind.IsDisabled);

    public IReadOnlyList<(Guid Id, string Name)> Users()
        => [.. users.GetUsers().Select(u => (u.Id, u.Username)).OrderBy(u => u.Username, StringComparer.CurrentCultureIgnoreCase)];

    public IReadOnlyDictionary<Guid, IReadOnlyList<WatchState>> ReadAll(IReadOnlyCollection<Guid> userIds)
    {
        // Bez użytkownika w zapytaniu: utrata dostępu do biblioteki nie zmienia tego, co ktoś już obejrzał.
        var items = List(null);
        return userIds.ToDictionary(id => id, id => (IReadOnlyList<WatchState>)(users.GetUserById(id) is { } user
            ? [.. items.Select(i => State(user, i)).Where(s => s.Played || s.Position > TimeSpan.Zero)]
            : []));
    }

    public IReadOnlyList<WatchState> Read(Guid userId, IReadOnlyCollection<Guid> versionIds)
        => users.GetUserById(userId) is not { } user ? [] : [.. versionIds.Chunk(500).SelectMany(ids => List(ids)).Select(i => State(user, i))];

    // Zawsze zapytanie, a nie GetItemById: obiekt z pamięci Jellyfina może mieć nieświeże dane użytkownika.
    private IReadOnlyList<BaseItem> List(Guid[]? ids) => library.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
        Recursive = true,
        IncludeOwnedItems = true,
        ItemIds = ids ?? [],
        DtoOptions = new DtoOptions(false) { EnableUserData = true }
    });

    private WatchState State(User user, BaseItem item)
    {
        var d = data.GetUserData(user, item);
        return new WatchState(item.Id, d?.Played ?? false, TimeSpan.FromTicks(d?.PlaybackPositionTicks ?? 0), TimeSpan.FromTicks(item.RunTimeTicks ?? 0), Utc(d?.LastPlayedDate));
    }

    internal static DateTimeOffset? Utc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Local } local => new DateTimeOffset(local).ToUniversalTime(),
        { } date => new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc))
    };
}
