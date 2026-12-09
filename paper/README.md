# Subtree-Aware GiST Indexing for Scoped Access Control in PostgreSQL

Source-of-truth Markdown manuscript, diagram generator, IEEEtran LaTeX converter, and compiled PDF.

## Files

- `subtree-gist-rls-2026.md` — Source manuscript.
- `subtree-gist-rls-2026.tex` — Generated IEEEtran two-column conference LaTeX source.
- `subtree-gist-rls-2026.pdf` — Compiled PDF with embedded vector diagrams and `pgfplots` charts.
- `make-figures.py` — Generates the four architectural and explanatory SVG diagrams under `figures/`.
- `build-tex.py` — Converts the Markdown manuscript to IEEEtran LaTeX with `booktabs` tables, `pgfplots` charts, and cross-reference validation.
- `build.sh` — Reproducible build (`make-figures.py` → `rsvg-convert` → `build-tex.py` → `tectonic`).

## Rebuilding

```bash
bash paper/build.sh
```
