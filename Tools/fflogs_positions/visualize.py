#!/usr/bin/env python3
"""Render out/m9s_positions.json as a self-contained HTML page: one arena map per
mechanic occurrence with role-colored average positions. Stdlib only.

    python3 visualize.py [out/m9s_positions.json]
"""

import html
import json
import sys
from pathlib import Path

import encounter_m9s as enc

ROLE_COLORS = {
    "MT": "#3b6fc4", "OT": "#7aa5e0",
    "H1": "#2e9e5b", "H2": "#7fd4a0",
    "M1": "#c43b3b", "M2": "#e08a7a",
    "R1": "#c4a13b", "R2": "#9d5bc4",
}

SVG_SIZE = 260


def to_svg(x, z):
    cx, cz = enc.ARENA_CENTER
    hw = enc.ARENA_HALF_WIDTH
    scale = SVG_SIZE / (2 * hw * 1.1)
    return (SVG_SIZE / 2 + (x - cx) * scale, SVG_SIZE / 2 + (z - cz) * scale)


def mechanic_svg(m):
    hw = enc.ARENA_HALF_WIDTH
    x0, z0 = to_svg(enc.ARENA_CENTER[0] - hw, enc.ARENA_CENTER[1] - hw)
    x1, z1 = to_svg(enc.ARENA_CENTER[0] + hw, enc.ARENA_CENTER[1] + hw)
    parts = [f'<svg viewBox="0 0 {SVG_SIZE} {SVG_SIZE}" width="{SVG_SIZE}" height="{SVG_SIZE}">',
             f'<rect x="{x0:.0f}" y="{z0:.0f}" width="{x1 - x0:.0f}" height="{z1 - z0:.0f}" class="arena"/>']
    mx, mz = to_svg(*enc.ARENA_CENTER)
    parts.append(f'<line x1="{mx}" y1="{z0:.0f}" x2="{mx}" y2="{z1:.0f}" class="grid"/>')
    parts.append(f'<line x1="{x0:.0f}" y1="{mz}" x2="{x1:.0f}" y2="{mz}" class="grid"/>')
    if m.get("boss"):
        bx, bz = to_svg(*m["boss"])
        parts.append(f'<circle cx="{bx:.1f}" cy="{bz:.1f}" r="10" class="boss"/>')
    for role, st in m["roles"].items():
        color = ROLE_COLORS.get(role, "#888")
        if st["multimodal"] and st["clusters"]:
            for c in st["clusters"]:
                px, pz = to_svg(*c["center"])
                parts.append(f'<circle cx="{px:.1f}" cy="{pz:.1f}" r="5" fill="{color}" opacity="0.55">'
                             f'<title>{role} cluster n={c["n"]}</title></circle>')
                parts.append(f'<text x="{px + 6:.1f}" y="{pz + 3:.1f}" fill="{color}">{role}*</text>')
        else:
            px, pz = to_svg(*st["median"])
            parts.append(f'<circle cx="{px:.1f}" cy="{pz:.1f}" r="{max(3.0, min(8.0, st["std"])):.1f}" '
                         f'fill="{color}" opacity="0.35"/>')
            parts.append(f'<circle cx="{px:.1f}" cy="{pz:.1f}" r="3" fill="{color}">'
                         f'<title>{role} ({st["median"][0]}, {st["median"][1]}) std={st["std"]} n={st["n"]}</title></circle>')
            parts.append(f'<text x="{px + 5:.1f}" y="{pz + 3:.1f}" fill="{color}">{role}</text>')
    parts.append("</svg>")
    return "".join(parts)


def main():
    src = Path(sys.argv[1] if len(sys.argv) > 1 else "out/m9s_positions.json")
    data = json.loads(src.read_text())
    cards = []
    for m in data["mechanics"]:
        flags = " ⚠" if any(st["multimodal"] for st in m["roles"].values()) else ""
        cards.append(
            f'<div class="card"><h3>{html.escape(m["key"])}{flags}</h3>'
            f'<div class="sub">t≈{m["t_median"]}s · {m["logs"]} logs</div>{mechanic_svg(m)}</div>')
    out = src.with_suffix(".html")
    out.write_text(f"""<!doctype html><meta charset="utf-8"><title>M9S mechanic positions</title>
<style>
 body {{ font: 13px sans-serif; background: #16181d; color: #ddd; margin: 16px; }}
 .grid-wrap {{ display: flex; flex-wrap: wrap; gap: 14px; }}
 .card {{ background: #1f232b; border-radius: 8px; padding: 10px; }}
 .card h3 {{ margin: 0 0 2px; font-size: 14px; }}
 .sub {{ color: #889; margin-bottom: 6px; }}
 .arena {{ fill: #2a2f39; stroke: #555; }}
 .grid {{ stroke: #3a4050; stroke-dasharray: 3 3; }}
 .boss {{ fill: none; stroke: #d4b03b; stroke-width: 2; }}
 svg text {{ font-size: 9px; }}
</style>
<h1>M9S mechanic positions ({data["meta"]["logs_used"]} logs)</h1>
<p>⚠ = at least one role is multimodal (two strat clusters) - hover dots for numbers. North is up.</p>
<div class="grid-wrap">{''.join(cards)}</div>""")
    print(f"wrote {out}")


if __name__ == "__main__":
    main()
