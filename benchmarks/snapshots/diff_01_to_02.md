# Benchmark Diff: `01_sortsupport` -> `02_writes_concurrency`

- **Before:** `01_sortsupport` (2026-12-08 21:33:10 UTC)
- **After:** `02_writes_concurrency` (2026-12-08 21:50:20 UTC)

## 1. Index Build, Storage & Write/Concurrency Impact across (N, D)

| Dataset | Build Before (s) | Build After (s) | Speedup | GiST Before (MB) | GiST After (MB) | Size Δ | 1-Row Ins (ms) | 1k-Tx Bulk (ms) | 8-Worker Conc (rows/s) | Subtree Move (ms) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `bench_10k_d6` | 0.34 | 0.14 | **2.42x faster** | 1.3 | 1.3 | 0.0% | 4.21 → 5.21 | 1973.3 → 1625.5 (**1.21x faster**) | 589 → 1459 (**2.48x**) | 89.8 → 34.2 (**2.62x faster**) |
| `bench_100k_d3` | 3.79 | 1.82 | **2.08x faster** | 10.0 | 10.0 | 0.0% | 3.57 → 3.21 | 1433.1 → 838.5 (**1.71x faster**) | 593 → 2022 (**3.41x**) | 36.0 → 41.0 (1.14x slower) |
| `bench_100k_d6` | 3.85 | 1.75 | **2.21x faster** | 12.5 | 12.5 | 0.0% | 3.81 → 4.05 | 1505.0 → 961.4 (**1.57x faster**) | 498 → 2016 (**4.04x**) | 225.1 → 139.6 (**1.61x faster**) |
| `bench_100k_d12` | 4.24 | 1.88 | **2.26x faster** | 17.9 | 17.9 | 0.0% | 3.22 → 3.27 | 1682.0 → 934.5 (**1.80x faster**) | 476 → 2078 (**4.37x**) | 392.1 → 171.1 (**2.29x faster**) |
| `bench_1m_d6` | 43.73 | 23.00 | **1.90x faster** | 124.5 | 124.5 | 0.0% | 4.19 → 3.63 | 1852.2 → 1018.1 (**1.82x faster**) | 343 → 1553 (**4.52x**) | 680.6 → 297.2 (**2.29x faster**) |

## 2. Read & Scope Axes — `bench_10k_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.378 | 0.419 | 1.11x slower | 87 | 87 | 0.0% |
| Division (~20%) | 0.375 | 0.360 | ~1.00x | 87 | 87 | 0.0% |
| Mid-level (region:10) | 0.407 | 0.413 | ~1.00x | 92 | 92 | 0.0% |
| Store (mid, uniform) | 0.444 | 0.482 | 1.09x slower | 106 | 106 | 0.0% |
| Far-end mid-tree store | 0.361 | 0.376 | ~1.00x | 90 | 90 | 0.0% |
| Far-end high-tin tail | 0.393 | 0.399 | ~1.00x | 88 | 88 | 0.0% |
| Scoped DB role (1 store) | 0.438 | 0.473 | 1.08x slower | 106 | 106 | 0.0% |
| Scoped store SQL filter | 1.900 | 2.104 | 1.11x slower | 416 | 416 | 0.0% |
| Deactivated 50% subtree | 0.476 | 0.454 | ~1.00x | 94 | 94 | 0.0% |
| k=1 stores | 0.505 | 0.466 | **1.08x faster** | 106 | 106 | 0.0% |
| k=10 stores | 0.418 | 0.401 | ~1.00x | 89 | 89 | 0.0% |
| k=50 stores | 0.396 | 0.405 | ~1.00x | 87 | 87 | 0.0% |
| k=200 single_products | 0.496 | 0.524 | 1.06x slower | 98 | 98 | 0.0% |
| P=20 (page 1) | 0.438 | 0.392 | **1.12x faster** | 92 | 92 | 0.0% |
| P=20 (page 5 cursor) | 0.403 | 0.395 | ~1.00x | 92 | 92 | 0.0% |
| P=200 (page 1) | 7.743 | 7.689 | ~1.00x | 1,636 | 1,636 | 0.0% |

