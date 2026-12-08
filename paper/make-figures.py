#!/usr/bin/env python3
"""Generate the four architectural and explanatory diagrams as SVG.

Run `rsvg-convert -f pdf -o figures/<name>.pdf figures/<name>.svg` afterwards
to produce crisp vector PDFs for IEEEtran LaTeX inclusion.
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


# ---------------------------------------------------------------- Figure 1
# The Two-Dimension Trap & Why [min_tin, max_tin] Fails on Mid-Tree Far-End Stores
def fig_two_dim_trap():
    body = []

    # Panel (a): Price-ordered scan trap (Plain RLS)
    x0, w = 88, 820
    ya = 42
    body.append(text(20, ya - 14, "(a)", size=15, weight="bold"))
    body.append(text(50, ya - 14, "Why sorting first fails (Plain RLS): 100 authorized rows at the high-price end of 1,000,000 rows", size=14))
    body.append(text(x0 - 8, ya + 21, "$0", size=13, fill=GRAY, anchor="end"))
    body.append(text(x0 + w + 8, ya + 21, "max price", size=13, fill=GRAY))

    examined = w * 983659 / 1_000_000
    body.append(rect(x0, ya, examined, 30, fill=SHADE, stroke="none", sw=0))
    body.append(rect(x0 + examined - 3, ya + 3, 9, 24, fill=RED, stroke="none", sw=0))
    body.append(rect(x0, ya, w, 30, fill="none", stroke=LINE, sw=1.2))
    body.append(
        f'<path d="M{x0},{ya + 36} L{x0},{ya + 42} L{x0 + examined:.1f},{ya + 42} L{x0 + examined:.1f},{ya + 36}" '
        f'fill="none" stroke="{INK}" stroke-width="1.2"/>'
    )
    body.append(text(x0 + examined / 2, ya + 59, "983,659 unauthorized rows checked &amp; rejected (4,925,935 buffers; 20.5 s)", size=13, anchor="middle"))

    # Panel (b): Why Euler [min_tin, max_tin] alone fails on a mid-tree store
    yb = 148
    body.append(text(20, yb - 16, "(b)", size=15, weight="bold"))
    body.append(text(50, yb - 16, "Why a GiST Euler bounding box [min_tin, max_tin] alone fails on a mid-tree far-end store (store:5000)", size=14))

    # Draw three cheap internal pages spanning the Euler number line
    body.append(text(x0, yb + 12, "Euler tree coordinate (tin):  1 (store:1)", size=12, fill=GRAY))
    body.append(text(x0 + w / 2, yb + 12, "500,000 (store:5000)", size=12, fill=RED, anchor="middle", weight="bold"))
    body.append(text(x0 + w, yb + 12, "1,000,000 (chain:50 tail)", size=12, fill=BLUE, anchor="end", weight="bold"))

    # Axis line
    axis_y = yb + 22
    body.append(line(x0, axis_y, x0 + w, axis_y, stroke=LINE, sw=1.4))
    # Target mid-tree store vertical band
    mid_x = x0 + w * 0.50
    tail_x = x0 + w * 0.96
    body.append(line(mid_x, axis_y - 4, mid_x, yb + 130, stroke=RED, sw=2.0, dash="4 3"))
    body.append(rect(tail_x, axis_y - 4, w * 0.04, 134, fill=BLUE_FILL, stroke=BLUE, sw=1.0, dash="3 3"))

    # Cheap page 1..3 spans (spanning store:1 to store:9800 -> swallows mid_x, misses tail_x)
    spans = [
        ("Cheap page 1 ($0-$12)", 0.01, 0.94, "Bloom: NO store:5000 -> PRUNED"),
        ("Cheap page 2 ($12-$25)", 0.02, 0.93, "Bloom: NO store:5000 -> PRUNED"),
        ("Cheap page 3 ($25-$38)", 0.01, 0.95, "Bloom: NO store:5000 -> PRUNED"),
    ]
    for idx, (lab, lo, hi, bnote) in enumerate(spans):
        ry = yb + 34 + idx * 32
        sx = x0 + w * lo
        sw_ = w * (hi - lo)
        body.append(rect(sx, ry, sw_, 22, fill=AMBER_FILL, stroke=AMBER, sw=1.1, rx=3))
        body.append(text(sx + 8, ry + 15, f"{lab}: [min_tin, max_tin] overlaps store:5000 (Euler fails!)", size=12, fill=INK))
        body.append(text(sx + sw_ - 8, ry + 15, bnote, size=12, fill=GREEN, anchor="end", weight="bold"))

    # Bottom takeaway legend
    yl = 302
    body.append(rect(x0, yl - 12, 16, 12, fill=BLUE_FILL, stroke=BLUE, sw=1.0))
    body.append(text(x0 + 22, yl - 1, "Tail grant (chain:50): outside cheap [min_tin, max_tin] (pruned by Euler alone: 109 buffers)", size=12.5, fill=INK))
    body.append(line(x0, yl + 14, x0 + 16, yl + 14, stroke=RED, sw=2.2, dash="4 3"))
    body.append(text(x0 + 22, yl + 18, "Mid-tree grant (store:5000): inside every cheap [min_tin, max_tin] (requires Ancestor Bloom: 12,117 -> 498 buffers)", size=12.5, fill=INK))
    return svg(1000, 332, body)


# ---------------------------------------------------------------- Figure 2
# Euler Tour Intervals & Interval Algebra (Grants \cap Scope) \ Deactivated
def fig_euler_intervals():
    body = []

    # (a) Resource tree with Euler (tin, tout) intervals
    body.append(text(18, 24, "(a)", size=15, weight="bold"))
    body.append(text(48, 24, "Resource tree with Euler tour intervals [tin, tout] (store S2 deactivated)", size=14))

    # Tree coordinates on left (width ~520)
    body += node(240, 38, "root", "[1, 1000]", w=110, h=34)
    body += node(240, 88, "D1", "[10, 900]", w=110, h=34)
    body.append(line(240, 72, 240, 88))
    body += node(240, 138, "C1", "[20, 800]", w=110, h=34)
    body.append(line(240, 122, 240, 138))

    # Regions R1 (granted) and R2
    body += node(145, 190, "R1 (Grant)", "[30, 400]", w=118, h=34, fill=BLUE_FILL, stroke=BLUE, sw=2.0, text_fill=BLUE)
    body += node(385, 190, "R2", "[410, 700]", w=106, h=34)
    body.append(line(220, 172, 155, 190))
    body.append(line(260, 172, 375, 190))

    # Stores S1 (active), S2 (deactivated!), S3 (active)
    body += node(76, 244, "S1", "[40, 190]", w=96, h=34, fill=GREEN_FILL, stroke=GREEN, sw=1.6, text_fill=GREEN)
    body += node(214, 244, "S2 (CLOSED)", "[200, 350]", w=118, h=34, fill=RED_FILL, stroke=RED, sw=1.8, dash="5 3", text_fill=RED)
    body += node(385, 244, "S3", "[420, 600]", w=96, h=34)
    body.append(line(125, 224, 82, 244))
    body.append(line(165, 224, 206, 244))
    body.append(line(385, 224, 385, 244))

    # Products p1..p6
    prods = [
        (44, 76, "p1 ($3)", "tin=50", True),
        (110, 76, "p2 ($9)", "tin=120", True),
        (180, 214, "p3 ($5)", "tin=220", False),
        (248, 214, "p4 ($7)", "tin=300", False),
        (352, 385, "p5 ($1)", "tin=450", None),
        (418, 385, "p6 ($2)", "tin=520", None),
    ]
    for px, sx, lab, tin_s, auth in prods:
        if auth is True:
            fill, st, tf = GREEN_FILL, GREEN, GREEN
        elif auth is False:
            fill, st, tf = RED_FILL, RED, RED
        else:
            fill, st, tf = "#ffffff", GRAY, GRAY
        body += node(px, 300, lab, tin_s, w=60, h=32, fill=fill, stroke=st, sw=1.2, size=11, dash="3 2" if auth is None else None, text_fill=tf)
        body.append(line(sx, 278, px, 300, stroke=st, sw=1.1, dash="3 2"))

    # (b) Right panel: Exact Interval Algebra on the number line
    bx = 498
    bw = 478
    body.append(text(bx, 24, "(b)", size=15, weight="bold"))
    body.append(text(bx + 30, 24, "Exact interval algebra for Maria (Manager at R1)", size=14))

    # Step 1: Grant at R1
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
        "1. Active grants union (G+): Manager at R1",
        [(30, 400, BLUE_FILL, BLUE, "R1: [30, 400]")],
        "Includes every descendant whose tin falls in [30, 400] (S1 and S2).",
    )
    numline(
        130,
        "2. Subtract deactivated subtrees (D): S2 closed",
        [(200, 350, RED_FILL, RED, "S2: [200, 350]")],
        "Deactivating S2 punches a hole in R1 without touching any product row.",
    )
    numline(
        204,
        "3. Effective authorized intervals A = G+ \\ D",
        [
            (30, 199, GREEN_FILL, GREEN, "[30, 199]"),
            (351, 400, GREEN_FILL, GREEN, "[351, 400]"),
        ],
        "Sorted disjoint intervals stored in AmbitQuery; checked in O(log |A|) binary search.",
    )

    # Product dots along final number line
    dy = 282
    body.append(text(bx, dy, "4. Leaf check: tin in A  (zero tree walk!)", size=13, weight="bold"))
    body.append(line(bx, dy + 22, bx + bw, dy + 22, stroke=LINE, sw=1.2))
    for lab, tin_v, ok in [("p1", 50, True), ("p2", 120, True), ("p3", 220, False), ("p4", 300, False), ("p5", 450, False), ("p6", 520, False)]:
        px = bx + bw * (tin_v / 620.0)
        col = GREEN if ok else RED
        body.append(f'<circle cx="{px:.1f}" cy="{dy + 22:.1f}" r="5" fill="{col}"/>')
        body.append(text(px, dy + 42, f"{lab} ({'OK' if ok else 'no'})", size=11, fill=col, anchor="middle", weight="bold" if ok else "normal"))

    return svg(1000, 344, body)


# ---------------------------------------------------------------- Figure 3
# Inside an AmbitDB GiST Tree: Sort-Partitioned Internal Nodes + Ancestor-Only Bloom
def fig_gist_bloom_trace():
    body = []

    body.append(text(18, 24, "Best-first kNN traversal for Lee (view products, scope = {R1}, ORDER BY price ASC LIMIT 2)", size=14.5, weight="bold"))

    # Query box top-left
    body.append(rect(18, 40, 290, 74, fill=BLUE_FILL, stroke=BLUE, sw=1.5, rx=6))
    body.append(text(30, 60, "AmbitQuery (computed once per query)", size=13, weight="bold", fill=BLUE))
    body.append(text(30, 78, "intervals: [30, 400]   (R1 active)", size=12, fill=INK))
    body.append(text(30, 95, "bloom probes: { tin(R1)=30 }   dir: ASC", size=12, fill=INK))

    # Root GiST page top-right
    rx, ry, rw, rh = 355, 38, 625, 76
    body.append(rect(rx, ry, rw, rh, fill="#f3f4f6", stroke=LINE, sw=1.5, rx=6))
    body.append(text(rx + 12, ry + 19, "GiST Root Page (3 sort-partitioned internal entries, pushed into kNN min-heap by min_sort)", size=12.5, weight="bold"))

    # 3 slots inside root
    slots = [
        (rx + 12, "Entry N1", "price [$1, $2]", "PRUNED", RED_FILL, RED),
        (rx + 216, "Entry N2", "price [$3, $5]", "VISITED #1", GREEN_FILL, GREEN),
        (rx + 420, "Entry N3", "price [$7, $9]", "NEVER POPPED", "#e5e7eb", GRAY),
    ]
    for sx, sname, sprice, sbadge, sfill, scol in slots:
        body.append(rect(sx, ry + 28, 192, 40, fill=sfill, stroke=scol, sw=1.4, rx=4))
        body.append(text(sx + 8, ry + 44, f"{sname}: {sprice}", size=12, weight="bold", fill=INK))
        body.append(text(sx + 8, ry + 60, sbadge, size=11.5, weight="bold", fill=scol))

    # Arrow from query to root
    body.append(line(308, 76, 353, 76, stroke=BLUE, sw=1.6, arrow="arrow-blue"))

    # Three internal summary detail boxes below
    cards = [
        (
            24,
            "Internal Entry N1 (min_sort = $1)",
            "sort: [$1, $2]   tin: [450, 520]",
            "Ancestor Bloom: {S3, R2, C1, D1, root}",
            "Step 1 (popped first: dist = $1):",
            "Euler &amp; Bloom miss R1 -> SUBTREE SKIPPED",
            RED_FILL,
            RED,
            rx + 108,
        ),
        (
            352,
            "Internal Entry N2 (min_sort = $3)",
            "sort: [$3, $5]   tin: [50, 220]",
            "Ancestor Bloom: {S1, S2, R1, C1, D1, root}",
            "Step 2 (popped second: dist = $3):",
            "Euler + Bloom HIT R1 -> DESCEND TO LEAF",
            GREEN_FILL,
            GREEN,
            rx + 312,
        ),
        (
            680,
            "Internal Entry N3 (min_sort = $7)",
            "sort: [$7, $9]   tin: [120, 300]",
            "Ancestor Bloom: {S1, S2, R1, C1, D1, root}",
            "Step 3 (dist = $7 in priority queue):",
            "LIMIT 2 already satisfied -> STOP EARLY",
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

    # Leaf page below N2 ONLY (N1 and N3 show unread/skipped boxes)
    ly = 290
    body.append(rect(24, ly, 300, 44, fill="#f9fafb", stroke=RED, sw=1.1, rx=5, dash="5 3"))
    body.append(text(174, ly + 20, "Leaf page [p5 ($1), p6 ($2)]", size=12, fill=GRAY, anchor="middle"))
    body.append(text(174, ly + 36, "0 disk/buffer reads (pruned in parent)", size=11.5, fill=RED, anchor="middle", weight="bold"))

    body.append(line(502, cy + ch, 502, ly - 2, stroke=GREEN, sw=1.8, arrow="arrow-green"))
    body.append(rect(352, ly, 300, 44, fill=GREEN_FILL, stroke=GREEN, sw=1.6, rx=5))
    body.append(text(502, ly + 19, "Leaf page: p1 ($3, tin=50), p3 ($5, tin=220)", size=12, fill=INK, anchor="middle", weight="bold"))
    body.append(text(502, ly + 36, "Both match [30, 400] -> RETURN [p1, p3]", size=11.5, fill=GREEN, anchor="middle", weight="bold"))

    body.append(rect(680, ly, 300, 44, fill="#f9fafb", stroke=GRAY, sw=1.1, rx=5, dash="5 3"))
    body.append(text(830, ly + 20, "Leaf page [p4 ($7), p2 ($9)]", size=12, fill=GRAY, anchor="middle"))
    body.append(text(830, ly + 36, "0 disk/buffer reads (stopped at LIMIT 2)", size=11.5, fill=GRAY, anchor="middle"))

    # Footnote about Ancestor-Only Bloom
    body.append(text(18, 355, "Note: Leaf own product tins (p1..p6) are intentionally omitted from internal Bloom filters so Level-2 nodes stay unsaturated (~68% vs. &gt;85% fill).", size=12, fill=GRAY, style="italic"))
    return svg(1000, 368, body)


# ---------------------------------------------------------------- Figure 4
# In-Engine Security & Execution Architecture (pg_ambit)
def fig_security_boundary():
    body = []

    # Left: Callers (Untrusted Client Layer)
    body.append(rect(16, 22, 210, 272, fill="#f9fafb", stroke="#9ca3af", sw=1.2, rx=8, dash="5 3"))
    body.append(text(121, 44, "Untrusted Clients", size=14, weight="bold", anchor="middle"))
    body.append(text(121, 61, "(SQL, PostgREST, BI, AI Agents)", size=11.5, fill=GRAY, anchor="middle"))

    callers = [
        ("Admin role", "Unrestricted DBA / migrations", 80),
        ("Direct role", "1 DB role = 1 principal (+ scope)", 148),
        ("Delegate role", "Pooled API / JWT via set_principal()", 216),
    ]
    for title, sub, y in callers:
        body.append(rect(30, y, 182, 54, fill="#ffffff", stroke=LINE, sw=1.2, rx=6))
        body.append(text(121, y + 22, title, size=12.5, weight="bold", anchor="middle"))
        body.append(text(121, y + 40, sub, size=11, fill=GRAY, anchor="middle"))

    # Big PostgreSQL Backend Boundary
    body.append(rect(264, 16, 720, 284, fill="#ffffff", stroke=BLUE, sw=2.0, rx=10))
    body.append(rect(264, 16, 720, 30, fill=BLUE_FILL, stroke=BLUE, sw=1.5, rx=6))
    body.append(text(624, 36, "PostgreSQL Backend Process  --  Mandatory pg_ambit C Security Boundary (Single MVCC Snapshot)", size=13.5, weight="bold", fill=BLUE, anchor="middle"))

    # Arrow from clients into PG backend
    body.append(line(226, 156, 262, 156, stroke=BLUE, sw=2.0, arrow="arrow-blue"))

    # Box 1 inside PG: C-Memory Principal & Hooks
    body.append(rect(282, 62, 224, 222, fill="#f8fafc", stroke=LINE, sw=1.3, rx=6))
    body.append(text(394, 83, "1. Identity &amp; Guard Hooks", size=13, weight="bold", anchor="middle"))

    body.append(rect(294, 96, 200, 68, fill=GREEN_FILL, stroke=GREEN, sw=1.2, rx=5))
    body.append(text(394, 114, "C-Memory Principal State", size=12, weight="bold", fill=GREEN, anchor="middle"))
    body.append(text(394, 130, "Not a GUC (blocks SET/set_config)", size=10.5, fill=INK, anchor="middle"))
    body.append(text(394, 145, "Xact &amp; SubXact auto-reset", size=10.5, fill=INK, anchor="middle"))

    body.append(rect(294, 174, 200, 98, fill="#ffffff", stroke=LINE, sw=1.1, rx=5))
    body.append(text(394, 192, "ProcessUtility &amp; Executor Hooks", size=11.5, weight="bold", anchor="middle"))
    body.append(text(394, 210, "- Blocks DDL / RLS disable", size=10.8, fill=INK, anchor="middle"))
    body.append(text(394, 226, "- updatedCols write-guard bitmask", size=10.8, fill=INK, anchor="middle"))
    body.append(text(394, 242, "- Clamps timeout &amp; work_mem", size=10.8, fill=INK, anchor="middle"))
    body.append(text(394, 258, "- Single-parent advisory write locks", size=10.8, fill=INK, anchor="middle"))

    # Box 2 inside PG: Auth Interval Algebra + FORCE RLS
    body.append(rect(528, 62, 208, 222, fill="#f8fafc", stroke=LINE, sw=1.3, rx=6))
    body.append(text(632, 83, "2. FORCE RLS &amp; Algebra", size=13, weight="bold", anchor="middle"))

    body.append(rect(540, 96, 184, 78, fill=AMBER_FILL, stroke=AMBER, sw=1.2, rx=5))
    body.append(text(632, 114, "ambit.auth_query()", size=12, weight="bold", fill=AMBER, anchor="middle"))
    body.append(text(632, 131, "(Grants &#x2229; Scope) \\ Deactivated", size=11, fill=INK, anchor="middle"))
    body.append(text(632, 147, "+ Ancestor-Only Bloom probes", size=10.8, fill=INK, anchor="middle"))
    body.append(text(632, 163, "Cached per tx + tree_version", size=10.5, fill=GRAY, anchor="middle"))

    body.append(rect(540, 186, 184, 86, fill=RED_FILL, stroke=RED, sw=1.2, rx=5))
    body.append(text(632, 205, "FORCE ROW LEVEL SECURITY", size=11.5, weight="bold", fill=RED, anchor="middle"))
    body.append(text(632, 223, "ambit_key @&gt; auth_query(...)", size=11, fill=INK, anchor="middle"))
    body.append(text(632, 240, "Enforced on every SELECT,", size=10.8, fill=INK, anchor="middle"))
    body.append(text(632, 255, "INSERT, UPDATE, DELETE", size=10.8, fill=INK, anchor="middle"))

    # Box 3 inside PG: Subtree-Aware GiST + Storage
    body.append(rect(758, 62, 210, 222, fill="#f8fafc", stroke=LINE, sw=1.3, rx=6))
    body.append(text(863, 83, "3. Subtree-Aware GiST", size=13, weight="bold", anchor="middle"))

    body.append(rect(770, 96, 186, 92, fill=BLUE_FILL, stroke=BLUE, sw=1.3, rx=5))
    body.append(text(863, 114, "Single GiST Index / Sort", size=12, weight="bold", fill=BLUE, anchor="middle"))
    body.append(text(863, 132, "- 1 physical tuple per row", size=10.8, fill=INK, anchor="middle"))
    body.append(text(863, 148, "- sortsupport bottom-up build", size=10.8, fill=INK, anchor="middle"))
    body.append(text(863, 164, "- kNN &lt;-&gt; priority queue", size=10.8, fill=INK, anchor="middle"))
    body.append(text(863, 180, "- 3-layer subtree pruning", size=10.8, fill=INK, anchor="middle"))

    body.append(rect(770, 198, 186, 74, fill="#ffffff", stroke=LINE, sw=1.1, rx=5))
    body.append(text(863, 217, "Protected Table Heap", size=12, weight="bold", anchor="middle"))
    body.append(text(863, 234, "Products + ambit_key col", size=10.8, fill=INK, anchor="middle"))
    body.append(text(863, 250, "Maintained atomically via", size=10.5, fill=GRAY, anchor="middle"))
    body.append(text(863, 264, "row triggers &amp; CTE refresh", size=10.5, fill=GRAY, anchor="middle"))

    # Connecting arrows inside PG
    body.append(line(506, 130, 538, 130, stroke=LINE, sw=1.5, arrow=True))
    body.append(line(736, 140, 768, 140, stroke=BLUE, sw=1.5, arrow="arrow-blue"))
    body.append(line(736, 228, 768, 228, stroke=RED, sw=1.5, arrow="arrow-red"))

    return svg(1000, 312, body)


for name, fn in [
    ("two-dim-trap", fig_two_dim_trap),
    ("euler-intervals", fig_euler_intervals),
    ("gist-bloom-trace", fig_gist_bloom_trace),
    ("security-boundary", fig_security_boundary),
]:
    (OUT / f"{name}.svg").write_text(fn(), encoding="utf-8")
    print("wrote", OUT / f"{name}.svg")
