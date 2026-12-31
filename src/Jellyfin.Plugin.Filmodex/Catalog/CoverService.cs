using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Storage;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Model.Drawing;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Catalog;

public interface ICoverConverter
{
    /// <summary>Wymiary obrazu w pikselach; zera, gdy nie da się ich odczytać.</summary>
    (int Width, int Height) GetSize(string path);

    /// <summary>Zapisuje pomniejszony JPEG. Zwraca false, gdy obrazu nie da się przerobić.</summary>
    bool ToJpeg(CoverSource source, string outputPath, int maxWidth, int maxHeight, int quality);
}

public sealed class JellyfinCoverConverter(IImageEncoder encoder) : ICoverConverter
{
    public (int Width, int Height) GetSize(string path)
    {
        var size = encoder.GetImageSize(path);
        return (size.Width, size.Height);
    }

    public bool ToJpeg(CoverSource source, string outputPath, int maxWidth, int maxHeight, int quality)
    {
        var options = new ImageProcessingOptions { MaxWidth = maxWidth, MaxHeight = maxHeight, Quality = quality, SupportedOutputFormats = [ImageFormat.Jpg] };
        var result = encoder.EncodeImage(source.Path, source.ModifiedUtc, outputPath, true, null, quality, options, ImageFormat.Jpg);
        return result == outputPath && File.Exists(outputPath);
    }
}

/// <summary>
/// Liczy skróty okładek i oddaje dokładnie te bajty, których skrót poszedł do portalu.
/// Wywoływane tylko przez synchronizację, więc nie wymaga blokad.
/// </summary>
public sealed class CoverService(PluginStore store, ICoverConverter converter, ILogger<CoverService> log)
{
    public const int MaxBytes = 5 * 1024 * 1024;
    private const long MaxSourceBytes = 100 * 1024 * 1024;

    // Limity okładek, które przyjmuje portal.
    private const int MinSide = 50;
    private const int MaxSide = 10_000;
    private const long MaxPixels = 40_000_000;

    // Rozpakowany obraz zajmuje 4 bajty na piksel, więc większych nie próbujemy zmniejszać.
    private const long MaxSourcePixels = 150_000_000;

    // Zwiększ po zmianie zasad: skróty policzone według starych zostaną policzone od nowa.
    private const int Rules = 1;

    private static readonly (int Width, int Height, int Quality)[] Sizes = [(2000, 3000, 90), (1000, 1500, 85), (600, 900, 80)];

    private bool _changed;

    /// <summary>Skrót okładki; liczony ponownie tylko po zmianie pliku albo na życzenie (<paramref name="reread"/>).
    /// Przy odłączonym dysku (<paramref name="keepMissing"/>) brak pliku nie kasuje znanego skrótu.</summary>
    public string? GetSha(Guid versionId, CoverSource? source, bool reread = false, bool keepMissing = false)
    {
        var known = store.Covers.GetValueOrDefault(versionId);
        try
        {
            var file = source is null ? null : new FileInfo(source.Path);
            if (file is not { Exists: true })
            {
                if (keepMissing && file is not null && known?.Path == source!.Path)
                {
                    return known.Sha256;
                }

                Forget(versionId, known);
                return null;
            }

            var ticks = file.LastWriteTimeUtc.Ticks;
            if (!reread && known is not null && known.Path == source!.Path && known.ModifiedTicks == ticks && known.Length == file.Length && known.Rules == Rules
                && (!known.Converted || File.Exists(ConvertedPath(known.Sha256!))))
            {
                return known.Sha256;
            }

            Forget(versionId, known);
            var (sha, converted) = file.Length > MaxSourceBytes ? (null, false) : Prepare(source!);
            store.Covers[versionId] = new CoverEntry { Path = source!.Path, ModifiedTicks = ticks, Length = file.Length, Sha256 = sha, Converted = converted, Rules = Rules };
            _changed = true;
            return sha;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Komunikat wyjątku zawiera ścieżkę, więc do logu idzie tylko jego typ.
            log.LogWarning("Nie udało się odczytać okładki ({Error})", ex.GetType().Name);
            return known?.Sha256;
        }
    }

