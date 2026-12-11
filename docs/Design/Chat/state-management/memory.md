# The daemon's memory on small machines

Written 9 December 2026, on the branch `claude/daemon-memory` from `main` at f581b64. Questions are numbered from Q530. What's described is built, to my recommendation on each question; an answer that differs will be built in its place. Please answer inline.

## Why

In the Raft tests of 8–9 December, the daemon took a third or more of a Pi Zero 2 W's 415 MB: 94 MB idle, 143–177 MB as a Raft member. This looks at the daemon from `main`, without Raft: what takes its memory, and what can be cut.

## How it was measured

On cloudberry and lingonberry (Pi Zero 2 W, Debian 13, aarch64 Cortex-A53, no LSE), each test daemon had a `MEEP_HOME` of its own in `~/meep-bench/memory`, which was removed afterwards. In the second round, both Zeros ran every setting, and the two runs agreed within 1–2 MB; the first round, of garbage collection and compilation settings, ran each setting once. The build was `dotnet publish src/Meep2.Cli -c Release -r linux-arm64 --self-contained`, .NET 11 RC3.

- **Idle:** `meep daemon`, then 30 s with no pipelines.
- **Busy:** two small pipelines, an HTTP `Listen` that answers with `Send`, and an `Interval 50ms` with a `Where` and a `WriteLine`. A client sent requests to the `Listen` one at a time for 35 s, about 10,000 in all. Measured 40 s after the pipelines started.
- From `/proc/<pid>/status` and `smaps_rollup`: RSS, PSS and anonymous memory, and per mapping from `smaps`. The managed heap came from the daemon's own `runtime` subscription over `/ws`, read only after the RSS, since subscribing loads code of its own (about 10 MB of it).
- On the Mac (Intel, macOS 15), the same script with `ps` and `footprint`. The Mac was heavily loaded by other work, so its request counts vary, but not its memory.

## Where it goes

The managed heap is small: 2–3 MB live and 7 MB committed when busy. Garbage collection settings can't help much, and they didn't (below). Almost all of the rest is code.

| On the Zero, MB | Idle | Busy |
|---|---|---|
| RSS | 66.8 | 111.9 |
| Jitted code and stubs (`memfd:doublemapper`) | 11.6 | 28.6 |
| Other anonymous memory: type data, the JIT's own, the GC heap | 6.5 | 23.3 |
| Assemblies, mapped from disk | 27.5 | 35.5 |
| `libcoreclr`, `libclrjit`, `libcrypto`, ICU, libc and the rest | 21.2 | 24.5 |
| Methods jitted | about 8,900 | about 23,000 |

The busy column was read just after one subscription, so it adds up to 112 rather than the 109 measured before it.

Two things make the Zero different from the Mac:

1. **Nothing is precompiled.** .NET 11 needs ARMv8.1's LSE atomics to run ReadyToRun code on Linux arm64, so on a Cortex-A53 every method is jitted, the framework's included. The Mac jits 1,500 methods at idle and the Zero 8,900. This is still so with the 11.0.1 runtime pack, and with Meep's own assemblies compiled for `armv8-a` by crossgen2: the runtime turns ReadyToRun off as a whole. On the Mac, turning ReadyToRun off (`DOTNET_ReadyToRun=0`) adds 7–10 MB to the footprint, so that's roughly what precompiled code would save on the Zero.
2. **Tiered compilation makes copies.** Of the 23,000 methods compiled when busy, 14,900 were Tier0, 5,500 Tier0 with instrumentation for profile-guided optimisation, and 3,200 Tier1. Each is a method's code, its stubs and its data, about 2 KB a method all told.

Assemblies and shared libraries mapped from disk are clean pages. The kernel drops them when memory is short and reads them back when they're needed. So RSS overstates what the daemon holds onto: what it can't give back is the jitted code and the anonymous memory, about 20 MB idle and 54 MB busy before these changes.

## What was tried

Each figure is RSS in MB on the Zero. Before is 67 idle and 108 busy.

| Setting | Idle | Busy | Kept? |
|---|---|---|---|
| `DOTNET_gcConcurrent=0` (server GC was already off) | 67 | 116 | No: no change |
| `DOTNET_GCConserveMemory=7` | 67 | 113 | No: no change |
| `DOTNET_GCgen0size=0x100000` (1 MB) | 67 | 113 | No: no change |
| `DOTNET_GCHeapHardLimit=0x3000000` (48 MB) | 67 | 113 | No: no change, and a risk to big pipelines |
| `DOTNET_EnableWriteXorExecute=0` | 67 | 113 | No: the code moves from the double mapping into anonymous memory, the same size |
| `DOTNET_TieredCompilation=0` | 73 | 111 | No: more memory idle, and starting took 8 s, not 4.5 |
| `DOTNET_TC_CallCountThreshold=1000` | 67 | 108 | No: no saving, and 27% fewer requests |
| `DOTNET_TieredPGO=0` | 67 | 103 | On small machines (Q530) |
| `MALLOC_ARENA_MAX=2` | 67 | 106 | On small machines (Q530) |
| Invariant globalization (no ICU) | 62 | 102 | Everywhere (Q531) |
| Dependency injection without Reflection.Emit | | | Everywhere, with the next |
| OpenTelemetry loaded only when exporting | | | Everywhere |
| Trimming the publish | | | No (Q532) |

The first round's rows, down to `TieredCompilation=0`, are from runs in which each idle reading was followed by a subscription, which raised every busy figure by about 5 MB: that round's own default was 112–115 busy. Compare those rows with each other, not with the rest.

## What was built

