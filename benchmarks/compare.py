#!/usr/bin/env python3
"""Compare two AmbitDB multi-axis benchmark snapshots and print a Markdown Big-O diff."""

from __future__ import annotations

import json
import sys
from pathlib import Path
from typing import Any


def fmt_delta(before: float | int | None, after: float | int | None, higher_is_better: bool = False) -> str:
    if before is None or after is None or before == 0:
        return "—"
    if higher_is_better:
        ratio = after / before
        return f"**{ratio:.2f}x**" if ratio >= 1.05 else f"{ratio:.2f}x"
    ratio = before / after if after > 0 else float("inf")
    if ratio >= 1.05:
        return f"**{ratio:.2f}x faster**"
    if ratio <= 0.95:
        return f"{1 / ratio:.2f}x slower"
    return "~1.00x"


def fmt_size_delta(before: float | int | None, after: float | int | None) -> str:
    if before is None or after is None or before == 0:
        return "—"
    pct = ((after - before) / before) * 100.0
    sign = "+" if pct > 0 else ""
    return f"{sign}{pct:.1f}%"


def fmt_ms(entry: dict[str, Any] | None) -> str:
    if not entry or entry.get("timed_out") or entry.get("median_ms") is None:
        return "—"
    return f"{entry['median_ms']:.3f}"


def fmt_buf(entry: dict[str, Any] | None) -> str:
    if not entry or entry.get("timed_out") or entry.get("buffers") is None:
        return "—"
    return f"{entry['buffers']:,}"


def has_two_track(snapshot: dict[str, Any]) -> bool:
    for ds in snapshot.get("datasets", {}).values():
        for r in ds.get("reads", []):
            if "track1" in r or "track2" in r:
                return True
    return False


