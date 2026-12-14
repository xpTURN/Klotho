#!/usr/bin/env bash
#
# check-godot-editor-reload.sh — the Klotho editor tools across C# reloads of a headless Godot (.NET) editor
#
# Opens a copy of a sample project in a headless editor, drives the Klotho editor plugin through the probe plugin in
# Tools/GodotEditorReloadProbe, rebuilds the C# project while the editor is open, and compares the state of the tools
# after every step. The editor sees the new assembly and reloads it by itself.
#
#   reopen   open, close, open again, Load, disable and enable the plugin — no reload
#   reload   three C# builds with the tools open, a DataAsset JSON conversion before each — every unload succeeds
#   idle     C# builds in a row without opening the tools in between, before and after using them
#   failed   an unload that fails (a thread keeps the assembly alive), then one that succeeds
#   convert  Samples/GodotSdSample: conversion, build, conversion
#
# A scenario passes when every step leaves the expected state, the number of successful and failed unloads is the
# expected one, every conversion gives the committed .bytes, and the log has no script error, no .NET exception and
# no error about a managed callable without a delegate.
#
# The copy is built with the Godot.NET.Sdk of the editor's version, which NuGet downloads when it is not cached.
# The projects use the deployed addon (addons/klotho) — run deploy-addon-to-samples.sh first when the adapter or the
# runtime changed. The editor runs with HOME set to a temporary directory, so it does not touch your editor settings.
#
# Usage:
#   Tools/check-godot-editor-reload.sh                  # every scenario
#   Tools/check-godot-editor-reload.sh reload failed    # the named ones
#   Tools/check-godot-editor-reload.sh --keep           # keep the temporary copies
#   Tools/check-godot-editor-reload.sh -h | --help
#
# Environment variables:
#   GODOT_PATH   Godot .NET (mono) executables, separated by ':' — each one runs every scenario
#                (default: every /Applications/Godot/*/Godot_mono.app, then /Applications/Godot_mono.app)
#   ADDON_PATH   Addon folder to test instead of the deployed one
#
# Logs go to Logs/godot-editor-reload/ (gitignored, cleared on start). One scenario takes about a minute.
#
# Exit code: 0 when everything passes, 1 when a scenario fails, 2 on a usage or setup error.

set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
LOG_DIR="${REPO_ROOT}/Logs/godot-editor-reload"
PROBE="${SCRIPT_DIR}/GodotEditorReloadProbe"

SCENARIOS=()
KEEP=0
while [ $# -gt 0 ]; do
  case "$1" in
    reopen|reload|idle|failed|convert) SCENARIOS+=("$1") ;;
    --keep) KEEP=1 ;;
    -h|--help) sed -n '3,/^$/p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "unknown argument: $1 (see --help)" >&2; exit 2 ;;
  esac
  shift
