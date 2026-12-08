# Benchmark Diff: `00_baseline` -> `01_sortsupport`

- **Before:** `00_baseline` (2026-12-08 21:25:49 UTC)
- **After:** `01_sortsupport` (2026-12-08 21:33:10 UTC)

## 1. Index Build, Storage & Write/Concurrency Impact across (N, D)

| Dataset | Build Before (s) | Build After (s) | Speedup | GiST Before (MB) | GiST After (MB) | Size Δ | 1-Row Ins (ms) | 1k-Tx Bulk (ms) | 8-Worker Conc (rows/s) | Subtree Move (ms) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `bench_10k_d6` | 0.52 | 0.34 | **1.55x faster** | 1.8 | 1.3 | -29.8% | 4.27 → 4.21 | 2034.3 → 1973.3 (~1.00x) | 539 → 589 (**1.09x**) | 94.5 → 89.8 (**1.05x faster**) |
| `bench_100k_d3` | 5.21 | 3.79 | **1.38x faster** | 15.0 | 10.0 | -33.4% | 3.10 → 3.57 | 1322.3 → 1433.1 (1.08x slower) | 530 → 593 (**1.12x**) | 34.4 → 36.0 (~1.00x) |
| `bench_100k_d6` | 5.17 | 3.85 | **1.34x faster** | 22.1 | 12.5 | -43.5% | 2.69 → 3.81 | 1280.9 → 1505.0 (1.17x slower) | 568 → 498 (0.88x) | 205.6 → 225.1 (1.09x slower) |
| `bench_100k_d12` | 5.01 | 4.24 | **1.18x faster** | 28.7 | 17.9 | -37.9% | 3.15 → 3.22 | 1358.8 → 1682.0 (1.24x slower) | 503 → 476 (0.95x) | 344.2 → 392.1 (1.14x slower) |
| `bench_1m_d6` | 60.69 | 43.73 | **1.39x faster** | 193.6 | 124.5 | -35.7% | 3.45 → 4.19 | 2096.5 → 1852.2 (**1.13x faster**) | 326 → 343 (**1.05x**) | 617.9 → 680.6 (1.10x slower) |

## 2. Read & Scope Axes — `bench_10k_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 139.521 | 0.378 | **369.10x faster** | 29,811 | 87 | -99.7% |
| Division (~20%) | 68.925 | 0.375 | **183.80x faster** | 14,781 | 87 | -99.4% |
| Mid-level (region:10) | 8.057 | 0.407 | **19.80x faster** | 1,712 | 92 | -94.6% |
| Store (mid, uniform) | 2.250 | 0.444 | **5.07x faster** | 448 | 106 | -76.3% |
| Far-end mid-tree store | 2.027 | 0.361 | **5.61x faster** | 357 | 90 | -74.8% |
| Far-end high-tin tail | 14.775 | 0.393 | **37.60x faster** | 3,080 | 88 | -97.1% |
| Scoped DB role (1 store) | 2.353 | 0.438 | **5.37x faster** | 451 | 106 | -76.5% |
| Scoped store SQL filter | 2.224 | 1.900 | **1.17x faster** | 452 | 416 | -8.0% |
| Deactivated 50% subtree | 5.186 | 0.476 | **10.89x faster** | 1,147 | 94 | -91.8% |
| k=1 stores | 2.265 | 0.505 | **4.49x faster** | 448 | 106 | -76.3% |
| k=10 stores | 15.526 | 0.418 | **37.14x faster** | 3,237 | 89 | -97.3% |
| k=50 stores | 74.644 | 0.396 | **188.49x faster** | 15,465 | 87 | -99.4% |
| k=200 single_products | 5.275 | 0.496 | **10.64x faster** | 1,561 | 98 | -93.7% |
| P=20 (page 1) | 8.178 | 0.438 | **18.67x faster** | 1,712 | 92 | -94.6% |
| P=20 (page 5 cursor) | 7.209 | 0.403 | **17.89x faster** | 1,443 | 92 | -93.6% |
| P=200 (page 1) | 8.314 | 7.743 | **1.07x faster** | 1,712 | 1,636 | -4.4% |

