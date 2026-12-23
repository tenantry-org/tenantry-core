#!/usr/bin/env bash
# Says whether HEAD needs a prerelease of its own: whether anything that reaches a package, or a file Tenantry Pro copies
# (eng/common/shared-files.txt), changed since <base>, the commit the newest prerelease was built from. ci.yml's
# prerelease job runs it for each push to master, so a change to the docs, tests, samples or workflows alone publishes
# nothing. From that commit, not the push's previous one: a push whose run failed published nothing, so its changes
# count with the next.
#
# By file, so a new file outside src/ and analyzers/ that reaches a package belongs in the list below. A build file here
# may hold a change only the tests see; that publishes too.
#
# Prints publish=true or false, and shared=true or false (whether a shared file changed), for GITHUB_OUTPUT; what
# decided it goes to stderr. With no base, or one this clone does not have, both are true.
#
# Usage: scripts/prerelease-changes.sh [<base>]
set -euo pipefail
cd "$(dirname "$0")/.."

packaged='^((src|analyzers)/|(Directory\.Build\.(props|targets)|Directory\.Packages\.props|LICENSE|eng/package-readme\.md)$)'

base="${1:-}"
if [[ -z "$base" ]] || ! git merge-base --is-ancestor "$base" HEAD 2> /dev/null; then
  echo "::warning::No earlier prerelease to compare with (${base:-its commit is not known}), so this commit counts as" \
    "changing the packages and the files Tenantry Pro copies." >&2
  printf 'publish=true\nshared=true\n'
  exit 0
fi

# A renamed file counts under both its names
changed="$(git diff --name-only --no-renames "$base" HEAD)"
in_packages="$(grep -E "$packaged" <<<"$changed" || true)"
in_pro="$(grep -Fx -f <(sed '/^#/d;/^$/d' eng/common/shared-files.txt) <<<"$changed" || true)"

if [[ -n "$in_packages" ]]; then
  printf 'Changed since %s, and part of the packages or their build:\n%s\n' "$base" "$in_packages" >&2
fi
if [[ -n "$in_pro" ]]; then
  printf 'Changed since %s, and copied by Tenantry Pro:\n%s\n' "$base" "$in_pro" >&2
fi
echo "publish=$([[ -n "$in_packages$in_pro" ]] && echo true || echo false)"
echo "shared=$([[ -n "$in_pro" ]] && echo true || echo false)"
