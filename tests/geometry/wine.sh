#!/usr/bin/env bash
# Runs the offline geometry tests as a Windows program under wine, against the
# Windows build of the native library (cross-compiled with the
# x86_64-pc-windows-gnu target, which needs MinGW-w64). From the repository root:
#   tests/geometry/wine.sh
set -euo pipefail
root=$(pwd)
out=$root/tests/geometry/bin/win-x64
(cd native/raytraced-audio && cargo build --release --target x86_64-pc-windows-gnu)
dotnet publish tests/geometry -c Release -r win-x64 --self-contained -p:BuildNative=false -o "$out" >/dev/null
bin64=$(dotnet msbuild tests/geometry -getProperty:Bin64)
export WINEDEBUG=${WINEDEBUG:--all}
export GEOMETRY_TESTS_BIN64="Z:${bin64//\//\\}"
export RAYTRACED_AUDIO_NATIVE="Z:${root//\//\\}\\native\\raytraced-audio\\target\\x86_64-pc-windows-gnu\\release"
wine "$out/GeometryTests.exe"
