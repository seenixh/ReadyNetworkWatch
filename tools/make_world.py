"""Builds the compact world outlines used by the Ready Network Watch map.

Input:  Natural Earth admin-0 country GeoJSON files (public domain),
        https://github.com/nvkelso/natural-earth-vector/tree/master/geojson
Output: src/ReadyNetworkWatch/wwwroot/data/world-{50m,110m}.json

Usage:  python tools/make_world.py <ne_50m.geojson> <ne_110m.geojson>
"""
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
OUT_DIR = os.path.join(HERE, "..", "src", "ReadyNetworkWatch", "wwwroot", "data")


def ring_to_flat(ring, nd):
    out = []
    last = None
    for x, y in ring:
        p = (round(x, nd), round(y, nd))
        if p != last:
            out.extend(p)
            last = p
    return out if len(out) >= 6 else None


def convert(src, dst, nd):
    with open(src, encoding="utf-8") as f:
        fc = json.load(f)
    countries = []
    for feat in fc["features"]:
        pr = feat["properties"]
        iso = pr.get("ISO_A2_EH") or pr.get("ISO_A2") or "-99"
        if iso == "-99":
            iso = pr.get("ISO_A2", "-99")
        if iso == "AQ":
            continue  # Antarctica: no traffic goes there and it dominates the map
        geom = feat["geometry"]
        polys = geom["coordinates"] if geom["type"] == "MultiPolygon" else [geom["coordinates"]]
        out_polys = []
        for poly in polys:
            rings = [r for r in (ring_to_flat(r, nd) for r in poly) if r]
            if rings:
                out_polys.append(rings)
        countries.append({
            "i": iso if iso != "-99" else "",
            "n": pr.get("NAME") or pr.get("ADMIN"),
            "ct": pr.get("CONTINENT", ""),
            "lx": round(pr.get("LABEL_X") or 0, 2),
            "ly": round(pr.get("LABEL_Y") or 0, 2),
            "p": out_polys,
        })
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    with open(dst, "w", encoding="utf-8") as f:
        json.dump({"source": "Natural Earth (public domain)", "c": countries}, f, separators=(",", ":"))
    print(dst, len(countries), "countries", os.path.getsize(dst) // 1024, "KB")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    convert(sys.argv[1], os.path.join(OUT_DIR, "world-50m.json"), 2)
    convert(sys.argv[2], os.path.join(OUT_DIR, "world-110m.json"), 2)
