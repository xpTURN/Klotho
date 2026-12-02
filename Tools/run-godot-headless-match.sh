#!/usr/bin/env bash
#
# run-godot-headless-match.sh — real-UDP P2P matches in headless Godot (.NET) processes
#
# Runs two self-checking Godot projects from a copy of the repository and judges them by exit code and
# log lines. Neither needs a window or an editor import.
#
#   netcheck  Samples/GodotNetCheck — host and guest in one process over LiteNetLib loopback, built from
#             the package sources (ProjectReference). 300 ticks, both peers' state hash compared every
#             tick. Its CountdownDurationMs is 0, so it does not go through a countdown.
#   p2p       Samples/GodotP2pSample — `-- host` and `-- join` as two processes, built against the
#             deployed addon DLLs (addons/klotho/lib — run deploy-addon-to-samples.sh first when the
#             runtime changed). 3 s countdown, then 60 ticks.
#
# A check passes when every process exits 0, prints its pass line, and no log line contains `Dropped` or
# `— disconnect`: the first-drop warnings of the P2P host's inbound guards and of its future-tick window all
# start with the first, and the warning of a host guard that disconnects a guest ends with the second. An
# honest match drops and disconnects nothing, so a guard that turns on an honest peer either stalls the
# match (no pass line) or logs one of those warnings. The absence of the warnings does not prove a message
# was processed. An honest match never desyncs, so the desync probe is not exercised here.
#
# The projects are copied to a temporary directory first. A Godot editor whose version differs from the
# projects' Godot.NET.Sdk can rewrite the csproj when it imports a project, and the build writes .godot/
# and obj/ next to the sources. The copy is never imported, so Godot warns that the uids in Main.tscn are
# unknown and loads the scripts by path — expected and harmless. Godot and the P2P sample's file logger
# also write under Godot's user data directory (app_userdata/<project>/).
#
# Usage:
#   Tools/run-godot-headless-match.sh                # both checks, working tree
#   Tools/run-godot-headless-match.sh netcheck       # one check: netcheck | p2p | all (default)
#   Tools/run-godot-headless-match.sh --rev HEAD     # a commit (git archive) instead of the working tree
#   Tools/run-godot-headless-match.sh --keep         # keep the temporary copy
#   Tools/run-godot-headless-match.sh -h | --help
#
# Environment variables:
#   GODOT_PATH     Godot .NET (mono) executable (default: /Applications/Godot_mono.app/Contents/MacOS/Godot,
#                  then `godot` on PATH)
#   GODOT_TIMEOUT  Limit of each check in seconds (default: 120)
#
# Logs go to Logs/godot-headless/ (gitignored, cleared on start). Both checks listen on port 7777, so they
# run one after the other, and the script is not safe to run twice concurrently.
#
# Exit code: 0 when every selected check passes, 1 when one fails, 2 on a usage or setup error.

set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
LOG_DIR="${REPO_ROOT}/Logs/godot-headless"
LIMIT="${GODOT_TIMEOUT:-120}"

# Everything the two projects reach through relative paths.
COPY_PATHS=(
  "com.xpturn.klotho"
  "Samples/Brawler/Assets/Tests/DeterminismVerification"
  "Samples/GodotNetCheck"
  "Samples/GodotP2pSample"
  "Samples/IdentityP2pRef"
)

WHICH="all"
REV=""
KEEP=0
while [ $# -gt 0 ]; do
  case "$1" in
    netcheck|p2p|all) WHICH="$1" ;;
    --rev)
      shift
      [ $# -gt 0 ] || { echo "--rev needs a revision" >&2; exit 2; }
      REV="$1" ;;
    --keep) KEEP=1 ;;
    -h|--help) sed -n '3,/^$/p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "unknown argument: $1 (see --help)" >&2; exit 2 ;;
  esac
  shift
done

# ── Godot ─────────────────────────────────────────────────────────────────────
GODOT="${GODOT_PATH:-}"
if [ -z "$GODOT" ]; then
  if [ -x /Applications/Godot_mono.app/Contents/MacOS/Godot ]; then
    GODOT=/Applications/Godot_mono.app/Contents/MacOS/Godot
  else
    GODOT="$(command -v godot || true)"
  fi
