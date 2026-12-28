#!/usr/bin/env bash
# measure-footprint.sh — idle resource footprint of shipped FlingLauncher
# binaries: RSS/PSS (smaps_rollup), threads, shipped size, idle CPU ticks.
#
# Usage: bench/measure-footprint.sh <label>=<binary> [<label>=<binary> ...]
#   bench/measure-footprint.sh \
#     avalonia=FlingLauncher/bin/Release/net10.0/linux-x64/publish/FlingLauncher \
#     awaui=FlingLauncher.AwAUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.AwAUI \
#     cushtyui=FlingLauncher.CushtyUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.CushtyUI \
#     gpui=$HOME/Code/checkouts/gpui/rust/target/release/fling-app
#
# Env: SETTLE_S (wait before first sample, default 3 — 1 s proved too short:
# cold-start tail work can land after it and masquerade as idle CPU),
#      IDLE_S  (sample interval for CPU delta, default 10)
#
# Protocol: launch detached, sample /proc/<pid> at SETTLE_S and again after
# IDLE_S; CPU delta = utime+stime (fields 14+15 of /proc/<pid>/stat) change
# over IDLE_S, in ticks (100/s). Shipped size = du of the binary itself
# (the *.dbg companion is not shipped and is excluded by construction).
# The process is killed afterwards.
#
# Measure SHIPPED binaries only (dotnet publish AOT / cargo --release),
# never the JIT form (`dotnet <dll>`): JIT idle RSS (243 MB) vs shipped
# AOT (183 MB) differ materially.
set -u

SETTLE_S="${SETTLE_S:-3}"
IDLE_S="${IDLE_S:-10}"

die() { echo "measure-footprint: $*" >&2; exit 1; }
[ $# -ge 1 ] || die "usage: $0 <label>=<binary> [...]"

sample() { # $1=pid -> "rss_kb pss_kb threads cpu_ticks"
  local pid="$1" rss pss_kb rss_kb threads cpu
  rss_kb=$(awk '/^VmRSS:/{print $2}' "/proc/$pid/status" 2>/dev/null || echo 0)
  threads=$(awk '/^Threads:/{print $2}' "/proc/$pid/status" 2>/dev/null || echo 0)
  read -r _ pss_kb _ <<< "$(awk '/^Pss:/{print $1, $2, $3}' "/proc/$pid/smaps_rollup" 2>/dev/null || echo 'Pss 0 kB')"
  cpu=$(awk '{print $14 + $15}' "/proc/$pid/stat" 2>/dev/null || echo 0)
  echo "${rss_kb:-0} ${pss_kb:-0} ${threads:-0} ${cpu:-0}"
}

for spec in "$@"; do
  label="${spec%%=*}"; bin="${spec#*=}"
  [ "$label" != "$spec" ] || die "bad spec '$spec' (want label=path)"
  [ -x "$bin" ] || die "$label: '$bin' is not an executable file"
  case "$bin" in *.dll) die "$label: refusing JIT dll, measure the shipped AOT binary";; esac

  setsid "$bin" >/dev/null 2>&1 &
  pid=""
  for _ in $(seq 1 20); do
    pid=$(pgrep -n -f "^$bin$") && break
    sleep 0.25
  done
  [ -n "$pid" ] || die "$label: could not find pid of '$bin'"
  sleep "$SETTLE_S"
  read -r rss1 pss1 thr1 cpu1 <<< "$(sample "$pid")"
  sleep "$IDLE_S"
  read -r rss2 pss2 thr2 cpu2 <<< "$(sample "$pid")"
  kill "$pid" >/dev/null 2>&1 || true

  size=$(du -h "$bin" | cut -f1)
  printf '%-12s size: %-7s RSS: %s kB  PSS: %s kB  threads: %s  idle CPU: %s ticks/%ss\n' \
    "$label" "$size" "$rss2" "$pss2" "$thr2" "$((cpu2 - cpu1))" "$IDLE_S"
done
