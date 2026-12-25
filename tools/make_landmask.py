"""Builds src/SkyCareer.Domain/World/landmask.bin.gz, the land/water grid used to place search areas.

Input: ne_10m_land, ne_10m_minor_islands and ne_10m_lakes as GeoJSON (Natural Earth, public domain) from
https://github.com/nvkelso/natural-earth-vector/tree/master/geojson
Usage: python tools/make_landmask.py <folder with the three files>      (needs numpy and Pillow)

Format (gzip): one byte per 1 x 1 degree tile, row by row from 90 N / 180 W (0 = water, 1 = land, 2 = mixed), then
450 bytes per mixed tile in the same order: 60 x 60 cells of one arc minute, row by row from the north-west corner,
most significant bit first, 1 = land. A cell touched by any land counts as land, so small islands aren't lost.
"""
import gzip, json, pathlib, sys
import numpy as np
from PIL import Image, ImageDraw

CELLS = 60
W, H = 360 * CELLS, 180 * CELLS
folder = pathlib.Path(sys.argv[1])
image = Image.new("L", (W, H), 0)
draw = ImageDraw.Draw(image)


def cells(ring):
    return [((lon + 180) * CELLS, (90 - lat) * CELLS) for lon, lat, *_ in ring]


def fill(ring, value):
    """Fills the cells whose centre lies inside, then marks every cell the outline passes as land."""
    points = cells(ring)
    draw.polygon([(x - 0.5, y - 0.5) for x, y in points], fill=value)
    draw.line([(int(x), int(y)) for x, y in points + points[:1]], fill=1)


def polygons(name):
    for feature in json.loads((folder / f"{name}.geojson").read_text(encoding="utf-8"))["features"]:
        g = feature["geometry"]
        yield from [g["coordinates"]] if g["type"] == "Polygon" else g["coordinates"]


for name in ("ne_10m_land", "ne_10m_minor_islands"):
    for outer, *holes in polygons(name):
        fill(outer, 1)
        for hole in holes:
            fill(hole, 0)
for outer, *holes in polygons("ne_10m_lakes"):
    fill(outer, 0)
    for hole in holes:
        fill(hole, 1)

grid = np.asarray(image, dtype=np.uint8)
kinds, mixed = bytearray(), bytearray()
for row in range(180):
    for col in range(360):
        tile = grid[row * CELLS:(row + 1) * CELLS, col * CELLS:(col + 1) * CELLS]
        total = int(tile.sum())
        kinds.append(0 if total == 0 else 1 if total == CELLS * CELLS else 2)
        if kinds[-1] == 2:
            mixed += np.packbits(tile).tobytes()
target = pathlib.Path(__file__).resolve().parent.parent / "src/SkyCareer.Domain/World/landmask.bin.gz"
target.write_bytes(gzip.compress(bytes(kinds + mixed), 9, mtime=0))
print(f"{kinds.count(2)} mixed tiles, {len(kinds) + len(mixed):,} bytes, {target.stat().st_size:,} compressed, land {grid.mean():.1%}")
