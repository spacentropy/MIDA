#!/usr/bin/env bash
# Runs one command on the Cloud Build private pool through cloudbuild.yaml, streams its log and copies its TestResults
# back. Fails unless the build succeeded. scripts/pool-setup.sh provisions the pool, and .github/actions/pool runs this.
# Usage: scripts/pool.sh [COMMAND] [TIMEOUT]
set +x
set -euo pipefail
cd "$(dirname "$0")/.."

if (( $# > 2 )); then
  echo "Usage: scripts/pool.sh [COMMAND] [TIMEOUT]" >&2
  exit 1
fi
source scripts/pool-config.sh
run=${1:-dotnet test --project tests/Mida.Tests -f net11.0}
# A mida test scenario at 1024 projects runs seven builds and the tests after most of them; 900 s was set for builds alone.
timeout=${2:-1800s}
where=(--project "$project" --region "$region")

# A .gcloudignore would override .gitignore.
if ! upload=$(gcloud meta list-files-for-upload 2>/dev/null); then
  echo "Could not check the pool upload." >&2
  exit 1
fi
if [[ $upload == *gha-creds* || $upload =~ (^|[[:space:]/])\.[Ee][Nn][Vv]([.[:space:]]|$) ]]; then
  echo "Refusing to upload a credentials or environment file." >&2
  exit 1
fi

# ^~~^ makes ~~ the separator between substitutions, so a command may contain commas.
if ! id=$(gcloud builds submit "${where[@]}" --async --format 'value(id)' --timeout "$timeout" \
  --worker-pool "projects/$project/locations/$region/workerPools/mida-8" \
  --service-account "projects/$project/serviceAccounts/mida-build@$project.iam.gserviceaccount.com" \
  --gcs-source-staging-dir "gs://$project-mida-builds/source" --gcs-log-dir "gs://$project-mida-builds/logs" \
  --substitutions "^~~^_RUN=$run" . 2>/dev/null); then
  echo "Pool submission failed." >&2
  exit 1
fi

chunk=$(mktemp)
trap 'rm -f "$chunk"' EXIT
# A cancelled job or Ctrl-C cancels the build, which would otherwise run on until its timeout.
trap 'gcloud builds cancel "$id" "${where[@]}" > /dev/null 2>&1 || true; exit 130' INT TERM

# Not gcloud builds log --stream: it asks for the build every second, and 14 jobs at once passed the project's 600
# requests a minute. Here the status is read every 30 s, and the log from the bucket, which has no such quota.
log="gs://$project-mida-builds/logs/log-$id.txt"
offset=0
partial=
while true; do
  # Read before the log, so the last pass prints what the build wrote before it ended. A failed read waits and retries.
  status=$(gcloud builds describe "$id" "${where[@]}" --format 'value(status)' 2> /dev/null || echo STATUS_UNKNOWN)
  # Fails until the log exists and when nothing is new.
  if gcloud storage cat --range "$offset-" "$log" > "$chunk" 2> /dev/null; then
    # A range can end halfway through a project ID.
    while IFS= read -r line; do
      line=$partial$line
      line=${line//$project/[redacted]}
      printf '%s\n' "${line//$region/[redacted]}"
      partial=
    done < "$chunk"
    partial+=$line
    offset=$((offset + $(wc -c < "$chunk")))
  fi
  case $status in
    PENDING | QUEUED | WORKING | STATUS_UNKNOWN) sleep 30 & wait $! ;;
    *) break ;;
  esac
done
if [[ -n $partial ]]; then
  partial=${partial//$project/[redacted]}
  printf '%s\n' "${partial//$region/[redacted]}"
fi

# Absent when the build failed before its tests, and gcloud's error then would only confuse.
gcloud storage cp -r "gs://$project-mida-builds/results/$id/TestResults" . > /dev/null 2>&1 || true
echo "Build $status"
[ "$status" = SUCCESS ]
