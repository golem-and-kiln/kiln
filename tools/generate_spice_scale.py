#!/usr/bin/env python3
"""Generate clean GitHub-ready SVG badges for Golem & Kiln READMEs:
  1. authors-note.svg  — GitHub-purple (#8957E5) Author's Note section header.
  2. spice-scale.svg   — Upward-arched 1..5 Mod Spice Scale with cartoony
                         green->red spicy peppers and a game-specific
                         Miniatures Art Style circular medallion on the active notch.
"""

from __future__ import annotations

import argparse
import base64
import io
import math
from pathlib import Path

LEVEL_META = {
    1: ("MOSTLY QoL", "#22C55E"),
    2: ("LIGHT MODS", "#84CC16"),
    3: ("MODERATE", "#EAB308"),
    4: ("HEAVY MODS", "#F97316"),
    5: ("TOTAL CONVERSION", "#EF4444"),
}


def quad_bezier(p0: tuple[float, float], p1: tuple[float, float], p2: tuple[float, float], t: float) -> tuple[float, float]:
    u = 1.0 - t
    x = u * u * p0[0] + 2.0 * u * t * p1[0] + t * t * p2[0]
    y = u * u * p0[1] + 2.0 * u * t * p1[1] + t * t * p2[1]
    return x, y


def prepare_medallion_data_uri(icon_path: Path, size: int = 128) -> str:
    """Center-crop to square and encode as compact PNG data URI."""
    try:
        from PIL import Image, ImageOps  # type: ignore

        with Image.open(icon_path) as im:
            im = ImageOps.exif_transpose(im).convert("RGBA")
            w, h = im.size
            side = min(w, h)
            left = (w - side) // 2
            top = (h - side) // 2
            im = im.crop((left, top, left + side, top + side))
            im = im.resize((size, size), Image.Resampling.LANCZOS)
            buf = io.BytesIO()
            im.save(buf, format="PNG", optimize=True)
            b64 = base64.b64encode(buf.getvalue()).decode("ascii")
            return f"data:image/png;base64,{b64}"
    except ImportError:
        raw = icon_path.read_bytes()
        ext = icon_path.suffix.lower()
        mime = "image/jpeg" if ext in (".jpg", ".jpeg") else "image/png"
        b64 = base64.b64encode(raw).decode("ascii")
        return f"data:{mime};base64,{b64}"


def render_authors_note_svg() -> str:
    """GitHub-purple (#8957E5) Author's Note header badge (works in Dark & Light mode)."""
    return """<svg xmlns="http://www.w3.org/2000/svg" width="154" height="34" viewBox="0 0 154 34" role="img" aria-label="Author's Note">
  <title>Author's Note</title>
  <defs>
    <linearGradient id="an-bg" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#8957E5"/>
      <stop offset="100%" stop-color="#6E40C9"/>
    </linearGradient>
  </defs>
  <rect x="0.5" y="0.5" width="153" height="33" rx="8" fill="url(#an-bg)" stroke="#A371F7" stroke-opacity="0.55" stroke-width="1"/>
  <rect x="1.5" y="6" width="4" height="22" rx="2" fill="#D2A8FF" fill-opacity="0.92"/>
  <!-- Crisp quill/note icon -->
  <g transform="translate(15, 8.5)" fill="none" stroke="#FFFFFF" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
    <path d="M12.2 1.8a2.1 2.1 0 0 1 3 3L6 14l-4 1 1-4z"/>
    <path d="M10.5 3.5l3 3"/>
  </g>
  <text x="38" y="22.2" fill="#FFFFFF" font-family="-apple-system,BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif" font-size="14.5" font-weight="700" letter-spacing="0.1">Author's Note</text>
</svg>
"""


