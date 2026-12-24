#!/usr/bin/env python3
"""Generate the Golem & Kiln Mod Spice Scale SVG (.github/badges/spice-scale.svg).

Everything is blueprinted except the game's unique **scale head** image:
  - Centered rating header (e.g. "Mostly QoL" / "Total Conversion") — NO
    "Mod Spice Scale" text, NO "X/5" text, and NO capsule/pill.
  - Gently upward-arched 5-notch horizontal gradient track (green -> red)
    flanked by cartoony mild green jalapeño and flaming red chili peppers.
  - Raw transparent **scale head** image floating directly above the active
    notch dot (no circle/ring/border). Solid backgrounds are keyed out cleanly
    via border flood-fill + anti-aliased edge feathering and de-fringing.
"""

from __future__ import annotations

import argparse
import base64
import io
from collections import deque
from pathlib import Path

LEVEL_META = {
    1: ("Mostly QoL", "#22C55E"),
    2: ("Light Mods", "#84CC16"),
    3: ("Moderate Mods", "#EAB308"),
    4: ("Heavy Mods", "#F97316"),
    5: ("Total Conversion", "#EF4444"),
}


def quad_bezier(
    p0: tuple[float, float],
    p1: tuple[float, float],
    p2: tuple[float, float],
    t: float,
) -> tuple[float, float]:
    u = 1.0 - t
    x = u * u * p0[0] + 2.0 * u * t * p1[0] + t * t * p2[0]
    y = u * u * p0[1] + 2.0 * u * t * p1[1] + t * t * p2[1]
    return x, y


def _color_dist(c1: tuple[int, int, int], c2: tuple[float, float, float]) -> float:
    dr = c1[0] - c2[0]
    dg = c1[1] - c2[1]
    db = c1[2] - c2[2]
    return (dr * dr + dg * dg + db * db) ** 0.5


