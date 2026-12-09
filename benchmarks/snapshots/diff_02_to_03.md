# Benchmark Diff: `02_writes_concurrency` -> `03_ancestor_bloom`

- **Before:** `02_writes_concurrency` (2026-12-08 21:50:20 UTC)
- **After:** `03_ancestor_bloom` (2026-12-08 21:59:07 UTC)

## 1. Index Build, Storage & Write/Concurrency Impact across (N, D)

| Dataset | Build Before (s) | Build After (s) | Speedup | GiST Before (MB) | GiST After (MB) | Size Δ | 1-Row Ins (ms) | 1k-Tx Bulk (ms) | 8-Worker Conc (rows/s) | Subtree Move (ms) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `bench_10k_d6` | 0.14 | 0.14 | ~1.00x | 1.3 | 1.3 | 0.0% | 5.21 → 5.78 | 1625.5 → 1791.0 (1.10x slower) | 1459 → 1436 (0.98x) | 34.2 → 40.1 (1.17x slower) |
| `bench_100k_d3` | 1.82 | 1.76 | ~1.00x | 10.0 | 10.0 | +0.1% | 3.21 → 4.15 | 838.5 → 1151.8 (1.37x slower) | 2022 → 1850 (0.91x) | 41.0 → 43.8 (1.07x slower) |
| `bench_100k_d6` | 1.75 | 1.81 | ~1.00x | 12.5 | 12.5 | +0.1% | 4.05 → 3.39 | 961.4 → 1217.1 (1.27x slower) | 2016 → 1645 (0.82x) | 139.6 → 128.9 (**1.08x faster**) |
| `bench_100k_d12` | 1.88 | 2.73 | 1.45x slower | 17.9 | 17.8 | -0.2% | 3.27 → 5.59 | 934.5 → 1290.6 (1.38x slower) | 2078 → 1756 (0.85x) | 171.1 → 184.3 (1.08x slower) |
| `bench_1m_d6` | 23.00 | 20.98 | **1.10x faster** | 124.5 | 124.5 | 0.0% | 3.63 → 3.41 | 1018.1 → 1149.5 (1.13x slower) | 1553 → 1697 (**1.09x**) | 297.2 → 367.3 (1.24x slower) |

## 2. Read & Scope Axes — `bench_10k_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.419 | 0.379 | **1.11x faster** | 87 | 87 | 0.0% |
| Division (~20%) | 0.360 | 0.376 | ~1.00x | 87 | 87 | 0.0% |
| Mid-level (region:10) | 0.413 | 0.383 | **1.08x faster** | 92 | 92 | 0.0% |
| Store (mid, uniform) | 0.482 | 0.438 | **1.10x faster** | 106 | 106 | 0.0% |
| Far-end mid-tree store | 0.376 | 0.371 | ~1.00x | 90 | 87 | -3.3% |
| Far-end high-tin tail | 0.399 | 0.377 | **1.06x faster** | 88 | 87 | -1.1% |
| Scoped DB role (1 store) | 0.473 | 0.446 | **1.06x faster** | 106 | 106 | 0.0% |
| Scoped store SQL filter | 2.104 | 2.016 | ~1.00x | 416 | 417 | +0.2% |
| Deactivated 50% subtree | 0.454 | 0.375 | **1.21x faster** | 94 | 94 | 0.0% |
| k=1 stores | 0.466 | 0.472 | ~1.00x | 106 | 106 | 0.0% |
| k=10 stores | 0.401 | 0.393 | ~1.00x | 89 | 89 | 0.0% |
| k=50 stores | 0.405 | 0.418 | ~1.00x | 87 | 87 | 0.0% |
| k=200 single_products | 0.524 | 0.451 | **1.16x faster** | 98 | 98 | 0.0% |
| P=20 (page 1) | 0.392 | 0.383 | ~1.00x | 92 | 92 | 0.0% |
| P=20 (page 5 cursor) | 0.395 | 0.401 | ~1.00x | 92 | 92 | 0.0% |
| P=200 (page 1) | 7.689 | 7.996 | ~1.00x | 1,636 | 1,636 | 0.0% |

