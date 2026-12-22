using Lumina;
using Lumina.Data.Files;
using Microsoft.Extensions.Caching.Memory;
using System.IO.Compression;
using System.Buffers.Binary;

namespace LoggingWayMaster.Web;

// Serves game icons straight out of the sqpack as PNG, so the site never shows a raw id
public static class GameIcons
{
    public static string Url(uint iconId) => $"/web/icon/{iconId}.png";

    // Ids with no icon (unknown actions, items from a newer patch) get a transparent pixel rather than a broken image
    // Lazy, static fields initialise in order and the CRC table further down must exist first
    private static readonly Lazy<byte[]> Blank = new(() => EncodePng(1, 1, [0, 0, 0, 0], alpha: true));

    // Ids come straight from the URL, so the cache is capped in bytes. Each entry counts at least 1 KB, misses included
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 256L * 1024 * 1024 });

    private static byte[]? Cached(string key, Func<byte[]?> create) => Cache.GetOrCreate(key, entry =>
    {
        entry.SlidingExpiration = TimeSpan.FromHours(1);
        var png = create();
        entry.Size = Math.Max(png?.Length ?? 0, 1024);
        return png;
    });

    public static IResult Get(uint iconId, GameData gameData, HttpResponse response)
    {
        var png = Cached($"icon:{iconId}", () =>
        {
            var folder = iconId / 1000 * 1000;
            var tex = iconId == 0 ? null
                : gameData.GetFile<TexFile>($"ui/icon/{folder:000000}/{iconId:000000}_hr1.tex")
                    ?? gameData.GetFile<TexFile>($"ui/icon/{folder:000000}/{iconId:000000}.tex");
            return tex is null ? Blank.Value : EncodePng(tex.Header.Width, tex.Header.Height, tex.ImageData, alpha: true);
        })!;

        // Icons only change with game patches
        response.Headers.CacheControl = "public, max-age=604800";
        return Results.Bytes(png, "image/png");
    }

    // Loading screens, the LoadingImage sheet names 37 of them at 3840x2160
    public static int SceneCount(GameData gameData) => gameData.GetExcelSheet<Lumina.Excel.Sheets.LoadingImage>()!.Count - 1;
    public static string SceneUrl(int index) => $"/web/scene/{index}.png";

    public static IResult GetScene(int index, GameData gameData, HttpResponse response)
    {
        var png = Cached($"scene:{index}", () =>
        {
            if (!gameData.GetExcelSheet<Lumina.Excel.Sheets.LoadingImage>()!.TryGetRow((uint)index, out var row))
                return null;
            var tex = gameData.GetFile<TexFile>($"ui/loadingimage/{row.FileName.ExtractText()}_hr1.tex");
            if (tex is null)
                return null;
            // Only ever seen behind blurred glass and a dark gradient, a third of 4K is plenty.
            // Opaque, so RGB without the alpha channel keeps the file smaller
            var (w, h, pixels) = Downscale(tex.Header.Width, tex.Header.Height, tex.ImageData, 1280);
            return EncodePng(w, h, pixels, alpha: false);
        });
        if (png is null)
            return Results.NotFound();

        response.Headers.CacheControl = "public, max-age=604800";
        return Results.Bytes(png, "image/png");
    }

    // Box filter down to a target width, plenty for a background
    private static (int Width, int Height, byte[] Bgra) Downscale(int width, int height, byte[] bgra, int targetWidth)
    {
        var factor = Math.Max(1, width / targetWidth);
        var w = width / factor;
        var h = height / factor;
        var result = new byte[w * h * 4];
        var area = factor * factor;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                int b = 0, g = 0, r = 0;
                for (var dy = 0; dy < factor; dy++)
                {
                    var src = ((y * factor + dy) * width + x * factor) * 4;
                    for (var dx = 0; dx < factor; dx++, src += 4)
                    {
                        b += bgra[src]; g += bgra[src + 1]; r += bgra[src + 2];
                    }
                }
                var dst = (y * w + x) * 4;
                result[dst] = (byte)(b / area);
                result[dst + 1] = (byte)(g / area);
                result[dst + 2] = (byte)(r / area);
                result[dst + 3] = 255;
            }
        return (w, h, result);
    }

    // Minimal PNG encoder, Lumina hands out BGRA. Every row uses the Paeth filter, which is what makes photos
    // like the loading screens compress, and costs little on icons
    private static byte[] EncodePng(int width, int height, byte[] bgra, bool alpha)
    {
        var bpp = alpha ? 4 : 3;
        var stride = width * bpp;
        var previous = new byte[stride];
        var current = new byte[stride];
        var raw = new byte[height * (stride + 1)];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var src = (y * width + x) * 4;
                var dst = x * bpp;
                current[dst] = bgra[src + 2];
                current[dst + 1] = bgra[src + 1];
                current[dst + 2] = bgra[src];
                if (alpha)
                    current[dst + 3] = bgra[src + 3];
            }

            var row = y * (stride + 1);
            raw[row] = 4; // Paeth
            for (var i = 0; i < stride; i++)
            {
                int a = i >= bpp ? current[i - bpp] : 0, b = previous[i], c = i >= bpp ? previous[i - bpp] : 0;
                int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                var predictor = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
                raw[row + 1 + i] = (byte)(current[i] - predictor);
            }
            (previous, current) = (current, previous);
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(raw);

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bit depth
        header[9] = (byte)(alpha ? 6 : 2); // RGBA or RGB
        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
        stream.Write(buffer);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        var crc = Crc32(typeBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(buffer, crc);
        stream.Write(buffer);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++)
            c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] type, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}
