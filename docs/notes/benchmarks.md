# Benchmarks and the test harness

For builds that start with an empty package folder, see the [NuGet cache benchmarks](nuget-cache.md#pool-results).

For the delay between command exit and the next build step, see [Cloud Build and pending disk writes](cloud-build-shutdown.md).

Status: built 2026-11-07, CI jobs added 2026-11-10 and moved to a Cloud Build private pool 2026-11-16, profiled there 2026-11-20 ([Profiling on the pool](#profiling-on-the-pool-2026-11-20)). The sections below are in the order they were measured, so the newest numbers are under [In CI](#in-ci) and [Real-world repos](#real-world-repos). Code: `tests/Mida.Tests/GeneratedRepo.cs` (generator), `GeneratedRepoTests.cs` (correctness, in the suite), `Benchmarks.cs` (timing, `[Explicit]`), `.github/workflows/bench.yml`.

## One generator, two consumers

`GeneratedRepo.Generate(root, count, seed, multiTargetEvery, testEvery)` writes a seeded layered DAG: `log2(count)` layers, each library references one or two libraries from lower layers, every fourth project above the bottom layer is a TUnit test project over one library below it, and every `multiTargetEvery`th library is `net10.0;net11.0`. The same seed gives the same graph on every machine, so a second checkout is a clean clone.

Every library's `Name()` nests its dependencies' names: `P5[P2[],P0[]]`. Each test asserts the full expected string, which the generator computes from the graph. That makes one graph the oracle for everything:

- `BodyEdit` changes a string literal: the key of that one project changes, and exactly the tests over its dependent closure fail.
- `ApiEdit` adds a public member: the reference assembly changes, so the keys of the whole dependent closure change, and no test fails.
- `Dependents(project)` is that closure, so tests assert exact hit counts and exact failing test projects, not "some hits".
- Later, `mida test` must run exactly the test projects in the closure of what changed. The same oracle covers it.

The hand-written `TestRepo` stays for the targeted scenarios (analyzer dependency, copied files, shared `OutDir`, web assets). Replacing it would be more code for nothing.

## Scenarios

| # | Scenario | Test asserts (8 projects, in the suite) | Benchmark records (8, 128, 1024) |
|---|---|---|---|
| 0 | `dotnet build`, cold checkout | | wall time, the baseline |
| 1 | `mida build`, empty cache | N misses | wall time, cache size |
| 2 | clean clone at another path | N hits, every test passes | wall time, the headline number |
| 3 | partial: {body, API} × {leaf, mid, root} edit | exact miss count, exact failing tests | leaf only: wall time, hits/misses |
| 4 | `mida test`, empty cache, clean clone, and after the same edits | exactly the test projects above the edit run | empty, clean clone, and a leaf's API edit and behaviour-keeping body edit: wall time beside `dotnet test` |

Every run includes restore, so the rows compare. Multi-targeting is off in the benchmark. Its dependents get keys since plan 4b item 1, but the generator's `net10.0;net11.0` needs SDK 11, which only the `net11.0` host loads, and the numbers below are on SDK 10.

Since 2026-11-10 each scenario is its own test: `Fresh`, `Unchanged`, `BodyEdit` and `ApiEdit`. Each one is shaped like a CI run:

- The edits and `Unchanged` start from a clean clone at another path, with a cache that an earlier build filled.
- Build servers are shut down before every timed run, because a runner starts with none.
- A plain `dotnet build` of the same repo is timed beside it, and the number to compare is the ratio `mida / dotnet`. Seconds differ between machines, the ratio far less.
- Both times are the fastest of three. Between single runs of one commit the ratio moved by 7% on a laptop. With the fastest of three, two runs at 1024 projects agreed within 1%, and one scenario takes about four and a half minutes there.
- Since 2026-11-19 every timing, here, in `RealWorld` and in runs on a local repo, goes through BenchmarkDotNet (`tests/Mida.Tests/Timed.cs`), and a time is the median of `MIDA_BENCH_ITERATIONS` runs, 3 unless set, with BenchmarkDotNet's table in the report. Numbers below from before that date are fastest-of-three or single runs. The runs are in-process, `ColdStart`, one build per iteration, with the clean clone made and removed in untimed `IterationSetup` and `IterationCleanup`. BenchmarkDotNet runs every iteration of one side before the next side's, where the loop before alternated them, so load that drifts during a run biases the ratio more than it did.
- The test fails unless the run hits and misses exactly the projects the graph says.

Run: `MIDA_BENCH_COUNT=1024 dotnet test --project tests/Mida.Tests -f net10.0 --treenode-filter "/*/*/Benchmarks/*" --output Detailed`, or name one scenario in place of the `*`. The count is 128 unless set. Each scenario writes `TestResults/bench-<scenario>-<count>.md`. `MIDA_BENCH_TOOL` names an installed mida to run in place of the build beside the tests.

### Publish benchmarks

Run the Benchmark workflow manually with **Run the publish benchmarks only** selected. Each scenario runs on the eight-processor pool with the packed tool. The report is `TestResults/bench-<scenario>.md`. To run one scenario from the checkout, use

```sh
scripts/pool.sh 'dotnet test --project tests/Mida.Tests -c Release -f net10.0 --treenode-filter "/*/*/Benchmarks/PublishThree" --output Detailed' 3600s
```

| Scenario | Workload | MIDA settings |
|---|---|---|
| `PublishOne` | One web app | Single project |
| `PublishThree` | Three independent web apps in a solution | `--jobs 1`, `3` |
| `PublishFifty` | Fifty independent web apps in a solution | `--jobs 1`, `8`, `16`, `50` |
| `PublishContainer` | One SDK image archive, without a registry push | Single project with cold and warm base image caches |

Each case compares against `dotnet publish --no-build --no-restore` for the same project or solution. Each generated app serves a small JavaScript asset. Setup builds the solution once and restores the same snapshot of sources, assemblies and intermediate files before each publish. No frontend files change. The timer excludes setup, build server shutdown and verification. The median covers three publishes by default.

The check compares the complete published file set and contents. It ignores only the generated `Last-Modified` values in static web asset endpoint manifests. The archive check compares the application layer against the unmodified publish directory. Cold image runs start with a fresh SDK cache. Warm runs reuse downloaded base layers. These are single-project results. Parallel MIDA workers have private temporary caches.

The report includes whole-machine CPU load and peak anonymous memory sampled from the Linux cgroup every 100 ms. The memory figure includes the harness and excludes file cache. Short peaks can fall between samples.

#### Pool results, 2026-12-28 and 2026-12-29

Publishing 50 apps with eight workers fell from 20.494 s to 6.271 s, a 69% reduction. Sharing one MSBuild session brought it down to 7.026 s. Evaluating projects in parallel with a shared MSBuild evaluation context saved another 0.755 s. Eight workers remained the fastest MIDA setting tested on this machine.

The three timing columns show separate runs of the original implementation, the shared session with serial discovery, and the shared session with parallel discovery. Each is the median of three iterations on eight Linux processors with .NET 10. Each run also measured the SDK on the same machine. CPU and memory show the final run's median utilization and highest sampled memory. The one-, three- and fifty-app outputs matched the SDK across 9, 27 and 450 files respectively, with the date exception described above.

| Apps | Publisher | Image cache | Original | Shared session | Parallel discovery | CPU busy | Peak memory |
|---|---|---|---:|---:|---:|---:|---:|
| 1 | `dotnet` | — | 0.715 s | 0.717 s | 0.725 s | 33% | 1,075 MiB |
| 1 | `mida` | — | 1.323 s | 1.204 s | 1.211 s | 31% | 1,105 MiB |
| 3 | `dotnet` | — | 1.188 s | 1.110 s | 1.129 s | 51% | 1,212 MiB |
| 3 | `mida --jobs 1` | — | 4.724 s | 1.796 s | 1.800 s | 22% | 1,149 MiB |
| 3 | `mida --jobs 3` | — | 2.119 s | 1.617 s | 1.576 s | 34% | 955 MiB |
| 50 | `dotnet` | — | 5.032 s | 5.057 s | 5.153 s | 94% | 1,636 MiB |
| 50 | `mida --jobs 1` | — | 72.237 s | 9.949 s | 9.761 s | 28% | 1,098 MiB |
| 50 | `mida --jobs 8` | — | 20.494 s | 7.026 s | 6.271 s | 83% | 1,666 MiB |
| 50 | `mida --jobs 16` | — | 22.192 s | 9.226 s | 8.416 s | 87% | 2,103 MiB |
| 50 | `mida --jobs 50` | — | 24.877 s | 20.446 s | 17.413 s | 86% | 3,936 MiB |
| 1 + archive | `dotnet` | cold | 2.415 s | 2.674 s | 2.455 s | 15% | 830 MiB |
| 1 + archive | `mida` | cold | 3.104 s | 3.054 s | 3.246 s | 14% | 870 MiB |
| 1 + archive | `dotnet` | warm | 1.335 s | 1.306 s | 1.284 s | 14% | 789 MiB |
| 1 + archive | `mida` | warm | 1.985 s | 1.943 s | 1.904 s | 15% | 829 MiB |

The final SDK solution publish took 5.153 s. MIDA took 1.118 s longer and refreshed the static asset manifest for every app. This benchmark does not isolate the cost of that refresh or exercise late frontend changes. The publish tests cover files added after compilation.

The archive runs verified a single app with both cache states. Container publishes in a batch still use separate processes to avoid concurrent writes to a shared layer. The 50-app results apply to directory publishes only.

### `mida test`, 2026-11-17

`TestFresh`, `TestUnchanged`, `TestBodyEdit` and `TestApiEdit` time `mida test` beside `dotnet test --solution`, which builds as well. They also fail unless exactly the test projects above a miss ran. `BodyEdit`'s edit fails tests, as it must, and a failed run is not timed, so `TestBodyEdit` makes one that keeps the value (`"Name".ToString()`): one project misses, and the test projects above it run anyway, since a test key has no early cutoff. In `bench.yml` since 2026-11-17, with the pool's limit raised from 900 s to 1800 s for them.

128 projects, 28 of them tests, macOS arm64 with 16 processors and APFS, the build beside the tests, fastest of three. One machine and one run, so a first look and not a baseline:

| scenario | `dotnet test` | `mida test` | mida / dotnet | test projects run |
|---|---|---|---|---|
| `TestFresh` | 10.6 s | 11.0 s | 1.04 | 28 |
| `TestUnchanged` | 10.5 s | 0.7 s | 0.07 | 0 |
| `TestApiEdit` | 10.4 s | 5.5 s | 0.53 | 3 |

Again later that day on net10.0, after test keys hashed each node once and stored passes were looked up before any test started: `TestFresh` 0.97, `TestUnchanged` 0.07, `TestBodyEdit` 0.38 (9.8 s against 3.8 s, 3 test projects run), `TestApiEdit` 0.51.

Before test projects ran in parallel, `TestFresh` was 40.5 s against 12.1 s, 3.34, and `TestApiEdit` 0.71. Each generated test project takes about a second to start and run its one test.

A `dotnet test` that a test starts inherits `TESTINGPLATFORM_DOTNETTEST_EXECUTIONID` from the run it is in and hands it to all its test projects, and SDK 10.0.404's reporter then ends the process with "Unexpected test result for attempt '8' while the last attempt is '9'". `TestRepo.Start` removes the variable.

## In CI

`.github/workflows/bench.yml` runs the eight scenarios at 1024 projects, one job each, on every push to `main` that changes more than docs. Since 2026-11-16 the job on GitHub only submits the work: `scripts/pool.sh` runs it on a Cloud Build private pool through `cloudbuild.yaml`, streams the log and copies `TestResults` back. Every run then has the same machine type, which the hosted runners could not give: see the numbers below. That was a `c3-highcpu-22` until 2026-11-19 and is a `c3-highcpu-8` since, the `mida-8` pool, which mida is tuned for. Each job packs mida and installs it with `dotnet tool install`, so the tool package is what gets measured. The job summary shows the ratio beside that of the last green run on `main`, which it reads from that run's artifact. That column is how to tell whether a commit made mida faster, as long as both runs had the same CPU model. Each result stores its model in `bench-<scenario>-<count>.cpu`. When the two differ, the column names the other model, and the difference says nothing about the commit.

Since 2026-11-20 `bench.yml` and `realworld.yml` put the pool's test bucket behind every cache, through `MIDA_BENCH_BUCKET`, as CI has it. A run that fills a cache writes it to its local directory and to a prefix of its own in the bucket. A run with a filled cache starts from an empty local directory, as on a fresh runner, and reads that prefix with `--read-only`, as on a pull request, so that its misses do not change what the next repetition finds. Its misses therefore store nothing, which a push to `main` would. The bucket is in the pool's region, so egress is not measured. Without the variable, as on a laptop, every cache stays local. The first run through the bucket compares with a last run that had none.

The first run through the bucket, 2026-11-20, commit `9b86cf5`, at 1024 projects, one run of each job, beside the last column of [Profiling on the pool](#profiling-on-the-pool-2026-11-20), which had the same mida and a local cache. Its own "last run" column compared with a run before both tiering changes.

| scenario | local cache | through the bucket | result |
|---|---|---|---|
| Fresh | 0.79 | 0.79 | 1024 misses |
| TestFresh | 0.98 | 1.01 | 1024 misses, 231 test projects run |
| Unchanged | 0.48 | 0.53 | 1024 hits |
| BodyEdit | 0.55 | 0.61 | 1023 hits, 1 miss |
| ApiEdit | 0.59 | 0.63 | 950 hits, 74 misses |
| TestUnchanged | 0.44 | 0.50 | 1024 hits, 231 passes from the bucket |
| TestBodyEdit | 0.52 | 0.58 | 11 test projects run, 220 passed before |
| TestApiEdit | 0.56 | 0.59 | the same |

- Uploading costs an empty cache almost nothing: `Fresh` did not move and `TestFresh` moved by 0.03.
- Fetching costs a filled cache 0.04 to 0.06 of a plain build, 5 to 7 s at these sizes: `Unchanged` took 58.5 s against a plain 110.9 s. The bucket is in the pool's region, so a runner elsewhere pays more, and egress.
- No store warning in any job.

Each summary also says what the runner is: CPU model, memory, disk and how fast that disk writes and reads. For each of the three repetitions it says what the whole machine did meanwhile: CPU busy, iowait and steal, and the memory left.

First numbers, 2026-11-10, Ubuntu 24.04 x64 with 4 processors, two runs of commit `6a619fd`, from before the summary said what the runner is:

| scenario | dotnet build | mida build | mida / dotnet | the same commit again |
|---|---|---|---|---|
| Fresh | 114.2 s | 113.1 s | 0.99 | 1.22 |
| Unchanged | 119.4 s | 84.7 s | 0.71 | 0.71 |
| BodyEdit | 139.5 s | 108.0 s | 0.77 | 0.72 |
| ApiEdit | 116.4 s | 87.8 s | 0.75 | 0.71 |

`Unchanged` held, the edits moved by 6 to 8%, and `Fresh` moved by 23%: its `mida build` took 143.7 s in two runs and 113.1 s in one, against a plain build of 114 to 118 s in all three.

The next run, of commit `b4c2bc5`, has the readout. Since `6a619fd` only the benchmark changed, not mida:

| scenario | CPU | disk writes | dotnet build | mida build | mida / dotnet | the run before |
|---|---|---|---|---|---|---|
| Fresh | AMD EPYC 7763 | 405 MB/s | 117.2 s | 146.9 s | 1.25 | 1.22 |
| Unchanged | AMD EPYC 7763 | 412 MB/s | 117.7 s | 84.4 s | 0.72 | 0.71 |
| BodyEdit | AMD EPYC 7763 | 399 MB/s | 120.6 s | 85.8 s | 0.71 | 0.72 |
| ApiEdit | AMD EPYC 9V45 | 186 MB/s | 112.1 s | 94.3 s | 0.84 | 0.71 |

The three repetitions in one job agree: `Fresh` took 146.9, 147.0 and 151.7 s, `Unchanged` 84.4, 84.7 and 84.4 s. The differences are between runners:

- The three jobs on the EPYC 7763 repeated the run before within 3%. The job on the EPYC 9V45, whose disk writes half as fast, moved by 18%.
- The ratio does not cancel the hardware out, because the two builds load it differently. On the EPYC 7763 a plain build kept the processors 88% busy with 6% iowait, and a fresh `mida build` 95% busy with none. A run that hits kept them 60 to 63% busy with 28 to 31% iowait. On the slower disk, with 74 misses among the hits, that was 46 to 52% busy with 42 to 49% iowait, and the plain build had 28 to 35% iowait too. iowait only counts a processor with nothing else to do, so the 6% is a floor.
- So `Fresh` is 1.25 on the EPYC 7763. Earlier runs gave 1.24, 0.99 and 1.22, and what those ran on is not recorded, so 0.99 is the odd one but not explained.
- A fresh `mida build` used about 30% more CPU time than the plain build beside it: 95% of four processors for 147 s against 88% for 117 to 123 s. Which part costs that is not measured.
- A run of hits waits on the disk. ext4 does not clone, so every hit is a plain copy, and a built checkout of this size is 12 to 14 GB: six fit in the 85 GB the runner has free and seven did not.

A job takes 14 to 18 minutes. A hosted runner's disk does not hold seven built checkouts of this size, so each is deleted once it is timed.

The first run on the pool, 2026-11-16, commit `8dd187e`: Ubuntu 26.04 x64, 22 processors, Intel Xeon Platinum 8481C. Since the tables above mida got the changes of 2026-11-11 and the [stored graph](stored-graph.md):

| scenario | dotnet build | mida build | mida / dotnet | the run before, on a hosted runner | processors busy, iowait during mida |
|---|---|---|---|---|---|
| Fresh | 46.9 s | 54.6 s | 1.16 | 1.16 | 68%, 2% |
| Unchanged | 47.3 s | 17.5 s | 0.37 | 0.28 | 7%, 71% |
| BodyEdit | 47.5 s | 24.1 s | 0.51 | 0.64 | 16%, 49% |
| ApiEdit | 47.3 s | 28.0 s | 0.59 | 0.71 | 27%, 43% |

- The three repetitions of each agree within 2%, and the plain build is 46.9 to 48.2 s in all twelve.
- The ratios do not compare with the hosted runners': with 22 processors the plain build is 2.5 times faster, and a run of hits is not, because it waits on the disk. `Unchanged` keeps the processors 7% busy. So this run is the pool's baseline, and the next one is the first that says something about a commit.
- `Unchanged` on a hosted runner went from 0.71 on 2026-11-10 to 0.28 on 2026-11-14, on the same CPU model. That is the stored graph and the changes of 2026-11-11.

The first run under BenchmarkDotNet, 2026-11-19, commit `d1a6a0c`, same pool, medians of 3, beside the last run's fastest of three: Fresh 1.15 (1.18), Unchanged 0.37 (0.37), BodyEdit 0.52 (0.52), ApiEdit 0.59 (0.58), TestFresh 1.33 (1.30), TestUnchanged 0.32 (0.32), TestBodyEdit 0.48 (0.53), TestApiEdit 0.52 (0.54). Six moved by 2% or less, so the change of method moved little. That commit also unset `NUGET_XMLDOC_MODE` on the pool, so restore extracts XML docs since.

## Numbers

These tables predate the method above: one iteration, build servers left warm, and both edits made in one checkout after its hit.

macOS 27.2.0 arm64 (APFS), SDK 10, Debug. The 1024 column is from 2026-11-08, after the stall fix below. The 8 and 128 columns are from 2026-11-07 and predate the restore fix below, so they overstate restore. The generated projects are one class each, so compile is nearly free and these numbers are the cache's overhead, not its saving. The real saving shows on a repo whose compile costs something: see [local-store.md](local-store.md) and plan 4b item 4.

| scenario | 8 | 128 | 1024 |
|---|---|---|---|
| dotnet build, cold | 0.7 s | 3.9 s | 27.1 s |
| mida build, empty cache | 1.8 s | 9.1 s | 40.1 s |
| mida build, clean clone, all hits | 0.8 s | 5.2 s | 25.4 s |
| body edit of the widest leaf, 1 miss | 0.8 s | 5.1 s | 25.8 s |
| API edit of the widest leaf, closure misses | 1.3 s (5) | 6.6 s (23) | 27.6 s (74), was 62.0 s |
| cache size | 39 MB | 47 MB | 111 MB |
| key computation | 0.01 s | 0.2 s | 2 s |

Linux arm64 in a Docker container on macOS, overlay2, SDK 11 rc.3 through the `net11.0` host, 1024 projects, 2026-11-08. Overlay cannot clone, so every hit copies:

| scenario | 1024 |
|---|---|
| dotnet build, cold | 27.4 s |
| mida build, empty cache | 39.3 s |
| mida build, clean clone, all hits | 17.7 s |
| body edit of the widest leaf, 1 miss | 17.2 s |
| API edit of the widest leaf, 74 misses | 18.3 s |

Plain copies cost nothing visible here, because these outputs are small: the cache is 103 MB. That says nothing about a repo whose `bin/` folders hold gigabytes of package DLLs, which plan 4b item 4 still has to measure.

Findings:

- The first 1024 run had an all-hit run slower than a cold `dotnet build` (33 s against 27 s). The phases were restore 21.5 s, graph evaluation 6.4 s, prediction 0.9 s, graph build with 1024 hits 6 s. The in-process restore had no `MaxNodeCount`, so it ran on one node; with `ProcessorCount` it takes 11 s, the same as `dotnet restore`, and the table above is after that fix.
- MSBuild's floor on this repo is most of every row: a warm `dotnet build --no-restore` with nothing to compile takes 18.8 s, and compile is 2 to 3 s of the cold build. A cache can only remove compile, so here an all-hit run can at best be a few seconds under cold. Overhead per project: about 11 ms to evaluate, 6 ms per hit in the build including the key. If the benchmark should show a saving rather than a floor, give the generator a classes-per-project knob.
- A miss costs about 14 ms per project over a plain build at 1024 (43 s against 29 s). Storing is the likely cost.
- **74 misses among 950 hits took 62 s, slower than 1024 misses (43 s).** Fixed 2026-11-08: now 27.6 s, against 25.4 s for all hits. It was not superlinear work but two thread-pool starvations, found with `dotnet-dump` during the stall. In both, the CPU was idle and every pool thread waited on an MSBuild lock. Each hit's completion callback queues a pool item that takes that lock, so a burst of hits fills the pool, and the pool grows by about one thread per half second. Repeated runs swung between 30 s and 105 s.
  - `BuildManager.HandleResult` waits synchronously on the plugin's `HandleProjectFinishedAsync` while it holds the lock. The save awaited pool threads, which were queued behind that lock. The hook now captures target results and returns, the save runs in the background, and `EndBuildAsync` awaits every save. A project sharing a directory with another still saves inline, because a dependent may already write there. The hook's token is cancelled when the build ends, so background saves run without it.
  - MSBuild starts worker nodes inside the same lock, and on Unix each pipe handshake read completes on a pool thread. The first miss after many hits needed nodes, so node startup stalled. `mida build` now starts every node before the graph build, through a throwaway project that asks for one request per node. The nodes stay up for the session. An all-hit run pays node startup, about 1 s at 1024 projects. The project's temporary directory must outlive the nodes, because it is their working directory and evaluation fails once it is gone.
  - Rejected: `DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1` fixed the stall but leaked to child processes, and the Roslyn compiler server deadlocked on it. Inline, a continuation did a synchronous read of its own pipe. A higher thread-pool minimum (`DOTNET_ThreadPool_ForceMinWorkerThreads` 128 to 1100) made runs slower, up to 156 s.

## Where the time goes, 2026-11-11

128 projects, macOS arm64 with 16 processors, SDK 10.0.404, Release. Phases timed inside the mida process, medians of five runs:

| phase | all hits | all misses |
|---|---|---|
| restore | 2.96 s | 2.84 s |
| graph evaluation | 0.96 s | 0.95 s |
| starting the worker nodes | 0.57 s | 0.55 s |
| graph build | 0.56 s | 4.67 s |
| the rest | 0.27 s | 0.28 s |
| total | 5.32 s | 9.29 s |

So in an all-hit build mida's own code is the 0.56 s of the graph build, and the rest is MSBuild and NuGet. A trace of the mida process (`dotnet-trace`, sampled thread time) splits its busy thread time into graph evaluation 38%, restoring hits 20% and starting nodes 15%. Half of the hits' share is `clonefile`. More than half of the evaluation is MSBuild's `FileUtilities.MaybeAdjustFilePath`, which asks the OS for the current directory on every relative value it checks: `getcwd` alone is 8 of the 17 s of evaluation thread time. That is MSBuild's code on macOS, and Linux was not traced.

Three changes came out of it, each measured against the one before in alternating runs:

| change | what it shortens | all hits | all misses |
|---|---|---|---|
| Restore with NuGet's static graph evaluation | restore, 2.9 to 2.2 s | 5.3 to 4.65 s | 9.3 to 8.6 s |
| No background garbage collector in mida | graph evaluation, 0.98 to 0.80 s | 4.42 to 4.35 s | 8.71 to 8.54 s |
| Worker nodes start while the graph is evaluated | the wait for nodes, 0.5 to 0.06 s | 4.54 to 4.22 s | 8.58 to 8.38 s |

- With the default restore every worker node evaluates projects, and mida has one cold node per processor, because it runs none in its own process. With static graph evaluation NuGet reads the projects in one process. NuGet calls the mode experimental and says a few repos restore differently with it, so `-p:RestoreUseStaticGraphEvaluation=false` turns it off. On the generated repo both modes gave the same keys.
- The nodes start on another thread once the build session begins, which is now before the graph exists. The plugin MSBuild takes at that moment is a `DeferredPlugin` that answers "not applicable" until the real one is set. The nodes are still all up before the first hit, which is what the stall fix above needs. Evaluation slows from 0.8 to 1.0 s beside the starting nodes, so the net is 0.3 s.

The benchmark at 128 projects, old build and new one back to back:

| scenario | mida build before | after | mida / dotnet before | after |
|---|---|---|---|---|
| Fresh | 9.5 s | 8.7 s | 1.43 | 1.31 |
| Unchanged | 5.1 s | 4.1 s | 0.78 | 0.61 |
| BodyEdit | 5.8 s | 4.9 s | 0.83 | 0.77 |
| ApiEdit | 7.5 s | 6.7 s | 1.16 | 1.04 |

Tried and dropped:

- Server GC shortens graph evaluation further, 0.98 to 0.70 s, but the process grows from 260 MB to about 600 MB.
- `TieredPGO` off and `TieredCompilation` off made no difference to the total. Here, at 128 projects on macOS. On the 8-processor pool both pay off: see [Profiling on the pool](#profiling-on-the-pool-2026-11-20).
- `ProjectInstance.TranslateEntireState`, which sends mida's evaluated project to the node in place of a second evaluation there, made no difference to a fresh build.

What is left: restore is half of an all-hit build, 2.2 of 4.2 s, and nothing caches it. Starting nodes is a fixed cost, so that change matters less at 1024 projects, and none of this was measured there or on Linux.

## How much of a hit is MSBuild, 2026-11-11

Status: measured 2026-11-11. The three rows of the last table were built the next day, see [stored-graph.md](stored-graph.md). 128 projects, SDK 10, Debug, mida in Release, a clean clone at another path, build servers shut down first. Two machines: macOS arm64 with 16 processors on APFS, and Linux arm64 in an OrbStack container pinned to 4 cores (`--cpuset-cpus 0-3`) on an ext4 loop image, SDK 10.0.402. Phases are timed inside mida, medians of three runs. Linux runs that stalled on the disk, see below, are left out.

All hits:

| phase | macOS, 16 processors | Linux, 4 cores |
|---|---|---|
| start: runtime, Locator, `dotnet --version` | 0.13 s | 0.08 s |
| restore: the node that runs the target | 0.24 s | 0.17 s |
| restore: NuGet's process evaluates the 128 projects | 1.45 s | 0.80 s |
| restore: the rest of NuGet's process | 0.45 s | 0.30 s |
| graph evaluation in mida | 0.9 s | 0.69 s |
| prediction | 0.1 s | 0.11 s |
| graph build: 128 keys, 5,979 files restored | 0.68 s | 0.18 s |
| total | 4.1 s | 2.4 s |
| plain `dotnet build` | 6.7 s | 7.2 s |

The other scenarios, total and the graph build in it:

| scenario | macOS | Linux |
|---|---|---|
| Fresh, 128 misses | 8.2 s, 4.8 s | 9.1 s, 6.8 s |
| BodyEdit, 1 miss | 4.8 s, 1.4 s | 3.1 to 3.4 s, 0.8 to 0.95 s |
| ApiEdit, 23 misses | 6.35 s, 2.9 s | 4.4 s, 2.2 s |

Restore, evaluation and prediction cost the same in every scenario.

- **MSBuild evaluates the 128 projects twice, in two processes.** NuGet's does it inside restore, and mida's does it for the graph. With prediction that is 2.45 of 4.1 s on macOS and 1.6 of 2.4 s on Linux. mida's own work on a hit, the keys and the restored files, is 0.68 s and 0.18 s.
- Restore is evaluation. On macOS a restore with nothing to do took 1.76 s, against 1.98 s on a clean clone. NuGet's evaluation costs more than mida's, and it also builds its collect targets in each project, which it reports as "128 builds".
- A second evaluation in one process is hardly cheaper than the first, 0.67 s against 0.77 s on macOS. So hosting NuGet's static graph restore inside mida would save two process starts, 0.3 to 0.4 s, and not the evaluation. Its class is internal, and its targets would run tasks in mida's process.
- Evaluation alone, as wall time and CPU time by processor count (`DOTNET_PROCESSOR_COUNT`):

  | processors | macOS | Linux |
  |---|---|---|
  | 1 | 1.90 s, 1.9 s | 1.27 s, 1.3 s |
  | 2 | 1.25 s, 2.3 s | 0.87 s, 1.5 s |
  | 4 | 0.77 s, 2.4 s | 0.48 s, 1.3 s |
  | 8 | 0.68 s, 3.7 s | |
  | 16 | 0.70 s, 6.9 s | |

  On macOS it gains nothing past 4 processors, and at 16 three quarters of its CPU time is in the kernel. So macOS numbers overstate what evaluation costs on a Linux runner.
- **MSBuild's scheduler is not what a hit waits for.** A prototype served every hit from mida's own walk of the graph, dependencies first, before the build session begins, and began no session when all hit. The walk took as long as the graph build had: 0.67 s against 0.68 s on macOS, 0.19 s against 0.19 to 0.31 s on Linux. What it saved is the worker nodes, which start beside the evaluation and are never used: 4.2 to 3.8 s on macOS, 2.45 to 2.3 s on Linux. The keys are the same: a cache filled through the plugin hit 128 of 128 through the walk, with `ProjectGraph.GetTargetLists` and each node's `GlobalProperties` in place of the request's.
- **What an evaluation asks can be recorded through public API.** `EvaluationContext.Create` takes an `MSBuildFileSystemBase`. Per project it saw about 57 existence checks, 14 of them distinct, and 3 enumerations inside the repo, plus the search for `Directory.Build.*` above it. `ProjectInstance.ImportPaths` lists the imports: 394 distinct files, 258 of them in the repo, which is two restore outputs per project and the two shared props. `EnvironmentVariableReadEventArgs` named 5 variables. Not checked: a property function that reads a file itself, such as `[System.IO.File]::ReadAllText`, should not pass through it.
- **An all-hit build writes 1.56 GB to restore 46 MB of blobs.** Each of the 28 test projects gets 55 MB of package files in `bin/`, among them TUnit's native coverage binaries for every platform. APFS clones them, ext4 copies them. With hard links in place of copies the graph build took 0.10 s, not 0.23 s, and the build 2.5 s, not 2.7 s (medians of ten, alternating). That was an experiment: a write through such a link would change the blob. A plain `dotnet build` writes the same bytes.
- On the ext4 image about one run in four lost about a second in a phase that writes. A thread pool of 64 did not change that, and mounting with `commit=60` made it rarer, so it is the disk and not mida. Whether a hosted runner does the same is unknown.

Where MSBuild could come out of a hit, with all-hit times that are sums of the phases above, not measurements, except the first:

| change | macOS | Linux |
|---|---|---|
| today | 4.1 s | 2.4 s |
| Hits before the session, no nodes when all hit (the prototype) | 3.8 s | 2.3 s |
| and no evaluation in mida: a stored graph, used when every recorded question still has the same answer | about 2.9 s | about 1.5 s |
| and no restore: its outputs come from the store when the same check passes and the packages are on disk | about 0.8 s | about 0.3 s |

The last row reverses the plan's "Restore: not cached". Restore outputs hold absolute paths, a floating package version would stay where the stored restore resolved it, and `dotnet test --no-build` has not run on such outputs. A miss still needs MSBuild, and with it an evaluation of at least the projects that are not yet decided.

## Real-world repos

Built and first run 2026-11-11: `tests/Mida.Tests/RealWorld.cs` (`[Explicit]`) and `.github/workflows/realworld.yml`, which runs only when dispatched: on GitHub's hosted runners until 2026-11-19, on the Cloud Build pool since, with a 3-hour limit per job. The pool's account can reach only the two buckets in `scripts/pool-setup.sh`, so the other people's code these jobs build could at worst touch other builds' logs and results there. One test per repo, each a pinned tag:

| repo | projects | SDK its `global.json` selects |
|---|---|---|
| a web CMS, runnable | 227 | 10.0.200, `latestMajor`: the newest installed |
| an application framework, a library | 270 | 10.0.100, `latestFeature`: SDK 10 |

A test clones the tag once, restores there to fill the package cache, and then builds clean clones of that clone, each at its own path:

1. `dotnet build` with the two properties `mida build` injects, `ContinuousIntegrationBuild=true` and `IncludeSourceRevisionInInformationalVersion=false`.
2. The same again at another path. A file that differs between 1 and 2 is not deterministic, so it is listed and not compared.
3. `mida build` with an empty cache.
4. `mida build` at a third path with the cache that 3 filled.

It hashes every file under a `bin` directory, with each mention of the checkout's own path replaced by a token. So a file that names its checkout compares equal across checkouts, and a file that a hit restored with the writer's path in it does not. The test fails unless 3 and 4 left the same files with the same hashes as 1. It writes `TestResults/realworld-<test>.md` with the times, the hit and miss counts and the first 50 differences, and all of them in the `.txt` beside it. Until 2026-11-19 the plain time was the faster of 1 and 2, and each mida time a single run. Since then BenchmarkDotNet runs each of plain, 3 and 4 `MIDA_BENCH_ITERATIONS` times, 3 unless set, every plain build one folder deeper than the last, and the times are medians. So a real-world job takes about three times as long as before. It needs at least 2 iterations, since the files that differ between plain builds are only found with two. Every plain build after the first stands for 2, and the n-th run of 4 reads the cache that the n-th run of 3 filled.

`RealWorld/Local`, `LocalTests` and `LocalEdits`, added 2026-11-19, run the same on a repo on this machine: `MIDA_LOCAL_REPO` is the folder that holds the solution, which may be inside the git repo, `MIDA_LOCAL_SOLUTION` the solution, `MIDA_LOCAL_BRANCH` the branch, `main` unless set, and `MIDA_LOCAL_MAYFAIL` the test projects that may fail. The repo is cloned, so its own tree is left alone. `LocalEdits` fills the cache once, then times a plain build beside `mida build` after a comment in 1 and in 10 projects, and after a new public type in 1 and in 10. Run locally, these check correctness only: since 2026-11-19 only a run on Google Cloud Build gives times to report ([AGENTS.md](../../AGENTS.md)).

The real-world test of the web CMS's test projects, added 2026-11-17, times `dotnet test --solution` beside `mida test` with an empty cache, then `mida test` in a clean clone at another path with the cache filled. It fails unless that last run runs exactly the test projects that failed before and takes the rest from the store. A test project that fails upstream is listed in the report, with the whole output in the `.txt` beside it, and does not fail the test. The framework has no such test: its tests are on an older test framework and VSTest, which `mida test` refuses. First run, macOS arm64 with 16 processors, the build beside the tests:

| repo | dotnet test | mida test, empty cache | mida / dotnet | mida test, filled cache | mida / dotnet |
|---|---|---|---|---|---|
| the web CMS | 67.8 s | 68.2 s | 1.00 | 11.6 s | 0.17 |

Four test projects. One, a browser-driven test project whose browser was not installed, failed in every run, `dotnet test`'s too, so the filled run ran it again and took the other three from the store. The build comparison on the same day still had 448 hits and no node without a key: 44.8 s, 48.0 s (1.07) and 7.7 s (0.17).

The same on GitHub Actions on 2026-11-17, `ubuntu-latest` x64, four processors, commit `462f77a`: 237.3 s for `dotnet test`, 229.8 s with an empty cache (0.97) and 19.0 s with a filled one (0.08), which ran only the browser-driven test project again. The run before it, at `5a295db`, also failed the main unit test project in both mida runs, on one test of 2,298 (among search index lock timeouts), and passed it in the next: flaky upstream.

A second test, added 2026-11-18, does the same for an SDK repo with 80 test projects, at a pinned tag (167 projects, none multi-targeted, SDK 10.0.403 `latestFeature`). Every run passes a property that points one project's download at the public npm registry, because that project downloads a CLI at build time from a private feed that answers 401 outside the repo's owner. A plain `dotnet test --solution` on macOS arm64 with 16 processors ran 80 test projects and 21,418 tests in 13.5 minutes, and four test projects failed, which the test allows: the core test project expects the commit in its informational version, which `IncludeSourceRevisionInInformationalVersion=false` leaves out; two others could not restore their recordings through the test proxy's git step; the server's test project needs `pwsh`. On GitHub Actions only the first of the four failed. A built checkout is 26 GB, mostly packages copied into every test project's `bin`; the runner had 86 GB free.

First run on GitHub Actions, 2026-11-18, `ubuntu-latest` x64, four processors, commit `23f2402`, passed:

| repo | dotnet test | mida test, empty cache | mida / dotnet | mida test, filled cache | mida / dotnet |
|---|---|---|---|---|---|
| the SDK repo | 680.5 s | 631.8 s | 0.93 | 82.5 s | 0.12 |

167 keys and 167 hits. The filled run ran the core test project again, which failed in every run, and took the other 79 from the store. In the same run the web CMS's tests were 214.0 s, 208.2 s (0.97) and 16.4 s (0.08), its build 145.3 s, 160.6 s (1.11) and 13.6 s (0.09), and the framework's build 125.1 s, 173.9 s (1.39) and 102.1 s (0.82).

The real-world test of a cloud app stack, added 2026-11-18, builds it at a pinned tag (483 projects, 74 multi-targeted, SDK 11.0.100), as a build comparison only, since its tests need Docker. The app stack's own CI builds through its shared build SDK's `./build.sh`, but the solution builds with `dotnet build` as well, given one thing: that build SDK's props set `NuGetPackageRoot` to `<repo>/.packages/` when `ContinuousIntegrationBuild` is true and `NUGET_PACKAGES` is not set. A restore without that property fills the default folder, and the build then looks in `.packages/`: every netstandard2.0 project loses `NETStandard.Library.targets`, whose import is conditioned on `Exists`, and 3,510 errors follow. So the test sets `NUGET_PACKAGES` to the default folder when it is unset. With it the plain parallel build took 88 s on macOS with a warm package folder, 0 warnings, and a built checkout is 17 GB. The same holds for any repo on that build SDK under `mida build`, which always sets `ContinuousIntegrationBuild`; what mida does there without `NUGET_PACKAGES` is not tried.

Its first runs found two mida bugs. A build-time reference to a project without a key threw `KeyNotFoundException` (it now says `its build-time reference X has no key`), which costs 118 nodes here, all through one build-tasks project on `net10.0;net472`. And a source file that one Blazor hosting project writes outside its output directories was missing after a hit, so a dependent's copy failed; such a project now gets no key ([relocation.md](relocation.md)), three here. The comparison skips files that come and go in a directory where the two plain builds' names differed too, such as fingerprinted `.wasm` files, and a folder under `artifacts/bin/` that holds a script's own build that no project owns. First passing run, macOS arm64, 16 processors, 2026-11-18:

| repo | dotnet build | mida build, empty cache | mida / dotnet | mida build, filled cache | mida / dotnet |
|---|---|---|---|---|---|
| the app stack | 138.0 s | 168.5 s | 1.22 | 70.0 s | 0.51 |

282 keys, 282 hits; 222 nodes without a key (219 multi-targeted, 3 that copy a file written outside their outputs) and 118 whose key could not be computed. Cache 1,063 MB. The run before, with the same code but the stricter comparison, gave 0.90 and 0.44.

First run on GitHub Actions, 2026-11-18, `ubuntu-latest` x64, four processors, commit `68eef76`, all five real-world tests passed. The app stack: 476.1 s plain, 444.5 s empty (0.93), 215.8 s filled (0.45), the same counts as on macOS and the same files as `dotnet build`. In the same run: the web CMS 0.10, the framework 0.80, the web CMS's tests 0.08, the SDK repo's tests 0.12, each with the key counts of the runs before, so the new rule took no keys there.

First runs on the Cloud Build pool, 2026-11-19, Ubuntu 26.04 x64, 22 processors, the medians of 3 runs under BenchmarkDotNet, every test passed:

| test | commit | plain | mida, empty cache | mida / plain | mida, filled cache | mida / plain |
|---|---|---|---|---|---|---|
| web CMS | `296b218` | 65.0 s | 70.7 s | 1.09 | 7.8 s | 0.12 |
| framework | `296b218` | 41.3 s | 61.4 s | 1.49 | 32.0 s | 0.77 |
| app stack | `7f12fd1` | 203.1 s | 208.6 s | 1.03 | 96.9 s | 0.48 |
| web CMS tests | `d1a6a0c` | 101.3 s | 101.7 s | 1.00 | 9.4 s | 0.09 |
| SDK repo tests | `0882a70` | 327.3 s | 344.0 s | 1.05 | 41.4 s | 0.13 |

- Every mida build left the same files under `bin` as `dotnet build`, and every filled `mida test` ran only what had failed with the empty cache: 1 of the SDK repo's 80 test projects.
- The key counts match the runs before: the app stack 282 keys and 282 hits, with 219 multi-targeted nodes, 3 under the copies rule and 118 not computable.
- Getting there took four fixes, none of them in mida. The SDK image sets `NUGET_XMLDOC_MODE=skip`, which failed the app stack's configuration schema check, so `cloudbuild.yaml` unsets it. The app stack's sample projects reference its analyzers project with `TargetFramework=netstandard2.0` and the solution without, so plain `dotnet build` built it twice at once, and 2 of 4 plain builds on 22 processors failed on its `deps.json`: the test passes the repo's property that skips that reference to every build. The SDK repo's test proxy prints "restore failed with exit code 1", which counted as a failed project until only mida's lines counted. And `scripts/pool.sh` reads the build's status every 30 s, since `gcloud builds log --stream` asks every second and 14 jobs at once passed the project's 600 requests a minute.
- On the pool, git in one of the SDK repo's test projects could not reach github.com for 131 s in all three mida runs with an empty cache and in none of the plain ones, so it may fail. Whether `mida test` running more test projects at once than `dotnet test` brought that on is not checked.
- The app stack has 539 files that differ between its three plain builds, 322 of them DLLs. They are not compared, so a file mida got wrong among them would not show.
- With 22 processors a plain build is 2 to 3 times faster than on a hosted runner and a hit is not, as for the benchmark above, so these ratios do not compare with the hosted runners'.

How busy the 22 processors were, the same day, commit `ae0c7f2`, run 44531779329, in which all five passed again with ratios within 0.06 of the table above. Each is the range over the three runs of a side, as the share of all processors busy and in iowait:

| test | plain | mida, empty cache | mida, filled cache |
|---|---|---|---|
| app stack | 80 to 84%, 0 to 2% | 84 to 87%, 0% | 72 to 74%, 2 to 3% |
| framework | 59 to 73%, 1 to 2% | 72 to 74%, 0% | 82%, 0% |
| web CMS | 68 to 74%, 1% | 69 to 70%, 0 to 1% | 29 to 31%, 4 to 5% |
| web CMS tests | 57 to 59%, 0 to 1% | 57 to 59%, 0 to 1% | 27 to 28%, 1 to 4% |
| SDK repo tests | 20 to 24%, 4 to 6% | 21 to 24%, 5 to 6% | 5%, 43 to 47% |

- A plain build of a large repo keeps 13 to 18 of the 22 busy on average, and mida with an empty cache the same, so neither saturates the machine and both would slow on fewer.
- With a filled cache, what is left decides. The app stack and the framework rebuild their multi-targeted projects, so they stay CPU-bound. The web CMS, which hits everywhere, uses 6 or 7 processors. The SDK repo's filled run waits on the disk, as the benchmark's hits do.
- The SDK repo's tests keep only about 5 processors busy under either runner: they wait on the test proxy and on replayed calls, not on the CPU.
- These are averages over a run, which hide peaks and stretches on one processor.

The same on a second pool, `mida-8`, c3-highcpu-8 workers with 8 processors and 16 GB, 2026-11-19, commit `b883b53`, benchmark run 44540603533 and real-world run 44540611329, every test passed. Its disk wrote 1 GiB at 205 MB/s, against 558 MB/s on `mida`: Google Cloud caps a disk's throughput partly by the machine's processors. Ratios, mida over plain, 8 processors beside 22:

| test | plain, 8 | mida empty / plain, 8 and 22 | mida filled / plain, 8 and 22 |
|---|---|---|---|
| Benchmark Fresh | 111.9 s | 0.93, 1.15 | |
| Benchmark Unchanged | 110.8 s | | 0.51, 0.37 |
| Benchmark BodyEdit | 112.4 s | | 0.57, 0.52 |
| Benchmark ApiEdit | 112.3 s | | 0.61, 0.59 |
| Benchmark TestFresh | 125.0 s | 1.10, 1.33 | |
| Benchmark TestUnchanged | 124.7 s | | 0.43, 0.32 |
| Benchmark TestBodyEdit | 121.9 s | | 0.53, 0.48 |
| Benchmark TestApiEdit | 123.3 s | | 0.60, 0.52 |
| app stack | 377.6 s | 0.97, 1.03 | 0.47, 0.49 |
| framework | 71.2 s | 1.49, 1.56 | 0.87, 0.82 |
| web CMS | 129.0 s | 1.06, 1.05 | 0.10, 0.12 |
| web CMS tests | 171.4 s | 1.03, 1.03 | 0.08, 0.10 |
| SDK repo tests | 429.8 s | 1.10, 1.08 | 0.26, 0.13 |

- A plain build took 1.9 to 2.4 times as long on 8 processors, and kept 74 to 86% of them busy, so the CPU limits it there.
- A run that restores much from the cache waits on the slower disk: the benchmark's `Unchanged` 86% in iowait, the SDK repo's filled run 79%. Those ratios got worse, the SDK repo's twice as bad. Where little is restored or much is rebuilt, the ratio barely moved.
- An empty-cache build got relatively cheaper, since the plain build beside it waits on the disk too.
- So on 8 processors the disk, not the processors, is what a hit needs.
- Since 2026-11-19 `mida-8` is the only pool, and the machine mida is tuned for: a small machine with a slow disk is closer to a developer's or a typical CI runner's than 22 processors, and it shows the cost of a hit instead of hiding it. The numbers above it are on `mida`, the 22-processor pool, which was removed that day.

The baseline on `mida-8` to optimize from, 2026-11-19, commit `63f697b`, benchmark run 44581954505 and real-world run 44581954603, every test passed, the empty-cache builds left the same files as `dotnet build`. Ratios are mida over plain:

| test | plain | mida, empty cache | mida, filled cache |
|---|---|---|---|
| Benchmark Fresh / Unchanged / BodyEdit / ApiEdit | 111.6 to 112.6 s | 0.91 | 0.48 / 0.59 / 0.62 |
| Benchmark TestFresh / TestUnchanged / TestBodyEdit / TestApiEdit | 120.7 to 124.7 s | 1.11 | 0.44 / 0.53 / 0.59 |
| app stack | 395.0 s | 0.89 | 0.43 |
| framework | 72.1 s | 1.47 | 0.87 |
| web CMS | 127.7 s | 1.06 | 0.10 |
| web CMS tests | 176.0 s | 1.01 | 0.08 |
| SDK repo tests | 432.0 s | 1.06 | 0.26 |

Every ratio is within 0.04 of the first run on `mida-8` above, except the app stack's empty cache, 0.89 against 0.97, whose plain build took 395.0 s against 377.6 s.

Run one: `dotnet test --project tests/Mida.Tests -f net11.0 --treenode-filter "/*/*/RealWorld/<test>" --output Detailed`, with the test's name in place of `<test>`. The net11.0 build of mida loads either SDK, and the net10.0 build refuses the web CMS on a machine that also has SDK 11.

First run, 2026-11-11, in an OrbStack container on four pinned cores, Ubuntu 24.04 arm64, ext4 loop image, SDK 10.0.402 and 11.0.100, mida's net11.0 build from the working tree. Both tests passed:

| repo | dotnet build | mida build, empty cache | mida / dotnet | mida build, filled cache | mida / dotnet | filled cache |
|---|---|---|---|---|---|---|
| the framework | 51.9 s | 68.4 s | 1.32 | 60.0 s | 1.16 | 163 keys, 122 hits, 41 misses |
| the web CMS | 85.8 s | 91.9 s | 1.07 | 95.6 s | 1.11 | 0 keys |

- The framework: 56,397 files under `bin`, of which 450 differ between the two plain builds, by their names mostly test projects' executables and assemblies. Every other file is the same after both mida builds. The two plain builds took 75.2 s and 51.9 s, so one run each says little about the ratio.
- The framework's 41 misses in an unchanged clone are all "static web assets name this checkout": 33 of the 45 Web and Razor SDK projects and 8 projects that copy their manifests. All 163 keys are the same at both paths. Neither build said so, because that line went to MSBuild's logger as a message and the console logger is quiet. It is now printed as a `mida:` line.
- The web CMS gets no keys: every project sets `TargetFrameworks`, with the one value `net10.0`, and a multi-targeted project is not cached. So this run compared three plain builds. Fixed 2026-11-12 ([cache-key.md](cache-key.md)), and the same test then gave 448 keys, two for each project: 88.5 s plain, 119.0 s with an empty cache (1.34), and 76.9 s with a filled one (0.87) on 339 hits and 109 misses. Which projects miss is not looked at yet.
- The framework again on 2026-11-12, once static web asset manifests were stored with tokens ([static-web-assets.md](static-web-assets.md)), same container on a 48 GB ext4 image (12 GB ran out): 49.2 s plain (the faster of 69.0 s and 49.2 s), 65.4 s with an empty cache (1.33), and 37.0 s with a filled one (0.75) on 163 hits and 0 misses, against 1.16 and 41 misses before. Both mida builds left the same files under `bin` as `dotnet build`, and neither said "not stored" or "different outputs". Cache 1,007 MB.
- Both on GitHub Actions on 2026-11-12, `ubuntu-latest` x64, four processors, after the static web asset change. Both passed, and both mida builds left the same files under `bin` as `dotnet build`. The framework: 127.0 s plain (the faster of 174.1 s and 127.0 s), 168.8 s empty (1.33), 101.5 s filled (0.80) on 163 hits and 0 misses. The web CMS: 212.4 s plain (the faster of 218.0 s and 212.4 s), 208.1 s empty (0.98), 19.9 s filled (0.09) on 448 hits and 0 misses, so its 109 misses were this too.
- Both again on 2026-11-16, same kind of runner, commit `8dd187e`, both passed. The framework: 123.2 s plain (the faster of 180.6 s and 123.2 s), 169.8 s empty (1.38), 100.7 s filled (0.82) on 163 hits. The web CMS: 162.9 s plain, 177.8 s empty (1.09), 16.8 s filled (0.10) on 448 hits. The framework's 0.82 is its 107 multi-targeted projects, which have no key ([multi-targeting.md](multi-targeting.md)).
- The web CMS's own assemblies differ between two plain builds: 9,089 of 17,957 files, about 250 assemblies and their copies. The assembly holds the full path of its PDB, since `SourceRoot` has the package folder and not the repo, so `PathMap` maps nothing in the checkout. The repo references `Microsoft.SourceLink.GitHub` 10.0.300 as a `GlobalPackageReference` and built on SDK 11. Which of the two leaves the repo's root out is not checked.

Not covered: `obj`, starting the app, and edits. The plan for edits stands: the scenarios 0 to 3, with one generic partial edit: append a comment line to a `.cs` in a leaf project. That changes the key but not the reference assembly, so it checks early cutoff without knowing the repo. API edits need repo knowledge, so skip them there.

Two filters: the repo must build with SDK 10 or 11 (`global.json`), and repos on the .NET team's shared build SDK (the app stack, the .NET runtime, the C# compiler, ASP.NET Core and others) bootstrap their own SDK through `eng/build.sh`, so they cost weeks, not an afternoon. The .NET runtime is out for good: native code, custom build. The app stack's solution builds with `dotnet build` once `NUGET_PACKAGES` is set, see above. Plain-SDK repos of real size to try first, in order: the 49-project repo the plan already names, the web CMS, an AI SDK's .NET folder, a telemetry library, an actor framework. Their SDK pins and project counts are unchecked.

## Profiling on the pool, 2026-11-20

Starting from the `mida-8` baseline above. `scripts/profile-mida.sh` stands in for mida as `MIDA_BENCH_TOOL` and leaves, per run, `MIDA_TIMINGS` phases, a `dotnet-trace` of the mida process, its `System.Runtime` counters and the bytes the machine wrote. `MIDA_EXTRA_ARGS` adds arguments to every run and `MIDA_PROFILE_ENV` variables for mida and everything it starts. Submitted with `scripts/pool.sh`, which uploads the working tree, so no commit is needed:

`MIDA_PROFILE_DIR="$PWD/TestResults/profile" MIDA_BENCH_ITERATIONS=2 MIDA_BENCH_TOOL="$PWD/scripts/profile-mida.sh" dotnet test --project tests/Mida.Tests -f net11.0 --treenode-filter "/*/*/RealWorld/<test>"`, with the framework's test in place of `<test>`, after installing `dotnet-trace`, `dotnet-counters` and the packed mida as the workflows do.

A traced run's BenchmarkDotNet time is not a result. The phases below are from inside mida and are compared only with other traced runs. The ratios are untraced runs of the full suite, as `bench.yml` and `realworld.yml` run it, one run each.

What the profiles said:

- **A run of hits is at the disk's floor.** `Unchanged` at 1024 projects spent 53 s restoring hits, while the machine wrote 12.6 GB, 235 MB/s on a disk that writes about 205 MB/s, with the processors 9% busy. No change to mida's code moves it. Only writing fewer bytes would.
- **An empty-cache build of the framework spent 35 s before its first project built:** restore 20.4 s, graph evaluation 11.1 s, prediction 3.1 s. Its build phase alone, 76 s, was about as long as a whole plain build: 72.1 s in the baseline, 89.0 s in that run.
- **The JIT was a quarter of mida's CPU time.** It took 25 to 28 s of mida's 110 to 135 s of CPU time on the framework, compiling 200 to 800 methods a second through graph evaluation and the first half of the build. In graph evaluation 38% of the running samples were struct copies inside MSBuild's evaluator.
- **Saving outputs costs the framework about 4 s of the build phase:** 70.6 s with `--read-only`, against 74.5 s. Of the managed samples on a processor in that phase, MSBuild's log packets took 20%, saving 12% and keys 10%, so nothing single stands out.

The framework, phases of traced runs in seconds, the mean of two, empty cache then filled:

| change | restore | graph evaluation | prediction | build | wall, empty | wall, filled |
|---|---|---|---|---|---|---|
| none | 20.4 | 11.1 | 3.1 | 76.2 | 111.4 | 66.3 |
| `-p:RestoreUseStaticGraphEvaluation=false` | 32.4 | 9.3 | 2.8 | 74.4 | | 94.4 |
| `<TieredPGO>false</TieredPGO>` in mida | 21.0 | 6.3 | 2.1 | 77.3 | 107.3 | 60.7 |
| `<TieredCompilation>false</TieredCompilation>` in mida | 21.4 | 5.5 | 2.0 | 74.5 | 103.9 | 59.0 |
| and `DOTNET_TieredPGO=0` for every process mida starts | 11.8 | 5.7 | 2.0 | 60.1 | 80.2 | 47.0 |
| and `DOTNET_TieredCompilation=0` for them instead | 12.5 | 5.6 | 2.0 | 61.5 | 82.1 | 47.2 |

- Static graph restore stays: off, restore took 12 s longer here, and 26.0 s against 15.8 s at 1024 generated projects. With it off the filled run restored again, for 33 s.
- The processes mida starts, NuGet's restore, the worker nodes and the compiler server, are as cold as mida: in a benchmark every build server is shut down first, and on a CI runner each build starts them. Without PGO's instrumented tier the summed build time of the web CMS's 448 projects fell from 4,797 s to 2,070 s.

So two changes, each measured over the full suite on the pool. `<TieredCompilation>false</TieredCompilation>` in `Mida.csproj`, commit `6ae5390`, and then `DOTNET_TieredPGO=0` for every process mida starts, set in `Program.Run` unless the user set it. Ratios are mida over plain:

| test | baseline | `TieredCompilation` off | and `DOTNET_TieredPGO=0` below |
|---|---|---|---|
| Benchmark Fresh | 0.91 | 0.87 | 0.79 |
| Benchmark Unchanged / BodyEdit / ApiEdit | 0.48 / 0.59 / 0.62 | 0.48 / 0.56 / 0.60 | 0.48 / 0.55 / 0.59 |
| Benchmark TestFresh | 1.11 | 1.08 | 0.98 |
| Benchmark TestUnchanged / TestBodyEdit / TestApiEdit | 0.44 / 0.53 / 0.59 | 0.45 / 0.52 / 0.56 | 0.44 / 0.52 / 0.56 |
| framework, empty / filled | 1.47 / 0.87 | 1.49 / 0.81 | 1.14 / 0.68 |
| web CMS, empty / filled | 1.06 / 0.10 | 1.03 / 0.10 | 0.59 / 0.08 |
| web CMS tests, empty / filled | 1.01 / 0.08 | 1.00 / 0.08 | 0.60 / 0.07 |
| app stack, empty / filled | 0.89 / 0.43 | 0.95 / 0.45 | 0.59 / 0.31 |
| SDK repo tests, empty / filled | 1.06 / 0.26 | 1.07 / 0.25 | 1.04 / 0.25 |

- Every test passed, with the same hits and misses as the baseline, and every mida build left the same files as `dotnet build`.
- The first change alone moved only the framework's filled ratio past the 0.04 that two baseline runs differed by: its mida build took 55.7 s, not 62.7 s. That and the halved evaluation are why it stays. The app stack's empty ratio rose because its plain build was faster that time, 373.5 s against 395.0 s, while mida took 353.8 s against 351.6 s.
- The hits did not move, as the disk's floor says they cannot.
- The SDK repo's tests, which `mida test` starts with the variable too, did not get slower, and that run's time is mostly its tests.
- **Much of the second change would speed up a plain build too.** The plain side never gets the variable. Run again with `DOTNET_TieredPGO=0` exported for the whole `dotnet test`, so for plain as well, one run each:

  | test | plain | mida | mida / plain | filled / plain |
  |---|---|---|---|---|
  | Benchmark Fresh | 95.7 s, was 111.8 s | 85.6 s | 0.89 | |
  | web CMS | 73.5 s, was 126.9 s | 75.2 s | 1.02 | 0.14 |
  | framework | 65.0 s, was 68.0 s | 80.5 s | 1.24 | 0.73 |

  So the web CMS's 0.59 is mostly the compiler running faster, which a plain build gets from the same variable. mida's own overhead there is about what it was, 1.02 against 1.06. The framework's plain build barely gains, so most of mida's gain there is its own, beginning with the static graph restore in NuGet's own process, 21.4 s to 11.8 s. Why its build phase gained 14 s and plain's whole build 3 s is not looked into. A user's absolute times are what fell: the web CMS's empty-cache `mida build` took 74.7 s, not 131.0 s.
- Tiering off costs a run that needs little: the framework with a filled cache reached its hits 0.78 s after starting, against 0.71 s.

Not done:

- Hard links from the store in place of copies would cut what a hit writes, which is the floor of every filled-cache ratio. [How much of a hit is MSBuild](#how-much-of-a-hit-is-msbuild-2026-11-11) tried them and set them aside, because a build that writes into a linked file would change the blob.
- `mida test` was not profiled on its own. TestFresh moved with the build.
- `DOTNET_TieredPGO=0` reaches every test process `mida test` starts and a compiler server that outlives mida. Only cold processes were measured, so a warm server or a long CPU-bound test suite could be slower without PGO.
- Saving outputs, about 4 s of the framework's build phase, is not shortened.

## Clean-clone replay of a distributed app framework, 2026-12-13

This workload had the largest filled-to-empty mida build ratio in the earlier run, 128.2 / 234.5 s (54.7%). The intervening multi-target and store changes were already present at `f27d887`. Its single diagnostic run took 41.7 s filled and omitted shared tools. The harness needs multiple plain builds to identify variable files.

BenchmarkDotNet medians of three runs per side on `mida-8`, packed Release tool on .NET 11, with packages already downloaded. Each filled run started in a new clone with an empty local store and a read-only GCS prefix.

| Version | Plain | Empty | Filled | Filled / empty | Local cache |
|---|---:|---:|---:|---:|---:|
| Five installer projects left to MSBuild | 373.5 s | 228.8 s | 54.7 s | 23.9% | 1,079 MB |
| Shared installation cached once | 371.8 s | 234.6 s | 34.8 s | 14.8% | 1,839 MB |

Both passed the file comparison. Of 57,963 entries under bin, 538 varied between plain builds. The harness also excludes an auxiliary file-based app. An intermediate run took 28.5 s filled but missed 595 stable files, so it failed.

All three shared-cache replays hit 622 nodes with zero misses. The median run spent 15.9 s reaching the cache walk, including 8.7 s restoring packages and 5.6 s evaluating the graph. A property function reads a file outside the recorded evaluation questions. The walk and materialization took 18.8 s, and the MSBuild build phase took 0.0 s.

Each replay fetched 11,972 objects (1.84 GB), peaking at 305–316 concurrent GETs. The worker recorded about 3.59 GB of writes per whole replay, including restore. These counters cannot establish sustained device throughput during materialization. The graph and restore work remains an independent cost.

## Selecting tests before restoring build outputs, 2026-12-15

BenchmarkDotNet medians of three runs on `mida-8`. Filled runs used a read-only bucket with no persistent local cache. Earlier medians include other code changes since those measurements.

| Workload | Plain .NET | Empty | Filled | Earlier filled |
|---|---:|---:|---:|---:|
| 128 generated projects, unchanged tests | 22.7 s | — | 1.0 s | — |
| 80 test projects, one failure | 429.8 s | 422.4 s | 16.3 s | 119.0 s |
| Distributed app framework, build | 381.8 s | 238.0 s | 30.7 s | 34.8 s |

Each generated replay loaded 28 passes from one solution entry and built zero projects. The larger suite reused 79 passes and restored 71 of 167 nodes to rerun the failing project. Plain, empty and filled runs all returned exit code 2.

All three framework replays loaded 623 manifests, hit 622 nodes and missed none. Both cache cases passed the same file comparison with the exclusions above. An item transform uses `Exists()` to select project references. MIDA cannot track those candidates yet, so it still restores and evaluates this graph.
