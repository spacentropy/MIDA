# Cloud Build delay after a full cache hit

In [#5](https://github.com/spacentropy/MIDA/issues/5), Bash reported that
`mida build` had returned, then Cloud Build took another 11.022 s to mark
the step finished. The next steps started within 1 ms. MIDA reported 50 hits,
zero misses and 0.001 s to end the build session.

**A full cache hit can still write gigabytes to disk.** On the pool,
unpacking NuGet packages left Linux with about 1.7 GiB waiting for disk
when MIDA returned. The next container started about 8 s after shell exit.
With the packages already installed, it started in about 0.5 s. The
original run lacked shell exit and disk counters, so its exact breakdown
is unknown.

Measure through the start of the next step. A forced `sync` moves the wait
into the current step. To reduce writes, [stage shared dependencies on the
output filesystem](#shared-dependencies). To overlap tests with writes,
[run tests in the build step](#starting-tests-sooner).

## Full hits with a fresh package folder

On 2026-12-24 we built 50 projects in Release with SDK 10 on the pool.
Each new container started with clean outputs and hit all 50 projects
in the remote cache. The eight NuGet archives contained either 3 or 4 GiB
of synthetic package data. The gap starts at Bash's `EXIT` trap. Total
time starts just before `mida build`. Both end at the next container's
first timestamp.

| Package folder | Runs | Dirty at return | Gap after exit | Total |
|---|---:|---:|---:|---:|
| Empty, unpack 3 GiB | 2 | 1.68–1.71 GiB | 7.55–7.98 s | 14.16–15.08 s |
| Empty, unpack 4 GiB | 3 | 1.66–1.71 GiB | 7.77–8.06 s | 19.20–19.47 s |
| Empty, unpack 4 GiB, then flush | 1 | 1.73 GiB | 0.44 s | 19.60 s |
| Keep installed packages | 4 | Under 2 MiB | 0.45–0.51 s | 1.71–1.86 s |

The flush (`sync -f /workspace`) took 7.83 s between MIDA and shell exit.
The 4 GiB hits spent 0.000 s compiling and at most 0.001 s ending MSBuild.
We found no surviving MSBuild or compiler server processes on warm runs.
With `exec`, the gap from the last log write was still 7.81 s. Moving
packages to the builder's home or a named volume also left the wait.
All three locations used the same device. We kept packages between steps
as a control. [Start each job with its own package folder](nuget-cache.md#using-the-cache).

Use `MIDA_TIMINGS=1` with a development build on Linux. Near command exit,
`Linux host Dirty` reports data waiting for writeback and `Linux host Writeback`
reports data being written. Both come from `/proc/meminfo` and include other
processes. The values matched the shell's readings on all six 4 GiB hits
where the shell ran after MIDA.

## Starting tests sooner

If tests can share the build step, run `mida test --build-all` so they
can start as soon as the outputs are ready. Keep separate steps when
they need different environments or when publish must start before
tests finish.

Three pairs of full hits ran the same TUnit test, which checked all 3 GiB
of installed data. Both columns start just before invoking MIDA. The
second ends when the step after the tests starts.

| Layout | Test starts | Following step starts |
|---|---:|---:|
| `mida build`, then `mida test --no-build` in another container | 16.49–16.90 s | 19.75–20.33 s |
| `mida test --build-all --all` in one container | 8.62–9.27 s | 18.12–18.80 s |

The combined command started the test earlier, but the next step still
waited 6.64–6.70 s after it returned. Starting writeback in the background
during a standalone build moved the wait inside the command without
getting the next step started sooner.

## Control without MIDA

On 2026-12-22, five consecutive steps on the Cloud Build pool used the
same .NET 10 SDK image. Each printed Bash's `$EPOCHREALTIME` on entry and
in an `EXIT` trap. The gap below includes starting the next container.

| Step | Dirty memory after write | Gap from exit trap to next step |
|---|---:|---:|
| No work | — | 0.45 s |
| Write 3 GiB | 2.20 GiB | 10.42 s |
| Write another 3 GiB | 2.27 GiB | 10.56 s |
| Write 3 GiB and run `sync -f /workspace` | 2.32 GiB before sync | 0.41 s |

The fifth step supplied the last start timestamp. Each writer used a
different file and read the host-wide `Dirty` counter from `/proc/meminfo`.

```bash
dd if=/dev/zero of="/workspace/$name" bs=1M count=3072 status=none
awk '/^(Dirty|Writeback):/' /proc/meminfo
```

The explicit flush took 9.97 s. Keep it out of normal builds.

## Worker process check

In fresh Linux arm64 containers with SDK 10 and MIDA rc.5, a synthetic
50-project solution restored a local NuGet package and copied a distinct
64 MiB file per project. Three warm runs each hit all 50 projects. Only
Bash remained in `/proc` after the output check. The cold run also left
`VBCSCompiler`. A fourth warm run using `exec` hit all 50 projects.

The corrected fixture also passed on the pool with four full hits of
50 projects each. The two ordinary warm runs left only Bash running and
less than 4 MiB dirty. The next steps started within 0.5 s. This local
cache case copied from disk and did not reproduce the remote-cache delay.

## Shared dependencies

On Linux, MIDA stages immutable dependencies from the remote cache in a
temporary directory. Hardlinks only work on the same filesystem. When
`/tmp` and `/workspace` are separate mounts, each destination gets a copy.
Check the device numbers with `stat -c '%d %n' /tmp /workspace`.

Treat the linked dependencies as read-only. A later MSBuild copy can
change a shared file in place, even if its mode was initially read-only.
Rebuilding a web project while tests have the same library mapped can
crash the test process. For late frontend assets, use
[`mida publish`](../plan.md#8-mida-publish). If you need to recompile,
wait for the tests to finish.

For a Cloud Build step using Bash, create a private temporary directory
on the workspace volume outside the solution. In inline Cloud Build YAML,
escape shell dollar signs as `$$`.

```bash
set -eu
TMPDIR=$(mktemp -d /workspace/.mida-tmp.XXXXXXXX)
export TMPDIR
trap 'rm -rf "$TMPDIR"' EXIT
mida test --build-all -c Release --cache "$CACHE"
```

Use `--build-all` with rc.6 or later when a later step needs the
whole solution. On rc.5 use `mida build` followed by `dotnet test --no-build`
in the same step.

### Remote cache check

With 2.25 GiB of fresh packages and a shared 32 MiB native library, all
six runs hit 50/50 projects. Workspace staging let the next step start
sooner even though the gap after shell exit sometimes grew. The last
column measures from just before `mida build` until that step started.

| Staging location | Copies of the library on disk in `bin` | Gap after exit | Time to next step |
|---|---:|---:|---:|
| Default, separate mount | 50 | 5.37–5.73 s | 17.80–18.91 s |
| Workspace | 1 | 5.63–6.74 s | 11.90–11.99 s |

On the pool, 50 executable projects shared a package containing one 64 MiB
native dependency. Each step started in a fresh SDK 10 container with a
clean output tree. All six warm runs hit all 50 projects. The table shows
allocated bytes across the 50 `bin` directories, counting a linked inode
once. These are output sizes, not total disk traffic.

| Sample | Links to the shared file | Allocated bytes |
|---|---:|---:|
| Default temporary directory | 1 | 3,362,611,200 |
| Workspace temporary directory | 50 | 73,875,456 |
| Workspace with `test --build-all --all` and one selected test | 50 | 73,871,360 |

The combined command read 50 solution entries from the preceding build
and ran the selected test executable. The fixture deliberately amplifies
duplication.

On the 50-project workload from #5, two rc.5 builds with workspace staging
hit all projects. The build step took 14.37 s and 13.95 s, including 5.76 s
and 5.75 s after the command returned. The first run later lost a unit test
process with exit code 135. The second isolated the web rebuilds and passed
both test suites and publish. These logs do not establish the exact cause
of the crash.

New manifests list larger files first so their transfers and writes can
overlap smaller ones within the restore queue. Existing manifests keep
their order. The pool check did not isolate the effect of ordering.
