#!/usr/bin/env bash
# The tag of the next automatic release for commit $1 (release.yml): prints "tag=v<upstream>-acg.<n+1>", counting from
# the newest v<upstream>-acg.<n> tag. Prints nothing when the commit needs no release:
# - it is in a release already (the newest tag's commit or one before it, e.g. tagged by hand)
# - since that release only files outside the server changed: workflows, docs, the relay kit, *.md
set -euo pipefail
sha=$1
latest=$(git tag --list 'v*-acg.*' | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+-acg\.[0-9]+$' | sort -V | tail -n 1 || true)
if [ -z "$latest" ]; then
  echo "no v<upstream>-acg.<n> tag to count from" >&2
  exit 1
fi
if git merge-base --is-ancestor "$sha" "$latest"; then
  echo "$sha is in $latest already" >&2
  exit 0
fi
changed=$(git diff --name-only "$latest" "$sha" | grep -vE '^(\.github/|docs/|deploy/relay/)|\.md$' || true)
if [ -z "$changed" ]; then
  echo "since $latest only workflows, docs or the relay kit changed" >&2
  exit 0
fi
echo "tag=${latest%-acg.*}-acg.$((${latest##*-acg.} + 1))"