done
[ ${#SCENARIOS[@]} -gt 0 ] || SCENARIOS=(reopen reload idle failed convert)

GODOTS=()
if [ -n "${GODOT_PATH:-}" ]; then
  IFS=: read -r -a GODOTS <<<"$GODOT_PATH"
else
  for g in /Applications/Godot/*/Godot_mono.app/Contents/MacOS/Godot /Applications/Godot_mono.app/Contents/MacOS/Godot; do
    [ -x "$g" ] && GODOTS+=("$g")
  done
fi
[ ${#GODOTS[@]} -gt 0 ] || { echo "Godot .NET executable not found — set GODOT_PATH" >&2; exit 2; }
for g in "${GODOTS[@]}"; do [ -x "$g" ] || { echo "not executable: $g" >&2; exit 2; }; done

TMP_ROOT="${TMPDIR:-/tmp}"
WORK="$(mktemp -d "${TMP_ROOT%/}/klotho-godot-editor.XXXXXX")"
WORK="$(cd "$WORK" && pwd -P)"
EDITOR_PID=""
cleanup() {
  [ -n "$EDITOR_PID" ] && kill "$EDITOR_PID" 2>/dev/null
  if [ "$KEEP" = 1 ]; then echo "kept: $WORK"; else rm -rf "$WORK"; fi
}
trap cleanup EXIT

rm -rf "$LOG_DIR"
mkdir -p "$LOG_DIR"

# ── Project under test ────────────────────────────────────────────────────────
prepare() {  # <work dir> <sample> <asset json>
  local dir="$1" sample="$2" p
  for p in "Samples/$sample" Samples/IdentityP2pRef Samples/IdentitySdRef; do
    mkdir -p "$dir/$p"
    rsync -a --exclude .godot/ --exclude obj/ --exclude bin/ --exclude Logs/ "$REPO_ROOT/$p/" "$dir/$p/" || return 1
  done
  PROJECT="$dir/Samples/$sample"
  CSPROJ="$sample.csproj"
  if [ -n "${ADDON_PATH:-}" ]; then
    rm -rf "$PROJECT/addons/klotho"
    cp -R "$ADDON_PATH" "$PROJECT/addons/klotho" || return 1
  fi
  # GodotSharp is not compatible downwards: an assembly built against a newer one misses methods in an older editor.
  sed -i.bak -E "s#Godot\.NET\.Sdk/[0-9.]+#Godot.NET.Sdk/$SDK#" "$PROJECT/$CSPROJ"
  # GodotSharp supports only .NET 10 from 4.8 on.
  case "$SDK" in
    4.[0-7].*) ;;
    *) sed -i.bak -E 's#<TargetFramework>net8\.0<#<TargetFramework>net10.0<#' "$PROJECT/$CSPROJ" ;;
  esac
  rm -f "$PROJECT/$CSPROJ.bak"
  grep -q "Godot.NET.Sdk/$SDK\"" "$PROJECT/$CSPROJ" || return 1
  mkdir -p "$PROJECT/addons/reload_probe"
  cp "$PROBE/plugin.cfg" "$PROBE/plugin.gd" "$PROJECT/addons/reload_probe/"
  cp "$PROBE/UnloadBlocker.cs.txt" "$PROJECT/UnloadBlocker.cs"
  cp "$REPO_ROOT/Samples/GodotPolySample/NavigationRegion3D.NavMeshData.bytes" "$PROJECT/probe.NavMeshData.bytes"
  cp "$REPO_ROOT/Samples/GodotPolySample/colliders.StaticColliders.bytes" "$PROJECT/probe.StaticColliders.bytes"
  cp "$PROJECT/$3" "$PROJECT/probe.json"
  EXPECTED_BYTES="$PROJECT/${3%.json}.bytes"
  sed -i.bak -E 's#^enabled=.*#enabled=PackedStringArray("res://addons/klotho/plugin.cfg", "res://addons/reload_probe/plugin.cfg")#' "$PROJECT/project.godot"
  rm -f "$PROJECT/project.godot.bak"
}

# ── Steps ─────────────────────────────────────────────────────────────────────
fail() { echo "      FAIL: $1"; FAILED=1; }

count() { local n; n="$(grep -c -E -- "$1" "$LOG" 2>/dev/null)"; echo "${n:-0}"; }

wait_count() {  # <pattern> <at least> <seconds>
  local i
  for ((i = 0; i < $3 * 5; i++)); do
    [ "$(count "$1")" -ge "$2" ] && return 0
    kill -0 "$EDITOR_PID" 2>/dev/null || return 1
    sleep 0.2
  done
  return 1
}

compile() {  # a changed source gives a new assembly
  echo "// $RANDOM$RANDOM" >>"$PROJECT/UnloadBlocker.cs"
  dotnet build "$PROJECT/$CSPROJ" -c Debug -nologo >"$BUILD_LOG" 2>&1 || { fail "dotnet build — ${BUILD_LOG#$REPO_ROOT/}"; return 1; }
}

STEP=0
step() {  # <step> <expected state>
  [ "$FAILED" = 0 ] || return 1
  local got
  STEP=$((STEP + 1))
  echo "$STEP $1" >"$PROJECT/probe_cmd.tmp" && mv "$PROJECT/probe_cmd.tmp" "$PROJECT/probe_cmd"
  wait_count "^\[probe\] $STEP " 1 60 || { fail "step $STEP ($1): no answer from the editor"; return 1; }
  got="$(sed -n "s/^\[probe\] $STEP [a-z]*: //p" "$LOG")"
  [ "$got" = "$2" ] || fail "step $STEP ($1): got '$got', expected '$2'"
}

convert() {  # <expected state>
  rm -f "$PROJECT/probe.bytes"
  step convert "$1" || return 1
  cmp -s "$PROJECT/probe.bytes" "$EXPECTED_BYTES" || fail "step $STEP (convert): output differs from ${EXPECTED_BYTES##*/}"
}

rebuild() {  # ok | fail
  [ "$FAILED" = 0 ] || return 1
  local ok gave
  ok="$(count 'Assembly load context unloaded successfully')"
  gave="$(count 'Giving up on assembly reloading')"
  compile || return 1
  if [ "$1" = ok ]; then
    wait_count 'Assembly load context unloaded successfully' $((ok + 1)) 60 || fail "the editor did not unload the assemblies"
  else
    wait_count 'Giving up on assembly reloading' $((gave + 1)) 60 || fail "the unload was expected to fail"
  fi
  # A second or so of frames on the new state: an error logged per frame shows up here.
  sleep 2
}

NONE="nav=0 sc=0 overlays=0 drawn=no"
BOTH="nav=1 sc=1 overlays=3 drawn=yes"

open_both() {
  step nav "nav=1 sc=0 overlays=2 drawn=no tools=live"
  step sc "nav=1 sc=1 overlays=3 drawn=no tools=live"
  step load "$BOTH tools=live"
}

