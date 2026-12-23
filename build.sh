#!/bin/bash
# Linux/macOS: builds dist/Glide-Setup-0.01.exe. Needs the .NET 10 SDK and nsis.
set -euo pipefail
cd "$(dirname "$0")"
rm -rf build/app; mkdir -p build dist
dotnet publish src/Glide -c Release -o build/app
makensis -V2 -DSRC="$PWD/build/app" -DOUT="$PWD/dist/Glide-Setup-0.01.exe" installer/glide.nsi
