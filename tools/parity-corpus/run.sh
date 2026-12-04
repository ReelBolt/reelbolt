#!/usr/bin/env bash
# Usage: tools/parity-corpus/run.sh <facts-dir> <out-dir>
#        tools/parity-corpus/run.sh --report <edition-dir>
#        tools/parity-corpus/run.sh --videos <compile.mp4> <shadow.mp4> <out-dir> [run-id]
# The --videos mode measures both films with the engine's ffmpeg helpers and writes <run>.compile.json, <run>.shadow.json, <run>.parity.md.
# Reads <run>.compile.json / <run>.shadow.json pairs and writes <run>.parity.md. Offline: starts no run.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
if [ "${1:-}" = "--report" ]; then
  # <edition-dir> holds <edition>.compile.mp4 + <edition>.render.mp4 (and optionally .plan.json, .config.json, .drops.json, .render.quality.json).
  # Writes <edition>.report.json and <edition>.report.md next to them and prints the report. A measurement report only: nothing is decided or switched.
  PARITY_REPORT_DIR="$(cd "${2:?edition dir}" && pwd)" \
    timeout "${PARITY_TIMEOUT:-1h}" dotnet test "$root/inference/tests/ReelBolt.WorkflowEngine.Tests" --filter "FullyQualifiedName~ParityCheckMeasurerTests.Operator_run" --logger "console;verbosity=detailed"
  exit 0
fi
if [ "${1:-}" = "--videos" ]; then
  compile_video="$(readlink -f "${2:?compile video}")"
  shadow_video="$(readlink -f "${3:?shadow video}")"
  mkdir -p "${4:?out dir}"
  PARITY_COMPILE_VIDEO="$compile_video" PARITY_SHADOW_VIDEO="$shadow_video" PARITY_OUT_DIR="$(cd "$4" && pwd)" PARITY_RUN_ID="${5:-run}" PARITY_FEATURES="${PARITY_FEATURES:-}" \
    timeout "${PARITY_TIMEOUT:-1h}" dotnet test "$root/inference/tests/ReelBolt.WorkflowEngine.Tests" --filter "FullyQualifiedName~ParityFactMeasurerTests.Operator_run"
  exit 0
fi
facts_dir="${1:?facts dir}"
out_dir="${2:?out dir}"
mkdir -p "$out_dir"
PARITY_FACTS_DIR="$(cd "$facts_dir" && pwd)" PARITY_OUT_DIR="$(cd "$out_dir" && pwd)" \
  timeout "${PARITY_TIMEOUT:-1h}" dotnet test "$root/inference/tests/ReelBolt.WorkflowEngine.Tests" --filter "FullyQualifiedName~ParityCorpusRunnerTests"