## 2. Read & Scope Axes — `bench_100k_d3`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.823 | 0.448 | **1.84x faster** | 164 | 130 | -20.7% |
| Store (mid, uniform) | 0.936 | 0.545 | **1.72x faster** | 204 | 160 | -21.6% |
| Far-end mid-tree store | 0.953 | 0.468 | **2.04x faster** | 223 | 194 | -13.0% |
| Far-end high-tin tail | 0.788 | 0.424 | **1.86x faster** | 217 | 195 | -10.1% |
| Scoped DB role (1 store) | 0.943 | 0.475 | **1.99x faster** | 209 | 160 | -23.4% |
| Scoped store SQL filter | 2.601 | 1.551 | **1.68x faster** | 782 | 575 | -26.5% |
| k=1 stores | 0.814 | 0.480 | **1.70x faster** | 204 | 160 | -21.6% |
| k=10 stores | 0.974 | 0.452 | **2.15x faster** | 215 | 145 | -32.6% |
| k=50 stores | 1.017 | 0.388 | **2.62x faster** | 360 | 132 | -63.3% |
| k=100 stores | 1.108 | 0.388 | **2.86x faster** | 560 | 131 | -76.6% |
| k=200 stores | 1.405 | 0.461 | **3.05x faster** | 961 | 131 | -86.4% |
| k=500 stores | 2.179 | 0.409 | **5.33x faster** | 2,182 | 130 | -94.0% |
| k=1,000 single_products | 5.521 | 0.650 | **8.49x faster** | 4,203 | 146 | -96.5% |
| P=20 (page 1) | 1.040 | 0.505 | **2.06x faster** | 204 | 160 | -21.6% |
| P=20 (page 5 cursor) | 0.967 | 0.538 | **1.80x faster** | 199 | 156 | -21.6% |
| P=200 (page 1) | 2.498 | 2.418 | ~1.00x | 777 | 750 | -3.5% |

## 2. Read & Scope Axes — `bench_100k_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.708 | 0.498 | **1.42x faster** | 142 | 109 | -23.2% |
| Division (~20%) | 0.781 | 0.415 | **1.88x faster** | 140 | 110 | -21.4% |
| Mid-level (region:50) | 0.809 | 0.514 | **1.57x faster** | 159 | 128 | -19.5% |
| Store (mid, uniform) | 0.890 | 0.514 | **1.73x faster** | 180 | 143 | -20.6% |
| Far-end mid-tree store | 0.740 | 0.522 | **1.42x faster** | 197 | 164 | -16.8% |
| Far-end high-tin tail | 0.864 | 0.390 | **2.22x faster** | 141 | 109 | -22.7% |
| Scoped DB role (1 store) | 0.930 | 0.551 | **1.69x faster** | 184 | 143 | -22.3% |
| Scoped store SQL filter | 2.584 | 1.684 | **1.53x faster** | 673 | 480 | -28.7% |
| Deactivated 50% subtree | 0.938 | 0.554 | **1.69x faster** | 186 | 150 | -19.4% |
| k=1 stores | 0.968 | 0.504 | **1.92x faster** | 180 | 143 | -20.6% |
| k=10 stores | 0.876 | 0.458 | **1.91x faster** | 192 | 125 | -34.9% |
| k=50 stores | 1.118 | 0.446 | **2.51x faster** | 340 | 112 | -67.1% |
| k=100 stores | 1.135 | 0.447 | **2.54x faster** | 540 | 111 | -79.4% |
| k=200 stores | 1.365 | 0.470 | **2.90x faster** | 938 | 110 | -88.3% |
| k=500 stores | 2.315 | 0.495 | **4.68x faster** | 2,155 | 109 | -94.9% |
| k=1,000 single_products | 6.087 | 0.617 | **9.87x faster** | 4,200 | 130 | -96.9% |
| P=20 (page 1) | 0.873 | 0.471 | **1.85x faster** | 159 | 128 | -19.5% |
| P=20 (page 5 cursor) | 0.865 | 0.521 | **1.66x faster** | 164 | 131 | -20.1% |
| P=200 (page 1) | 19.523 | 4.446 | **4.39x faster** | 5,245 | 1,218 | -76.8% |

