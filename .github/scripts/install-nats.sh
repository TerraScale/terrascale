#!/usr/bin/env bash
set -euo pipefail

version=v2.11.17
sha256=ad608dd0ea8bbfa58c40e3b8f58ed67478eec26166ec49c502db8d17589b51b5
name="nats-server-$version-linux-amd64"
folder="$(mktemp -d)"
trap 'rm -rf "$folder"' EXIT

curl -fsSL --retry 3 --max-time 60 -o "$folder/nats.tar.gz" "https://github.com/nats-io/nats-server/releases/download/$version/$name.tar.gz"
echo "$sha256  $folder/nats.tar.gz" | sha256sum --check --strict
tar -xzf "$folder/nats.tar.gz" -C "$folder" "$name/nats-server"
sudo install -m 0755 "$folder/$name/nats-server" /usr/sbin/nats-server
nats-server --version
