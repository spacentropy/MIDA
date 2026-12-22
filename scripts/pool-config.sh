#!/usr/bin/env bash
config="$(dirname "${BASH_SOURCE[0]}")/../.env"
project=${PROJECT:-}
if [[ -z $project && -f $config ]]; then
  project=$(sed -n 's/^PROJECT=//p' "$config")
fi
if [[ ! $project =~ ^[a-z][a-z0-9-]*[a-z0-9]$ ]]; then
  echo "Set PROJECT in .env or the environment." >&2
  exit 1
fi
region=${REGION:-}
if [[ -z $region && -f $config ]]; then
  region=$(sed -n 's/^REGION=//p' "$config")
fi
if [[ ! $region =~ ^[a-z]+-[a-z]+[0-9]+$ ]]; then
  echo "Set REGION in .env or the environment." >&2
  exit 1
fi
