#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$DIR"

echo "[1/4] Generating SVG diagrams..."
python3 make-figures.py

echo "[2/4] Converting SVG diagrams to vector PDF..."
for svg in figures/*.svg; do
    pdf="${svg%.svg}.pdf"
    rsvg-convert -f pdf -o "$pdf" "$svg"
done

echo "[3/4] Converting Markdown manuscript to IEEEtran LaTeX..."
python3 build-tex.py ambitdb-gist-authz-2026.md ambitdb-gist-authz-2026.tex

echo "[4/4] Compiling PDF with tectonic..."
tectonic ambitdb-gist-authz-2026.tex

rm -rf tex-work
echo "Done: $DIR/ambitdb-gist-authz-2026.pdf"
