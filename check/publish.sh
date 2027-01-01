#!/usr/bin/env bash
set -eu
while read -r name commit; do
  git worktree add -q --detach "/tmp/src-$name" "$commit"
  (cd "/tmp/src-$name" && dotnet publish src/TerraScale.Server/TerraScale.Server.csproj -c Release -r "linux-$(uname -m | sed 's/aarch64/arm64/; s/x86_64/x64/')" --self-contained true -p:PublishReadyToRunComposite=true -p:PublishSingleFile=false --nologo -v q -o "$BENCH/$name" | grep -E "error" || true)
  ls "$BENCH/$name/TerraScale.Server"
  git worktree remove --force "/tmp/src-$name"
done < check/versions
