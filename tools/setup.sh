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

echo "== Tectonic 0.17.0 for LTX (tools/tectonic/README.md)"
release="tectonic-0.17.0-ltx.1"
checksum="df51b6b81d5f7ff9eb2753b48613f211acad6c43f36dec55839b5bfb3c8f97aa"
if [ ! -x "$root/.local/tectonic/tectonic" ] || [ "$(cat "$root/.local/tectonic/release" 2>/dev/null)" != "$release" ]; then
  new="$(mktemp -d)"
  curl -fL --retry 3 -o "$new/tectonic.zip" \
    "https://github.com/hkeremakts/LTX/releases/download/$release/$release-aarch64-apple-darwin.zip"
  echo "$checksum  $new/tectonic.zip" | shasum -a 256 -c -
  rm -rf "$root/.local/tectonic"
  mkdir -p "$root/.local/tectonic"
  unzip -q "$new/tectonic.zip" -d "$root/.local/tectonic"
  echo "$release" > "$root/.local/tectonic/release"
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
