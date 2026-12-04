#!/usr/bin/env bash
# Tests of next-release-tag.sh in a throwaway repository
set -euo pipefail
script=$(cd "$(dirname "$0")" && pwd)/next-release-tag.sh
repo=$(mktemp -d)
trap 'rm -rf "$repo"' EXIT
cd "$repo"
git init -q
git config user.name test
git config user.email test@example.com
commit() { mkdir -p "$(dirname "$1")"; echo "$RANDOM" >> "$1"; git add -A; git commit -qm "$1"; git rev-parse HEAD; }
expect() {
  local got
  got=$(bash "$script" "$2" 2>/dev/null)
  if [ "$got" != "$3" ]; then echo "FAIL $1: expected '$3', got '$got'"; exit 1; fi
  echo "ok   $1"
}

if bash "$script" "$(commit AssettoServer/a.cs)" 2>/dev/null; then echo 'FAIL no tag to count from: should fail'; exit 1; fi
echo 'ok   no tag to count from: fails'
first=$(git rev-parse HEAD)
git tag v0.0.54-acg.9 "$first"
expect 'tagged commit' "$first" ''
server=$(commit AssettoServer/b.cs)
expect 'server change' "$server" 'tag=v0.0.54-acg.10'
git tag v0.0.54-acg.10 "$server"
commit docs/x.md > /dev/null
commit .github/workflows/x.yml > /dev/null
commit deploy/relay/x.sh > /dev/null
readme=$(commit README.md)
expect 'only docs, workflows, relay kit, *.md' "$readme" ''
lua=$(commit AssettoServer/Server/Navi/acg_navi.lua)
expect 'a script after docs' "$lua" 'tag=v0.0.54-acg.11'
expect 'an older commit than the newest tag' "$first" ''
git tag v0.0.54-acg.11-pre1 "$lua"
expect 'a -pre tag is not counted' "$lua" 'tag=v0.0.54-acg.11'
git tag v0.0.55-acg.1 "$lua"
expect 'tagged by hand with a new upstream' "$lua" ''
next=$(commit AssettoServer/c.cs)
expect 'counts from the new upstream' "$next" 'tag=v0.0.55-acg.2'
