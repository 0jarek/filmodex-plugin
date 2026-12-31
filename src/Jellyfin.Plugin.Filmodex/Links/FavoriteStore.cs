using System.Text.Json.Serialization;
using Jellyfin.Plugin.Filmodex.Storage;

namespace Jellyfin.Plugin.Filmodex.Links;

/// <summary>Zawartość ulubione/&lt;linkId&gt;.json.</summary>
public sealed class FavoriteFile
{
    public long Revision { get; set; }

    /// <summary>Kopie, które portal ma jako ulubione.</summary>
    public Dictionary<string, SentFavorite> Sent { get; set; } = [];

    /// <summary>Kiedy ta osoba sama zmieniła ulubione w Jellyfinie. Rozstrzyga konflikt z prośbą z portalu.</summary>
    public Dictionary<Guid, DateTimeOffset> Changed { get; set; } = [];
}

public sealed record SentFavorite
{
    /// <summary>Portal nie znał tej kopii, więc niczego nie zapisał.</summary>
    [JsonPropertyName("u"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unknown { get; init; }

    [JsonPropertyName("s"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Resend { get; init; }
}

/// <summary>Osobno od historii, żeby aktualizacja pluginu nie ruszała jej plików.</summary>
public sealed class FavoriteStore
{
    private readonly string _folder;

    public FavoriteStore(string dataFolder)
    {
        _folder = Path.Combine(dataFolder, "ulubione");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_folder);
        }
        else
        {
            Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public FavoriteFile Load(string linkId) => File(linkId).Load(out _) ?? new FavoriteFile();

    public void Save(string linkId, FavoriteFile file) => File(linkId).Save(file);

    /// <summary>Usuwa pliki powiązań, których już nie ma.</summary>
    public void Keep(IReadOnlyCollection<string> linkIds)
    {
        foreach (var path in Directory.EnumerateFiles(_folder).Where(p => !linkIds.Contains(Path.GetFileName(p).Split('.')[0])).ToList())
        {
            System.IO.File.Delete(path);
        }
    }

    private JsonFile<FavoriteFile> File(string linkId) => new(Path.Combine(_folder, linkId + ".json"));
}
