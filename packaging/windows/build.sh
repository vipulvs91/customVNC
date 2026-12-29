#!/bin/bash
# Builds the Windows installer into dist/. Runs on Linux and needs the .NET 10 SDK and NSIS (apt install nsis).
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/src/customVNC.csproj")"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$root/dist"

dotnet publish "$root/src" -c Release -r win-x64 --self-contained -p:PublishTrimmed=true -o "$work/app"
(cd "$work/app" && find . -maxdepth 1 -type f -printf 'Delete "$INSTDIR\\%f"\n') > "$work/delete.nsh"
makensis -V2 -DROOT="$root" -DAPP="$work/app" -DVERSION="$version" -DDELETELIST="$work/delete.nsh" \
  -DOUT="$root/dist/customVNC-$version-windows-x64-setup.exe" "$root/packaging/windows/installer.nsi"
