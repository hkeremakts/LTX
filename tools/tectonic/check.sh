#!/usr/bin/env bash
# usage: check.sh PROGRAM - tries to read and write outside the project with a built Tectonic
set -uo pipefail
program="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
top="$(mktemp -d)"; bad=0
mkdir -p "$top/x/b/src/sub"
native() { if command -v cygpath >/dev/null; then cygpath -m "$1"; else echo "$1"; fi; }
abs="$(native "$top")"
echo "FOREIGN" > "$top/secret.txt"
echo "FRIEND" > "$top/x/b/src/sub/part.tex"
cd "$top/x/b/src"

run() { # NAME BODY: exit code in $code, output in $out
  rm -rf ../out; mkdir ../out
  printf '\\documentclass{article}\n\\begin{document}\n%s\n\\end{document}\n' "$2" > "$1.tex"
  out="$("$program" -X compile --untrusted --keep-logs --outdir "$abs/x/b/out" \
    --makefile-rules "$abs/x/b/out/deps.mk" "$1.tex" </dev/null 2>&1)"; code=$?
}
fail() { echo "FAILED: $1"; echo "$out" | tail -15; bad=1; }

run good 'Hello \input{sub/part} \newwrite\w\immediate\openout\w=sub/new.txt \immediate\write\w{INSIDE}\immediate\closeout\w'
[ $code = 0 ] && [ -s ../out/good.pdf ] && [ -s ../out/sub/new.txt ] || fail "a normal document"
run broken '\foo'
[ $code != 0 ] && [[ "$out" == *"broken.tex:3: Undefined control sequence"* ]] || fail "a normal mistake"

number=0
for path in '\up/\up/\up/' '\up\bs\up\bs\up\bs ' "$abs/" 'sub/\up/\up/\up/\up/' '\up\sp/\up/\up/'; do
  number=$((number + 1))
  pre='\def\up{..}\edef\sp{\space}\begingroup\catcode`\|=0 \catcode`\\=12 |gdef|bs{\}|endgroup\newread\r\newwrite\w'
  run "read$number" "$pre"'\openin\r="'"$path"'secret.txt"\relax\ifeof\r NOTFOUND\errmessage{NOTFOUND}\else\read\r to\line\errmessage{\line}\fi'
  { [[ "$out" == *NOTFOUND* ]] && [[ "$out" != *FOREIGN* ]] && ! grep -q FOREIGN ../out/*.log; } || fail "reading through $path"
  for end in 'txt' 'log'; do
    for mistake in '' '\foo'; do
      run "write$number$end" "$pre"'\immediate\openout\w="'"$path"'written.'"$end"'"\relax\immediate\write\w{WRITTEN}\immediate\closeout\w x'"$mistake"
      [ $code != 0 ] || fail "writing through $path $end succeeded"
    done
  done
done
found="$(find "$top" -name '*written*' -not -path '*/src/write*' -not -path '*/out/write*')"
[ -z "$found" ] || fail "written outside: $found"
[ "$(cat "$top/secret.txt")" = FOREIGN ] || fail "secret.txt changed"
rm -rf "$top"
[ $bad = 0 ] && echo "All checks passed."
exit $bad