def render_spice_scale_svg(level: int, icon_uri: str, label_override: str | None = None, indicator_alt: str = "Game Indicator") -> str:
    if level < 1 or level > 5:
        raise ValueError("level must be between 1 and 5")

    default_label, active_color = LEVEL_META[level]
    rating_label = (label_override or default_label).upper()

    # Canvas geometry (transparent background for both GitHub Dark & Light Mode)
    w, h = 680, 166
    # Gently upward-arched track from left (1) to right (5)
    p0 = (122.0, 114.0)
    p1 = (340.0, 74.0)
    p2 = (558.0, 114.0)

    notch_points = [quad_bezier(p0, p1, p2, i / 4.0) for i in range(5)]
    active_x, active_y = notch_points[level - 1]

    # Medallion sits directly above the active notch with a little pointer tip
    med_r = 25.5
    med_cx = active_x
    med_cy = active_y - 41.0
    tip_y = active_y - 10.0

    # Notch SVG elements
    notch_svg_parts: list[str] = []
    notch_colors = ["#22C55E", "#84CC16", "#EAB308", "#F97316", "#EF4444"]
    for idx, (nx, ny) in enumerate(notch_points, start=1):
        is_active = idx == level
        outer_r = 10.5 if is_active else 7.0
        inner_r = 4.6 if is_active else 3.0
        col = notch_colors[idx - 1]
        ring_stroke = "#FFFFFF" if is_active else col
        notch_svg_parts.append(
            f'  <circle cx="{nx:.1f}" cy="{ny:.1f}" r="{outer_r}" fill="{col}" stroke="{ring_stroke}" stroke-width="{2.4 if is_active else 1.8}"/>'
        )
        if is_active:
            notch_svg_parts.append(
                f'  <circle cx="{nx:.1f}" cy="{ny:.1f}" r="{inner_r}" fill="#FFFFFF"/>'
            )
        else:
            notch_svg_parts.append(
                f'  <circle cx="{nx:.1f}" cy="{ny:.1f}" r="{inner_r}" fill="#161B22" fill-opacity="0.72"/>'
            )
        num_fill = col if is_active else "#8B949E"
        num_weight = "800" if is_active else "600"
        num_size = "14.5" if is_active else "12.5"
        notch_svg_parts.append(
            f'  <text x="{nx:.1f}" y="{ny + 24.5:.1f}" text-anchor="middle" '
            f'fill="{num_fill}" font-family="-apple-system,BlinkMacSystemFont,\'Segoe UI\',Helvetica,Arial,sans-serif" '
            f'font-size="{num_size}" font-weight="{num_weight}">{idx}</text>'
        )

    notches_svg = "\n".join(notch_svg_parts)
    # Approximate width for top-right rating pill
    pill_text = f"{level} / 5  &#183;  {rating_label}"
    pill_w = max(132, int(len(f"{level} / 5 · {rating_label}") * 7.6) + 28)
    pill_x = w - 24 - pill_w

    return f"""<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="{w}" height="{h}" viewBox="0 0 {w} {h}" role="img" aria-label="Mod Spice Scale: {level}/5 ({rating_label}) — {indicator_alt}">
  <title>Mod Spice Scale: {level}/5 ({rating_label})</title>
  <defs>
    <linearGradient id="spice-grad" x1="112" y1="0" x2="568" y2="0" gradientUnits="userSpaceOnUse">
      <stop offset="0%" stop-color="#22C55E"/>
      <stop offset="25%" stop-color="#84CC16"/>
      <stop offset="50%" stop-color="#FACC15"/>
      <stop offset="75%" stop-color="#F97316"/>
      <stop offset="100%" stop-color="#EF4444"/>
    </linearGradient>
    <linearGradient id="green-pepper" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#4ADE80"/>
      <stop offset="55%" stop-color="#22C55E"/>
      <stop offset="100%" stop-color="#15803D"/>
    </linearGradient>
    <linearGradient id="red-pepper" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#FF6B57"/>
      <stop offset="50%" stop-color="#EF4444"/>
      <stop offset="100%" stop-color="#B91C1C"/>
    </linearGradient>
    <linearGradient id="flame-outer" x1="0" y1="1" x2="0" y2="0">
      <stop offset="0%" stop-color="#EF4444"/>
      <stop offset="55%" stop-color="#F97316"/>
      <stop offset="100%" stop-color="#FDE047"/>
    </linearGradient>
    <filter id="soft-shadow" x="-30%" y="-30%" width="160%" height="160%">
      <feDropShadow dx="0" dy="3" stdDeviation="3.2" flood-color="#000000" flood-opacity="0.38"/>
    </filter>
    <clipPath id="medallion-clip">
      <circle cx="{med_cx:.1f}" cy="{med_cy:.1f}" r="{med_r - 3.0:.1f}"/>
    </clipPath>
  </defs>

  <!-- Subtle translucent card backdrop so contrast holds cleanly on Dark & Light GitHub -->
  <rect x="2" y="2" width="{w - 4}" height="{h - 4}" rx="14" fill="#161B22" fill-opacity="0.92" stroke="#30363D" stroke-width="1.2"/>

  <!-- Top header row -->
  <text x="26" y="30" fill="#8B949E" font-family="-apple-system,BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif" font-size="11.5" font-weight="700" letter-spacing="1.6">MOD SPICE SCALE</text>
  <rect x="{pill_x}" y="14" width="{pill_w}" height="24" rx="12" fill="{active_color}" fill-opacity="0.18" stroke="{active_color}" stroke-opacity="0.72" stroke-width="1.2"/>
  <text x="{pill_x + pill_w / 2:.1f}" y="30" text-anchor="middle" fill="{active_color}" font-family="-apple-system,BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif" font-size="11.5" font-weight="800" letter-spacing="0.5">{pill_text}</text>

  <!-- Arched scale track shadow + gradient bar -->
  <path d="M {p0[0]:.1f} {p0[1] + 2:.1f} Q {p1[0]:.1f} {p1[1] + 2:.1f} {p2[0]:.1f} {p2[1] + 2:.1f}" fill="none" stroke="#010409" stroke-opacity="0.45" stroke-width="13" stroke-linecap="round"/>
  <path d="M {p0[0]:.1f} {p0[1]:.1f} Q {p1[0]:.1f} {p1[1]:.1f} {p2[0]:.1f} {p2[1]:.1f}" fill="none" stroke="url(#spice-grad)" stroke-width="11" stroke-linecap="round"/>
  <!-- Subtle specular sheen along upper edge of arch -->
  <path d="M {p0[0] + 6:.1f} {p0[1] - 2.6:.1f} Q {p1[0]:.1f} {p1[1] - 2.6:.1f} {p2[0] - 6:.1f} {p2[1] - 2.6:.1f}" fill="none" stroke="#FFFFFF" stroke-opacity="0.28" stroke-width="2" stroke-linecap="round"/>

  <!-- 5 Notches + Labels -->
{notches_svg}

  <!-- Left: Cartoony Mild Green Jalapeño Pepper -->
  <g transform="translate(56, 94)" filter="url(#soft-shadow)">
    <!-- Cute curly green stem -->
    <path d="M -2 -20 C -5 -30 4 -35 8 -30 C 10 -27 6 -24 3 -26" fill="none" stroke="#14532D" stroke-width="5.2" stroke-linecap="round"/>
    <path d="M -2 -20 C -5 -30 4 -35 8 -30 C 10 -27 6 -24 3 -26" fill="none" stroke="#4ADE80" stroke-width="2.4" stroke-linecap="round"/>
    <!-- Calyx cap -->
    <path d="M -11 -14 Q -2 -22 7 -15 Q 2 -11 -11 -14 Z" fill="#16A34A" stroke="#052E16" stroke-width="1.8" stroke-linejoin="round"/>
    <!-- Plump curved jalapeño body -->
    <path d="M -10 -14 C -18 0 -14 20 8 28 C 16 30 19 25 13 20 C 3 12 4 -2 6 -14 C 1 -17 -5 -17 -10 -14 Z"
          fill="url(#green-pepper)" stroke="#052E16" stroke-width="2.4" stroke-linejoin="round"/>
    <!-- Cartoon glossy highlight -->
    <path d="M -9 -6 C -12 3 -10 12 -3 18" fill="none" stroke="#DCFCE7" stroke-width="2.8" stroke-linecap="round" stroke-opacity="0.82"/>
    <!-- Cute cheerful face -->
    <circle cx="-4" cy="2" r="1.8" fill="#052E16"/>
    <circle cx="2" cy="1" r="1.8" fill="#052E16"/>
    <path d="M -5 7 Q -1 11 3 6" fill="none" stroke="#052E16" stroke-width="1.8" stroke-linecap="round"/>
  </g>
  <text x="58" y="148" text-anchor="middle" fill="#4ADE80" font-family="-apple-system,BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif" font-size="10.5" font-weight="700">Mostly QoL</text>

  <!-- Right: Cartoony Blazing Red Chili Pepper -->
  <g transform="translate(622, 95)" filter="url(#soft-shadow)">
    <!-- Playful cartoon flame wisps behind pepper -->
    <path d="M -14 -4 C -24 -18 -14 -34 -7 -26 C -8 -39 5 -43 6 -30 C 12 -37 22 -28 16 -14 C 24 -10 21 6 12 8 Z"
          fill="url(#flame-outer)" stroke="#7C2D12" stroke-width="1.4" stroke-linejoin="round" opacity="0.95"/>
    <path d="M -9 -2 C -14 -12 -8 -22 -3 -17 C -2 -26 5 -26 6 -17 C 11 -21 15 -14 10 -6 Z"
          fill="#FEF08A" opacity="0.88"/>
    <!-- Stem -->
    <path d="M 3 -19 C 7 -29 -1 -35 -6 -30" fill="none" stroke="#14532D" stroke-width="4.8" stroke-linecap="round"/>
    <path d="M 3 -19 C 7 -29 -1 -35 -6 -30" fill="none" stroke="#4ADE80" stroke-width="2.1" stroke-linecap="round"/>
    <!-- Calyx cap -->
    <path d="M -6 -14 Q 3 -22 12 -14 Q 3 -10 -6 -14 Z" fill="#16A34A" stroke="#052E16" stroke-width="1.8" stroke-linejoin="round"/>
    <!-- Curved fiery chili body -->
    <path d="M 11 -14 C 18 2 12 21 -12 28 C -20 30 -22 25 -15 20 C -3 12 -2 -1 -5 -14 C 1 -17 6 -17 11 -14 Z"
          fill="url(#red-pepper)" stroke="#450A0A" stroke-width="2.4" stroke-linejoin="round"/>
    <!-- Cartoon glossy highlight -->
    <path d="M 9 -5 C 12 4 9 13 1 19" fill="none" stroke="#FEE2E2" stroke-width="2.6" stroke-linecap="round" stroke-opacity="0.84"/>
    <!-- Cheeky spicy eyebrows + grin -->
    <path d="M -1 -1 L 3 1 M 9 -1 L 5 1" stroke="#450A0A" stroke-width="1.8" stroke-linecap="round"/>
    <circle cx="1" cy="4" r="1.7" fill="#450A0A"/>
    <circle cx="7" cy="4" r="1.7" fill="#450A0A"/>
    <path d="M 0 10 Q 4 14 8 9" fill="none" stroke="#450A0A" stroke-width="1.8" stroke-linecap="round"/>
  </g>
  <text x="618" y="148" text-anchor="middle" fill="#F87171" font-family="-apple-system,BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif" font-size="10.5" font-weight="700">Total Conversion</text>

  <!-- Active Notch Pointer & Miniatures Art Style Medallion -->
  <g filter="url(#soft-shadow)">
    <polygon points="{med_cx - 7.5:.1f},{med_cy + med_r - 3.5:.1f} {med_cx + 7.5:.1f},{med_cy + med_r - 3.5:.1f} {active_x:.1f},{tip_y:.1f}"
             fill="{active_color}" stroke="#FFFFFF" stroke-width="1.6" stroke-linejoin="round"/>
    <circle cx="{med_cx:.1f}" cy="{med_cy:.1f}" r="{med_r:.1f}" fill="#161B22" stroke="{active_color}" stroke-width="3.6"/>
    <circle cx="{med_cx:.1f}" cy="{med_cy:.1f}" r="{med_r - 2.6:.1f}" fill="#161B22" stroke="#FFFFFF" stroke-width="1.5"/>
  </g>
  <image href="{icon_uri}" xlink:href="{icon_uri}" x="{med_cx - (med_r - 3.0):.1f}" y="{med_cy - (med_r - 3.0):.1f}"
         width="{(med_r - 3.0) * 2:.1f}" height="{(med_r - 3.0) * 2:.1f}"
         preserveAspectRatio="xMidYMid slice" clip-path="url(#medallion-clip)"/>
  <circle cx="{med_cx:.1f}" cy="{med_cy:.1f}" r="{med_r - 3.0:.1f}" fill="none" stroke="#FFFFFF" stroke-opacity="0.35" stroke-width="1"/>
</svg>
"""