## 2. Read & Scope Axes — `bench_100k_d3`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.487 | 0.465 | ~1.00x | 130 | 130 | 0.0% |
| Store (mid, uniform) | 0.592 | 0.543 | **1.09x faster** | 160 | 159 | -0.6% |
| Far-end mid-tree store | 0.533 | 0.427 | **1.25x faster** | 194 | 130 | -33.0% |
| Far-end high-tin tail | 0.517 | 0.422 | **1.23x faster** | 195 | 132 | -32.3% |
| Scoped DB role (1 store) | 0.570 | 0.468 | **1.22x faster** | 160 | 159 | -0.6% |
| Scoped store SQL filter | 1.649 | 1.624 | ~1.00x | 575 | 575 | 0.0% |
| k=1 stores | 0.559 | 0.476 | **1.17x faster** | 160 | 159 | -0.6% |
| k=10 stores | 0.544 | 0.449 | **1.21x faster** | 145 | 145 | 0.0% |
| k=50 stores | 0.477 | 0.385 | **1.24x faster** | 132 | 132 | 0.0% |
| k=100 stores | 0.471 | 0.378 | **1.25x faster** | 131 | 131 | 0.0% |
| k=200 stores | 0.465 | 0.473 | ~1.00x | 131 | 131 | 0.0% |
| k=500 stores | 0.478 | 0.416 | **1.15x faster** | 130 | 130 | 0.0% |
| k=1,000 single_products | 0.703 | 0.665 | **1.06x faster** | 146 | 146 | 0.0% |
| P=20 (page 1) | 0.501 | 0.466 | **1.08x faster** | 160 | 159 | -0.6% |
| P=20 (page 5 cursor) | 0.552 | 0.452 | **1.22x faster** | 156 | 150 | -3.8% |
| P=200 (page 1) | 2.400 | 2.367 | ~1.00x | 750 | 735 | -2.0% |

## 2. Read & Scope Axes — `bench_100k_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.434 | 0.412 | **1.05x faster** | 109 | 109 | 0.0% |
| Division (~20%) | 0.453 | 0.470 | ~1.00x | 110 | 110 | 0.0% |
| Mid-level (region:50) | 0.484 | 0.513 | 1.06x slower | 128 | 128 | 0.0% |
| Store (mid, uniform) | 0.553 | 0.529 | ~1.00x | 143 | 142 | -0.7% |
| Far-end mid-tree store | 0.519 | 0.442 | **1.17x faster** | 164 | 109 | -33.5% |
| Far-end high-tin tail | 0.425 | 0.397 | **1.07x faster** | 109 | 109 | 0.0% |
| Scoped DB role (1 store) | 0.519 | 0.511 | ~1.00x | 143 | 142 | -0.7% |
| Scoped store SQL filter | 1.622 | 1.690 | ~1.00x | 480 | 480 | 0.0% |
| Deactivated 50% subtree | 0.629 | 0.588 | **1.07x faster** | 150 | 150 | 0.0% |
| k=1 stores | 0.511 | 0.519 | ~1.00x | 143 | 142 | -0.7% |
| k=10 stores | 0.538 | 0.588 | 1.09x slower | 125 | 125 | 0.0% |
| k=50 stores | 0.478 | 0.505 | 1.06x slower | 112 | 112 | 0.0% |
| k=100 stores | 1.290 | 0.406 | **3.18x faster** | 111 | 111 | 0.0% |
| k=200 stores | 0.478 | 0.467 | ~1.00x | 110 | 110 | 0.0% |
| k=500 stores | 0.466 | 0.485 | ~1.00x | 109 | 109 | 0.0% |
| k=1,000 single_products | 0.630 | 0.612 | ~1.00x | 130 | 130 | 0.0% |
| P=20 (page 1) | 0.512 | 0.512 | ~1.00x | 128 | 128 | 0.0% |
| P=20 (page 5 cursor) | 0.589 | 0.581 | ~1.00x | 131 | 131 | 0.0% |
| P=200 (page 1) | 4.508 | 4.494 | ~1.00x | 1,218 | 1,218 | 0.0% |