def compare(before_path: Path, after_path: Path) -> str:
    b = json.loads(before_path.read_text(encoding="utf-8"))
    a = json.loads(after_path.read_text(encoding="utf-8"))
    two_track = has_two_track(a)

    lines = [
        f"# Benchmark Diff: `{b['label']}` -> `{a['label']}`",
        "",
        f"- **Before:** `{b['label']}` ({b['timestamp_utc']})",
        f"- **After:** `{a['label']}` ({a['timestamp_utc']})",
        "",
    ]

    common_dbs = [k for k in b["datasets"] if k in a["datasets"]]

    # 1. Index build & storage across (N, D)
    lines.append("## 1. Index Build, Storage & Write/Concurrency Impact across (N, D)")
    lines.append("")
    lines.append(
        "| Dataset | Build Before (s) | Build After (s) | Speedup | GiST Before (MB) | GiST After (MB) | "
        "Size Δ | 1-Row Ins (ms) | 1k-Tx Bulk (ms) | 8-Worker Conc (rows/s) | Subtree Move (ms) |"
    )
    lines.append("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
    for db in common_dbs:
        bm, am = b["datasets"][db]["meta"], a["datasets"][db]["meta"]
        bw, aw = b["datasets"][db]["writes"], a["datasets"][db]["writes"]
        t1_ins = f" (T1: {aw['track1_insert_1_ms']:.2f})" if "track1_insert_1_ms" in aw else ""
        lines.append(
            f"| `{db}` | {bm['timings']['build_gist_s']:.2f} | {am['timings']['build_gist_s']:.2f} | "
            f"{fmt_delta(bm['timings']['build_gist_s'], am['timings']['build_gist_s'])} | "
            f"{bm['storage']['gist_price_index_mb']:.1f} | {am['storage']['gist_price_index_mb']:.1f} | "
            f"{fmt_size_delta(bm['storage']['gist_price_index_mb'], am['storage']['gist_price_index_mb'])} | "
            f"{bw['insert_1_ms']:.2f} → {aw['insert_1_ms']:.2f}{t1_ins} | "
            f"{bw['insert_1000_tx_ms']:.1f} → {aw['insert_1000_tx_ms']:.1f} ({fmt_delta(bw['insert_1000_tx_ms'], aw['insert_1000_tx_ms'])}) | "
            f"{bw['concurrent_8w_rows_per_sec']:.0f} → {aw['concurrent_8w_rows_per_sec']:.0f} ({fmt_delta(bw['concurrent_8w_rows_per_sec'], aw['concurrent_8w_rows_per_sec'], True)}) | "
            f"{bw['move_subtree_ms']:.1f} → {aw['move_subtree_ms']:.1f} ({fmt_delta(bw['move_subtree_ms'], aw['move_subtree_ms'])}) |"
        )
    lines.append("")

    # 2. Read latency & buffer comparisons per dataset
    for db in common_dbs:
        lines.append(f"## 2. Read & Scope Axes — `{db}`")
        lines.append("")
        if two_track:
            lines.append(
                "| Scenario | Before v0.5 (`@>`/`<->`) (ms) | Track 1 Plain SQL (ms) | Track 2 Plain SQL (ms) | "
                "T2 vs Before | Before Bufs | T1 Bufs | T2 Bufs | Native SQL RLS (ms) | Plain RLS (ms) |"
            )
            lines.append("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")

            b_reads = {r["name"]: r for r in b["datasets"][db]["reads"]}
            for r in a["datasets"][db]["reads"]:
                name = r["name"]
                br = b_reads.get(name, {}).get("ambit_gist")
                t1 = r.get("track1")
                t2 = r.get("track2") or r.get("ambit_gist")
                nsql = r.get("native_sql_rls")
                prls = r.get("plain_rls")
                lines.append(
                    f"| {name} | {fmt_ms(br)} | {fmt_ms(t1)} | {fmt_ms(t2)} | "
                    f"{fmt_delta(br['median_ms'] if br else None, t2['median_ms'] if t2 else None)} | "
                    f"{fmt_buf(br)} | {fmt_buf(t1)} | {fmt_buf(t2)} | {fmt_ms(nsql)} | {fmt_ms(prls)} |"
                )

            b_ks = {(r["kind"], r["k"]): r["ambit_gist"] for r in b["datasets"][db]["k_sweep"]}
            for r in a["datasets"][db]["k_sweep"]:
                key = (r["kind"], r["k"])
                br = b_ks.get(key)
                t1 = r.get("track1")
                t2 = r.get("track2") or r.get("ambit_gist")
                lines.append(
                    f"| k={r['k']:,} {r['kind']} | {fmt_ms(br)} | {fmt_ms(t1)} | {fmt_ms(t2)} | "
                    f"{fmt_delta(br['median_ms'] if br else None, t2['median_ms'] if t2 else None)} | "
                    f"{fmt_buf(br)} | {fmt_buf(t1)} | {fmt_buf(t2)} | — | — |"
                )

            b_pg = {r["label"]: r["ambit_gist"] for r in b["datasets"][db]["pagination"]}
            for r in a["datasets"][db]["pagination"]:
                br = b_pg.get(r["label"])
                t1 = r.get("track1")
                t2 = r.get("track2") or r.get("ambit_gist")
                lines.append(
                    f"| {r['label']} | {fmt_ms(br)} | {fmt_ms(t1)} | {fmt_ms(t2)} | "
                    f"{fmt_delta(br['median_ms'] if br else None, t2['median_ms'] if t2 else None)} | "
                    f"{fmt_buf(br)} | {fmt_buf(t1)} | {fmt_buf(t2)} | — | — |"
                )
        else:
            lines.append("| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |")
            lines.append("| --- | ---: | ---: | ---: | ---: | ---: | ---: |")

            b_reads = {r["name"]: r["ambit_gist"] for r in b["datasets"][db]["reads"]}
            a_reads = {r["name"]: r["ambit_gist"] for r in a["datasets"][db]["reads"]}
            for name in b_reads:
                if name not in a_reads:
                    continue
                br, ar = b_reads[name], a_reads[name]
                lines.append(
                    f"| {name} | {br['median_ms']:.3f} | {ar['median_ms']:.3f} | "
                    f"{fmt_delta(br['median_ms'], ar['median_ms'])} | "
                    f"{br['buffers']:,} | {ar['buffers']:,} | {fmt_size_delta(br['buffers'], ar['buffers'])} |"
                )

            b_ks = {(r["kind"], r["k"]): r["ambit_gist"] for r in b["datasets"][db]["k_sweep"]}
            a_ks = {(r["kind"], r["k"]): r["ambit_gist"] for r in a["datasets"][db]["k_sweep"]}
            for key in b_ks:
                if key not in a_ks:
                    continue
                kind, k = key
                br, ar = b_ks[key], a_ks[key]
                lines.append(
                    f"| k={k:,} {kind} | {br['median_ms']:.3f} | {ar['median_ms']:.3f} | "
                    f"{fmt_delta(br['median_ms'], ar['median_ms'])} | "
                    f"{br['buffers']:,} | {ar['buffers']:,} | {fmt_size_delta(br['buffers'], ar['buffers'])} |"
                )

            b_pg = {r["label"]: r["ambit_gist"] for r in b["datasets"][db]["pagination"]}
            a_pg = {r["label"]: r["ambit_gist"] for r in a["datasets"][db]["pagination"]}
            for label in b_pg:
                if label not in a_pg:
                    continue
                br, ar = b_pg[label], a_pg[label]
                lines.append(
                    f"| {label} | {br['median_ms']:.3f} | {ar['median_ms']:.3f} | "
                    f"{fmt_delta(br['median_ms'], ar['median_ms'])} | "
                    f"{br['buffers']:,} | {ar['buffers']:,} | {fmt_size_delta(br['buffers'], ar['buffers'])} |"
                )
        lines.append("")

    return "\n".join(lines)


def main() -> None:
    if len(sys.argv) < 3:
        print("Usage: compare.py <before.json> <after.json> [out.md]", file=sys.stderr)
        sys.exit(1)
    report = compare(Path(sys.argv[1]), Path(sys.argv[2]))
    if len(sys.argv) >= 4:
        Path(sys.argv[3]).write_text(report + "\n", encoding="utf-8")
    else:
        print(report)


if __name__ == "__main__":
    main()