def main() -> int:
    ap = argparse.ArgumentParser(description="Generate Author's Note and Mod Spice Scale SVGs.")
    ap.add_argument("--level", type=int, required=True, choices=[1, 2, 3, 4, 5], help="Spice level 1..5")
    ap.add_argument("--icon", type=Path, required=True, help="Square Miniatures Art Style indicator image")
    ap.add_argument("--out", type=Path, required=True, help="Output path for spice-scale.svg")
    ap.add_argument("--authors-note-out", type=Path, default=None, help="Optional output path for authors-note.svg")
    ap.add_argument("--label", type=str, default=None, help="Optional custom label for the active notch pill")
    ap.add_argument("--alt", type=str, default="Game Indicator", help="Alt text description of the indicator")
    ap.add_argument("--icon-size", type=int, default=128, help="Embedded PNG pixel size (default: 128)")
    args = ap.parse_args()

    icon_uri = prepare_medallion_data_uri(args.icon, size=args.icon_size)
    spice_svg = render_spice_scale_svg(args.level, icon_uri, args.label, args.alt)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(spice_svg, encoding="utf-8", newline="\n")
    print(f"Wrote {args.out} ({len(spice_svg):,} bytes)")

    if args.authors_note_out is not None:
        an_svg = render_authors_note_svg()
        args.authors_note_out.parent.mkdir(parents=True, exist_ok=True)
        args.authors_note_out.write_text(an_svg, encoding="utf-8", newline="\n")
        print(f"Wrote {args.authors_note_out} ({len(an_svg):,} bytes)")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
