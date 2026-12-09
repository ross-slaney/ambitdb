#!/usr/bin/env python3
"""Generate the four explanatory diagrams as crisp SVG (converted to PDF via rsvg-convert).

All labels use plain domain terminology with zero internal code or benchmark identifiers.
"""
from pathlib import Path

OUT = Path(__file__).parent / "figures"
OUT.mkdir(parents=True, exist_ok=True)

FONT = 'font-family="Helvetica, Arial, sans-serif"'
INK, GRAY, LINE = "#111827", "#6b7280", "#374151"
BLUE_FILL, BLUE = "#dbeafe", "#1d4ed8"
RED_FILL, RED = "#fee2e2", "#b91c1c"
GREEN_FILL, GREEN = "#dcfce7", "#15803d"
AMBER_FILL, AMBER = "#fef3c7", "#b45309"
SHADE = "#d1d5db"

DEFS = (
    "<defs>"
    '<marker id="arrow" viewBox="0 0 10 10" refX="9" refY="5" '
    'markerWidth="7" markerHeight="7" orient="auto-start-reverse">'
    '<path d="M 0 0 L 10 5 L 0 10 z" fill="#374151"/></marker>'
    '<marker id="arrow-blue" viewBox="0 0 10 10" refX="9" refY="5" '
    'markerWidth="7" markerHeight="7" orient="auto-start-reverse">'
    '<path d="M 0 0 L 10 5 L 0 10 z" fill="#1d4ed8"/></marker>'
    '<marker id="arrow-red" viewBox="0 0 10 10" refX="9" refY="5" '
    'markerWidth="7" markerHeight="7" orient="auto-start-reverse">'
    '<path d="M 0 0 L 10 5 L 0 10 z" fill="#b91c1c"/></marker>'
    '<marker id="arrow-green" viewBox="0 0 10 10" refX="9" refY="5" '
    'markerWidth="7" markerHeight="7" orient="auto-start-reverse">'
    '<path d="M 0 0 L 10 5 L 0 10 z" fill="#15803d"/></marker>'
    "</defs>"
)


def svg(w, h, body):
    return (
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{w}" height="{h}" '
        f'viewBox="0 0 {w} {h}" {FONT}>\n'
        f'{DEFS}\n<rect width="{w}" height="{h}" fill="#ffffff"/>\n'
        + "\n".join(body)
        + "\n</svg>\n"
    )


def text(x, y, s, size=14, fill=INK, anchor="start", weight="normal", style="normal"):
    return (
        f'<text x="{x:.1f}" y="{y:.1f}" font-size="{size}" fill="{fill}" '
        f'text-anchor="{anchor}" font-weight="{weight}" font-style="{style}">{s}</text>'
    )


def rect(x, y, w, h, fill="#ffffff", stroke=LINE, sw=1.2, rx=0, dash=None):
    d = f' stroke-dasharray="{dash}"' if dash else ""
    return (
        f'<rect x="{x:.1f}" y="{y:.1f}" width="{w:.1f}" height="{h:.1f}" '
        f'rx="{rx}" fill="{fill}" stroke="{stroke}" stroke-width="{sw}"{d}/>'
    )


def line(x1, y1, x2, y2, stroke=LINE, sw=1.3, arrow=None, dash=None):
    a = ""
    if arrow is True:
        a = ' marker-end="url(#arrow)"'
    elif isinstance(arrow, str):
        a = f' marker-end="url(#{arrow})"'
    d = f' stroke-dasharray="{dash}"' if dash else ""
    return (
        f'<line x1="{x1:.1f}" y1="{y1:.1f}" x2="{x2:.1f}" y2="{y2:.1f}" '
        f'stroke="{stroke}" stroke-width="{sw}"{a}{d}/>'
    )


