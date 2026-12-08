# Benchmark Diff: `00_baseline` -> `03_ancestor_bloom`

- **Before:** `00_baseline` (2026-12-08 21:25:49 UTC)
- **After:** `03_ancestor_bloom` (2026-12-08 21:59:07 UTC)

## 1. Index Build, Storage & Write/Concurrency Impact across (N, D)

| Dataset | Build Before (s) | Build After (s) | Speedup | GiST Before (MB) | GiST After (MB) | Size Δ | 1-Row Ins (ms) | 1k-Tx Bulk (ms) | 8-Worker Conc (rows/s) | Subtree Move (ms) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `bench_10k_d6` | 0.52 | 0.14 | **3.77x faster** | 1.8 | 1.3 | -29.8% | 4.27 → 5.78 | 2034.3 → 1791.0 (**1.14x faster**) | 539 → 1436 (**2.66x**) | 94.5 → 40.1 (**2.35x faster**) |
| `bench_100k_d3` | 5.21 | 1.76 | **2.95x faster** | 15.0 | 10.0 | -33.4% | 3.10 → 4.15 | 1322.3 → 1151.8 (**1.15x faster**) | 530 → 1850 (**3.49x**) | 34.4 → 43.8 (1.27x slower) |
| `bench_100k_d6` | 5.17 | 1.81 | **2.86x faster** | 22.1 | 12.5 | -43.5% | 2.69 → 3.39 | 1280.9 → 1217.1 (**1.05x faster**) | 568 → 1645 (**2.89x**) | 205.6 → 128.9 (**1.59x faster**) |
| `bench_100k_d12` | 5.01 | 2.73 | **1.84x faster** | 28.7 | 17.8 | -38.0% | 3.15 → 5.59 | 1358.8 → 1290.6 (**1.05x faster**) | 503 → 1756 (**3.49x**) | 344.2 → 184.3 (**1.87x faster**) |
| `bench_1m_d6` | 60.69 | 20.98 | **2.89x faster** | 193.6 | 124.5 | -35.7% | 3.45 → 3.41 | 2096.5 → 1149.5 (**1.82x faster**) | 326 → 1697 (**5.20x**) | 617.9 → 367.3 (**1.68x faster**) |

## 2. Read & Scope Axes — `bench_10k_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 139.521 | 0.379 | **368.13x faster** | 29,811 | 87 | -99.7% |
| Division (~20%) | 68.925 | 0.376 | **183.31x faster** | 14,781 | 87 | -99.4% |
| Mid-level (region:10) | 8.057 | 0.383 | **21.04x faster** | 1,712 | 92 | -94.6% |
| Store (mid, uniform) | 2.250 | 0.438 | **5.14x faster** | 448 | 106 | -76.3% |
| Far-end mid-tree store | 2.027 | 0.371 | **5.46x faster** | 357 | 87 | -75.6% |
| Far-end high-tin tail | 14.775 | 0.377 | **39.19x faster** | 3,080 | 87 | -97.2% |
| Scoped DB role (1 store) | 2.353 | 0.446 | **5.28x faster** | 451 | 106 | -76.5% |
| Scoped store SQL filter | 2.224 | 2.016 | **1.10x faster** | 452 | 417 | -7.7% |
| Deactivated 50% subtree | 5.186 | 0.375 | **13.83x faster** | 1,147 | 94 | -91.8% |
| k=1 stores | 2.265 | 0.472 | **4.80x faster** | 448 | 106 | -76.3% |
| k=10 stores | 15.526 | 0.393 | **39.51x faster** | 3,237 | 89 | -97.3% |
| k=50 stores | 74.644 | 0.418 | **178.57x faster** | 15,465 | 87 | -99.4% |
| k=200 single_products | 5.275 | 0.451 | **11.70x faster** | 1,561 | 98 | -93.7% |
| P=20 (page 1) | 8.178 | 0.383 | **21.35x faster** | 1,712 | 92 | -94.6% |
| P=20 (page 5 cursor) | 7.209 | 0.401 | **17.98x faster** | 1,443 | 92 | -93.6% |
| P=200 (page 1) | 8.314 | 7.996 | ~1.00x | 1,712 | 1,636 | -4.4% |

