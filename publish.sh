#!/bin/sh
# Makes one self-contained program per system in dist/. Nothing needs to be installed where it runs.
set -e
cd "$(dirname "$0")"
for r in ${*:-win-x64 linux-x64}; do
  dotnet publish src/App/App.csproj -c Release -r "$r" --self-contained -o "dist/$r" -v q
done