def node(cx, y, label, sub=None, w=104, h=30, fill="#f3f4f6", stroke=LINE, sw=1.2, size=13, dash=None, text_fill=INK):
    out = [rect(cx - w / 2, y, w, h, fill=fill, stroke=stroke, sw=sw, rx=6, dash=dash)]
    if sub is None:
        out.append(text(cx, y + h / 2 + 4.5, label, size=size, fill=text_fill, anchor="middle", weight="bold"))
    else:
        out.append(text(cx, y + 14.5, label, size=size, fill=text_fill, anchor="middle", weight="bold"))
        out.append(text(cx, y + 28.5, sub, size=size - 2, fill=GRAY if text_fill == INK else text_fill, anchor="middle"))
    return out


# ---------------------------------------------------------------- Figure 2
def fig_euler_intervals():
    body = []

    body.append(text(18, 24, "(a)", size=15, weight="bold"))
    body.append(text(48, 24, "Resource hierarchy with entry/exit numbers [tin, tout]", size=14))

    body += node(240, 38, "root", "[1, 1000]", w=110, h=34)
    body += node(240, 88, "D1", "[10, 900]", w=110, h=34)
    body.append(line(240, 72, 240, 88))
    body += node(240, 138, "C1", "[20, 800]", w=110, h=34)
    body.append(line(240, 122, 240, 138))

    body += node(145, 190, "R1 (Grant)", "[30, 400]", w=118, h=34, fill=BLUE_FILL, stroke=BLUE, sw=2.0, text_fill=BLUE)
    body += node(385, 190, "R2", "[410, 700]", w=106, h=34)
    body.append(line(220, 172, 155, 190))
    body.append(line(260, 172, 375, 190))

    body += node(76, 244, "S1", "[40, 190]", w=96, h=34, fill=GREEN_FILL, stroke=GREEN, sw=1.6, text_fill=GREEN)
    body += node(214, 244, "S2 (Inactive)", "[200, 350]", w=120, h=34, fill=RED_FILL, stroke=RED, sw=1.8, dash="5 3", text_fill=RED)
    body += node(385, 244, "S3", "[420, 600]", w=96, h=34)
    body.append(line(125, 224, 82, 244))
    body.append(line(165, 224, 206, 244))
    body.append(line(385, 224, 385, 244))

    prods = [
        (44, 76, "p1 (price 3)", "tin = 50", True),
        (110, 76, "p2 (price 9)", "tin = 120", True),
        (180, 214, "p3 (price 5)", "tin = 220", False),
        (248, 214, "p4 (price 7)", "tin = 300", False),
        (352, 385, "p5 (price 1)", "tin = 450", None),
        (418, 385, "p6 (price 2)", "tin = 520", None),
    ]
    for px, sx, lab, tin_s, auth in prods:
        if auth is True:
            fill, st, tf = GREEN_FILL, GREEN, GREEN
        elif auth is False:
            fill, st, tf = RED_FILL, RED, RED
        else:
            fill, st, tf = "#ffffff", GRAY, GRAY
        body += node(px, 300, lab, tin_s, w=64, h=32, fill=fill, stroke=st, sw=1.2, size=10, dash="3 2" if auth is None else None, text_fill=tf)
        body.append(line(sx, 278, px, 300, stroke=st, sw=1.1, dash="3 2"))

    bx = 498
    bw = 478
    body.append(text(bx, 24, "(b)", size=15, weight="bold"))
    body.append(text(bx + 30, 24, "Maria's effective access on the number line (Manager at R1)", size=14))

    def numline(y, title, segs, note):
        body.append(text(bx, y, title, size=13, weight="bold", fill=INK))
        ly = y + 12
        body.append(rect(bx, ly, bw, 22, fill="#f9fafb", stroke="#d1d5db", sw=1.0, rx=3))
        for lo, hi, fill, stroke, lab in segs:
            x1 = bx + bw * (lo / 620.0)
            x2 = bx + bw * (hi / 620.0)
            seg_w = max(4, x2 - x1)
            body.append(rect(x1, ly + 2, seg_w, 18, fill=fill, stroke=stroke, sw=1.3, rx=2))
            if lab:
                if seg_w >= 64:
                    body.append(text((x1 + x2) / 2, ly + 15, lab, size=11, fill=stroke, anchor="middle", weight="bold"))
                else:
                    body.append(text(x2 + 6, ly + 15, lab, size=11, fill=stroke, anchor="start", weight="bold"))
        body.append(text(bx, ly + 37, note, size=12, fill=GRAY))

    numline(
        56,
        "1. Start with Maria's active grants: R1",
        [(30, 400, BLUE_FILL, BLUE, "R1: [30, 400]")],
        "Covers every descendant whose entry number lies between 30 and 400.",
    )
    numline(
        130,
        "2. Subtract inactive subtrees: S2 closed",
        [(200, 350, RED_FILL, RED, "S2: [200, 350]")],
        "Closing store S2 cuts a gap out of R1 without rewriting any product row.",
    )
    numline(
        204,
        "3. Remaining allowed intervals A",
        [
            (30, 199, GREEN_FILL, GREEN, "[30, 199]"),
            (351, 400, GREEN_FILL, GREEN, "[351, 400]"),
        ],
        "Sorted disjoint intervals; checking one product is one binary search.",
    )

    dy = 282
    body.append(text(bx, dy, "4. Check each product's entry number tin against A", size=13, weight="bold"))
    body.append(line(bx, dy + 22, bx + bw, dy + 22, stroke=LINE, sw=1.2))
    for lab, tin_v, ok in [("p1", 50, True), ("p2", 120, True), ("p3", 220, False), ("p4", 300, False), ("p5", 450, False), ("p6", 520, False)]:
        px = bx + bw * (tin_v / 620.0)
        col = GREEN if ok else RED
        body.append(f'<circle cx="{px:.1f}" cy="{dy + 22:.1f}" r="5" fill="{col}"/>')
        body.append(text(px, dy + 42, f"{lab} ({'yes' if ok else 'no'})", size=11, fill=col, anchor="middle", weight="bold" if ok else "normal"))

    return svg(1000, 344, body)


