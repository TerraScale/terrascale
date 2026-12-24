#!/usr/bin/env bash
set -euo pipefail

arch=${1:?architecture required}
if ! command -v podman >/dev/null 2>&1; then
  sudo apt-get update
  sudo apt-get install -y --no-install-recommends podman crun catatonit netavark aardvark-dns
fi
sudo sysctl -w kernel.apparmor_restrict_unprivileged_userns=0 >/dev/null 2>&1 || true
for file in /etc/subuid /etc/subgid; do
  if ! grep -q "^${USER}:" "$file" 2>/dev/null; then
    printf '%s:100000:65536\n' "$USER" | sudo tee -a "$file" >/dev/null
  fi
done
base=$(awk '$1 == "FROM" && $2 ~ /^mcr[.]microsoft[.]com\/dotnet\/aspnet:/ {print $2}' Dockerfile | sort -u)
[[ $base =~ @sha256:[0-9a-f]{64}$ ]]
podman pull --quiet --platform "linux/$arch" "$base"
