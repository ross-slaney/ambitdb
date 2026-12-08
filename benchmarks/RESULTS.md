# AmbitDB 1,000,000-Product Benchmark Results

Measured on 2026-12-07 04:54:24 UTC against a live `ambitdb:dev` (PostgreSQL 17.12 (Debian 17.12-1.pgdg12+1)) Docker container with real non-superuser `delegate` roles (`bench_delegate`, `bench_scoped_store`) and `FORCE ROW LEVEL SECURITY` enabled on `bench.products`.

## Hardware and Container Configuration

- **Host OS / Architecture:** Darwin 27.2.0 (arm64)
- **CPU / Memory:** Apple M1 Max (10 cores, 32.0 GB RAM)
- **Database Image:** `ambitdb:dev` (PostgreSQL 17.12 (Debian 17.12-1.pgdg12+1) + `pg_ambit` 1.0)
- **PostgreSQL Settings:** `shared_buffers=512MB`, `work_mem=64MB`, `--shm-size=2g`
- **Dataset:** 1,010,556 resources (1 root -> 5 divisions -> 50 chains -> 500 regions -> 10,000 stores -> 1,000,000 products)
- **Price Distribution:** `((i::bigint * 7919) % 99991)::double precision / 100.0 + CASE WHEN store >= 9801 THEN 1000.0 ELSE 0.0 END` (Chain 50's 20,000 products sit at the very far end of the price sort order)
- **Reproduce:** `./benchmarks/run.sh`

## 1. First Page of 20 Products Sorted by Price (Paper 2 Callers)

Every AmbitDB query ran as a non-superuser `delegate` role with `FORCE ROW LEVEL SECURITY` active and verified 100% exact top-20 equality against ground truth.

| Caller | Visible Rows | AmbitDB GiST + RLS (ms) | AmbitDB Buffers (hit+read) | Plain Postgres RLS (ms) | Plain RLS Buffers | Paper 2 PG16 Method A (ms) | Paper 2 PG16 Method B Projections (ms) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator | 1,000,000 | **1.03** | 220 | 0.71 | 158 | 5.6 | 14.0 |
| Region manager | 2,000 | **0.80** | 201 | 170.70 | 55,941 | 416.8 | 18.6 |
| Store manager | 100 | **0.95** | 352 | 3711.59 | 1,106,644 | 8420.0 | 22.6 |
| 100 stores | 10,000 | **1.34** | 591 | 38.65 | 13,131 | 107.6 | 21.8 |
| 10,000 single products | 10,000 | **60.72** | 40,325 | 86.84 | 49,528 | 70.8 | 390.2 |
| Far end (chain:50) | 20,000 | **0.85** | 167 | 19339.11 | 5,887,623 | 44208.0 | 16.4 |
| Scoped store manager | 100 | **3.87** | 1,530 | 0.81 | 152 | 5.4 | 12.8 |
| Scoped DB role (store:5000) | 100 | **1.11** | 357 | 3613.22 | 1,106,644 | — | — |

## 2. RQ3 Sweep: Number of Granted Stores (1 to 500 Stores)

| Granted Stores | Visible Rows | AmbitDB GiST + RLS (ms) | AmbitDB Buffers | Plain Postgres RLS (ms) | Plain RLS Buffers | Paper 2 PG16 Method A (ms) | Paper 2 PG16 Method B (ms) |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 100 | **1.22** | 352 | 3540.17 | 1,106,644 | 11707.8 | 15.5 |
| 10 | 1,000 | **1.32** | 287 | 361.97 | 111,824 | 1295.4 | 16.3 |
| 45 | 4,500 | **1.32** | 396 | 168.86 | 54,016 | 204.3 | 17.8 |
| 100 | 10,000 | **1.44** | 596 | 41.98 | 13,136 | 105.5 | 20.2 |
| 500 | 50,000 | **2.71** | 2,173 | 9.00 | 4,244 | 24.0 | 38.9 |

## 3. Index Storage (1,000,000 Products, 6 Hierarchy Levels)

AmbitDB stores one compact GiST entry per product row (no 6x ancestor-row amplification table).

| Storage Artifact | Size (MB) | Build Time (s) | Notes |
| --- | ---: | ---: | --- |
| `bench.products` heap | 240.0 | 16.40 | 1,000,000 rows including `_ambit_k_idx_bench_price_gist` column |
| `bench.products` total (heap + all indexes) | 696.5 | — | Heap + PK + ResourceId unique + 2 B-trees + 1 GiST index |
| **AmbitDB GiST price index (`idx_bench_price_gist`)** | **193.8** | **61.62** | Single native GiST index with Euler bounds + 4,096-bit ancestor Bloom filter |
| Standard B-tree `(price, id)` | 60.2 | 0.57 | Plain Postgres baseline sort index |
| Standard B-tree `(store_id, price, id)` | 105.2 | — | Scoped store baseline index |
| Paper 2 `(Price, Id)` projection (PostgreSQL 16) | 706.0 | 55.0 | 6,000,000 projection rows (6x amplification) |

## 4. Write Latencies (1,000,000-Row Table with Active GiST Index & RLS)

| Operation | AmbitDB (`pg_ambit` + GiST + RLS) (ms) | Paper 2 PG16 Without Projections (ms) | Paper 2 PG16 With 3 Projections (ms) |
| --- | ---: | ---: | ---: |
| Insert 1 product (auto-resource + GiST update, median of 10) | **2.99** | 1.4 | 5.7 |
| Insert 1,000 products in 1 transaction | **3433.29** | 211.8 | 635.6 |
| Move `region:123` (2,000 products) to `chain:7` | **480.64** | 5.2 | 501.0 |

After moving `region:123` to `chain:7`, `caller:chain7` immediately saw all 22,000 authorized products (20,000 original + 2,000 moved) through the GiST index with zero manual rebuild.