## 2. Read & Scope Axes — `bench_100k_d12`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.470 | 0.477 | ~1.00x | 109 | 109 | 0.0% |
| Mid-level (l6:32) | 0.455 | 0.469 | ~1.00x | 126 | 126 | 0.0% |
| Store (mid, uniform) | 0.439 | 0.482 | 1.10x slower | 160 | 149 | -6.9% |
| Far-end mid-tree store | 0.464 | 0.451 | ~1.00x | 237 | 114 | -51.9% |
| Far-end high-tin tail | 0.399 | 0.428 | 1.07x slower | 109 | 109 | 0.0% |
| Scoped DB role (1 store) | 0.449 | 0.465 | ~1.00x | 160 | 149 | -6.9% |
| Scoped store SQL filter | 1.559 | 1.658 | 1.06x slower | 502 | 502 | 0.0% |
| Deactivated 50% subtree | 0.544 | 0.519 | ~1.00x | 144 | 143 | -0.7% |
| k=1 stores | 0.450 | 0.524 | 1.16x slower | 160 | 149 | -6.9% |
| k=10 stores | 0.424 | 0.543 | 1.28x slower | 128 | 127 | -0.8% |
| k=50 stores | 0.393 | 0.449 | 1.14x slower | 114 | 114 | 0.0% |
| k=100 stores | 0.420 | 0.460 | 1.10x slower | 112 | 112 | 0.0% |
| k=200 stores | 0.409 | 0.504 | 1.23x slower | 111 | 111 | 0.0% |
| k=500 stores | 0.465 | 0.426 | **1.09x faster** | 109 | 109 | 0.0% |
| k=1,024 single_products | 0.652 | 0.636 | ~1.00x | 142 | 142 | 0.0% |
| P=20 (page 1) | 0.449 | 0.467 | ~1.00x | 126 | 126 | 0.0% |
| P=20 (page 5 cursor) | 0.433 | 0.516 | 1.19x slower | 128 | 128 | 0.0% |
| P=200 (page 1) | 4.039 | 4.008 | ~1.00x | 1,193 | 1,193 | 0.0% |

## 2. Read & Scope Axes — `bench_1m_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.548 | 0.724 | 1.32x slower | 149 | 149 | 0.0% |
| Division (~20%) | 0.414 | 0.472 | 1.14x slower | 110 | 110 | 0.0% |
| Mid-level (region:250) | 0.547 | 0.547 | ~1.00x | 137 | 137 | 0.0% |
| Store (mid, uniform) | 0.941 | 0.614 | **1.53x faster** | 311 | 165 | -46.9% |
| Far-end mid-tree store | 2.256 | 0.906 | **2.49x faster** | 1,014 | 498 | -50.9% |
| Far-end high-tin tail | 0.399 | 0.383 | ~1.00x | 109 | 109 | 0.0% |
| Scoped DB role (1 store) | 0.687 | 0.501 | **1.37x faster** | 311 | 165 | -46.9% |
| Scoped store SQL filter | 1.669 | 1.604 | ~1.00x | 492 | 492 | 0.0% |
| Deactivated 50% subtree | 0.703 | 0.764 | 1.09x slower | 169 | 167 | -1.2% |
| k=1 stores | 0.968 | 0.617 | **1.57x faster** | 311 | 165 | -46.9% |
| k=10 stores | 1.203 | 0.735 | **1.64x faster** | 223 | 204 | -8.5% |
| k=50 stores | 0.696 | 0.742 | 1.07x slower | 137 | 132 | -3.6% |
| k=100 stores | 0.634 | 1.645 | 2.59x slower | 130 | 128 | -1.5% |
| k=200 stores | 0.600 | 0.722 | 1.20x slower | 124 | 123 | -0.8% |
| k=500 stores | 0.545 | 0.621 | 1.14x slower | 112 | 112 | 0.0% |
| k=10,000 single_products | 1.637 | 1.723 | ~1.00x | 134 | 134 | 0.0% |
| P=20 (page 1) | 0.550 | 0.588 | 1.07x slower | 137 | 137 | 0.0% |
| P=20 (page 5 cursor) | 0.598 | 0.576 | ~1.00x | 140 | 140 | 0.0% |
| P=200 (page 1) | 4.777 | 4.446 | **1.07x faster** | 1,302 | 1,299 | -0.2% |

