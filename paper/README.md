# AmbitDB IEEE Paper

Source-of-truth Markdown manuscript, diagram generator, IEEEtran LaTeX converter, and compiled PDF for:

> **Subtree-Aware GiST Indexing and In-Engine Enforcement for Hierarchical Role-Based Access Control in PostgreSQL**

## Files

- `ambitdb-gist-authz-2026.md` — Source manuscript (Markdown + math + citations + tables).
- `ambitdb-gist-authz-2026.tex` — Generated IEEEtran two-column conference LaTeX source.
- `ambitdb-gist-authz-2026.pdf` — Compiled PDF with embedded vector diagrams and `pgfplots` charts.
- `make-figures.py` — Generates the four architectural and algorithmic SVG diagrams under `figures/`.
- `build-tex.py` — Converts the Markdown manuscript into `IEEEtran` LaTeX with `booktabs` floats, `pgfplots` charts, and citation/cross-reference validation.
- `build.sh` — One-command reproducible build (`make-figures.py` -> `rsvg-convert` -> `build-tex.py` -> `tectonic`).

## Rebuilding

Requires `python3`, `rsvg-convert` (`librsvg`), `pandoc`, and `tectonic`:

```bash
bash paper/build.sh
```

All benchmark numbers in the manuscript and charts come verbatim from the committed multi-axis snapshots in `benchmarks/snapshots/` (`00_baseline.json` through `03_ancestor_bloom.json`).
