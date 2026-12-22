# Cloud Build delay after a full cache hit

In [#5](https://github.com/spacentropy/MIDA/issues/5), Bash reported that
`mida build` had returned, then Cloud Build took another 11.022 s to mark
the step finished. The next steps started within 1 ms. MIDA reported 50 hits,
zero misses and 0.001 s to end the build session.

Pending writes to `/workspace` can account for this delay. A fast restore
can finish while Linux still has gigabytes of data waiting to reach disk.
The original run did not record pending writes or shell exit, so its exact
breakdown is unknown.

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

The explicit flush took 9.97 s. It moved the wait inside the step.
Keep it out of normal builds. When evaluating changes to restore, measure
through the start of the dependent step so deferred writes count.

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
crash the test process. Move the web project's output directory aside
before rebuilding, or wait for the tests to finish.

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
in the same step. This lets the tests start while Linux writes dirty pages.

### Remote cache check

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
