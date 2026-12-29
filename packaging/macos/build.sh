#!/bin/bash
# Builds a Mac disk image into dist/. Runs on a Mac and needs the .NET 10 SDK.
# Usage: build.sh arm64 (Apple silicon) or build.sh x64 (Intel)
set -euo pipefail
arch="$1"
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/src/customVNC.csproj")"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
app="$work/image/customVNC.app"
mkdir -p "$app/Contents/Resources" "$work/icon.iconset" "$root/dist"

dotnet publish "$root/src" -c Release -r "osx-$arch" --self-contained -p:PublishTrimmed=true -o "$app/Contents/MacOS"
sed "s/@VERSION@/$version/" "$root/packaging/macos/Info.plist" > "$app/Contents/Info.plist"

for size in 16 32 128 256 512; do
  sips -z $size $size "$root/assets/icon.png" --out "$work/icon.iconset/icon_${size}x${size}.png" >/dev/null
  sips -z $((size * 2)) $((size * 2)) "$root/assets/icon.png" --out "$work/icon.iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$work/icon.iconset" -o "$app/Contents/Resources/icon.icns"

# "-" signs without a developer certificate. Apple silicon refuses to run code with no signature at all.
codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"
ln -s /Applications "$work/image/Applications"

# hdiutil now and then fails with "Resource busy" while macOS is still scanning the new files.
for try in 1 2 3 4 5; do
  hdiutil create -volname customVNC -srcfolder "$work/image" -ov -format UDZO "$root/dist/customVNC-$version-macos-$arch.dmg" && exit
  sleep $((try * 5))
done
exit 1
