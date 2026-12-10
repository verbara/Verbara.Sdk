#!/usr/bin/env bash
set -euo pipefail

# Usage: verify-aot.sh [rid]
#   rid (optional): target runtime (linux-x64 default). Pass win-x64 or osx-arm64
#                   for multi-runtime validation. Self-contained publish is forced.

RID="${1:-linux-x64}"
PROJECT="tools/AotCanary/AotCanary.csproj"
OUT_DIR="tools/AotCanary/bin/Release/net10.0/${RID}/publish"

# The dotnet CLI's telemetry must stay off for every dotnet command below. On a runner where this
# SDK has never run, `dotnet publish` creates the first-use sentinel, so the NEXT command is the
# first with telemetry on: it starts `ifconfig -a` / `ip link` in the background to hash a machine
# id, and when that command finishes first, its exit handler SIGTERMs the child and returns the
# child's 143 as its own exit code. That is how `dotnet --info` failed this job with a bare
# "exit code 143" right after a clean publish.
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

# Every stage announces itself, and any exit that is not a pass names the stage it happened in, so
# a failure is never a bare exit code again.
STAGE="setup"
stage() {
  STAGE="$1"
  echo "verify-aot: [${STAGE}]"
}

PUBLISH_LOG=$(mktemp)
INFO_LOG=$(mktemp)
on_exit() {
  local rc=$?
  rm -f "$PUBLISH_LOG" "$INFO_LOG"
  if [[ $rc -ne 0 ]]; then
    echo "verify-aot: FAILED in stage '${STAGE}' with exit code ${rc}." >&2
  fi
  return "$rc"
}
trap on_exit EXIT
# A signal ends the script with no failing command, so the EXIT trap alone would see status 0 and
# stay silent: name the stage and keep the conventional 128+signal status.
on_signal() {
  echo "verify-aot: killed by SIG$1 in stage '${STAGE}'." >&2
  trap - EXIT
  rm -f "$PUBLISH_LOG" "$INFO_LOG"
  exit "$2"
}
trap 'on_signal TERM 143' TERM
trap 'on_signal INT 130' INT

# ILC is incremental: with its intermediates present and no input changed it does not run, prints
# nothing, and a scan of its output would pass over a stale image. Clear them so every run compiles.
rm -rf "tools/AotCanary/obj/Release/net10.0/${RID}/native"

stage "publish"
echo "Verifying AOT publish safety for RID=${RID}..."
# The exit codes of both sides of the pipe are read explicitly rather than through pipefail, so a
# failure says which one failed. tee must succeed too: a short log would hide an ILC line below.
set +e
dotnet publish "$PROJECT" \
  -c Release \
  -r "$RID" \
  --self-contained \
  --nologo \
  /warnaserror 2>&1 | tee "$PUBLISH_LOG"
publish_codes=("${PIPESTATUS[@]}")
set -e
if [[ ${publish_codes[0]} -ne 0 ]]; then
  echo "ERROR: dotnet publish exited with ${publish_codes[0]}."
  exit "${publish_codes[0]}"
fi
if [[ ${publish_codes[1]} -ne 0 ]]; then
  echo "ERROR: tee exited with ${publish_codes[1]}, so the publish log may be incomplete."
  exit "${publish_codes[1]}"
fi

# ILC's "will always throw" report is not an MSBuild warning, so /warnaserror does not fail on it:
# a method compiled against a type its dependency no longer has publishes cleanly and throws at run
# time. Read ILC's output instead — and require its compile line, or the scan proves nothing.
stage "scan ILC output"
if ! grep -q "Generating native code" "$PUBLISH_LOG"; then
  echo "ERROR: ILC did not run (no 'Generating native code' line), so its output proves nothing about this tree."
  exit 4
fi
if grep -q "will always throw" "$PUBLISH_LOG"; then
  echo "ERROR: ILC compiled a method that will always throw:"
  grep "will always throw" "$PUBLISH_LOG"
  exit 3
fi

# Smoke-run the binary when the target RID matches the host RID.
# Detect host RID via `dotnet --info` rather than uname so we don't false-fail
# across musl/glibc variants inside CI containers. Its whole output goes to a file first and is
# parsed afterwards: no reader that stops early, and its exit code is checked on its own.
stage "detect host RID"
info_rc=0
dotnet --info >"$INFO_LOG" 2>/dev/null || info_rc=$?
if [[ $info_rc -ne 0 ]]; then
  echo "ERROR: 'dotnet --info' exited with ${info_rc}; its output was:"
  cat "$INFO_LOG"
  exit "$info_rc"
fi
HOST_RID=""
while IFS= read -r line; do
  if [[ "$line" =~ ^[[:space:]]*RID:[[:space:]]*([^[:space:]]+) ]]; then
    HOST_RID="${BASH_REMATCH[1]}"
    break
  fi
done <"$INFO_LOG"
if [[ -z "$HOST_RID" ]]; then
  echo "ERROR: no 'RID:' line in 'dotnet --info' output:"
  cat "$INFO_LOG"
  exit 5
fi

if [[ "$RID" == "$HOST_RID" ]]; then
  stage "smoke run"
  BIN_NAME="AotCanary"
  if [[ "$RID" == win-* ]]; then
    BIN_NAME="${BIN_NAME}.exe"
  fi
  BIN_PATH="${OUT_DIR}/${BIN_NAME}"
  if [[ ! -x "$BIN_PATH" ]]; then
    echo "ERROR: expected binary not found at $BIN_PATH"
    ls -la "$OUT_DIR" || true
    exit 2
  fi
  echo "Smoke-running $BIN_PATH..."
  "$BIN_PATH"
else
  echo "Skipping smoke-run (host RID=$HOST_RID, target RID=$RID — cross-RID)."
fi

STAGE="done"
echo "AOT verification passed for RID=${RID} — 0 trim warnings"
