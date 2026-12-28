# FlingLauncher benchmarks

Repeatable measurements for the shipped builds. Scripts assume this KDE/Wayland
workstation; results are only comparable within the same machine/session.

## Builds under test (shipped forms only)

| Build | Binary | How to produce |
|---|---|---|
| Avalonia AOT | `FlingLauncher/bin/Release/net10.0/linux-x64/publish/FlingLauncher` | `dotnet publish FlingLauncher -c Release -r linux-x64` (`PublishAot=true`) |
| AwAUI AOT | `FlingLauncher.AwAUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.AwAUI` | `dotnet publish FlingLauncher.AwAUI -c Release -r linux-x64` (experiment/awaui branch) |
| CushtyUI AOT | `FlingLauncher.CushtyUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.CushtyUI` | `dotnet publish FlingLauncher.CushtyUI -c Release -r linux-x64` (experiment/cushtyui branch) |
| Rust/GPUI | `rust/target/release/fling-app` (Code/checkouts/gpui) | `cargo build --release` |

Never measure the JIT form (`dotnet FlingLauncher.dll`, the `bin/Release/net10.0`
directory with all-RID `runtimes/`): JIT idle RSS was 243 MB vs 183 MB shipped AOT.
The `FlingLauncher.dbg` / `FlingLauncher.AwAUI.dbg` companions are not shipped.

## Startup latency — `measure-startup.sh`

KDE/Wayland only (`qdbus6` + `journalctl --user`). Installs a one-shot KWin
`windowAdded` hook that prints `FLINGWIN <epoch-ms>` when a window with caption
containing `FLiNG` maps; latency = that timestamp − shell `t0` at exec.
3 runs per binary, window killed between runs, median reported. First run can be
cold (page cache, Vulkan init); compare warm medians.

```sh
bench/measure-startup.sh \
  avalonia=FlingLauncher/bin/Release/net10.0/linux-x64/publish/FlingLauncher \
  awaui=FlingLauncher.AwAUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.AwAUI \
  cushtyui=FlingLauncher.CushtyUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.CushtyUI \
  gpui=$HOME/Code/checkouts/gpui/rust/target/release/fling-app
```

## Idle footprint — `measure-footprint.sh`

Launch detached, let it settle (default 3 s — see the GPUI note under the
2026-12-20 results), then sample `/proc/<pid>` (`VmRSS`, `Threads`, `Rss`/`Pss`
from `smaps_rollup`, CPU ticks = stat fields 14+15) twice 10 s apart; CPU delta
over 10 s. Process killed afterwards.

```sh
bench/measure-footprint.sh \
  avalonia=FlingLauncher/bin/Release/net10.0/linux-x64/publish/FlingLauncher \
  awaui=FlingLauncher.AwAUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.AwAUI \
  cushtyui=FlingLauncher.CushtyUI/bin/Release/net10.0/linux-x64/publish/FlingLauncher.CushtyUI \
  gpui=$HOME/Code/checkouts/gpui/rust/target/release/fling-app
```

## Results (2026-12-20, KDE/Wayland, this workstation)

Startup (exec → mapped, ms, 3 runs, median):

| Build | Runs | Median |
|---|---|---|
| Avalonia AOT | 100 / 105 / 93 | 100 |
| AwAUI AOT | 121 / 129 / 127 | 127 |
| Rust/GPUI | 210 / 188 / 194 | 194 |

Idle footprint (window open, shipped forms, 10 s CPU sample):

| | Avalonia AOT | AwAUI AOT | Rust/GPUI |
|---|---|---|---|
| RSS / PSS | 100336 / 94312 kB | 129800 / 120434 kB | 130184 / 122039 kB |
| Idle CPU (ticks/10 s) | 0 | 0 | 0 |
| Threads | 12 | 18 | 37 |
| Binary size (du) | 27 MB | 20 MB | 44 MB |

Note on GPUI idle CPU: the first 2026-12-20 run recorded 19 ticks/10 s. Three
reruns (including `SETTLE_S=5`) and a 30 s per-2 s tick trace all read 0 after
startup — the 19 was cold-start tail work landing between the 1 s and 11 s
samples, not idle burn. The running-probe loop (`workbench.rs`, 3 s timer)
fires ~10 times in such a trace at under a tick total. Lesson: if a footprint
run shows nonzero idle ticks, rerun before believing it; the script's default
settle is now 3 s.

## Results (2026-12-28, after Workbench seam refactor, KDE/Wayland)

Startup (exec → mapped, ms, 3 runs, median):

| Build | Runs | Median |
|---|---|---|
| Avalonia AOT | 141 / 89 / 76 | 89 |
| AwAUI AOT | 123 / 71 / 69 | 71 |
| CushtyUI AOT (new) | 143 / 59 / 61 | 61 |
| Rust/GPUI | 852 (cold) / 178 / 181 | 181 |

Idle footprint (window open, shipped forms, 10 s CPU sample):

| | Avalonia AOT | AwAUI AOT | CushtyUI AOT | Rust/GPUI |
|---|---|---|---|---|
| RSS / PSS | 115376 / 100654 kB | 128152 / 72616 kB | 115112 / 60436 kB | 136668 / 90751 kB |
| Idle CPU (ticks/10 s) | 0 | 0 | 0 | 1 |
| Threads | 12 | 19 | 16 | 37 |
| Binary size (du) | 28 MB | 20 MB | 15 MB | 43 MB |

Notes: GPUI idle read 1 tick in two consecutive runs (10 ms CPU per 10 s —
the 3 s running-probe timer), effectively idle. PSS values swing between
sessions with shared-page accounting (AwAUI PSS 120 MB on 2026-12-20 vs
73 MB here at the same RSS); compare RSS within a session. No shell
regressed versus the 2026-12-20 baseline beyond session variance.

## Historical results (2026-12-16, KDE/Wayland, this workstation)

Startup (exec → mapped, ms, 3 runs):

| Build | Runs | Median |
|---|---|---|
| Avalonia AOT | 205 / 203 / 177 | ~203 |
| AwAUI AOT | 172 / 162 / 160 | ~162 |
| Rust/GPUI | 634 (cold) / 243 / 238 | ~240 warm |

Idle footprint (window open, shipped forms):

| | Avalonia AOT | AwAUI AOT | Rust/GPUI |
|---|---|---|---|
| RSS / PSS | 183 / 172 MB | 128 / 123 MB | 132 / 128 MB |
| Idle CPU (ticks/10 s) | 0 | 1 | 0 |
| Threads | 24 | 18 | 37 |
| Shipped size | 27 MB + 14 MB native libs ≈ 41 MB | 19 MB single binary | 45 MB unstripped |

Note: after the Linux/X11 software-rendering default, Avalonia AOT idle RSS
dropped 183 → 114 MB (`Default to software rendering on Linux/X11`).

Traps: GPUI idle CPU depends on the 3 s timer in the running-probe loop of
`rust/fling-app/src/workbench.rs` (a 100 ms poll version cost 9 ticks/10 s).
All warm starts < 250 ms; 40–80 ms differences are below perception for a launcher.