fi
if [ -z "$GODOT" ] || [ ! -x "$GODOT" ]; then
  echo "Godot .NET executable not found — set GODOT_PATH" >&2
  exit 2
fi
GODOT_VERSION="$("$GODOT" --version 2>/dev/null | tail -1)"
case "$GODOT_VERSION" in
  *mono*) ;;
  *) echo "not a Godot .NET (mono) build: $GODOT ($GODOT_VERSION)" >&2; exit 2 ;;
esac

# ── Copy ──────────────────────────────────────────────────────────────────────
# A path with `//` (TMPDIR ends in `/` on macOS) or a symlink in it keeps the Godot source generator from
# placing the sources under the project directory: the assembly then has no script paths, and Godot
# cannot instantiate any C# script.
TMP_ROOT="${TMPDIR:-/tmp}"
WORK="$(mktemp -d "${TMP_ROOT%/}/klotho-godot-headless.XXXXXX")"
WORK="$(cd "$WORK" && pwd -P)"
cleanup() {
  if [ "$KEEP" = 1 ]; then echo "kept: $WORK"; else rm -rf "$WORK"; fi
}
trap cleanup EXIT

if [ -n "$REV" ]; then
  if ! git -C "$REPO_ROOT" rev-parse --verify --quiet "${REV}^{commit}" >/dev/null; then
    echo "not a commit: $REV" >&2
    exit 2
  fi
  # git archive takes paths from the repository root, which may sit above this directory.
  TOPLEVEL="$(git -C "$REPO_ROOT" rev-parse --show-toplevel)"
  PREFIX="$(git -C "$REPO_ROOT" rev-parse --show-prefix)"
  ARCHIVE_PATHS=()
  for p in "${COPY_PATHS[@]}"; do ARCHIVE_PATHS+=("${PREFIX}${p}"); done
  if ! (cd "$TOPLEVEL" && git archive "$REV" "${ARCHIVE_PATHS[@]}") | tar -x -C "$WORK"; then
    echo "git archive $REV failed" >&2
    exit 2
  fi
  SRC="$WORK/${PREFIX%/}"
  SOURCE_LABEL="$REV ($(git -C "$REPO_ROOT" rev-parse --short "${REV}^{commit}"))"
else
  for p in "${COPY_PATHS[@]}"; do
    mkdir -p "$WORK/$p"
    if ! rsync -a --exclude .godot/ --exclude obj/ --exclude bin/ "$REPO_ROOT/$p/" "$WORK/$p/"; then
      echo "copy of $p failed" >&2
      exit 2
    fi
  done
  SRC="$WORK"
  SOURCE_LABEL="working tree"
fi

rm -rf "$LOG_DIR"
mkdir -p "$LOG_DIR"
echo "==> godot $GODOT_VERSION · source: $SOURCE_LABEL · logs: ${LOG_DIR#$REPO_ROOT/}/"

# ── Helpers ───────────────────────────────────────────────────────────────────
build() {  # <project dir> <csproj>
  local log
  log="$LOG_DIR/build-$(basename "$2" .csproj).log"
  if dotnet build "$1/$2" -c Debug -nologo >"$log" 2>&1; then
    echo "    build: $(grep -E '^ +[0-9]+ Warning\(s\)' "$log" | tr -s ' ' | sed 's/^ //') · $(grep -E '^ +[0-9]+ Error\(s\)' "$log" | tr -s ' ' | sed 's/^ //')"
    return 0
  fi
  echo "    build FAILED — ${log#$REPO_ROOT/}"
  return 1
}

# 0 when every pid has exited within LIMIT seconds; otherwise kills the survivors and returns 1.
wait_limit() {
  local i p alive
  for ((i = 0; i < LIMIT; i++)); do
    alive=0
    for p in "$@"; do kill -0 "$p" 2>/dev/null && alive=1; done
    [ "$alive" = 0 ] && return 0
    sleep 1
  done
  for p in "$@"; do kill "$p" 2>/dev/null; done
  return 1
}

