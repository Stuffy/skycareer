using System.IO.Compression;

namespace SkyCareer.Domain.World;

/// <summary>
/// Whether a position is land or water, on a grid of one arc minute (about 1 nm north–south) from Natural Earth's coastlines and
/// large lakes (tools/make_landmask.py). A cell with any land counts as land; small lakes and rivers are missing. Use
/// <see cref="IsAll"/> with a margin where a mistake would show, e.g. for an object placed in the world.
/// </summary>
public sealed class LandMask
{
    private const int Cells = 60, TileBytes = Cells * Cells / 8, Rows = 180, Columns = 360;

    private static readonly Lazy<LandMask> Shared = new(Load);
    public static LandMask Default => Shared.Value;

    private readonly byte[] _data;
    /// <summary>Offset of each mixed tile's cells in <see cref="_data"/>; −1 = all water, −2 = all land.</summary>
    private readonly int[] _tiles = new int[Rows * Columns];

    private LandMask(byte[] data)
    {
        _data = data;
        int next = _tiles.Length;
        for (int i = 0; i < _tiles.Length; i++)
        {
            _tiles[i] = data[i] switch { 0 => -1, 1 => -2, _ => next };
            if (_tiles[i] >= 0) next += TileBytes;
        }
        if (next != data.Length) throw new InvalidDataException("The land mask is damaged.");
    }

    private static LandMask Load()
    {
        using var resource = typeof(LandMask).Assembly.GetManifestResourceStream("SkyCareer.Domain.World.landmask.bin.gz")
                             ?? throw new InvalidOperationException("The land mask is missing from the build.");
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var data = new MemoryStream();
        gzip.CopyTo(data);
        return new LandMask(data.ToArray());
    }

    public bool IsLand(GeoPosition p)
    {
        int y = Math.Clamp((int)Math.Floor((90 - p.Latitude) * Cells), 0, Rows * Cells - 1);
        int x = (int)Math.Floor((p.Longitude + 180) * Cells) % (Columns * Cells);
        if (x < 0) x += Columns * Cells;
        int tile = _tiles[y / Cells * Columns + x / Cells];
        if (tile < 0) return tile == -2;
        int bit = y % Cells * Cells + x % Cells;
        return (_data[tile + bit / 8] & (0x80 >> (bit % 8))) != 0;
    }

    /// <summary>True when the position and its surroundings up to <paramref name="marginNm"/> are all land (or all water).</summary>
    public bool IsAll(bool land, GeoPosition p, double marginNm)
    {
        if (IsLand(p) != land) return false;
        // Rings one nautical mile apart, so no cell in between is skipped.
        for (int ring = (int)Math.Ceiling(marginNm); ring >= 1; ring--)
        {
            double radius = marginNm * ring / Math.Ceiling(marginNm);
            int points = Math.Max(8, (int)Math.Ceiling(2 * Math.PI * radius));
            for (int i = 0; i < points; i++)
                if (IsLand(p.Toward(360.0 * i / points, radius)) != land) return false;
        }
        return true;
    }
}
