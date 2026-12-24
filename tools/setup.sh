#!/usr/bin/env bash
# Run once on the Mac, with internet, before the first task: bash tools/setup.sh
#  1. makes the browser libraries in src/Ltx/wwwroot/lib (commit them),
#  2. downloads the NuGet packages and writes the lock files (commit them),
#  3. puts Tectonic and its LaTeX packages in .local (never committed).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
lib="$root/src/Ltx/wwwroot/lib"
mkdir -p "$lib" "$root/.local"

echo "== Browser libraries"
cd "$root/tools/vendor"
npm install --ignore-scripts --no-audit --no-fund
npx --no-install esbuild entry.mjs --bundle --format=esm --minify --target=es2022 \
  --outfile="$lib/codemirror.js"
cp node_modules/pdfjs-dist/build/pdf.min.mjs "$lib/pdf.mjs"
cp node_modules/pdfjs-dist/build/pdf.worker.min.mjs "$lib/pdf.worker.mjs"
cp node_modules/pdfjs-dist/web/pdf_viewer.mjs node_modules/pdfjs-dist/web/pdf_viewer.css "$lib/"
# The licences ask for their text to be passed on with the code.
: > "$lib/LICENSES.txt"
find node_modules -type f -iname 'LICENSE*' ! -path '*esbuild*' | sort | while read -r file; do
  printf '\n===== %s\n' "$file" >> "$lib/LICENSES.txt"
  cat "$file" >> "$lib/LICENSES.txt"
done

echo "== NuGet packages"
cd "$root"
dotnet restore Ltx.slnx

echo "== Tectonic 0.17.0"
if [ ! -x "$root/.local/tectonic/tectonic" ]; then
  new="$(mktemp -d)"
  curl -fL --retry 3 -o "$new/tectonic.tar.gz" \
    "https://github.com/tectonic-typesetting/tectonic/releases/download/tectonic%400.17.0/tectonic-0.17.0-aarch64-apple-darwin.tar.gz"
  mkdir -p "$root/.local/tectonic"
  tar -xzf "$new/tectonic.tar.gz" -C "$root/.local/tectonic"
  rm -rf "$new"
fi

echo "== LaTeX packages for the tests"
warm="$(mktemp -d)"
cat > "$warm/main.tex" <<'TEX'
\documentclass{article}
\usepackage{amsmath,amssymb,geometry,graphicx,hyperref,booktabs,xcolor}
\begin{document}
\section{Test}\label{s}
Türkçe: ğüşıöç ĞÜŞİÖÇ. See section~\ref{s}. \textbf{Bold} \emph{italic} \texttt{code}
\begin{equation} \int_0^1 x^2\,dx = \frac13 \end{equation}
\end{document}
TEX
(cd "$warm" && TECTONIC_CACHE_DIR="$root/.local/tectonic-cache" \
  "$root/.local/tectonic/tectonic" -X compile --untrusted main.tex)
test -s "$warm/main.pdf"
rm -rf "$warm"
echo "Setup finished. Commit to the branch dev: src/Ltx/wwwroot/lib, tools/vendor/package-lock.json and the packages.lock.json files."
