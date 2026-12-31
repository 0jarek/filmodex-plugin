namespace Jellyfin.Plugin.Filmodex;

/// <summary>Jedyne miejsce z nazwą widoczną dla użytkownika.</summary>
public static class AppInfo
{
    public const string DisplayName = "Filmodex";

    public const int ContractVersion = 1;

    public static string Version { get; } = typeof(AppInfo).Assembly.GetName().Version!.ToString(3);
}
