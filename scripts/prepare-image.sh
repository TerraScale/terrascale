#!/usr/bin/env bash
set -euo pipefail

cd "${1:?publish root required}"
test -x out/terrascale
for file in terrascale.dll TerraScale.Sdk.dll TerraScale.Sdk.Core.dll libe_sqlite3.so libsodium.so libwasmtime.so wwwroot/apps.css; do
  test -s "out/$file"
done
chmod -R u=rwX,go=rX out
mkdir data deps
for file in out/*.so out/*.dll; do
  case "${file##*/}" in
    TerraScale.*|terrascale.dll) continue ;;
  esac
  mv "$file" deps/
done
touch -d @0 deps/* deps data