## 2. Read & Scope Axes — `bench_100k_d3`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.823 | 0.465 | **1.77x faster** | 164 | 130 | -20.7% |
| Store (mid, uniform) | 0.936 | 0.543 | **1.72x faster** | 204 | 159 | -22.1% |
| Far-end mid-tree store | 0.953 | 0.427 | **2.23x faster** | 223 | 130 | -41.7% |
| Far-end high-tin tail | 0.788 | 0.422 | **1.87x faster** | 217 | 132 | -39.2% |
| Scoped DB role (1 store) | 0.943 | 0.468 | **2.01x faster** | 209 | 159 | -23.9% |
| Scoped store SQL filter | 2.601 | 1.624 | **1.60x faster** | 782 | 575 | -26.5% |
| k=1 stores | 0.814 | 0.476 | **1.71x faster** | 204 | 159 | -22.1% |
| k=10 stores | 0.974 | 0.449 | **2.17x faster** | 215 | 145 | -32.6% |
| k=50 stores | 1.017 | 0.385 | **2.64x faster** | 360 | 132 | -63.3% |
| k=100 stores | 1.108 | 0.378 | **2.93x faster** | 560 | 131 | -76.6% |
| k=200 stores | 1.405 | 0.473 | **2.97x faster** | 961 | 131 | -86.4% |
| k=500 stores | 2.179 | 0.416 | **5.24x faster** | 2,182 | 130 | -94.0% |
| k=1,000 single_products | 5.521 | 0.665 | **8.30x faster** | 4,203 | 146 | -96.5% |
| P=20 (page 1) | 1.040 | 0.466 | **2.23x faster** | 204 | 159 | -22.1% |
| P=20 (page 5 cursor) | 0.967 | 0.452 | **2.14x faster** | 199 | 150 | -24.6% |
| P=200 (page 1) | 2.498 | 2.367 | **1.06x faster** | 777 | 735 | -5.4% |

## 2. Read & Scope Axes — `bench_100k_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.708 | 0.412 | **1.72x faster** | 142 | 109 | -23.2% |
| Division (~20%) | 0.781 | 0.470 | **1.66x faster** | 140 | 110 | -21.4% |
| Mid-level (region:50) | 0.809 | 0.513 | **1.58x faster** | 159 | 128 | -19.5% |
| Store (mid, uniform) | 0.890 | 0.529 | **1.68x faster** | 180 | 142 | -21.1% |
| Far-end mid-tree store | 0.740 | 0.442 | **1.67x faster** | 197 | 109 | -44.7% |
| Far-end high-tin tail | 0.864 | 0.397 | **2.18x faster** | 141 | 109 | -22.7% |
| Scoped DB role (1 store) | 0.930 | 0.511 | **1.82x faster** | 184 | 142 | -22.8% |
| Scoped store SQL filter | 2.584 | 1.690 | **1.53x faster** | 673 | 480 | -28.7% |
| Deactivated 50% subtree | 0.938 | 0.588 | **1.60x faster** | 186 | 150 | -19.4% |
| k=1 stores | 0.968 | 0.519 | **1.87x faster** | 180 | 142 | -21.1% |
| k=10 stores | 0.876 | 0.588 | **1.49x faster** | 192 | 125 | -34.9% |
| k=50 stores | 1.118 | 0.505 | **2.21x faster** | 340 | 112 | -67.1% |
| k=100 stores | 1.135 | 0.406 | **2.80x faster** | 540 | 111 | -79.4% |
| k=200 stores | 1.365 | 0.467 | **2.92x faster** | 938 | 110 | -88.3% |
| k=500 stores | 2.315 | 0.485 | **4.77x faster** | 2,155 | 109 | -94.9% |
| k=1,000 single_products | 6.087 | 0.612 | **9.95x faster** | 4,200 | 130 | -96.9% |
| P=20 (page 1) | 0.873 | 0.512 | **1.71x faster** | 159 | 128 | -19.5% |
| P=20 (page 5 cursor) | 0.865 | 0.581 | **1.49x faster** | 164 | 131 | -20.1% |
| P=200 (page 1) | 19.523 | 4.494 | **4.34x faster** | 5,245 | 1,218 | -76.8% |

