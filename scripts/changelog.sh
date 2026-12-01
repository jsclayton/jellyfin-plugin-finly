#!/usr/bin/env bash
# Print the body of CHANGELOG.md's `## <version>` section, without its heading or the blank
# lines around it. Prints nothing when the section is missing.
#
#   scripts/changelog.sh <version: a.b.c>
set -euo pipefail

[[ $# -eq 1 ]] || { echo "usage: $0 <version>" >&2; exit 2; }
root=$(cd "$(dirname "$0")/.." && pwd)

awk -v heading="## $1" '
    $0 == heading { inside = 1; next }
    inside && /^## / { exit }
    inside { lines[++n] = $0 }
    END {
        first = 1; while (first <= n && lines[first] ~ /^[[:space:]]*$/) first++
        last = n;  while (last >= first && lines[last] ~ /^[[:space:]]*$/) last--
        for (i = first; i <= last; i++) print lines[i]
    }
' "$root/CHANGELOG.md"