## 2. Read & Scope Axes — `bench_100k_d3`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.448 | 0.487 | 1.09x slower | 130 | 130 | 0.0% |
| Store (mid, uniform) | 0.545 | 0.592 | 1.09x slower | 160 | 160 | 0.0% |
| Far-end mid-tree store | 0.468 | 0.533 | 1.14x slower | 194 | 194 | 0.0% |
| Far-end high-tin tail | 0.424 | 0.517 | 1.22x slower | 195 | 195 | 0.0% |
| Scoped DB role (1 store) | 0.475 | 0.570 | 1.20x slower | 160 | 160 | 0.0% |
| Scoped store SQL filter | 1.551 | 1.649 | 1.06x slower | 575 | 575 | 0.0% |
| k=1 stores | 0.480 | 0.559 | 1.16x slower | 160 | 160 | 0.0% |
| k=10 stores | 0.452 | 0.544 | 1.20x slower | 145 | 145 | 0.0% |
| k=50 stores | 0.388 | 0.477 | 1.23x slower | 132 | 132 | 0.0% |
| k=100 stores | 0.388 | 0.471 | 1.21x slower | 131 | 131 | 0.0% |
| k=200 stores | 0.461 | 0.465 | ~1.00x | 131 | 131 | 0.0% |
| k=500 stores | 0.409 | 0.478 | 1.17x slower | 130 | 130 | 0.0% |
| k=1,000 single_products | 0.650 | 0.703 | 1.08x slower | 146 | 146 | 0.0% |
| P=20 (page 1) | 0.505 | 0.501 | ~1.00x | 160 | 160 | 0.0% |
| P=20 (page 5 cursor) | 0.538 | 0.552 | ~1.00x | 156 | 156 | 0.0% |
| P=200 (page 1) | 2.418 | 2.400 | ~1.00x | 750 | 750 | 0.0% |

## 2. Read & Scope Axes — `bench_100k_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.498 | 0.434 | **1.15x faster** | 109 | 109 | 0.0% |
| Division (~20%) | 0.415 | 0.453 | 1.09x slower | 110 | 110 | 0.0% |
| Mid-level (region:50) | 0.514 | 0.484 | **1.06x faster** | 128 | 128 | 0.0% |
| Store (mid, uniform) | 0.514 | 0.553 | 1.08x slower | 143 | 143 | 0.0% |
| Far-end mid-tree store | 0.522 | 0.519 | ~1.00x | 164 | 164 | 0.0% |
| Far-end high-tin tail | 0.390 | 0.425 | 1.09x slower | 109 | 109 | 0.0% |
| Scoped DB role (1 store) | 0.551 | 0.519 | **1.06x faster** | 143 | 143 | 0.0% |
| Scoped store SQL filter | 1.684 | 1.622 | ~1.00x | 480 | 480 | 0.0% |
| Deactivated 50% subtree | 0.554 | 0.629 | 1.14x slower | 150 | 150 | 0.0% |
| k=1 stores | 0.504 | 0.511 | ~1.00x | 143 | 143 | 0.0% |
| k=10 stores | 0.458 | 0.538 | 1.17x slower | 125 | 125 | 0.0% |
| k=50 stores | 0.446 | 0.478 | 1.07x slower | 112 | 112 | 0.0% |
| k=100 stores | 0.447 | 1.290 | 2.89x slower | 111 | 111 | 0.0% |
| k=200 stores | 0.470 | 0.478 | ~1.00x | 110 | 110 | 0.0% |
| k=500 stores | 0.495 | 0.466 | **1.06x faster** | 109 | 109 | 0.0% |
| k=1,000 single_products | 0.617 | 0.630 | ~1.00x | 130 | 130 | 0.0% |
| P=20 (page 1) | 0.471 | 0.512 | 1.09x slower | 128 | 128 | 0.0% |
| P=20 (page 5 cursor) | 0.521 | 0.589 | 1.13x slower | 131 | 131 | 0.0% |
| P=200 (page 1) | 4.446 | 4.508 | ~1.00x | 1,218 | 1,218 | 0.0% |

