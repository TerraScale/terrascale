#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
dotnet build "$root/Transport.csproj" -c Release >&2
runtime="$(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" && $2 ~ /^11[.]/ {gsub(/\[|\]/,"",$3); print $3"/../../dotnet"; exit}')"
for profile in local wan loss; do
  sudo -n unshare --net bash -eu -c '
    ip link set lo mtu 1500 up
    /usr/sbin/ethtool -K lo tso off gso off gro off >&2
    case "$1" in
      wan) /usr/sbin/tc qdisc add dev lo root netem delay 30ms ;;
      loss) /usr/sbin/tc qdisc add dev lo root netem delay 30ms loss random 1% seed 75 ;;
    esac
    shift
    exec setpriv --reuid="$SUDO_UID" --regid="$SUDO_GID" --init-groups env DOTNET_TieredCompilation=0 DOTNET_PROCESSOR_COUNT=3 "$@"
  ' bash "$profile" "$runtime" "$root/bin/Release/net11.0/Transport.dll" "$@" | sed -u "s/^{/{\"profile\":\"$profile\",/"
done
