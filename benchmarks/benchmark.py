#!/usr/bin/env python3
"""1,000,000-product plain-SQL benchmark wrapper for AmbitDB v0.6.0 (pg_ambit 1.3).

Delegates to benchmarks/suite.py on the 1,000,000-row 6-level retail hierarchy (bench_1m_d6)
using 100% plain unmodified SQL across Track 1 (Stateless ambit.visible) and Track 2
(FORCE ROW LEVEL SECURITY via ambit.protect_table), verifying Custom Scan (AmbitSubtreeIndexScan)
and 100% exact ground-truth row equality.
"""

from __future__ import annotations

import json
from datetime import datetime, timezone
from pathlib import Path

from suite import get_host_specs, run_db_suite

OUT_DIR = Path(__file__).resolve().parent


def main() -> None:
    ds = run_db_suite(
        "ambit_bench_1m",
        n_products=1_000_000,
        depth=6,
        run_plain_rls=True,
        run_ablation=True,
    )
    payload = {
        "label": "bench_1m_v060",
        "timestamp_utc": datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC"),
        "host": get_host_specs(),
        "dataset": ds,
    }
    out_json = OUT_DIR / "results.json"
    out_json.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    print(f"\nWrote 1M plain-SQL results to {out_json}")


if __name__ == "__main__":
    main()
