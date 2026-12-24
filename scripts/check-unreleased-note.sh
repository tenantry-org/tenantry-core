#!/usr/bin/env bash
# Checks the note at the top of README.md and docs/README.md that says they document a version not yet released. On
# master, or a branch for it, both must have it, naming the minor master works towards (MinVerMinimumMajorMinor). On
# release/X.Y, whose documentation is of the version it releases, neither may. scripts/cut-release.sh writes both.
# Usage:
#
#   scripts/check-unreleased-note.sh <branch>      the branch checked, or a pull request's base
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <branch>" >&2
  exit 2
fi
cd "$(dirname "$0")/.."

minor="$(sed -n 's:.*<MinVerMinimumMajorMinor>\(.*\)</MinVerMinimumMajorMinor>.*:\1:p' Directory.Build.props)"
failed=0
for file in README.md docs/README.md; do
  noted="$(sed -n 's/^> This branch documents Tenantry \([0-9.]*\), which is not released yet\..*/\1/p' "$file")"
  if [[ "$1" == release/* ]]; then
    [[ -z "$noted" ]] || { echo "$file says it documents an unreleased version: delete the note here" >&2; failed=1; }
  elif [[ "$noted" != "$minor" ]]; then
    echo "$file's note names Tenantry '$noted', but master works towards $minor (MinVerMinimumMajorMinor)" >&2
    failed=1
  fi
done
exit $failed
