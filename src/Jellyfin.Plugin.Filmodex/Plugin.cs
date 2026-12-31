using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Links;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Storage;
using Jellyfin.Plugin.Filmodex.Sync;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Filmodex;

/// <summary>
/// Celowo bez standardowej konfiguracji pluginu (BasePlugin{T}): Jellyfin oddaje ją w całości przez API.
/// Ustawienia i sekrety są w osobnym folderze, a strona korzysta z <see cref="Web.SettingsController"/>.
/// </summary>
public class Plugin : BasePlugin, IHasWebPages
{
    private readonly ServerLanguage _language;

    public Plugin(IApplicationPaths paths, ServerLanguage language)
    {
        _language = language;

        // Robi to dopiero BasePlugin{T}. Bez wersji i ścieżki Jellyfin wyłącza plugin, a lista pluginów kończy się błędem.
        var assembly = GetType().Assembly;
        SetAttributes(assembly.Location, Path.Combine(paths.DataPath, "filmodex"), assembly.GetName().Version!);
    }

    public override string Name => AppInfo.DisplayName;

    public override string Description => _language.Pick(
        "Sends the list of movies and series with their technical data to the portal and, for linked accounts, watch history and favorites.",
        "Wysyła do portalu listę filmów i seriali oraz ich dane techniczne, a po połączeniu konta także historię oglądania i ulubione.");

    public override Guid Id => new("0c1de8a4-6f3b-4d5e-9b7a-2f64c08e51d7");

    public IEnumerable<PluginPageInfo> GetPages() =>
        [new PluginPageInfo { Name = "Filmodex", DisplayName = AppInfo.DisplayName, EmbeddedResourcePath = "settings.html" }];
}

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton(p => new ServerLanguage(() => p.GetRequiredService<IServerConfigurationManager>().Configuration.UICulture));
        serviceCollection.AddSingleton(p => new PluginStore(Path.Combine(p.GetRequiredService<IApplicationPaths>().DataPath, "filmodex")));
        serviceCollection.AddSingleton<ICatalog, JellyfinCatalog>();
        serviceCollection.AddSingleton<ICoverConverter, JellyfinCoverConverter>();
        serviceCollection.AddSingleton<CoverService>();
        serviceCollection.AddSingleton(_ => new PortalClient(jellyfinVersion: applicationHost.ApplicationVersionString));
        serviceCollection.AddSingleton(new SyncOptions());
        serviceCollection.AddSingleton<SyncEngine>();
        serviceCollection.AddHostedService<SyncWorker>();

        // PluginStore tworzy folder z właściwymi prawami, dlatego musi powstać pierwszy.
        serviceCollection.AddSingleton(p =>
        {
            p.GetRequiredService<PluginStore>();
            return new LinkStore(Path.Combine(p.GetRequiredService<IApplicationPaths>().DataPath, "filmodex"));
        });
        serviceCollection.AddSingleton<IWatchSource, JellyfinWatchSource>();
        serviceCollection.AddSingleton(new LinkOptions());
        serviceCollection.AddSingleton<LinkEngine>();
        serviceCollection.AddSingleton<LinkSessions>();
        serviceCollection.AddScoped<IEventConsumer<UserDeletedEventArgs>, UserDeletedConsumer>();
        serviceCollection.AddHostedService<LinkWorker>();
        serviceCollection.AddSingleton(p =>
        {
            p.GetRequiredService<PluginStore>();
            return new FavoriteStore(Path.Combine(p.GetRequiredService<IApplicationPaths>().DataPath, "filmodex"));
        });
        serviceCollection.AddSingleton<IFavoriteSource, JellyfinFavoriteSource>();
        serviceCollection.AddSingleton(new FavoriteOptions());
        serviceCollection.AddSingleton<FavoriteEngine>();
        serviceCollection.AddHostedService<FavoriteWorker>();
    }
}
