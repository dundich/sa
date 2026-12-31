#!/usr/bin/env bash
set -euo pipefail

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
directory=${1:-"$here"}
mkdir -p "$directory"
cd "$directory"

verify_model() {
    printf '%s  %s\n' "$sha" "$1" | sha256sum --check
}

part=
trap 'if [[ -n "$part" ]]; then rm -f -- "$part"; fi' EXIT
while read -r file sha url; do
    if [[ -f $file ]]; then
        verify_model "$file"
        continue
    fi
    part=$(mktemp "./$file.XXXXXXXX.part")
    curl -fSL --retry 2 -o "$part" "$url"
    verify_model "$part"
    mv -n -- "$part" "$file"
    if [[ -f $part ]]; then
        verify_model "$file"
        rm -f -- "$part"
    fi
    part=
done < "$here/manifest.txt"
