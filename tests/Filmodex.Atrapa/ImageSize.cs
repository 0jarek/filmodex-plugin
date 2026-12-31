using System.Buffers.Binary;

namespace Filmodex.Atrapa;

/// <summary>Limity okładek portalu, sprawdzane po treści pliku i niezależnie od pluginu.</summary>
public static class ImageSize
{
    public static bool IsAllowed(ReadOnlySpan<byte> image)
        => Read(image) is var (w, h) && Math.Min(w, h) >= 50 && Math.Max(w, h) <= 10_000 && (long)w * h <= 40_000_000;

    /// <summary>Plugin wysyła oryginały PNG, WebP i JPEG; WebP nie jest potrzebny w testach.</summary>
    private static (int W, int H)? Read(ReadOnlySpan<byte> b)
    {
        if (b.Length > 24 && b[..4].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]))
        {
            return (BinaryPrimitives.ReadInt32BigEndian(b[16..]), BinaryPrimitives.ReadInt32BigEndian(b[20..]));
        }

        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8)
        {
            return null;
        }

        // JPEG: kolejne segmenty aż do SOF, w którym są wymiary.
        for (var i = 2; i + 9 < b.Length && b[i] == 0xFF; i += 2 + BinaryPrimitives.ReadUInt16BigEndian(b[(i + 2)..]))
        {
            if (b[i + 1] is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                return (BinaryPrimitives.ReadUInt16BigEndian(b[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..]));
            }
        }

        return null;
    }
}
