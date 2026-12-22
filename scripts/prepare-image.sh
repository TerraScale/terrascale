#!/usr/bin/env bash
set -euo pipefail

cd "${1:?publish root required}"
test -x out/TerraScale.Server
for file in TerraScale.Server.dll TerraScale.dll libe_sqlite3.so libsodium.so libwasmtime.so wwwroot/apps.css; do
  test -s "out/$file"
done
chmod -R u=rwX,go=rX out
mkdir data deps
for file in out/*.so out/*.dll; do
  case "${file##*/}" in
    TerraScale.dll|TerraScale.*) continue ;;
  esac
  mv "$file" deps/
done
touch -d @0 deps/* deps data
