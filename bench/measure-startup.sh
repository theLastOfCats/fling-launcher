#!/usr/bin/env bash
# measure-startup.sh — cold-start latency (exec -> window mapped) for shipped
# FlingLauncher binaries on KDE/Wayland, via a one-shot KWin windowAdded hook.
#
# Usage: bench/measure-startup.sh <label>=<binary> [<label>=<binary> ...]
#   bench/measure-startup.sh \
#     avalonia=FlingLauncher/bin/Release/net10.0/linux-x64/publish/FlingLauncher \
#     awaui=FlingLauncher.AwAUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.AwAUI \
#     cushtyui=FlingLauncher.CushtyUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.CushtyUI \
#     gpui=$HOME/Code/checkouts/gpui/rust/target/release/fling-app
#
# Env: RUNS (default 3), WAIT_S (seconds to wait for mapping, default 4),
#      CAPTION (substring matched in window caption, default FLiNG)
#
# Protocol: KWin prints "FLINGWIN <epoch-ms>" (Date.now()) to the user journal
# when a window whose caption contains CAPTION is mapped. Latency per run =
# that timestamp minus the shell t0 taken just before exec. Prints each run
# and the median. First run of a binary can be cold (page cache / Vulkan
# init); the median of 3 warm runs is the comparable number.
#
# KDE/Wayland only: needs qdbus6 and journalctl --user. Measure SHIPPED
# binaries only (dotnet publish AOT / cargo --release), never `dotnet <dll>`.
set -u

RUNS="${RUNS:-3}"
WAIT_S="${WAIT_S:-4}"
CAPTION="${CAPTION:-FLiNG}"

die() { echo "measure-startup: $*" >&2; exit 1; }

command -v qdbus6 >/dev/null || die "qdbus6 not found (KDE session required)"
[ -n "${XDG_SESSION_TYPE:-}" ] && [ "$XDG_SESSION_TYPE" = wayland ] \
  || echo "measure-startup: warning: XDG_SESSION_TYPE='${XDG_SESSION_TYPE:-unset}', hook needs KWin/Wayland" >&2
[ $# -ge 1 ] || die "usage: $0 <label>=<binary> [...]"

HOOK="$(mktemp --suffix=.js)"
trap 'qdbus6 org.kde.KWin /Scripting org.kde.kwin.Scripting.unloadScript "$HOOK" >/dev/null 2>&1 || true; rm -f "$HOOK"' EXIT

cat > "$HOOK" <<JS
workspace.windowAdded.connect(function(w) {
    if (w.caption.indexOf("$CAPTION") >= 0) {
        print("FLINGWIN " + Date.now());
    }
});
print("FLINGWIN hooked");
JS

# KWin prints script output to the user journal prefixed with "js: ".
journal_mark() { journalctl --user --since '30 seconds ago' -o cat 2>/dev/null | grep -c 'FLINGWIN hooked' || true; }
qdbus6 org.kde.KWin /Scripting org.kde.kwin.Scripting.loadScript "$HOOK" >/dev/null \
  || die "loadScript failed"
qdbus6 org.kde.KWin /Scripting org.kde.kwin.Scripting.start >/dev/null \
  || die "scripting start failed"
for _ in 1 2 3 4 5 6 7 8 9 10; do
  [ "$(journal_mark)" -ge 1 ] && break
  sleep 0.5
done
[ "$(journal_mark)" -ge 1 ] || die "KWin hook did not engage (no 'FLINGWIN hooked' in journal)"

median() { printf '%s\n' "$@" | sort -n | awk '{ a[NR]=$1 } END { print (NR % 2) ? a[(NR + 1) / 2] : (a[NR / 2] + a[NR / 2 + 1]) / 2 }'; }

for spec in "$@"; do
  label="${spec%%=*}"; bin="${spec#*=}"
  [ "$label" != "$spec" ] || die "bad spec '$spec' (want label=path)"
  [ -x "$bin" ] || die "$label: '$bin' is not an executable file"
  case "$bin" in *.dll) die "$label: refusing JIT dll, measure the shipped AOT binary";; esac

  runs=()
  for i in $(seq 1 "$RUNS"); do
    t0=$(date +%s%3N)
    setsid "$bin" >/dev/null 2>&1 &
    # Kill by exact pid later: `pkill -f "$bin"` would match this script's own
    # command line (the path is one of its arguments) and kill the measurer.
    sleep 0.3
    pid=$(pgrep -n -f "^$bin( |$)" || true)
    sleep "$WAIT_S"
    ts=""
    while IFS= read -r line; do
      v="${line##*FLINGWIN }"
      case "$v" in ''|*[!0-9]*) continue;; esac
      [ "$v" -ge "$t0" ] && { ts="$v"; break; }
    done < <(journalctl --user --since "@$((t0 / 1000))" -o cat 2>/dev/null | grep 'FLINGWIN [0-9]')
    [ -n "$pid" ] && kill "$pid" >/dev/null 2>&1 || true
    sleep 1
    if [ -n "$ts" ]; then
      runs+=("$((ts - t0))")
    else
      runs+=("timeout")
    fi
  done
  numeric=()
  for r in "${runs[@]}"; do [ "$r" != timeout ] && numeric+=("$r"); done
  if [ ${#numeric[@]} -gt 0 ]; then
    printf '%-12s runs: %s  median: %s ms\n' "$label" "$(IFS=/; echo "${runs[*]}")" "$(median "${numeric[@]}")"
  else
    printf '%-12s runs: %s  median: n/a (no window mapped)\n' "$label" "$(IFS=/; echo "${runs[*]}")"
  fi
done