- **Dependency injection without the dynamic engine** (`Microsoft.Extensions.DependencyInjection.DisableDynamicEngine`, also in `Directory.Build.props`). Kestrel's container otherwise compiles resolvers with Reflection.Emit after a service's second use, which is more jitted code for a host that resolves a few services. The `requests` benchmark on the Mac didn't change.
- **OpenTelemetry loaded only when exporting.** `Telemetry.Start` named OpenTelemetry's types, so compiling it loaded three assemblies even with nowhere to export. The building moved to a method of its own, never inlined.
- **`SmallMachine`, in `src/Meep2.Daemon/SmallMachine.cs`**: on a machine with less than 1 GiB, `meep daemon install` writes `DOTNET_TieredPGO=0`, `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` and, on Linux, `MALLOC_ARENA_MAX=2` into the service, unless they're set already, and says so. Invariant globalization was first built in for every project (`InvariantGlobalization` in `Directory.Build.props`) and moved here after Q531. Meeplang already formats and compares in the invariant culture (expressions.md), so the only change is that ICU isn't loaded. IDN host names still work: .NET has its own IDNA code for invariant mode. Tested in `SystemServiceTests`.
- docs/troubleshooting.md, "Memory", says what the daemon takes and how to set these by hand.

## Before and after

RSS, with PSS and anonymous memory, in MB. "Changes" is this branch; "small machine" adds what `meep daemon install` sets on one. The "changes" rows were measured with invariant globalization built in, before Q531 moved it to the small-machine settings: without it, expect the Zero's "changes" row to be about 5–6 MB higher. The "small machine" row has every setting, and is what an installed daemon on a Zero gets.

| Machine | Build | Idle RSS | Busy RSS | Busy PSS | Busy anonymous |
|---|---|---|---|---|---|
| Pi Zero 2 W | main | 67.3 | 108.5 | 96.8 | 24.3 |
| Pi Zero 2 W | changes | 61.1 | 101.8 | 90.4 | 26.4 |
| Pi Zero 2 W | changes, small machine | 60.3 | 91.2 | 79.5 | 18.8 |
| Mac | main | 40.8 | 82.1 | footprint 46 | |
| Mac | changes | 40.4 | 79.9 | footprint 47 | |

On the Zero, that's 10% less idle and 16% less busy. Starting is unchanged at about 4.5 s. On the Mac nothing much changes: its ICU is the system's, shared with every other program, and it has precompiled code.

## What it costs

- **Profile-guided optimisation off.** On the Zero, `state-pipeline` from the benchmarks (two pipelines stepping through 100,000 messages as fast as they can) ran 10–15% slower; the HTTP requests above were 5% faster, because there was less to compile. On a Pi 4 the pipelines ran 15–20% slower, which is why it's for small machines only.
- **Invariant globalization, on small machines.** A plugin that sorts or compares text by culture gets ordinal results there, and a different order from a larger machine's. Nothing in Meep did.

## Questions

**Q530. Profile-guided optimisation on small machines.** Turning it off saves about 6 MB of a busy daemon's 108, but costs 10–15% on a pipeline that's as busy as it can be. A Zero is more likely to run out of memory than to run a pipeline at 100,000 messages a second, so I've turned it off where `meep daemon install` sees less than 1 GiB, and left it on everywhere else. The install says so, and a `DOTNET_TieredPGO` already in the environment is kept, so `DOTNET_TieredPGO=1 meep daemon install` keeps it on.

The alternatives:
- Leave it on everywhere, for speed, and document the setting.
- Turn it off for every linux-arm64 build, in the runtimeconfig. That would also cover `meep daemon` in a terminal, but the Pi 4's pipelines would lose 15–20% for 6 MB they don't need.

Recommendation: off on small machines, at install, as built.

**Answer:** Off for small machines at install.

**Q531. Invariant globalization everywhere.** It saves 5 MB idle and about 6 MB busy on the Zero, and nothing in Meep uses a culture. It also makes every machine compare and sort text the same way, which matters more as daemons share state. The cost is to a plugin that wants culture-aware sorting or a localised date: it would get the invariant culture's.

Recommendation: everywhere, as built. If a verb ever needs a culture, such as a `Render` that formats dates for people, it could ask for one by name and fail clearly if ICU isn't there.

**Answer:** Only for small machines.

**Q532. Trimming.** A trimmed publish would map fewer assemblies' pages, but the pages it saves are clean ones the kernel can drop anyway, and Meep loads plugins built against the whole framework. A trimmed framework would break any plugin that uses something Meep doesn't. I haven't tried it.

Recommendation: don't trim.

**Answer:** Don't trim.

**Q533. `meep daemon` in a terminal on a small machine.** The settings in Q530 reach the service that `meep daemon install` writes, but not a daemon started by hand, because .NET and glibc read them before Meep runs. The daemon could say so in its log when it starts on a small machine without them, or restart itself with them, which would cost another second of starting on a Zero.

Recommendation: leave it to the docs (troubleshooting.md, "Memory"), as built. Most daemons on a Pi are services.

**Answer:** Leave to the docs.

## Left for later

- **ReadyToRun on ARMv8.0.** Try again with each .NET 11 servicing release, and see whether the requirement for LSE is meant to apply to code compiled for `armv8-a`. If it's lifted, the Zero should save another 7–10 MB, and much of its 4.5 s start. In ToDo.md.
- **The control socket without ASP.NET Core.** At idle, Kestrel, hosting and dependency injection are about 1,500 of the 8,900 jitted methods, and they're needed for the socket's HTTP, WebSockets and the remote TLS listener. A server of our own for the Unix socket alone might save 3–5 MB idle, but a `Listen` or a remote listener would load Kestrel anyway. Not worth it yet.
- **Raft's share.** A Raft member took 143–177 MB on the Zeros; this note doesn't measure the Raft branch. Measure it again there once these changes are merged.
