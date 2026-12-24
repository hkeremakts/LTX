#!/usr/bin/env bash
# bash tools/deploy.sh <folder with the published app>
# Used by .github/workflows/deploy.yml. It also works on the Mac, if GitHub Actions cannot push:
#   dotnet publish src/Ltx/Ltx.csproj -c Release -o out -p:UseAppHost=false && bash tools/deploy.sh out
#
# Plesk copies the branch "main" to the server. Windows cannot overwrite the DLLs of a running
# app, so every release gets its own folder. The first push only adds that folder. The second
# push changes web.config, which makes IIS restart the app from the new folder. If the release
# does not start, the reason is printed here and web.config goes back to what it was.
set -euo pipefail
published="$(cd "$1" && pwd)"
root="$(cd "$(dirname "$0")/.." && pwd)"
address="https://ltx.keremaktas.tr"
cd "$root"
id="$(date -u +%Y%m%d%H%M%S)-$(git rev-parse --short=7 HEAD)"
site="$(mktemp -d)/site"

as_robot() {
  git -c user.name="github-actions[bot]" \
    -c user.email="41898282+github-actions[bot]@users.noreply.github.com" "$@"
}
push() { git push -q origin HEAD:refs/heads/main; }

depth=""
if [ -n "${GITHUB_ACTIONS:-}" ]; then depth="--depth=1"; fi
# shellcheck disable=SC2086
git fetch $depth origin "+refs/heads/main:refs/remotes/origin/main"
git worktree add --detach "$site" origin/main
trap 'git -C "$root" worktree remove --force "$site" || true' EXIT
cd "$site"

running="$(sed -n 's/.*releases\\\([0-9a-f-]*\)\\Ltx\.dll.*/\1/p' web.config)"
mkdir -p "releases/$id"
cp -R "$published/." "releases/$id/"
if [ -d "releases/$id/runtimes" ]; then
  find "releases/$id/runtimes" -mindepth 1 -maxdepth 1 ! -name 'win*' -exec rm -rf {} +
  rm -rf "releases/$id/runtimes/win-arm" "releases/$id/runtimes/win-arm64"
fi
# Keep the new release, the running one and the newest other one.
others=0
for old in $(ls -1 releases | sort -r); do
  if [ "$old" = "$id" ] || [ "$old" = "$running" ]; then continue; fi
  others=$((others + 1))
  if [ "$others" -gt 1 ]; then rm -rf "releases/$old"; fi
done
cp "$root/hosting/README.md" README.md
git add -A -f
as_robot commit -qm "Add release $id"
push

sleep 60 # Plesk copies within about 10 seconds
sed "s/__RELEASE__/$id/" "$root/hosting/web.config" > web.config
grep -q "$id" web.config
rm -f index.html # only the placeholder from before the first release
git add -A -f
as_robot commit -qm "Start release $id"
push

started=no
for _ in $(seq 1 30); do
  sleep 5
  answer="$(curl -sL -m 10 "$address/api/health" || true)"
  if [[ "$answer" == *"\"version\":\"$id\""* && "$answer" == *'"state":"ok"'* ]]; then
    started=yes
    break
  fi
done

if [ "$started" = yes ]; then
  reachable=no
  for path in App_Data/ltx-data.txt App_Data/ltx/ltx.db; do
    code="$(curl -s -m 10 --retry 3 -o /dev/null -w '%{http_code}' "$address/$path" || true)"
    if [ "$code" != 404 ]; then
      echo "::error::/$path answered $code instead of 404."
      reachable=yes
    fi
  done
  if [ "$reachable" = no ]; then
    echo "Release $id is running."
    exit 0
  fi
else
  echo "::error::Release $id did not start. The answer of /api/health:"
  # The page of IIS names an error number such as 500.31, the app names the failed step.
  { curl -sL -m 10 -w '\nHTTP status %{http_code}\n' "$address/api/health" 2>&1 \
    | tr '\r\n' '  ' | sed -e 's/<style.*<\/style>//' -e 's/<[^>]*>/ /g' | tr -s ' ' | cut -c 1-3000; } || true
  echo
fi

echo "Going back to the state before this release."
as_robot revert --no-edit HEAD
push
exit 1
