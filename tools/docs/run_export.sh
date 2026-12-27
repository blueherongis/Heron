#!/bin/bash
# Opens Rhino 8 on a Mac and runs export_components.py in it. Usage: run_export.sh <output folder>
# Afterwards, copy components.json to docs/_data, images to docs/assets/components and icons to docs/assets/icons.
OUT="$1"; HERE="$(cd "$(dirname "$0")" && pwd)"; RC="/Applications/Rhino 8.app/Contents/Resources/bin/rhinocode"
mkdir -p "$OUT"; rm -f "$OUT/export.log"
sed "s|__OUT__|$OUT|" "$HERE/export_components.py" > "$OUT/_run.py"
open -a "/Applications/Rhino 8.app"
for i in $(seq 30); do [ "$("$RC" list | wc -l)" -gt 1 ] && break; sleep 1; done
sleep 3; "$RC" script "$OUT/_run.py"
for i in $(seq 45); do grep -q '^DONE' "$OUT/export.log" 2>/dev/null && break; sleep 1; done
rm -f "$OUT/_run.py"; cat "$OUT/export.log"
