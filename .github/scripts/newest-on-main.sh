#!/usr/bin/env bash
set -euo pipefail

task=${1:?what depends on the newest commit is required}
commit=${GITHUB_SHA:?GITHUB_SHA is required}
output=${GITHUB_OUTPUT:-/dev/null}
summary=${GITHUB_STEP_SUMMARY:-/dev/null}

newest=
for attempt in {1..5}; do
  if (( attempt > 1 )); then
    echo "main could not be read from GitHub; trying again"
    sleep $((attempt * 2))
  fi
  newest=$(timeout 20 git ls-remote --exit-code origin refs/heads/main | cut -f 1) || newest=
  if [[ $newest =~ ^[0-9a-f]{40}$ ]]; then
    break
  fi
  newest=
done
if [[ -z $newest ]]; then
  echo "::error title=Newest commit unknown::main could not be read from GitHub, so this run did not ${task}. Run the job again." >&2
  exit 1
fi

if [[ $newest == "$commit" ]]; then
  echo "newest=true" >> "$output"
  echo "${commit} is the newest commit of main."
elif [[ ${ON_PURPOSE:-false} == true && ${GITHUB_RUN_ATTEMPT:-1} == 1 ]]; then
  echo "newest=true" >> "$output"
  echo "::warning title=Older commit on purpose::This manual run was started to ${task} for ${commit} even though main is at ${newest}."
else
  echo "newest=false" >> "$output"
  message="This run did not ${task}: it belongs to ${commit}, and main is already at ${newest}. The run of the newest commit takes care of it. To put an older version live on purpose, use ts-orch rollback or ts-orch deploy."
  echo "::notice title=Not the newest commit::${message}"
  printf '\n### Not the newest commit\n\n%s\n' "$message" >> "$summary"
fi