## 2. Read & Scope Axes — `bench_100k_d12`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.701 | 0.477 | **1.47x faster** | 142 | 109 | -23.2% |
| Mid-level (l6:32) | 0.806 | 0.469 | **1.72x faster** | 159 | 126 | -20.8% |
| Store (mid, uniform) | 0.753 | 0.482 | **1.56x faster** | 194 | 149 | -23.2% |
| Far-end mid-tree store | 0.784 | 0.451 | **1.74x faster** | 199 | 114 | -42.7% |
| Far-end high-tin tail | 0.810 | 0.428 | **1.89x faster** | 142 | 109 | -23.2% |
| Scoped DB role (1 store) | 0.850 | 0.465 | **1.83x faster** | 198 | 149 | -24.7% |
| Scoped store SQL filter | 2.391 | 1.658 | **1.44x faster** | 710 | 502 | -29.3% |
| Deactivated 50% subtree | 0.968 | 0.519 | **1.87x faster** | 178 | 143 | -19.7% |
| k=1 stores | 0.859 | 0.524 | **1.64x faster** | 194 | 149 | -23.2% |
| k=10 stores | 0.883 | 0.543 | **1.63x faster** | 198 | 127 | -35.9% |
| k=50 stores | 0.947 | 0.449 | **2.11x faster** | 341 | 114 | -66.6% |
| k=100 stores | 1.152 | 0.460 | **2.50x faster** | 540 | 112 | -79.3% |
| k=200 stores | 1.304 | 0.504 | **2.59x faster** | 938 | 111 | -88.2% |
| k=500 stores | 2.272 | 0.426 | **5.33x faster** | 2,156 | 109 | -94.9% |
| k=1,024 single_products | 5.902 | 0.636 | **9.28x faster** | 4,303 | 142 | -96.7% |
| P=20 (page 1) | 0.845 | 0.467 | **1.81x faster** | 159 | 126 | -20.8% |
| P=20 (page 5 cursor) | 0.936 | 0.516 | **1.81x faster** | 159 | 128 | -19.5% |
| P=200 (page 1) | 26.883 | 4.008 | **6.71x faster** | 8,276 | 1,193 | -85.6% |

## 2. Read & Scope Axes — `bench_1m_d6`

| Scenario | Before (ms) | After (ms) | Latency Δ | Buffers Before | Buffers After | Buffer Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 1.031 | 0.724 | **1.42x faster** | 184 | 149 | -19.0% |
| Division (~20%) | 0.829 | 0.472 | **1.76x faster** | 141 | 110 | -22.0% |
| Mid-level (region:250) | 0.922 | 0.547 | **1.69x faster** | 178 | 137 | -23.0% |
| Store (mid, uniform) | 1.223 | 0.614 | **1.99x faster** | 303 | 165 | -45.5% |
| Far-end mid-tree store | 2.108 | 0.906 | **2.33x faster** | 965 | 498 | -48.4% |
| Far-end high-tin tail | 0.914 | 0.383 | **2.39x faster** | 143 | 109 | -23.8% |
| Scoped DB role (1 store) | 1.219 | 0.501 | **2.43x faster** | 307 | 165 | -46.3% |
| Scoped store SQL filter | 4.025 | 1.604 | **2.51x faster** | 1,254 | 492 | -60.8% |
| Deactivated 50% subtree | 1.049 | 0.764 | **1.37x faster** | 221 | 167 | -24.4% |
| k=1 stores | 1.132 | 0.617 | **1.83x faster** | 303 | 165 | -45.5% |
| k=10 stores | 1.574 | 0.735 | **2.14x faster** | 317 | 204 | -35.6% |
| k=50 stores | 1.291 | 0.742 | **1.74x faster** | 371 | 132 | -64.4% |
| k=100 stores | 1.457 | 1.645 | 1.13x slower | 585 | 128 | -78.1% |
| k=200 stores | 1.874 | 0.722 | **2.60x faster** | 959 | 123 | -87.2% |
| k=500 stores | 2.642 | 0.621 | **4.25x faster** | 2,152 | 112 | -94.8% |
| k=10,000 single_products | 59.794 | 1.723 | **34.70x faster** | 40,317 | 134 | -99.7% |
| P=20 (page 1) | 1.147 | 0.588 | **1.95x faster** | 178 | 137 | -23.0% |
| P=20 (page 5 cursor) | 0.981 | 0.576 | **1.70x faster** | 179 | 140 | -21.8% |
| P=200 (page 1) | 5.514 | 4.446 | **1.24x faster** | 1,421 | 1,299 | -8.6% |

