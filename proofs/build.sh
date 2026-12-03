#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
if [[ ${1:-} == --run ]]; then
  shift
  program="$1"
  shift
  exec ./build.sh proofs exec "$program" -- "$@"
fi
exec ./build.sh proofs build