judge() {  # <name> <exit code> <log> <pass line>
  local name="$1" rc="$2" log="$3" pass="$4" guard seen
  guard="$(grep -c -e 'Dropped' -e '— disconnect' "$log" || true)"
  if grep -qF -- "$pass" "$log"; then seen="pass line"; else seen="no pass line"; fi
  if [ "$rc" = 0 ] && [ "$seen" = "pass line" ] && [ "$guard" = 0 ]; then
    echo "    $name: PASS (exit 0 · $seen · guard warnings 0)"
    return 0
  fi
  echo "    $name: FAIL (exit $rc · $seen · guard warnings $guard) — ${log#$REPO_ROOT/}"
  return 1
}

# ── Checks ────────────────────────────────────────────────────────────────────
run_netcheck() {
  local dir="$SRC/Samples/GodotNetCheck" log="$LOG_DIR/netcheck.log" pid rc
  echo "==> netcheck — Samples/GodotNetCheck (one process · host + guest)"
  build "$dir" GodotNetCheck.csproj || return 1
  "$GODOT" --headless --path "$dir" >"$log" 2>&1 &
  pid=$!
  if ! wait_limit "$pid"; then
    wait "$pid" 2>/dev/null
    echo "    netcheck: TIMEOUT after ${LIMIT}s — ${log#$REPO_ROOT/}"
    return 1
  fi
  wait "$pid"
  rc=$?
  grep -E '^\[NetCheck\] ticks' "$log" | sed 's/^/      /'
  judge netcheck "$rc" "$log" "=== NETCHECK PASSED"
}

run_p2p() {
  local dir="$SRC/Samples/GodotP2pSample" hlog="$LOG_DIR/p2p-host.log" jlog="$LOG_DIR/p2p-join.log"
  local hpid jpid hrc jrc i fail=0
  echo "==> p2p — Samples/GodotP2pSample (two processes · -- host / -- join)"
  build "$dir" GodotP2pSample.csproj || return 1
  "$GODOT" --headless --path "$dir" -- host >"$hlog" 2>&1 &
  hpid=$!
  # The guest does not retry a refused join, so it starts once the host listens.
  for ((i = 0; i < LIMIT; i++)); do
    grep -q 'Server listening' "$hlog" 2>/dev/null && break
    kill -0 "$hpid" 2>/dev/null || break
    sleep 1
  done
  if ! grep -q 'Server listening' "$hlog" 2>/dev/null; then
    kill "$hpid" 2>/dev/null
    wait "$hpid" 2>/dev/null
    echo "    host: did not start listening — ${hlog#$REPO_ROOT/}"
    return 1
  fi
  "$GODOT" --headless --path "$dir" -- join >"$jlog" 2>&1 &
  jpid=$!
  if ! wait_limit "$hpid" "$jpid"; then
    wait "$hpid" 2>/dev/null
    wait "$jpid" 2>/dev/null
    echo "    p2p: TIMEOUT after ${LIMIT}s — ${hlog#$REPO_ROOT/} · ${jlog#$REPO_ROOT/}"
    return 1
  fi
  wait "$hpid"
  hrc=$?
  wait "$jpid"
  jrc=$?
  grep -hE 'Session phase: (Countdown|Playing)|auto\([12]\) tick=' "$hlog" "$jlog" | sed 's/^/      /'
  judge host "$hrc" "$hlog" "=== P2P STANDALONE OK" || fail=1
  judge join "$jrc" "$jlog" "=== P2P STANDALONE OK" || fail=1
  return $fail
}

RESULT=0
case "$WHICH" in
  netcheck) run_netcheck || RESULT=1 ;;
  p2p) run_p2p || RESULT=1 ;;
  all)
    run_netcheck || RESULT=1
    run_p2p || RESULT=1 ;;
esac

if [ "$RESULT" = 0 ]; then echo "==> PASSED"; else echo "==> FAILED"; fi
exit $RESULT
