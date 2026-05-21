#!/usr/bin/env bash
# Run after every library or benchmark harness change (tests + macro tail/baseline).
# Optional: VERIFY_QUICK=1 uses 500k logs; VERIFY_TOTAL_LOGS / VERIFY_THREADS override defaults.
# VERIFY_APPEND_LOG=path appends a timestamped comparison snapshot (path relative to repo root ok).
# Requires a normal local shell — locked-down environments may fail MSBuild IPC (named pipes).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

THREADS="${VERIFY_THREADS:-8}"
if [[ -n "${VERIFY_QUICK:-}" ]]; then
  TOTAL_LOGS="${VERIFY_TOTAL_LOGS:-500000}"
else
  TOTAL_LOGS="${VERIFY_TOTAL_LOGS:-8000000}"
fi

QUICK_TAG="${VERIFY_QUICK:+VERIFY_QUICK=1 }THREADS=${THREADS} TOTAL_LOGS=${TOTAL_LOGS}"

HARNESS_LINES="$(mktemp)"
trap 'rm -f "$HARNESS_LINES"' EXIT

comparison_block() {
  echo ""
  echo "=== Comparison snapshot (${QUICK_TAG}) — diff vs prior run same flags ==="
  grep -E '^(scenario=|elapsedMs=|allocatedBytesTotal|gcCollections)' "$HARNESS_LINES" || true
  echo "=== Primary signals (same hardware): tail bytes/log + GC gens; throughput is noisy ==="
}

append_if_requested() {
  [[ -z "${VERIFY_APPEND_LOG:-}" ]] && return 0
  local path="$VERIFY_APPEND_LOG"
  if [[ "$path" != /* ]]; then path="$ROOT/$path"; fi
  {
    echo ""
    echo "# $(date -u +"%Y-%m-%dT%H:%M:%SZ")  ${QUICK_TAG}"
    grep -E '^(scenario=|elapsedMs=|allocatedBytesTotal|gcCollections)' "$HARNESS_LINES" || true
    echo ""
  } >>"$path"
  echo "(Appended comparison snapshot to ${path})"
}

echo "==> dotnet test -c Release ($ROOT)"
dotnet test -c Release

BENCH="$ROOT/benchmarks/OtelTailLogs.Benchmarks"

echo ""
echo "==> macro harness: tail (threads=$THREADS total-logs=$TOTAL_LOGS noop --gc-start)"
dotnet run -c Release --project "$BENCH" -- \
  --scenario tail \
  --threads "$THREADS" \
  --total-logs "$TOTAL_LOGS" \
  --export noop \
  --gc-start 2>&1 | tee -a "$HARNESS_LINES"

echo ""
echo "==> macro harness: baseline (same flags)"
dotnet run -c Release --project "$BENCH" -- \
  --scenario baseline \
  --threads "$THREADS" \
  --total-logs "$TOTAL_LOGS" \
  --export noop \
  --gc-start 2>&1 | tee -a "$HARNESS_LINES"

comparison_block
append_if_requested

echo ""
echo "Done. Paste snapshots into docs/benchmark-results/ or VERIFY_APPEND_LOG=... to accumulate."
