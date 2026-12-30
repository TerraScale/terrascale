#!/usr/bin/env bash
set -euo pipefail

cd "${1:?publish root required}"
test -x out/TerraScale.Server
test -x out/fn/ts-fn-runner
test -s out/fn/ts-fn-runner.dll
for file in TerraScale.Server.dll TerraScale.dll libe_sqlite3.so libsodium.so libwasmtime.so; do
  test -s "out/$file"
done
find out -type f -print0 | LC_ALL=C sort -z | xargs -0 sha256sum | sha256sum | cut -c1-32 > build-id
mv build-id out/build-id
chmod -R u=rwX,go=rX out
mkdir data deps
for file in out/*.so out/*.dll; do
  case "${file##*/}" in
    TerraScale.dll|TerraScale.*) continue ;;
  esac
  mv "$file" deps/
done
test -s /usr/share/zoneinfo/America/Sao_Paulo
mkdir deps/zoneinfo
tar -C /usr/share/zoneinfo -ch --exclude=./posix --exclude=./right --exclude=./localtime --exclude=./posixrules . | tar -C deps/zoneinfo -x --no-same-owner
chmod -R u=rwX,go=rX deps/zoneinfo
find deps data -exec touch -d @0 {} +
