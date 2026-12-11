# AmbitDB 1,000,000-Product Plain-SQL Benchmark Results (`v0.6.0` / `pg_ambit 1.3`)

Measured on 2026-12-11 against `ambitdb:v060` (PostgreSQL 17.12 + `pg_ambit 1.3`) using **100% plain unmodified SQL** (zero custom `@>` or `<->` query operators) across both AmbitDB product tracks and Native Unindexed PostgreSQL Row-Level Security (`FORCE ROW LEVEL SECURITY`). Every read query asserted via `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)` that PostgreSQL selected `Custom Scan (AmbitSubtreeIndexScan)` over the auto-mirrored `ambit_ckey_ops` GiST index, and verified 100% exact top-`P` `(id, price)` equality against an independent ground-truth Euler query.

## Hardware and Container Configuration

- **Host OS / Architecture:** Darwin 27.2.0 (`arm64`)
- **CPU / Memory:** Apple M1 Max (10 cores, 32.0 GB RAM)
- **Database Image:** `ambitdb:v060` (PostgreSQL 17.12 + `pg_ambit 1.3`)
- **PostgreSQL Settings:** `shared_buffers=512MB`, `work_mem=64MB`, `maintenance_work_mem=512MB`, `--shm-size=2g`
- **Dataset (`bench_1m_d6`):** `1,010,556` resources (`1` root -> `5` divisions -> `50` chains -> `500` regions -> `10,000` stores -> `1,000,000` products, depth `D = 6`)
- **Adversarial Far-End Callers:** `store:200` (`100` rows), `store:5000` (`100` rows, mid-tree), and `chain:50` (`20,000` rows, high-`tin` tail) are shifted `+1000.0` to the far end of the `(price ASC, id ASC)` sort order.
- **Reproduce:**
  ```bash
  AMBIT_IMAGE=ambitdb:v060 bash benchmarks/run_suite.sh \
    --mode full --ablation \
    --label "04_two_track_v060" \
    --out "benchmarks/snapshots/04_two_track_v060.json"
  ```

## 1. First Page of 20 Products Sorted by `(price ASC, id ASC)` on 1,000,000 Rows

- **Track 1 (Stateless Backend Mode):** `ambit.index_table(...)` + normal `CREATE INDEX` + 1 normal DB connection + `WHERE ambit.visible(resource_id, $1, 'products.read') ORDER BY price ASC, id ASC LIMIT 20` (zero RLS, zero `set_principal`).
- **Track 2 (Scoped Connections & `FORCE RLS`):** `ambit.protect_table(...)` + normal `CREATE INDEX` + `set_principal` / `create_principal_login` + `SELECT id, price, name FROM bench.products ORDER BY price ASC, id ASC LIMIT 20`.
- **Native PostgreSQL RLS Baselines:** Standard `FORCE ROW LEVEL SECURITY` over normal B-tree indexes (`Plain RLS` = per-row `ambit.accessible`; `Native SQL RLS` = pure inline SQL `EXISTS` hierarchy + group join).

| Caller / Tree Position | Visible Rows | Track 1 Stateless (ms) | Track 2 `FORCE RLS` (ms) | Track 2 Buffers | Plain Postgres RLS (ms) | Native SQL RLS (ms) | Paper 2 PG16 Projections (ms) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (broad root, 100%) | 1,000,000 | **1.53** | **0.54** | 75 | 1.08 | 1,493.54 | 14.0 |
| Division manager (~20%) | 200,000 | **1.55** | **0.56** | 76 | 1.37 | 1,142.79 | — |
| Region manager (`region:250`, via group) | 2,000 | **1.51** | **0.65** | 107 | 70.01 | 1,664.79 | 18.6 |
| Early store (`store:1`, uniform) | 100 | **1.70** | **0.67** | 135 | — | 1,307.29 | — |
| Mid-tree store (`store:4999`, uniform) | 100 | **1.50** | **0.68** | 134 | 1,283.69 | 1,213.14 | 22.6 |
| Far-end store (`store:200`, far tail) | 100 | **2.10** | **1.09** | 321 | 6,750.56 | 2,131.19 | — |
| Far-end mid-tree store (`store:5000`, far tail) | 100 | **2.20** | **1.21** | 540 | 6,797.00 | 2,050.73 | — |
| Far-end tail chain (`chain:50`, far tail) | 20,000 | **1.54** | **0.55** | 78 | 6,675.47 | 2,061.57 | 16.4 |
| Sparse single product leaf (`1` row) | 1 | **2.11** | **1.19** | 375 | — | 2,046.71 | — |
| Deactivated subtree (`0` rows, Bloom pruned) | 0 | **0.79** | **0.49** | 54 | — | 1,705.33 | — |
| Deactivated 50% subtree (`region:2`) | 1,000 | **1.67** | **0.76** | 147 | — | 1,066.15 | — |
| Per-principal DB login (`create_principal_login`, 1 store) | 100 | — | **0.75** | 154 | — | — | — |
| Leading SQL equality (`WHERE store_id = 4999`) | 100 | **1.41** | **0.63** | 74 | 0.94 | 0.56 | 12.8 |

## 2. Grant Fan-Out (`k`) & Pagination / Deep Keyset Cursor (`N = 1,000,000`)

| Workload Axis | Setting | Track 1 Stateless (ms) | Track 2 `FORCE RLS` (ms) | Track 2 Buffers |
| --- | --- | ---: | ---: | ---: |
| Grant fan-out `k` | `k = 1` store (`100` rows) | **1.67** | **0.68** | 134 |
| Grant fan-out `k` | `k = 8` stores (`800` rows) | **1.80** | **0.73** | 175 |
| Grant fan-out `k` | `k = 64` stores (`6,400` rows) | **2.89** | **1.12** | 604 |
| Grant fan-out `k` | `k = 100` stores (`10,000` rows) | **3.27** | **1.33** | 907 |
| Grant fan-out `k` | `k = 256` stores (`25,600` rows) | **5.15** | **2.44** | 2,131 |
| Page size & cursor | `P = 10` (page 1) | **1.62** | **0.58** | 78 |
| Page size & cursor | `P = 20` (page 1) | **1.62** | **0.67** | 107 |
| Page size & cursor | `P = 20` (page 5 keyset cursor) | **1.74** | **0.67** | 112 |
| Page size & cursor | `P = 50` (page 1) | **1.91** | **0.85** | 190 |
| Page size & cursor | `P = 200` (page 1) | **3.23** | **1.87** | 605 |
| Page size & cursor | `P = 20` (**deep page 100** keyset cursor) | **1.77** | **0.70** | 100 |

## 3. Storage, Index Build Time, Writes, and Concurrency (`N = 1,000,000`, `D = 6`)

| Metric | AmbitDB `v0.6.0` (`pg_ambit 1.3`) | Paper 2 PG16 With Ancestor Projections | Notes |
| --- | ---: | ---: | --- |
| Auto-mirrored GiST `(price, id)` index | **146.8 MB** | 706.0 MB | **4.81x smaller** (single index entry per row vs. 6x shadow rows) |
| Sorted GiST index build (`REINDEX`) | **4.03 s** | 55.0 s | **13.6x faster** bottom-up `sortsupport` build |
| Standard B-tree `(price, id)` | **30.1 MB** | — | Normal PostgreSQL 17 deduplicated B-tree |
| Single-row insert (Track 1 / Track 2) | **3.80 ms / 6.42 ms** | 5.7 ms | Atomic auto-resource + inline composite `ambit_ckey` maintenance |
| 8-worker concurrent inserts (distinct stores) | **1,035.2 rows/s** | — | Two-tier per-parent advisory locking |
