using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Filmodex.Storage;

/// <summary>Folder danych pluginu: sekrety, stan i przerobione okładki.</summary>
public sealed class PluginStore
{
    private readonly JsonFile<Secrets> _secretsFile;
    private readonly JsonFile<SyncState> _stateFile;
    private readonly JsonFile<Dictionary<Guid, CoverEntry>> _coversFile;

    public PluginStore(string folder)
    {
        CoverFolder = Path.Combine(folder, "okladki");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(CoverFolder);
        }
        else
        {
            const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(folder, OwnerOnly);
            File.SetUnixFileMode(folder, OwnerOnly);
            Directory.CreateDirectory(CoverFolder, OwnerOnly);
        }

        _secretsFile = new(Path.Combine(folder, "sekrety.json"));
        _stateFile = new(Path.Combine(folder, "stan.json"));
        _coversFile = new(Path.Combine(folder, "okladki.json"));

        Secrets = _secretsFile.Load(out _) ?? new Secrets();
        var state = _stateFile.Load(out _);
        State = state ?? new SyncState();
        Covers = _coversFile.Load(out _) ?? [];

        if (Secrets.CopyIdKey is null)
        {
            Secrets.CopyIdKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            SaveSecrets();
        }

        // Inny klucz daje inne copyId, więc zapamiętane kopie i niewysłana partia tracą sens.
        // Pełna synchronizacja z complete usunie z portalu stare identyfikatory.
        var fingerprint = Convert.ToHexStringLower(HMACSHA256.HashData(CopyIdKey, "fingerprint"u8));
        if (State.KeyFingerprint != fingerprint)
        {
            State.KeyFingerprint = fingerprint;
            State.Copies = [];
            State.Outbox = null;
            State.FullSyncNeeded = true;
            State.AutoFullNotBefore = null;
            SaveState();
        }
    }

    public Secrets Secrets { get; }

    public SyncState State { get; }

    public Dictionary<Guid, CoverEntry> Covers { get; }

    public string CoverFolder { get; }

    private byte[] CopyIdKey => Convert.FromBase64String(Secrets.CopyIdKey!);

    /// <summary>copyId, czyli stały identyfikator kopii: HMAC z tekstu „libraryId:ID wersji”.</summary>
    public string CopyId(string libraryId, Guid versionId)
        => Convert.ToHexStringLower(HMACSHA256.HashData(CopyIdKey, Encoding.UTF8.GetBytes($"{libraryId}:{versionId:D}")));

    public void SaveSecrets() => _secretsFile.Save(Secrets);

    public void SaveState() => _stateFile.Save(State);

    public void SaveCovers() => _coversFile.Save(Covers);
}
