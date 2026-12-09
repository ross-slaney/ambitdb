---
name: ambitdb-benchmark
description: >-
  Run and compare AmbitDB's deterministic multi-axis Big-O performance benchmark suite
  across table size (N), hierarchy depth (D), selectivity/position (including mid-tree far-end
  and deactivated subtrees), grant fan-out (k), page size/cursor (P), and write/concurrency loads.
  Use this skill whenever evaluating a pg_ambit optimization PR, checking for regressions, or
  collecting reproducible before-and-after measurements for papers.
---

# AmbitDB Multi-Axis Big-O Benchmark Skill

Use this workflow to measure every `pg_ambit` C or SQL optimization consistently across all six Big-O axes before and after each change.

## Axes Covered

1. **Table Size (`N`)**: `10,000` (`D=6`), `100,000` (`D=6`), `1,000,000` (`D=6`) — verifies $O(\log N)$ read scaling and index build/size scaling.
2. **Hierarchy Depth (`D`)**: `D=3`, `D=6`, `D=12` (at `N ≈ 100k`) — verifies Bloom depth saturation and write ancestor-walk scaling.
3. **Selectivity ($\sigma$) & Adversarial Position**: Administrator (`100%`), Division (`~20%`), Mid-level region, Store (`0.01%`), High-`tin` Far-End tail (Euler bounding-box pruning), **Mid-tree Far-End store** (forces pure Bloom pruning where `[min_tin, max_tin]` cannot prune), Scoped DB role, Scoped SQL filter, and 50%-Deactivated subtree.
4. **Grant Fan-Out (`k`)**: `k = 1, 10, 50, 100, 200, 500` stores plus scattered single-product direct leaf grants.
5. **Page Size (`P`) & Cursor Depth**: `P=20` page 1, `P=20` page 5 (keyset cursor), and `P=200`.
6. **Writes, Subtree Moves & Concurrency**: Single-row insert median, 1,000-row single-tx bulk insert, 8-worker concurrent parallel inserts into distinct stores, and subtree reparenting (`UPDATE ambit.resources SET parent_id = ...`).

## Procedure

### 1. Build the candidate Docker image and verify correctness
```bash
docker build -t ambitdb:bench .
AMBIT_IMAGE=ambitdb:bench bash pg_ambit/tests/run_tests.sh
```
Never trust benchmark numbers unless `pg_ambit/tests/run_tests.sh` passes 100% (including the brute-force security oracle in Test 03 and adversarial suite in Test 05).

### 2. Run the multi-axis benchmark suite
- **Full suite** (`10k`, `100k D=3/6/12`, and `1M D=6`):
```bash
AMBIT_IMAGE=ambitdb:bench bash benchmarks/run_suite.sh \
  --mode full \
  --label "<snapshot_name>" \
  --out "benchmarks/snapshots/<snapshot_name>.json"
```
- **With pruning ablation** (when `ambit.gist_prune_mode` is available):
```bash
AMBIT_IMAGE=ambitdb:bench bash benchmarks/run_suite.sh \
  --mode full --ablation \
  --label "<snapshot_name>" \
  --out "benchmarks/snapshots/<snapshot_name>.json"
```
- **Quick iteration loop** (skips `1M`, finishes in <60s):
```bash
AMBIT_IMAGE=ambitdb:bench bash benchmarks/run_suite.sh \
  --mode quick \
  --label "<snapshot_name>" \
  --out "benchmarks/snapshots/<snapshot_name>.json"
```

### 3. Generate a before/after diff report
```bash
python3 benchmarks/compare.py \
  benchmarks/snapshots/<before>.json \
  benchmarks/snapshots/<after>.json
```

## Validation Rules
- Every read query in `benchmarks/suite.py` asserts exact `(id, price)` equality against an independent ground-truth Euler query; any mismatch aborts immediately.
- Always compare both **wall-clock median latency (ms)** AND **buffer touches (`shared_hit + shared_read`)**, since buffer counts are hardware-independent and directly reflect Big-O tree traversal work.
- Include the full `compare.py` diff table in the PR description for every optimization PR.