# ---------------------------------------------------------------- Figure 3
def fig_bounding_box_trap():
    body = []

    x0, w = 88, 820
    ya = 42
    body.append(text(20, ya - 14, "(a)", size=15, weight="bold"))
    body.append(text(50, ya - 14, "Checking rows in price order (plain RLS): 100 authorized products at the high-price end", size=14))
    body.append(text(x0 - 8, ya + 21, "low price", size=12.5, fill=GRAY, anchor="end"))
    body.append(text(x0 + w + 8, ya + 21, "high price", size=12.5, fill=GRAY))

    examined = w * 983659 / 1_000_000
    body.append(rect(x0, ya, examined, 30, fill=SHADE, stroke="none", sw=0))
    body.append(rect(x0 + examined - 3, ya + 3, 9, 24, fill=RED, stroke="none", sw=0))
    body.append(rect(x0, ya, w, 30, fill="none", stroke=LINE, sw=1.2))
    body.append(
        f'<path d="M{x0},{ya + 36} L{x0},{ya + 42} L{x0 + examined:.1f},{ya + 42} L{x0 + examined:.1f},{ya + 36}" '
        f'fill="none" stroke="{INK}" stroke-width="1.2"/>'
    )
    body.append(text(x0 + examined / 2, ya + 59, "983,659 unauthorized rows checked and discarded (20.5 s)", size=13, anchor="middle"))

    yb = 148
    body.append(text(20, yb - 16, "(b)", size=15, weight="bold"))
    body.append(text(50, yb - 16, "Why a page's [min_tin, max_tin] range alone cannot skip cheap pages for a middle-of-tree store", size=14))

    body.append(text(x0, yb + 12, "Tree position (tin):  Store 1 (left edge)", size=12, fill=GRAY))
    body.append(text(x0 + w / 2, yb + 12, "Store 5,000 (middle of tree)", size=12, fill=RED, anchor="middle", weight="bold"))
    body.append(text(x0 + w, yb + 12, "Chain 50 (right edge)", size=12, fill=BLUE, anchor="end", weight="bold"))

    axis_y = yb + 22
    body.append(line(x0, axis_y, x0 + w, axis_y, stroke=LINE, sw=1.4))
    mid_x = x0 + w * 0.50
    tail_x = x0 + w * 0.96
    body.append(line(mid_x, axis_y - 4, mid_x, yb + 130, stroke=RED, sw=2.0, dash="4 3"))
    body.append(rect(tail_x, axis_y - 4, w * 0.04, 134, fill=BLUE_FILL, stroke=BLUE, sw=1.0, dash="3 3"))

    spans = [
        ("Cheap page 1 (lowest prices)", 0.01, 0.94, "Bloom filter: no Store 5,000 -> SKIP"),
        ("Cheap page 2 (next prices)", 0.02, 0.93, "Bloom filter: no Store 5,000 -> SKIP"),
        ("Cheap page 3 (next prices)", 0.01, 0.95, "Bloom filter: no Store 5,000 -> SKIP"),
    ]
    for idx, (lab, lo, hi, bnote) in enumerate(spans):
        ry = yb + 34 + idx * 32
        sx = x0 + w * lo
        sw_ = w * (hi - lo)
        body.append(rect(sx, ry, sw_, 22, fill=AMBER_FILL, stroke=AMBER, sw=1.1, rx=3))
        body.append(text(sx + 8, ry + 15, f"{lab}: [min_tin, max_tin] spans Stores 1..9,800 (overlaps middle)", size=11.8, fill=INK))
        body.append(text(sx + sw_ - 8, ry + 15, bnote, size=11.8, fill=GREEN, anchor="end", weight="bold"))

    yl = 302
    body.append(rect(x0, yl - 12, 16, 12, fill=BLUE_FILL, stroke=BLUE, sw=1.0))
    body.append(text(x0 + 22, yl - 1, "Right-edge chain (Chain 50): sits outside cheap [min_tin, max_tin] ranges (interval bound alone skips it)", size=12.3, fill=INK))
    body.append(line(x0, yl + 14, x0 + 16, yl + 14, stroke=RED, sw=2.2, dash="4 3"))
    body.append(text(x0 + 22, yl + 18, "Middle store (Store 5,000): sits inside every cheap [min_tin, max_tin] range (requires ancestor Bloom filter)", size=12.3, fill=INK))
    return svg(1000, 332, body)


