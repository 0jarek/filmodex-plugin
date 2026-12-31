using Jellyfin.Plugin.Filmodex.Storage;

namespace Jellyfin.Plugin.Filmodex.Links;

/// <summary>Powiązania i to, co o każdym wie portal. Pliki mają takie same prawa jak sekrety.</summary>
public sealed class LinkStore
{
    private readonly JsonFile<LinkFile> _file;
    private readonly string _folder;

    public LinkStore(string dataFolder)
    {
        _file = new(Path.Combine(dataFolder, "powiazania.json"));
        _folder = Path.Combine(dataFolder, "historia");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_folder);
        }
        else
        {
            Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        File = _file.Load(out _) ?? new LinkFile();
        File.Links.RemoveAll(l => !Guid.TryParseExact(l.LinkId, "D", out _));

        // Po uszkodzeniu albo utracie listy powiązań historia nie ma już właściciela.
        foreach (var path in Directory.EnumerateFiles(_folder))
        {
            if (!File.Links.Any(l => l.State == LinkState.Active && Path.GetFileName(path) == l.LinkId + ".json"))
            {
                System.IO.File.Delete(path);
            }
        }
    }

    public LinkFile File { get; }

    public void Save() => _file.Save(File);

    public Dictionary<string, SentState> LoadHistory(string linkId) => History(linkId).Load(out _) ?? [];

    public void SaveHistory(string linkId, Dictionary<string, SentState> sent) => History(linkId).Save(sent);

    public void DeleteHistory(string linkId)
    {
        foreach (var path in Directory.EnumerateFiles(_folder, linkId + ".*"))
        {
            System.IO.File.Delete(path);
        }
    }

    private JsonFile<Dictionary<string, SentState>> History(string linkId) => new(Path.Combine(_folder, linkId + ".json"));
}