    /// <summary>Treść okładki o podanym skrócie. Null, gdy jej nie ma albo plik zmienił się od policzenia skrótu.</summary>
    public (byte[] Bytes, string ContentType)? Find(string sha256, out Guid? stale)
    {
        stale = null;
        foreach (var (versionId, entry) in store.Covers.Where(c => c.Value.Sha256 == sha256))
        {
            try
            {
                var bytes = File.ReadAllBytes(entry.Converted ? ConvertedPath(sha256) : entry.Path);
                if (RequestSigner.Hash(bytes) == sha256 && ContentType(bytes) is { } type)
                {
                    return (bytes, type);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("Nie udało się odczytać okładki do wysłania ({Error})", ex.GetType().Name);
            }

            stale = versionId;
        }

        return null;
    }

    /// <summary>Portal na stałe odrzucił tę treść. Pamiętamy to do zmiany pliku, także po restarcie.</summary>
    public void Refuse(string sha256)
    {
        foreach (var entry in store.Covers.Values.Where(c => c.Sha256 == sha256))
        {
            entry.Refused = true;
            _changed = true;
        }
    }

    public bool IsRefused(string sha256) => store.Covers.Values.Any(c => c.Sha256 == sha256 && c.Refused);

    /// <summary>Liczy skrót od nowa z pliku. Zwraca filmy, których skrót okazał się inny.</summary>
    public IReadOnlyList<Guid> Recompute(string sha256)
    {
        var entries = store.Covers.Where(c => c.Value.Sha256 == sha256).ToList();
        foreach (var (id, entry) in entries)
        {
            Forget(id, entry);
        }

        return [.. entries.Where(e => GetSha(e.Key, new CoverSource(e.Value.Path, new DateTime(e.Value.ModifiedTicks, DateTimeKind.Utc))) != sha256).Select(e => e.Key)];
    }

    /// <summary>Zapomina nieudane przeróbki, żeby spróbować ich jeszcze raz.</summary>
    public void RetryFailed()
    {
        foreach (var id in store.Covers.Where(c => c.Value.Sha256 is null).Select(c => c.Key).ToList())
        {
            Forget(id, store.Covers[id]);
        }
    }

    public void Prune(IReadOnlySet<Guid> versions)
    {
        foreach (var id in store.Covers.Keys.Where(id => !versions.Contains(id)).ToList())
        {
            Forget(id, store.Covers[id]);
        }
    }

    public void Save()
    {
        if (_changed)
        {
            store.SaveCovers();
            _changed = false;
        }
    }

    public static string? ContentType(ReadOnlySpan<byte> b)
        => b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
            : b.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
            : b.Length > 12 && b.StartsWith("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
            : null;

    private (string? Sha, bool Converted) Prepare(CoverSource source)
    {
        var temp = Path.Combine(store.CoverFolder, "tymczasowa.jpg");
        try
        {
            var (sourceWidth, sourceHeight) = converter.GetSize(source.Path);
            if (Math.Min(sourceWidth, sourceHeight) < MinSide || (long)sourceWidth * sourceHeight > MaxSourcePixels)
            {
                return (null, false);
            }

            var original = File.ReadAllBytes(source.Path);
            if (original.Length <= MaxBytes && ContentType(original) is not null && Fits(sourceWidth, sourceHeight))
            {
                return (RequestSigner.Hash(original), false);
            }

            foreach (var (width, height, quality) in Sizes)
            {
                if (!converter.ToJpeg(source, temp, width, height, quality))
                {
                    break;
                }

                // Bardzo wydłużony obraz po zmniejszeniu może być za wąski.
                var (w, h) = converter.GetSize(temp);
                if (!Fits(w, h))
                {
                    break;
                }

                var bytes = File.ReadAllBytes(temp);
                if (bytes.Length <= MaxBytes && ContentType(bytes) is not null)
                {
                    // Skrót liczymy z gotowych bajtów i te same bajty zachowujemy do wysłania.
                    var sha = RequestSigner.Hash(bytes);
                    File.Move(temp, ConvertedPath(sha), overwrite: true);
                    return (sha, true);
                }
            }
        }
#pragma warning disable CA1031 // Uszkodzony obraz może rzucić dowolny wyjątek kodera; film ma pójść bez okładki.
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
#pragma warning restore CA1031
        {
            log.LogWarning("Nie udało się przerobić okładki ({Error})", ex.GetType().Name);
        }
        finally
        {
            File.Delete(temp);
        }

        return (null, false);
    }

    private static bool Fits(int width, int height)
        => Math.Min(width, height) >= MinSide && Math.Max(width, height) <= MaxSide && (long)width * height <= MaxPixels;

    private void Forget(Guid versionId, CoverEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        store.Covers.Remove(versionId);
        _changed = true;
        if (entry.Converted && !store.Covers.Values.Any(c => c.Converted && c.Sha256 == entry.Sha256))
        {
            File.Delete(ConvertedPath(entry.Sha256!));
        }
    }

    private string ConvertedPath(string sha256) => Path.Combine(store.CoverFolder, sha256 + ".jpg");
}
