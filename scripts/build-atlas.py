"""Optional build-time conversion of Natural Earth 5.1.2 GeoJSON. See docs/MAP_DATA_LICENSES.md."""
import argparse
import collections
import gzip
import io
import json
import math
import pathlib
import struct

N = 32
SIZE = 32768
WORLD = N * SIZE
cells = collections.defaultdict(lambda: [[] for _ in range(8)])


def point(lon, lat, *_):
    y = math.asinh(math.tan(math.radians(min(85.05112878, max(-85.05112878, lat)))))
    return (min(WORLD - 1, max(0, round((180 + lon) / 360 * WORLD))),
            min(WORLD - 1, max(0, round((1 - y / math.pi) / 2 * WORLD))))


def simplify(path, tolerance=3):
    # Iterative Douglas-Peucker, in projected coordinates.
    keep = {0, len(path) - 1}
    work = [(0, len(path) - 1)]
    while work:
        i, j = work.pop()
        if j <= i + 1:
            continue
        a, b = path[i]
        dx, dy = path[j][0] - a, path[j][1] - b
        maximum = tolerance * math.hypot(dx, dy)
        best = None
        for k in range(i + 1, j):
            x, y = path[k]
            error = abs(dx * (y - b) - dy * (x - a)) if dx or dy else math.hypot(x - a, y - b)
            if error > maximum:
                maximum, best = error, k
        if best is not None:
            keep.add(best)
            work.extend(((i, best), (best, j)))
    return [path[i] for i in sorted(keep)]


def clip(ring, dim, edge, lower):
    out = []
    a = ring[-1]
    for b in ring:
        ia = a[dim] >= edge if lower else a[dim] <= edge
        ib = b[dim] >= edge if lower else b[dim] <= edge
        if ia != ib:
            t = (edge - a[dim]) / (b[dim] - a[dim])
            out.append(tuple(round(u + (v - u) * t) for u, v in zip(a, b)))
        if ib:
            out.append(b)
        a = b
    return out


def draw_line(path, layer):
    # Split a segment only where it crosses a cell edge. Never stroke a polygon clipping edge.
    previous = None
    for a, b in zip(path, path[1:]):
        cuts = [0, 1]
        for u, v in zip(a, b):
            for edge in range((min(u, v) // SIZE + 1) * SIZE, max(u, v), SIZE):
                cuts.append((edge - u) / (v - u))
        start = a
        for t in sorted(cuts)[1:]:
            end = tuple(round(u + (v - u) * t) for u, v in zip(a, b))
            if start != end:
                key = tuple((u + v) // (2 * SIZE) for u, v in zip(start, end))
                lines = cells[key][layer]
                if previous == key and lines[-1][-1] == start:
                    lines[-1].append(end)
                else:
                    lines.append([start, end])
                previous = key
            start = end


def polygon(ring, layer):
    if len(ring) < 4:
        return
    if layer == 0:
        draw_line(ring, 2)
    xs, ys = zip(*ring)
    for x in range(min(xs) // SIZE, max(xs) // SIZE + 1):
        piece = clip(ring, 0, x * SIZE, True)
        if piece:
            piece = clip(piece, 0, (x + 1) * SIZE, False)
        for y in range(min(ys) // SIZE, max(ys) // SIZE + 1):
            fragment = clip(piece, 1, y * SIZE, True) if piece else []
            if fragment:
                fragment = clip(fragment, 1, (y + 1) * SIZE, False)
            if len(fragment) >= 3:
                cells[x, y][layer].append(fragment)


def convert(source):
    def features(name):
        data = source / ('ne_10m_' + name + '.geojson')
        return json.loads(data.read_bytes())['features']

    for name, layer in [('admin_0_countries', 0), ('lakes', 1), ('admin_1_states_provinces_lines', 3),
                        ('rivers_lake_centerlines', 4), ('roads', 5)]:
        for f in features(name):
            g, props = f['geometry'], f['properties']
            if not g:
                continue
            if layer == 5 and ('Ferry' in props['type'] or props['featurecla'] != 'Road'):
                continue
            kind = 6 if layer == 5 and props['type'] in ('Major Highway', 'Beltway') else layer
            paths = g['coordinates']
            if g['type'] == 'MultiPolygon':
                paths = [ring for p in paths for ring in p]
            elif g['type'] == 'LineString':
                paths = [paths]
            else:
                assert g['type'] in ('Polygon', 'MultiLineString')
            for coords in paths:
                if len(coords) < 2:
                    continue
                path = simplify([point(*p) for p in coords])
                if layer < 2:
                    polygon(path, layer)
                else:
                    draw_line(path, kind)

    for f in features('populated_places_simple'):
        p = f['properties']
        x, y = point(*f['geometry']['coordinates'])
        z = max(4, min(9, round(p.get('min_zoom') or 5)))
        cells[x // SIZE, y // SIZE][7].append((z, x, y, p['name'].encode('utf8')))


def write(output):
    # Each z5 cell is independently compressed. Directory offsets are big-endian.
    body = io.BytesIO()
    offsets = []
    for row in range(N):
        for col in range(N):
            offsets.append(body.tell())
            if (col, row) not in cells:
                continue
            layers = cells[col, row]
            chunk = io.BytesIO()

            def put(fmt, *values):
                chunk.write(struct.pack('>' + fmt, *values))

            for paths in layers[:7]:
                put('H', len(paths))
                for path in paths:
                    put('H', len(path))
                    for x, y in path:
                        put('HH', x - col * SIZE, y - row * SIZE)
            put('H', len(layers[7]))
            for z, x, y, name in sorted(layers[7]):
                put('BHHB', z, x % SIZE, y % SIZE, len(name))
                chunk.write(name)
            body.write(gzip.compress(chunk.getvalue(), compresslevel=6, mtime=0))
    offsets.append(body.tell())
    output.write_bytes(b'PDA1' + struct.pack('>1025I', *offsets) + body.getvalue())


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=pathlib.Path)
    parser.add_argument('output', type=pathlib.Path)
    args = parser.parse_args()
    convert(args.source)
    write(args.output)