# ---------------------------------------------------------------- Figure 4
def fig_gist_search_trace():
    body = []

    body.append(text(18, 24, "Best-first search for Lee: first 2 products Lee may view (region R1), sorted by price ascending", size=14.5, weight="bold"))

    body.append(rect(18, 40, 290, 74, fill=BLUE_FILL, stroke=BLUE, sw=1.5, rx=6))
    body.append(text(30, 60, "Query summary (computed once)", size=13, weight="bold", fill=BLUE))
    body.append(text(30, 78, "Allowed intervals: [30, 400]  (R1 active)", size=12, fill=INK))
    body.append(text(30, 95, "Bloom probe: { tin(R1) = 30 }   Order: ASC", size=12, fill=INK))

    rx, ry, rw, rh = 355, 38, 625, 76
    body.append(rect(rx, ry, rw, rh, fill="#f3f4f6", stroke=LINE, sw=1.5, rx=6))
    body.append(text(rx + 12, ry + 19, "GiST Root Page (three price-ordered child summaries, placed in min-heap by lowest price)", size=12.3, weight="bold"))

    slots = [
        (rx + 12, "Child N1", "prices [1, 2]", "SKIPPED", RED_FILL, RED),
        (rx + 216, "Child N2", "prices [3, 5]", "VISITED", GREEN_FILL, GREEN),
        (rx + 420, "Child N3", "prices [7, 9]", "NOT NEEDED", "#e5e7eb", GRAY),
    ]
    for sx, sname, sprice, sbadge, sfill, scol in slots:
        body.append(rect(sx, ry + 28, 192, 40, fill=sfill, stroke=scol, sw=1.4, rx=4))
        body.append(text(sx + 8, ry + 44, f"{sname}: {sprice}", size=12, weight="bold", fill=INK))
        body.append(text(sx + 8, ry + 60, sbadge, size=11.5, weight="bold", fill=scol))

    body.append(line(308, 76, 353, 76, stroke=BLUE, sw=1.6, arrow="arrow-blue"))

    cards = [
        (
            24,
            "Summary N1 (lowest price = 1)",
            "prices: [1, 2]   tin range: [450, 520]",
            "Ancestor Bloom: {S3, R2, C1, D1, root}",
            "Step 1 (popped first: lowest price):",
            "No R1 in range or Bloom -> SKIP SUBTREE",
            RED_FILL,
            RED,
            rx + 108,
        ),
        (
            352,
            "Summary N2 (lowest price = 3)",
            "prices: [3, 5]   tin range: [50, 220]",
            "Ancestor Bloom: {S1, S2, R1, C1, D1, root}",
            "Step 2 (popped second: next price):",
            "Matches R1 -> READ LEAF PAGE",
            GREEN_FILL,
            GREEN,
            rx + 312,
        ),
        (
            680,
            "Summary N3 (lowest price = 7)",
            "prices: [7, 9]   tin range: [120, 300]",
            "Ancestor Bloom: {S1, S2, R1, C1, D1, root}",
            "Step 3 (still waiting in priority queue):",
            "Page already has 2 rows -> STOP",
            "#f9fafb",
            GRAY,
            rx + 516,
        ),
    ]
    cy = 148
    cw, ch = 300, 114
    for cx, t1, t2, t3, t4, t5, cfill, ccol, parent_x in cards:
        body.append(line(parent_x, ry + 68, cx + cw / 2, cy - 2, stroke=ccol, sw=1.5, arrow=True, dash="4 3" if ccol != GREEN else None))
        body.append(rect(cx, cy, cw, ch, fill="#ffffff", stroke=ccol, sw=1.6, rx=6))
        body.append(rect(cx, cy, cw, 24, fill=cfill, stroke=ccol, sw=1.2, rx=4))
        body.append(text(cx + 10, cy + 16.5, t1, size=12, weight="bold", fill=ccol))
        body.append(text(cx + 10, cy + 43, t2, size=12, fill=INK))
        body.append(text(cx + 10, cy + 61, t3, size=11.5, fill=INK))
        body.append(text(cx + 10, cy + 84, t4, size=11.5, fill=GRAY))
        body.append(text(cx + 10, cy + 101, t5, size=11.5, weight="bold", fill=ccol))

    ly = 290
    body.append(rect(24, ly, 300, 44, fill="#f9fafb", stroke=RED, sw=1.1, rx=5, dash="5 3"))
    body.append(text(174, ly + 20, "Leaf page: p5 (price 1), p6 (price 2)", size=12, fill=GRAY, anchor="middle"))
    body.append(text(174, ly + 36, "Never read (skipped at parent)", size=11.5, fill=RED, anchor="middle", weight="bold"))

    body.append(line(502, cy + ch, 502, ly - 2, stroke=GREEN, sw=1.8, arrow="arrow-green"))
    body.append(rect(352, ly, 300, 44, fill=GREEN_FILL, stroke=GREEN, sw=1.6, rx=5))
    body.append(text(502, ly + 19, "Leaf page: p1 (price 3), p3 (price 5)", size=12, fill=INK, anchor="middle", weight="bold"))
    body.append(text(502, ly + 36, "Both inside [30, 400] -> RETURN [p1, p3]", size=11.5, fill=GREEN, anchor="middle", weight="bold"))

    body.append(rect(680, ly, 300, 44, fill="#f9fafb", stroke=GRAY, sw=1.1, rx=5, dash="5 3"))
    body.append(text(830, ly + 20, "Leaf page: p4 (price 7), p2 (price 9)", size=12, fill=GRAY, anchor="middle"))
    body.append(text(830, ly + 36, "Never read (stopped after 2 rows)", size=11.5, fill=GRAY, anchor="middle"))

    body.append(text(18, 355, "Leaf product IDs (p1..p6) are omitted from internal Bloom filters so upper internal pages stay unsaturated.", size=12, fill=GRAY, style="italic"))
    return svg(1000, 368, body)


