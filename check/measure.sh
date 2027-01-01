#!/usr/bin/env bash
ulimit -c 0
load(){ timeout -k 5 420 bun check/load.ts "$1" p500 "$2" 20 90 2>&1 | grep -E "RESULT|ended early|rror" | cut -c1-430; }
if [ "$(cat check/count)" -lt 50 ]; then load main 0; load kept 60; df -h /mnt/bench | tail -1; exit 0; fi
for round in 1 2 3; do for case in "main 0" "main 60" "before 0" "kept 0"; do load $case; done; done
for name in main before kept main; do timeout -k 5 1500 bun check/start2.ts "$name" p500 kill 100% 30 2>&1 | grep -E "RESULT|DEAD" | cut -c1-300; done
for case in "main 0" "main 60" "kept 0" "kept 60"; do echo "rests higher:"; LIM=2700 load $case; done
for name in main kept; do timeout -k 5 420 bun check/wake.ts "$name" 2>&1 | grep -E "RESULT|rror" | cut -c1-240; done
df -h /mnt/bench | tail -1
