namespace Jellyfin.Plugin.Filmodex.Catalog;

public enum FolderState
{
    Readable,
    Empty,
    Unreadable
}

/// <summary>Sprawdza folder przez próbę odczytu. Directory.Exists nie wykrywa pustego punktu montowania ani braku uprawnień.</summary>
public static class FolderProbe
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    public static async Task<FolderState> CheckAsync(string path, CancellationToken ct)
    {
        try
        {
            // Zerwany udział sieciowy potrafi zawiesić odczyt, stąd limit czasu.
            return await Task.Run(() => Read(path), ct).WaitAsync(Limit, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return FolderState.Unreadable;
        }
    }

    /// <summary>
    /// Czy zniknięciu odcinków można wierzyć: folder serialu i jego podfoldery dają się odczytać albo folder naprawdę usunięto.
    /// Jellyfin przy nieczytelnym folderze usuwa odcinki tak samo jak po skasowaniu plików.
    /// </summary>
    public static async Task<bool> IsSeriesReadableAsync(string? path, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        try
        {
            return await Task.Run(() => Readable(new DirectoryInfo(path), depth: 2), ct).WaitAsync(Limit, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static bool Readable(DirectoryInfo folder, int depth)
    {
        try
        {
            if (!folder.Exists)
            {
                // Dowiązanie donikąd to odłączony dysk. Folder skasowany poznajemy po czytelnym, niepustym folderze nadrzędnym.
                return folder.LinkTarget is null && folder.Parent is { } parent && parent.EnumerateFileSystemInfos().Any();
            }

            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                // File.Exists dla samego dowiązania zwraca prawdę także wtedy, gdy prowadzi donikąd.
                if (entry.LinkTarget is not null && !Path.Exists(entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName))
                {
                    return false;
                }

                if (entry is DirectoryInfo directory && depth > 0 && !Readable(directory, depth - 1))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static FolderState Read(string path)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(path).Any() ? FolderState.Readable : FolderState.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return FolderState.Unreadable;
        }
    }
}
