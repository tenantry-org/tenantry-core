#!/usr/bin/env bash
# The daily audit (.github/workflows/dependency-audit.yml): fails on an advisory NuGet knows about a package this
# repository's committed versions take, in the places where a pull request only gets a warning: the samples, eng/aot-smoke
# and the scripts (AdvisoriesNotAsErrors, in Directory.Build.props), and the templates. It restores and builds nothing.
# The solution's restore covers src and the analyzers too, which fail everywhere. The tests stay warnings here as well
# (tests/Directory.Build.props). It checks everything before it fails, so that one advisory does not hide another.
# Usage:
#
#   scripts/audit-dependencies.sh [report]
#
# With a report file, writes one markdown line there for each advisory, and for each restore that failed without one.
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
report="${1:-/dev/null}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
export AdvisoriesAsErrors=true DOTNET_NOLOGO=1

findings="$work/findings"
: > "$findings"

audit() { # <name> <dotnet restore arguments>...
  local name="$1" log="$work/restore.log" advisories
  shift
  # Forced: a restore with nothing to do would not ask for new advisories
  if dotnet restore "$@" --force > "$log" 2>&1; then
    echo "ok   $name"
    return
  fi
  echo "FAIL $name" >&2
  # Only errors: a test's advisory is a warning
  grep -E 'error (NU|MSB|NETSDK|CS)[0-9]+' "$log" | sort -u | sed 's/^/     /' >&2 || cat "$log" >&2
  advisories="$(sed -nE "s/.*error NU190[1-4]: .*Package '([^']+)' ([^ ]+) has a known ([a-z]+) severity vulnerability, (https:[^ ]+).*/- \`\1\` \2 (\3): \4/p" "$log" | sort -u)"
  if [[ -n "$advisories" ]]; then
    sed "s|\$|, in $name|" <<<"$advisories" >> "$findings"
  fi
  others="$(grep -E 'error [A-Z]+[0-9]+' "$log" | grep -vE 'error NU190[1-4]' || true)"
  if [[ -z "$advisories" || -n "$others" ]]; then
    echo "- The restore of $name failed for another reason: see the run's log" >> "$findings"
  fi
}

cd "$repo"
audit "the solution" Tenantry.slnx --locked-mode
audit "eng/aot-smoke" eng/aot-smoke/AotSmoke.csproj
for script in scripts/*.cs; do
  audit "$script" "$script"
done

# The templates' projects as an application gets them, outside the repository, but without their Tenantry packages, whose
# dependencies src's restore covers
for project in templates/content/*/*.csproj templates/content/*/*/*.csproj; do
  copy="$work/$(basename "$project" .csproj)"
  mkdir "$copy"
  cp nuget.config global.json "$copy/"
  grep -v 'Include="Tenantry\.\|<ProjectReference' "$project" > "$copy/$(basename "$project")"
  audit "$project" "$copy/$(basename "$project")" -p:TreatWarningsAsErrors=true
done

cp "$findings" "$report"
if [[ -s "$findings" ]]; then
  echo "Raise each package an advisory names (CONTRIBUTING.md)." >&2
  exit 1
fi
echo "No known vulnerability in the committed versions."