# ---------------------------------------------------------------- Figure 5
def fig_engine_architecture():
    body = []

    body.append(rect(16, 22, 210, 272, fill="#f9fafb", stroke="#9ca3af", sw=1.2, rx=8, dash="5 3"))
    body.append(text(121, 44, "Database Clients", size=14, weight="bold", anchor="middle"))
    body.append(text(121, 61, "(Apps, APIs, BI Tools, AI Agents)", size=11.2, fill=GRAY, anchor="middle"))

    callers = [
        ("Administrator role", "Schema migrations and setup", 80),
        ("Direct role", "Fixed principal + scope ceiling", 148),
        ("Delegate role", "Pooled API switching principal", 216),
    ]
    for title, sub, y in callers:
        body.append(rect(30, y, 182, 54, fill="#ffffff", stroke=LINE, sw=1.2, rx=6))
        body.append(text(121, y + 22, title, size=12.5, weight="bold", anchor="middle"))
        body.append(text(121, y + 40, sub, size=11, fill=GRAY, anchor="middle"))

    body.append(rect(264, 16, 720, 284, fill="#ffffff", stroke=BLUE, sw=2.0, rx=10))
    body.append(rect(264, 16, 720, 30, fill=BLUE_FILL, stroke=BLUE, sw=1.5, rx=6))
    body.append(text(624, 36, "PostgreSQL Server  --  Mandatory In-Engine Authorization Boundary (Single Transaction Snapshot)", size=13.3, weight="bold", fill=BLUE, anchor="middle"))

    body.append(line(226, 156, 262, 156, stroke=BLUE, sw=2.0, arrow="arrow-blue"))

    body.append(rect(282, 62, 224, 222, fill="#f8fafc", stroke=LINE, sw=1.3, rx=6))
    body.append(text(394, 83, "1. Identity &amp; Safety Hooks", size=13, weight="bold", anchor="middle"))

    body.append(rect(294, 96, 200, 68, fill=GREEN_FILL, stroke=GREEN, sw=1.2, rx=5))
    body.append(text(394, 114, "Process-Memory Principal", size=12, weight="bold", fill=GREEN, anchor="middle"))
    body.append(text(394, 130, "Not writable via SQL SET", size=10.8, fill=INK, anchor="middle"))
    body.append(text(394, 145, "Auto-cleared on commit / abort", size=10.8, fill=INK, anchor="middle"))

    body.append(rect(294, 174, 200, 98, fill="#ffffff", stroke=LINE, sw=1.1, rx=5))
    body.append(text(394, 192, "DDL &amp; Executor Guards", size=11.5, weight="bold", anchor="middle"))
    body.append(text(394, 210, "- Blocks RLS / policy tampering", size=10.8, fill=INK, anchor="middle"))
    body.append(text(394, 226, "- Enforces column write rules", size=10.8, fill=INK, anchor="middle"))
    body.append(text(394, 242, "- Caps query timeout &amp; memory", size=10.8, fill=INK, anchor="middle"))
    body.append(text(394, 258, "- Per-parent write concurrency", size=10.8, fill=INK, anchor="middle"))

    body.append(rect(528, 62, 208, 222, fill="#f8fafc", stroke=LINE, sw=1.3, rx=6))
    body.append(text(632, 83, "2. Interval Algebra &amp; RLS", size=13, weight="bold", anchor="middle"))

    body.append(rect(540, 96, 184, 78, fill=AMBER_FILL, stroke=AMBER, sw=1.2, rx=5))
    body.append(text(632, 114, "Query Auth Summary", size=12, weight="bold", fill=AMBER, anchor="middle"))
    body.append(text(632, 131, "(Grants &#x2229; Scope) \\ Inactive", size=11, fill=INK, anchor="middle"))
    body.append(text(632, 147, "+ Ancestor-only Bloom probes", size=10.8, fill=INK, anchor="middle"))
    body.append(text(632, 163, "Evaluated once per statement", size=10.5, fill=GRAY, anchor="middle"))

    body.append(rect(540, 186, 184, 86, fill=RED_FILL, stroke=RED, sw=1.2, rx=5))
    body.append(text(632, 205, "FORCE ROW LEVEL SECURITY", size=11.5, weight="bold", fill=RED, anchor="middle"))
    body.append(text(632, 223, "Exact interval check on row", size=11, fill=INK, anchor="middle"))
    body.append(text(632, 240, "Applies to every SELECT,", size=10.8, fill=INK, anchor="middle"))
    body.append(text(632, 255, "INSERT, UPDATE, DELETE", size=10.8, fill=INK, anchor="middle"))

    body.append(rect(758, 62, 210, 222, fill="#f8fafc", stroke=LINE, sw=1.3, rx=6))
    body.append(text(863, 83, "3. Subtree-Aware GiST", size=13, weight="bold", anchor="middle"))

    body.append(rect(770, 96, 186, 92, fill=BLUE_FILL, stroke=BLUE, sw=1.3, rx=5))
    body.append(text(863, 114, "One Index per Sort Order", size=12, weight="bold", fill=BLUE, anchor="middle"))
    body.append(text(863, 132, "- Single entry per table row", size=10.8, fill=INK, anchor="middle"))
    body.append(text(863, 148, "- Bottom-up sorted build", size=10.8, fill=INK, anchor="middle"))
    body.append(text(863, 164, "- Best-first priority queue", size=10.8, fill=INK, anchor="middle"))
    body.append(text(863, 180, "- 3-layer subtree pruning", size=10.8, fill=INK, anchor="middle"))

    body.append(rect(770, 198, 186, 74, fill="#ffffff", stroke=LINE, sw=1.1, rx=5))
    body.append(text(863, 217, "Application Table", size=12, weight="bold", anchor="middle"))
    body.append(text(863, 234, "Rows + compact sort key", size=10.8, fill=INK, anchor="middle"))
    body.append(text(863, 250, "Updated atomically inside", size=10.5, fill=GRAY, anchor="middle"))
    body.append(text(863, 264, "the writing transaction", size=10.5, fill=GRAY, anchor="middle"))

    body.append(line(506, 130, 538, 130, stroke=LINE, sw=1.5, arrow=True))
    body.append(line(736, 140, 768, 140, stroke=BLUE, sw=1.5, arrow="arrow-blue"))
    body.append(line(736, 228, 768, 228, stroke=RED, sw=1.5, arrow="arrow-red"))

    return svg(1000, 312, body)


for name, fn in [
    ("euler-intervals", fig_euler_intervals),
    ("bounding-box-trap", fig_bounding_box_trap),
    ("gist-search-trace", fig_gist_search_trace),
    ("engine-architecture", fig_engine_architecture),
]:
    (OUT / f"{name}.svg").write_text(fn(), encoding="utf-8")
    print("wrote", OUT / f"{name}.svg")
