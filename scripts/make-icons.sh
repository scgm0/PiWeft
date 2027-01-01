#!/usr/bin/env bash
# Regenerate the PiWeft application icon assets from piweft.svg.
#
# Only needed when the icon changes; the generated files are committed.
# Requires rsvg-convert (librsvg) and ImageMagick (magick) on PATH.
#
# Kept in the repo:
#   piweft.ico             Windows exe icon and Window.Icon
#   png/piweft-1024.png    full-bleed 1024 master
#   png/piweft-mac-1024.png macOS iconset source: Big Sur safe area (824 content centred in 1024 transparent canvas)
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
dir="$root/src/PiWeft.Desktop/Resources/appicon"
svg="$dir/piweft.svg"

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

for size in 16 24 32 48 64 128 256 512 1024; do
  rsvg-convert -w "$size" -h "$size" "$svg" -o "$tmp/piweft-$size.png"
done

mkdir -p "$dir/png"
cp "$tmp/piweft-1024.png" "$dir/png/"

# macOS 图标规范：1024 画布上主体 824 居中，四周留透明边距；满画布在 Dock 里会显得过大。
magick "$tmp/piweft-1024.png" -resize 824x824 -background none -gravity center -extent 1024x1024 "$dir/png/piweft-mac-1024.png"

# ICO caps at 256; keep small-to-large order, which is what Windows expects.
magick "$tmp"/piweft-{16,24,32,48,64,128,256}.png "$dir/piweft.ico"

echo "wrote $dir/piweft.ico, png/piweft-1024.png and png/piweft-mac-1024.png"