def _remove_solid_background(im, hard_tol: float = 26.0, soft_tol: float = 64.0):
    """Border flood-fill background removal with soft alpha feather + de-fringe."""
    w, h = im.size
    px = im.load()

    # Estimate uniform corner background color
    samples: list[tuple[int, int, int]] = []
    for cx, cy in ((0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1)):
        r, g, b, _ = px[cx, cy]
        samples.append((r, g, b))
    # Also sample edge midpoints for robustness
    for cx, cy in ((w // 2, 0), (w // 2, h - 1), (0, h // 2), (w - 1, h // 2)):
        r, g, b, _ = px[cx, cy]
        samples.append((r, g, b))

    bg = (
        sum(s[0] for s in samples) / len(samples),
        sum(s[1] for s in samples) / len(samples),
        sum(s[2] for s in samples) / len(samples),
    )

    visited = bytearray(w * h)
    q: deque[tuple[int, int]] = deque()

    def push(x: int, y: int) -> None:
        idx = y * w + x
        if visited[idx]:
            return
        r, g, b, a = px[x, y]
        if a < 10 or _color_dist((r, g, b), bg) <= soft_tol:
            visited[idx] = 1
            q.append((x, y))

    for x in range(w):
        push(x, 0)
        push(x, h - 1)
    for y in range(h):
        push(0, y)
        push(w - 1, y)

    while q:
        x, y = q.popleft()
        r, g, b, a = px[x, y]
        d = _color_dist((r, g, b), bg)
        if d <= hard_tol:
            px[x, y] = (r, g, b, 0)
            if x > 0:
                push(x - 1, y)
            if x + 1 < w:
                push(x + 1, y)
            if y > 0:
                push(x, y - 1)
            if y + 1 < h:
                push(x, y + 1)
        elif d <= soft_tol:
            # Soft feather edge and un-premultiply background color to prevent halos
            alpha_f = (d - hard_tol) / max(1.0, soft_tol - hard_tol)
            alpha_f = max(0.0, min(1.0, alpha_f))
            # Unblend bg slightly so bright white backgrounds don't leave a halo on dark mode
            if alpha_f > 0.08:
                nr = int(max(0.0, min(255.0, (r - (1.0 - alpha_f) * bg[0]) / alpha_f)))
                ng = int(max(0.0, min(255.0, (g - (1.0 - alpha_f) * bg[1]) / alpha_f)))
                nb = int(max(0.0, min(255.0, (b - (1.0 - alpha_f) * bg[2]) / alpha_f)))
            else:
                nr, ng, nb = r, g, b
            new_a = int(min(a, round(alpha_f * 255.0)))
            px[x, y] = (nr, ng, nb, new_a)

    # Extra 1-pixel edge inward cleanup: pull bright semi-transparent fringe slightly toward neighbor
    # interior pixel colors and suppress stray dust pixels.
    for y in range(1, h - 1):
        for x in range(1, w - 1):
            r, g, b, a = px[x, y]
            if a == 0:
                continue
            neighbors_zero = (
                px[x - 1, y][3] == 0
                or px[x + 1, y][3] == 0
                or px[x, y - 1][3] == 0
                or px[x, y + 1][3] == 0
            )
            if neighbors_zero:
                d = _color_dist((r, g, b), bg)
                if d < soft_tol * 0.85:
                    fade = max(0.0, min(1.0, (d - hard_tol * 0.6) / max(1.0, soft_tol * 0.85 - hard_tol * 0.6)))
                    px[x, y] = (r, g, b, int(a * fade))

    return im


def prepare_scale_head_image(
    head_path: Path,
    no_key: bool = False,
):
    """Return a tightly cropped transparent RGBA PIL Image of the scale head."""
    from PIL import Image, ImageOps  # type: ignore

    with Image.open(head_path) as raw:
        im = ImageOps.exif_transpose(raw).convert("RGBA")
        w, h = im.size
        px = im.load()

        border_transparent = 0
        border_total = 0
        for x in range(0, w, max(1, w // 32)):
            border_total += 2
            if px[x, 0][3] < 245:
                border_transparent += 1
            if px[x, h - 1][3] < 245:
                border_transparent += 1
        already_transparent = border_total > 0 and (border_transparent / border_total) > 0.5

        if not already_transparent and not no_key:
            im = _remove_solid_background(im)

        # Trim transparent padding tightly
        bbox = im.getbbox()
        if bbox:
            im = im.crop(bbox)
        return im.copy()


def make_square_scale_head(head_img, target_size: int = 512, pad_ratio: float = 0.06):
    """Center head_img proportionally on a transparent target_size x target_size RGBA canvas."""
    from PIL import Image  # type: ignore

    inner = max(1, int(round(target_size * (1.0 - 2.0 * pad_ratio))))
    tw, th = head_img.size
    scale = min(inner / max(1, tw), inner / max(1, th))
    nw = max(1, int(round(tw * scale)))
    nh = max(1, int(round(th * scale)))
    resized = head_img.resize((nw, nh), Image.Resampling.LANCZOS)
    canvas = Image.new("RGBA", (target_size, target_size), (0, 0, 0, 0))
    canvas.alpha_composite(resized, ((target_size - nw) // 2, (target_size - nh) // 2))
    return canvas


def save_scale_head_ico(head_img, ico_path: Path, pad_ratio: float = 0.06) -> None:
    """Save a multi-resolution Windows launch/window .ico from the scale head."""
    canvas = make_square_scale_head(head_img, target_size=256, pad_ratio=pad_ratio)
    ico_path.parent.mkdir(parents=True, exist_ok=True)
    sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
    canvas.save(ico_path, format="ICO", sizes=sizes)


def save_scale_head_png(head_img, png_path: Path, size: int = 512, pad_ratio: float = 0.06) -> None:
    """Save a reusable transparent square PNG of the scale head."""
    canvas = make_square_scale_head(head_img, target_size=size, pad_ratio=pad_ratio)
    png_path.parent.mkdir(parents=True, exist_ok=True)
    canvas.save(png_path, format="PNG", optimize=True)


def prepare_scale_head_data_uri(
    head_path: Path,
    max_dim: int = 160,
    no_key: bool = False,
) -> tuple[str, int, int]:
    """Ensure the scale head is a tight-cropped transparent PNG data URI."""
    from PIL import Image  # type: ignore

    im = prepare_scale_head_image(head_path, no_key=no_key)
    tw, th = im.size
    scale = min(max_dim / max(1, tw), max_dim / max(1, th))
    if scale < 1.0 or max(tw, th) < max_dim // 2:
        tw = max(1, int(round(tw * scale)))
        th = max(1, int(round(th * scale)))
        im = im.resize((tw, th), Image.Resampling.LANCZOS)

    buf = io.BytesIO()
    im.save(buf, format="PNG", optimize=True)
    b64 = base64.b64encode(buf.getvalue()).decode("ascii")
    return f"data:image/png;base64,{b64}", tw, th


def render_spice_scale_svg(
    level: int,
    head_uri: str,
    head_w: int,
    head_h: int,
    label_override: str | None = None,
    head_alt: str = "Scale Head",
) -> str:
    if level < 1 or level > 5:
        raise ValueError("level must be between 1 and 5")

    default_label, active_color = LEVEL_META[level]
    rating_label = label_override or default_label

    # Canvas geometry (transparent outer background; subtle dark rounded card inside
    # so both GitHub Dark Mode and Light Mode keep crisp legibility)
    w, h = 680, 178
    # Gently upward-arched track from left (1) to right (5)
    p0 = (122.0, 128.0)
    p1 = (340.0, 88.0)
    p2 = (558.0, 128.0)

    notch_points = [quad_bezier(p0, p1, p2, i / 4.0) for i in range(5)]
    active_x, active_y = notch_points[level - 1]

    # Raw transparent scale head sits directly above the active notch dot (no circle!)
    max_head_h = 56.0
    max_head_w = 56.0
    fit = min(max_head_w / max(1, head_w), max_head_h / max(1, head_h))
    draw_w = head_w * fit
    draw_h = head_h * fit
    head_x = active_x - draw_w * 0.5
    head_y = active_y - 13.0 - draw_h

    # Notch SVG elements
    notch_svg_parts: list[str] = []
    notch_colors = ["#22C55E", "#84CC16", "#EAB308", "#F97316", "#EF4444"]
    for idx, (nx, ny) in enumerate(notch_points, start=1):
        is_active = idx == level
        outer_r = 9.5 if is_active else 6.8
        inner_r = 4.2 if is_active else 2.8
        col = notch_colors[idx - 1]
        ring_stroke = "#FFFFFF" if is_active else col
        notch_svg_parts.append(
            f'  <circle cx="{nx:.1f}" cy="{ny:.1f}" r="{outer_r}" fill="{col}" stroke="{ring_stroke}" stroke-width="{2.2 if is_active else 1.7}"/>'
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

    return f"""<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="{w}" height="{h}" viewBox="0 0 {w} {h}" role="img" aria-label="{rating_label} — {head_alt}">
  <title>{rating_label}</title>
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
    <filter id="soft-shadow" x="-35%" y="-35%" width="170%" height="170%">
      <feDropShadow dx="0" dy="3" stdDeviation="3.0" flood-color="#000000" flood-opacity="0.45"/>
    </filter>
  </defs>

  <!-- Subtle dark card surface so contrast stays sharp in both GitHub Dark & Light Mode -->
  <rect x="2" y="2" width="{w - 4}" height="{h - 4}" rx="14" fill="#161B22" fill-opacity="0.92" stroke="#30363D" stroke-width="1.2"/>

  <!-- Centered Rating Header (no "Mod Spice Scale", no "1/5", no capsule) -->
  <text x="{w / 2:.1f}" y="39" text-anchor="middle" fill="{active_color}"
        font-family="-apple-system,BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif"
        font-size="22" font-weight="800" letter-spacing="0.2">{rating_label}</text>

  <!-- Arched scale track shadow + gradient bar -->
  <path d="M {p0[0]:.1f} {p0[1] + 2:.1f} Q {p1[0]:.1f} {p1[1] + 2:.1f} {p2[0]:.1f} {p2[1] + 2:.1f}" fill="none" stroke="#010409" stroke-opacity="0.45" stroke-width="13" stroke-linecap="round"/>
  <path d="M {p0[0]:.1f} {p0[1]:.1f} Q {p1[0]:.1f} {p1[1]:.1f} {p2[0]:.1f} {p2[1]:.1f}" fill="none" stroke="url(#spice-grad)" stroke-width="11" stroke-linecap="round"/>
  <!-- Subtle specular sheen along upper edge of arch -->
  <path d="M {p0[0] + 6:.1f} {p0[1] - 2.6:.1f} Q {p1[0]:.1f} {p1[1] - 2.6:.1f} {p2[0] - 6:.1f} {p2[1] - 2.6:.1f}" fill="none" stroke="#FFFFFF" stroke-opacity="0.28" stroke-width="2" stroke-linecap="round"/>

  <!-- 5 Notches + Numbers -->
{notches_svg}

  <!-- Left: Cartoony Mild Green Jalapeño Pepper -->
  <g transform="translate(56, 108)" filter="url(#soft-shadow)">
    <path d="M -2 -20 C -5 -30 4 -35 8 -30 C 10 -27 6 -24 3 -26" fill="none" stroke="#14532D" stroke-width="5.2" stroke-linecap="round"/>
    <path d="M -2 -20 C -5 -30 4 -35 8 -30 C 10 -27 6 -24 3 -26" fill="none" stroke="#4ADE80" stroke-width="2.4" stroke-linecap="round"/>
    <path d="M -11 -14 Q -2 -22 7 -15 Q 2 -11 -11 -14 Z" fill="#16A34A" stroke="#052E16" stroke-width="1.8" stroke-linejoin="round"/>
    <path d="M -10 -14 C -18 0 -14 20 8 28 C 16 30 19 25 13 20 C 3 12 4 -2 6 -14 C 1 -17 -5 -17 -10 -14 Z"
          fill="url(#green-pepper)" stroke="#052E16" stroke-width="2.4" stroke-linejoin="round"/>
    <path d="M -9 -6 C -12 3 -10 12 -3 18" fill="none" stroke="#DCFCE7" stroke-width="2.8" stroke-linecap="round" stroke-opacity="0.82"/>
    <circle cx="-4" cy="2" r="1.8" fill="#052E16"/>
    <circle cx="2" cy="1" r="1.8" fill="#052E16"/>
    <path d="M -5 7 Q -1 11 3 6" fill="none" stroke="#052E16" stroke-width="1.8" stroke-linecap="round"/>
  </g>
  <text x="58" y="160" text-anchor="middle" fill="#4ADE80" font-family="-apple-system,BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif" font-size="10.5" font-weight="700">Mostly QoL</text>

  <!-- Right: Cartoony Blazing Red Chili Pepper -->
  <g transform="translate(622, 109)" filter="url(#soft-shadow)">
    <path d="M -14 -4 C -24 -18 -14 -34 -7 -26 C -8 -39 5 -43 6 -30 C 12 -37 22 -28 16 -14 C 24 -10 21 6 12 8 Z"
          fill="url(#flame-outer)" stroke="#7C2D12" stroke-width="1.4" stroke-linejoin="round" opacity="0.95"/>
    <path d="M -9 -2 C -14 -12 -8 -22 -3 -17 C -2 -26 5 -26 6 -17 C 11 -21 15 -14 10 -6 Z"
          fill="#FEF08A" opacity="0.88"/>
    <path d="M 3 -19 C 7 -29 -1 -35 -6 -30" fill="none" stroke="#14532D" stroke-width="4.8" stroke-linecap="round"/>
    <path d="M 3 -19 C 7 -29 -1 -35 -6 -30" fill="none" stroke="#4ADE80" stroke-width="2.1" stroke-linecap="round"/>
    <path d="M -6 -14 Q 3 -22 12 -14 Q 3 -10 -6 -14 Z" fill="#16A34A" stroke="#052E16" stroke-width="1.8" stroke-linejoin="round"/>
    <path d="M 11 -14 C 18 2 12 21 -12 28 C -20 30 -22 25 -15 20 C -3 12 -2 -1 -5 -14 C 1 -17 6 -17 11 -14 Z"
          fill="url(#red-pepper)" stroke="#450A0A" stroke-width="2.4" stroke-linejoin="round"/>
    <path d="M 9 -5 C 12 4 9 13 1 19" fill="none" stroke="#FEE2E2" stroke-width="2.6" stroke-linecap="round" stroke-opacity="0.84"/>
    <path d="M -1 -1 L 3 1 M 9 -1 L 5 1" stroke="#450A0A" stroke-width="1.8" stroke-linecap="round"/>
    <circle cx="1" cy="4" r="1.7" fill="#450A0A"/>
    <circle cx="7" cy="4" r="1.7" fill="#450A0A"/>
    <path d="M 0 10 Q 4 14 8 9" fill="none" stroke="#450A0A" stroke-width="1.8" stroke-linecap="round"/>
  </g>
  <text x="618" y="160" text-anchor="middle" fill="#F87171" font-family="-apple-system,BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif" font-size="10.5" font-weight="700">Total Conversion</text>

  <!-- Raw transparent Scale Head floating directly above the active notch dot -->
  <image href="{head_uri}" xlink:href="{head_uri}"
         x="{head_x:.1f}" y="{head_y:.1f}"
         width="{draw_w:.1f}" height="{draw_h:.1f}"
         preserveAspectRatio="xMidYMid meet"
         filter="url(#soft-shadow)"/>
</svg>
"""


def main() -> int:
    ap = argparse.ArgumentParser(description="Generate the Golem & Kiln Mod Spice Scale SVG and/or launch .ico.")
    ap.add_argument("--level", type=int, default=None, choices=[1, 2, 3, 4, 5], help="Spice level 1..5 (required when --out is set)")
    ap.add_argument("--head", "--icon", dest="head", type=Path, required=True, help="Game's Miniatures Art Style scale head image")
    ap.add_argument("--out", type=Path, default=None, help="Output path for spice-scale.svg")
    ap.add_argument("--ico", type=Path, action="append", default=[], help="Output path(s) for multi-size Windows launch/window .ico")
    ap.add_argument("--head-png", type=Path, action="append", default=[], help="Output path(s) for reusable transparent square scale_head.png")
    ap.add_argument("--label", type=str, default=None, help="Optional custom centered header label")
    ap.add_argument("--alt", type=str, default="Scale Head", help="Alt text description of the scale head")
    ap.add_argument("--head-size", type=int, default=160, help="Max embedded PNG dimension in px (default: 160)")
    ap.add_argument("--no-key", action="store_true", help="Disable automatic solid-background removal")
    args = ap.parse_args()

    if args.out is None and not args.ico and not args.head_png:
        ap.error("Specify at least one output: --out (with --level), --ico, or --head-png.")
    if args.out is not None and args.level is None:
        ap.error("--level is required when generating --out spice-scale.svg.")

    head_img = prepare_scale_head_image(args.head, no_key=args.no_key)

    if args.out is not None:
        from PIL import Image  # type: ignore

        svg_im = head_img
        tw, th = svg_im.size
        scale = min(args.head_size / max(1, tw), args.head_size / max(1, th))
        if scale < 1.0 or max(tw, th) < args.head_size // 2:
            tw = max(1, int(round(tw * scale)))
            th = max(1, int(round(th * scale)))
            svg_im = svg_im.resize((tw, th), Image.Resampling.LANCZOS)
        buf = io.BytesIO()
        svg_im.save(buf, format="PNG", optimize=True)
        b64 = base64.b64encode(buf.getvalue()).decode("ascii")
        head_uri = f"data:image/png;base64,{b64}"

        spice_svg = render_spice_scale_svg(args.level, head_uri, tw, th, args.label, args.alt)
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(spice_svg, encoding="utf-8", newline="\n")
        print(f"Wrote {args.out} ({len(spice_svg):,} bytes, head={tw}x{th}px)")

    for ico_path in args.ico:
        save_scale_head_ico(head_img, ico_path)
        print(f"Wrote {ico_path} ({ico_path.stat().st_size:,} bytes, 16..256px ICO)")

    for png_path in args.head_png:
        save_scale_head_png(head_img, png_path, size=512)
        print(f"Wrote {png_path} ({png_path.stat().st_size:,} bytes, 512x512 RGBA PNG)")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
