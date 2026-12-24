#!/usr/bin/env bash
# Follows docs/getting-started.md as a reader would, against freshly packed packages: runs the commands of its first
# step, puts its code in the files it names, starts the application, and sends the requests of its last step, each of
# which must answer with the status its comment gives. check-doc-snippets.sh only compiles the code. The .NET SDK is the
# one global.json names, as the newest is what a new reader installs. Usage:
#
#   scripts/check-getting-started.sh <package folder>
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <package folder>" >&2
  exit 2
fi

repo="$(cd "$(dirname "$0")/.." && pwd)"
packages="$(cd "$1" && pwd)"
guide="$repo/docs/getting-started.md"
work="$(mktemp -d)"
pid=""
cleanup() {
  [[ -n "$pid" ]] && kill "$pid" 2>/dev/null || true
  rm -rf "$work"
}
trap cleanup EXIT

fail() {
  local message="$1" log="${2:-}"
  echo "FAIL $message" >&2
  [[ -z "$log" ]] || sed 's/^/     /' "$log" >&2
  exit 1
}

# Each code block goes to a file: the first bash block (the setup) and the last (the requests), and each csharp block to
# the file the paragraph above it names ("In a new file, `Order.cs`"), or else to Program.cs.
awk -v out="$work" '
  /^```bash$/   { bash++; target = out "/bash-" bash; inside = 1; next }
  /^```csharp$/ { target = out "/" (file ? file : "Program.cs"); inside = 1; file = ""; next }
  /^```/        { inside = 0; next }
  inside        { print > target; next }
  { text = previous " " $0; if (match(text, /new file, `[A-Za-z]+\.cs`/)) { file = substr(text, RSTART + 11, RLENGTH - 12) } previous = $0 }
' "$guide"
for file in bash-1 bash-2 Program.cs Order.cs AppDbContext.cs; do
  [[ -s "$work/$file" ]] || fail "docs/getting-started.md has no block for $file, or this script cannot find it"
done

cat > "$work/nuget.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="Tenantry.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
XML
jq '{sdk}' "$repo/global.json" > "$work/global.json"
export NUGET_PACKAGES="$work/packages" DOTNET_NOLOGO=1

# The guide installs the newest release. These packages' version is given instead: dotnet add package picks the newest on
# any source, whatever the source mapping, and that is not these.
core=("$packages"/Tenantry.Core.[0-9]*.nupkg)
version="$(unzip -p "${core[0]}" '*.nuspec' | sed -n 's:.*<version>\(.*\)</version>.*:\1:p' | head -n 1)"
sed -i.bak "s/^dotnet add package Tenantry\.[A-Za-z]*\$/& --version $version/" "$work/bash-1"
(cd "$work" && bash -e bash-1) > "$work/log" 2>&1 || fail "the commands of step 1" "$work/log"
cp "$work/Program.cs" "$work/Order.cs" "$work/AppDbContext.cs" "$work/Orders/"
cd "$work/Orders"
dotnet build > "$work/log" 2>&1 || fail "the build" "$work/log"

dotnet run --no-build --urls http://127.0.0.1:0 > "$work/log" 2>&1 &
pid=$!
url=""
for _ in $(seq 1 240); do
  url="$(sed -n 's/.*Now listening on: \(http:[^ ]*\).*/\1/p' "$work/log" | head -n 1)"
  [[ -n "$url" ]] && break
  kill -0 "$pid" 2>/dev/null || fail "the application stopped" "$work/log"
  sleep 0.25
done
[[ -n "$url" ]] || fail "the application did not start listening" "$work/log"

# Each request with the status, or the body, its comment names; the first, which creates the order, has none.
checked=0
while IFS= read -r line; do
  [[ "$line" == curl* ]] || continue
  request="${line%%  #*}" expected="200" body="$work/body"
  case "$line" in
    *"# 4"*) expected="$(sed 's/.*# \([0-9]*\).*/\1/' <<<"$line")" ;;
    *"-X POST"*) expected="201" ;;
  esac
  status="$(bash -c "${request//http:\/\/localhost:5000/$url} -s -o '$body' -w '%{http_code}'")"
  [[ "$status" == "$expected" ]] || fail "$request answered $status, not $expected" "$work/log"
  if [[ "$line" == *"# shows the order"* ]]; then grep -q Widgets "$body" || fail "Acme does not see its order"; fi
  if [[ "$line" == *"# empty"* ]]; then [[ "$(< "$body")" == "[]" ]] || fail "Globex sees $(< "$body")"; fi
  checked=$((checked + 1))
done < "$work/bash-2"
[[ $checked -ge 6 ]] || fail "only $checked of the guide's requests were found"
echo "ok   docs/getting-started.md: its commands, its application and its $checked requests"
