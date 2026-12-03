#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
exec ./build.sh proofs differential --count "${1:-400}" --seed "${2:-1}"