## 2. Read & Scope Axes — `bench_100k_d12`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.701 | 0.453 | **1.55x faster** | 142 | 109 | -23.2% |
| Mid-level (l6:32) | 0.806 | 0.470 | **1.71x faster** | 159 | 126 | -20.8% |
| Store (mid, uniform) | 0.753 | 0.490 | **1.54x faster** | 194 | 160 | -17.5% |
| Far-end mid-tree store | 0.784 | 0.570 | **1.38x faster** | 199 | 237 | +19.1% |
| Far-end high-tin tail | 0.810 | 0.450 | **1.80x faster** | 142 | 109 | -23.2% |
| Scoped DB role (1 store) | 0.850 | 0.552 | **1.54x faster** | 198 | 160 | -19.2% |
| Scoped store SQL filter | 2.391 | 1.615 | **1.48x faster** | 710 | 502 | -29.3% |
| Deactivated 50% subtree | 0.968 | 0.563 | **1.72x faster** | 178 | 144 | -19.1% |
| k=1 stores | 0.859 | 0.518 | **1.66x faster** | 194 | 160 | -17.5% |
| k=10 stores | 0.883 | 0.509 | **1.73x faster** | 198 | 128 | -35.4% |
| k=50 stores | 0.947 | 0.482 | **1.96x faster** | 341 | 114 | -66.6% |
| k=100 stores | 1.152 | 0.480 | **2.40x faster** | 540 | 112 | -79.3% |
| k=200 stores | 1.304 | 0.505 | **2.58x faster** | 938 | 111 | -88.2% |
| k=500 stores | 2.272 | 0.513 | **4.43x faster** | 2,156 | 109 | -94.9% |
| k=1,024 single_products | 5.902 | 0.644 | **9.16x faster** | 4,303 | 142 | -96.7% |
| P=20 (page 1) | 0.845 | 0.454 | **1.86x faster** | 159 | 126 | -20.8% |
| P=20 (page 5 cursor) | 0.936 | 0.427 | **2.19x faster** | 159 | 128 | -19.5% |
| P=200 (page 1) | 26.883 | 4.341 | **6.19x faster** | 8,276 | 1,193 | -85.6% |

## 2. Read & Scope Axes — `bench_1m_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 1.031 | 0.619 | **1.67x faster** | 184 | 149 | -19.0% |
| Division (~20%) | 0.829 | 0.462 | **1.79x faster** | 141 | 110 | -22.0% |
| Mid-level (region:250) | 0.922 | 0.514 | **1.79x faster** | 178 | 137 | -23.0% |
| Store (mid, uniform) | 1.223 | 0.689 | **1.78x faster** | 303 | 312 | +3.0% |
| Far-end mid-tree store | 2.108 | 2.178 | ~1.00x | 965 | 1,014 | +5.1% |
| Far-end high-tin tail | 0.914 | 0.451 | **2.03x faster** | 143 | 109 | -23.8% |
| Scoped DB role (1 store) | 1.219 | 0.662 | **1.84x faster** | 307 | 312 | +1.6% |
| Scoped store SQL filter | 4.025 | 1.586 | **2.54x faster** | 1,254 | 492 | -60.8% |
| Deactivated 50% subtree | 1.049 | 0.693 | **1.51x faster** | 221 | 169 | -23.5% |
| k=1 stores | 1.132 | 0.784 | **1.44x faster** | 303 | 312 | +3.0% |
| k=10 stores | 1.574 | 1.044 | **1.51x faster** | 317 | 223 | -29.7% |
| k=50 stores | 1.291 | 0.622 | **2.08x faster** | 371 | 137 | -63.1% |
| k=100 stores | 1.457 | 0.628 | **2.32x faster** | 585 | 130 | -77.8% |
| k=200 stores | 1.874 | 0.585 | **3.20x faster** | 959 | 124 | -87.1% |
| k=500 stores | 2.642 | 0.567 | **4.66x faster** | 2,152 | 112 | -94.8% |
| k=10,000 single_products | 59.794 | 1.669 | **35.83x faster** | 40,317 | 134 | -99.7% |
| P=20 (page 1) | 1.147 | 0.613 | **1.87x faster** | 178 | 137 | -23.0% |
| P=20 (page 5 cursor) | 0.981 | 0.613 | **1.60x faster** | 179 | 140 | -21.8% |
| P=200 (page 1) | 5.514 | 4.563 | **1.21x faster** | 1,421 | 1,302 | -8.4% |