scenario_reopen() {
  step nav "nav=1 sc=0 overlays=2 drawn=no tools=live"
  step nav "$NONE tools=live"
  step nav "nav=1 sc=0 overlays=2 drawn=no tools=live"
  step sc "nav=1 sc=1 overlays=3 drawn=no tools=live"
  step sc "nav=1 sc=0 overlays=2 drawn=no tools=live"
  step sc "nav=1 sc=1 overlays=3 drawn=no tools=live"
  step load "$BOTH tools=live"
  step off "$NONE tools=off"
  step on "$NONE tools=live"
  open_both
  step nav "nav=0 sc=1 overlays=1 drawn=yes tools=live"
  step sc "$NONE tools=live"
  step off "$NONE tools=off"
}

scenario_reload() {
  local i
  for i in 1 2 3; do
    open_both
    convert "$BOTH tools=live"
    rebuild ok
    step state "$NONE tools=live"
  done
  step off "$NONE tools=off"
  step on "$NONE tools=live"
  open_both
}

scenario_idle() {
  rebuild ok
  step state "$NONE tools=live"
  rebuild ok
  step state "$NONE tools=live"
  open_both
  rebuild ok
  step state "$NONE tools=live"
  rebuild ok
  step state "$NONE tools=live"
  open_both
}

scenario_failed() {
  open_both
  rebuild fail
  step state "$NONE tools=dead"
  step nav "$NONE tools=dead"
  step sc "$NONE tools=dead"
  rm -f "$BLOCKER"
  rebuild ok
  step state "$NONE tools=live"
  convert "$NONE tools=live"
  open_both
  rebuild ok
  step state "$NONE tools=live"
}

scenario_convert() {
  convert "$NONE tools=live"
  rebuild ok
  convert "$NONE tools=live"
}

run_scenario() {  # <godot> <label> <scenario>
  local godot="$1" name="$3" dir="$WORK/$2-$3" sample=GodotP2pSample json=Data/P2pAssets.json n
  local unloads=0 failures=0
  LOG="$LOG_DIR/$2-$3.log"
  BUILD_LOG="$LOG_DIR/$2-$3-build.log"
  FAILED=0
  STEP=0
  BLOCKER="$dir/blocker"
  case "$name" in
    reload) unloads=3 ;;
    idle) unloads=4 ;;
    failed) unloads=2; failures=1 ;;
    convert) unloads=1; sample=GodotSdSample; json=Data/SdAssets.json ;;
  esac
  mkdir -p "$dir/home"
  prepare "$dir" "$sample" "$json" || { echo "    $name: copy failed"; return 1; }
  [ "$name" = failed ] && touch "$BLOCKER"
  : >"$LOG"
  if compile; then
    # The first editor run on a fresh copy only registers the C# classes.
    HOME="$dir/home" "$godot" --headless --editor --quit --path "$PROJECT" >"$LOG_DIR/$2-$3-import.log" 2>&1
    HOME="$dir/home" KLOTHO_UNLOAD_BLOCKER="$BLOCKER" "$godot" --headless --editor --path "$PROJECT" >"$LOG" 2>&1 &
    EDITOR_PID=$!
    step state "$NONE tools=live"
    "scenario_$name"
    kill "$EDITOR_PID" 2>/dev/null
    wait "$EDITOR_PID" 2>/dev/null
    EDITOR_PID=""
  fi
  if [ "$FAILED" = 0 ]; then
    n="$(count 'Assembly load context unloaded successfully')"; [ "$n" = "$unloads" ] || fail "successful unloads: $n, expected $unloads"
    n="$(count 'Giving up on assembly reloading')"; [ "$n" = "$failures" ] || fail "failed reloads: $n, expected $failures"
  fi
  # Not anchored: Godot 4.4 colors its output even when it goes to a file.
  n="$(count 'SCRIPT ERROR')"; [ "$n" = 0 ] || fail "script errors: $n"
  n="$(count 'System\.[A-Za-z.]*Exception')"; [ "$n" = 0 ] || fail ".NET exceptions: $n"
  n="$(count 'delegate_handle\.value == nullptr')"; [ "$n" = 0 ] || fail "managed callables without a delegate: $n"
  rm -rf "$([ "$KEEP" = 1 ] || echo "$dir")"
  if [ "$FAILED" = 0 ]; then echo "    $name: PASS ($STEP steps · unloads $unloads · failed $failures)"; return 0; fi
  echo "    $name: FAIL — ${LOG#$REPO_ROOT/}"
  return 1
}

RESULT=0
for g in "${GODOTS[@]}"; do
  version="$("$g" --version 2>/dev/null | tail -1)"
  case "$version" in *mono*) ;; *) echo "not a Godot .NET (mono) build: $g ($version)" >&2; exit 2 ;; esac
  SDK="${version%%.stable*}"
  case "$SDK" in *.*.*) ;; *) SDK="$SDK.0" ;; esac
  echo "==> godot $version · Godot.NET.Sdk/$SDK"
  for s in "${SCENARIOS[@]}"; do run_scenario "$g" "$SDK" "$s" || RESULT=1; done
done
if [ "$RESULT" = 0 ]; then echo "==> PASSED"; else echo "==> FAILED"; fi
exit $RESULT
