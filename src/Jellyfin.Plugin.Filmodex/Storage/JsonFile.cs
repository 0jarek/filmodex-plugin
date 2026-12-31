using System.Text.Json;

namespace Jellyfin.Plugin.Filmodex.Storage;

/// <summary>Plik JSON zapisywany w całości i atomowo, dostępny tylko dla procesu Jellyfina.</summary>
public sealed class JsonFile<T>(string path)
    where T : class
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Uszkodzony plik jest odkładany na bok, żeby plugin mógł zacząć od nowa.</summary>
    public T? Load(out bool corrupted)
    {
        corrupted = false;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(path);
            var value = JsonSerializer.Deserialize<T>(stream, Options);
            corrupted = value is null;
            if (value is not null)
            {
                return value;
            }
        }
        catch (JsonException)
        {
            corrupted = true;
        }

        File.Move(path, path + ".uszkodzony", overwrite: true);
        return null;
    }

    public void Save(T value)
    {
        var temp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        File.Delete(temp);
        using (var stream = new FileStream(temp, options))
        {
            JsonSerializer.Serialize(stream, value, Options);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }
}