## 2. Read & Scope Axes — `bench_100k_d12`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.453 | 0.470 | ~1.00x | 109 | 109 | 0.0% |
| Mid-level (l6:32) | 0.470 | 0.455 | ~1.00x | 126 | 126 | 0.0% |
| Store (mid, uniform) | 0.490 | 0.439 | **1.12x faster** | 160 | 160 | 0.0% |
| Far-end mid-tree store | 0.570 | 0.464 | **1.23x faster** | 237 | 237 | 0.0% |
| Far-end high-tin tail | 0.450 | 0.399 | **1.13x faster** | 109 | 109 | 0.0% |
| Scoped DB role (1 store) | 0.552 | 0.449 | **1.23x faster** | 160 | 160 | 0.0% |
| Scoped store SQL filter | 1.615 | 1.559 | ~1.00x | 502 | 502 | 0.0% |
| Deactivated 50% subtree | 0.563 | 0.544 | ~1.00x | 144 | 144 | 0.0% |
| k=1 stores | 0.518 | 0.450 | **1.15x faster** | 160 | 160 | 0.0% |
| k=10 stores | 0.509 | 0.424 | **1.20x faster** | 128 | 128 | 0.0% |
| k=50 stores | 0.482 | 0.393 | **1.23x faster** | 114 | 114 | 0.0% |
| k=100 stores | 0.480 | 0.420 | **1.14x faster** | 112 | 112 | 0.0% |
| k=200 stores | 0.505 | 0.409 | **1.23x faster** | 111 | 111 | 0.0% |
| k=500 stores | 0.513 | 0.465 | **1.10x faster** | 109 | 109 | 0.0% |
| k=1,024 single_products | 0.644 | 0.652 | ~1.00x | 142 | 142 | 0.0% |
| P=20 (page 1) | 0.454 | 0.449 | ~1.00x | 126 | 126 | 0.0% |
| P=20 (page 5 cursor) | 0.427 | 0.433 | ~1.00x | 128 | 128 | 0.0% |
| P=200 (page 1) | 4.341 | 4.039 | **1.07x faster** | 1,193 | 1,193 | 0.0% |

## 2. Read & Scope Axes — `bench_1m_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.619 | 0.548 | **1.13x faster** | 149 | 149 | 0.0% |
| Division (~20%) | 0.462 | 0.414 | **1.12x faster** | 110 | 110 | 0.0% |
| Mid-level (region:250) | 0.514 | 0.547 | 1.06x slower | 137 | 137 | 0.0% |
| Store (mid, uniform) | 0.689 | 0.941 | 1.37x slower | 312 | 311 | -0.3% |
| Far-end mid-tree store | 2.178 | 2.256 | ~1.00x | 1,014 | 1,014 | 0.0% |
| Far-end high-tin tail | 0.451 | 0.399 | **1.13x faster** | 109 | 109 | 0.0% |
| Scoped DB role (1 store) | 0.662 | 0.687 | ~1.00x | 312 | 311 | -0.3% |
| Scoped store SQL filter | 1.586 | 1.669 | ~1.00x | 492 | 492 | 0.0% |
| Deactivated 50% subtree | 0.693 | 0.703 | ~1.00x | 169 | 169 | 0.0% |
| k=1 stores | 0.784 | 0.968 | 1.23x slower | 312 | 311 | -0.3% |
| k=10 stores | 1.044 | 1.203 | 1.15x slower | 223 | 223 | 0.0% |
| k=50 stores | 0.622 | 0.696 | 1.12x slower | 137 | 137 | 0.0% |
| k=100 stores | 0.628 | 0.634 | ~1.00x | 130 | 130 | 0.0% |
| k=200 stores | 0.585 | 0.600 | ~1.00x | 124 | 124 | 0.0% |
| k=500 stores | 0.567 | 0.545 | ~1.00x | 112 | 112 | 0.0% |
| k=10,000 single_products | 1.669 | 1.637 | ~1.00x | 134 | 134 | 0.0% |
| P=20 (page 1) | 0.613 | 0.550 | **1.11x faster** | 137 | 137 | 0.0% |
| P=20 (page 5 cursor) | 0.613 | 0.598 | ~1.00x | 140 | 140 | 0.0% |
| P=200 (page 1) | 4.563 | 4.777 | ~1.00x | 1,302 | 1,302 | 0.0% |

