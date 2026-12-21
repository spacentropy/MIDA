# NuGet caching on a fresh runner

`mida build` and `mida test` automatically cache NuGet packages alongside build outputs. A fresh runner can reuse those packages without downloading them from the feed again. NuGet still resolves dependencies, checks lock files and runs the configured audit.

## Using the cache

```sh
mida test -c Release --cache 'gs://<bucket>/mida'
```

Give each job an empty package folder. The usual NuGet location works. Use `--read-only` for readers. Start with a fresh folder when switching stores.

If a job needs the downloaded `.nupkg` files themselves, run `--evaluate` with a fresh folder. That runs SDK restore and evaluation without reading or saving a graph or package snapshot.

**Trust the writer and authorize every reader.** A hit reuses files installed by the writer, including private packages and build targets. The store's hashes detect corruption. Anyone with write access can supply code. Keep separate stores across trust boundaries.

Use one HTTPS or local feed with immutable package versions. A solution in `build/` and projects in `src/` can share a root `NuGet.Config`. A separate config on a project's path or a solution import requires SDK installation.

MIDA also uses SDK installation for required signatures, trusted signers, explicit verification or revocation settings, configured source credentials, fallback folders, restore overrides and graphs whose restore inputs cannot be reused safely. Existing package directories are never replaced.

## How it works

1. **Look up the snapshot.** Check a stored graph's source inputs and independent filesystem probes. MIDA looks up a list of archive hashes using the graph digest, archive format, SDK, platform, feed, NuGet configuration and XML documentation setting.
2. **Read in parallel.** Verify each archive through the existing content-addressed store and extract it to staging. Check all expected package markers before moving package directories into place. A missing or damaged archive leaves the SDK to fetch packages.
3. **Run one SDK restore.** NuGet finds installed packages on a hit and fetches missing packages on a miss. A failed restore fails the command. MIDA rechecks generated imports and filesystem probes before using the graph. A marker in the package folder keeps retries from skipping restore after a failure. An SDK restore must succeed for that solution and store before [ordinary graph reuse](stored-graph.md) resumes.
4. **Save on a miss.** After a successful restore, MIDA can add a snapshot to an existing graph or one it just stored. It groups package IDs by size into at most eight archives and uploads each one as soon as compression finishes. Compilation can start when the last archive is in memory, so build targets cannot change the snapshot. MIDA publishes the list of hashes only after every upload succeeds. Budget memory for all active transfers. A read-only job never publishes.

The .NET 11 tool uses `TarWriter` and [`ZstandardStream`](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/libraries#zstandard-compression) for tar.zst. The .NET 10 tool uses the built-in Brotli stream at quality 2 for tar.br. The tool runtime selects the format, so the .NET 11 tool also uses Zstandard for solutions pinned to SDK 10. Neither needs an external program. MIDA omits the downloaded `<id>.<version>.nupkg` at the root of each package version. It preserves embedded archives and empty directories.

`MIDA_TIMINGS=1` shows cache decisions and separate timings for package prefetch and SDK restore. Keep retention aligned for blobs and their descriptors. Objects are create-only, so an expired blob causes SDK fallback until its descriptor expires.

### Why restore the solution?

MIDA learns which projects need rebuilding after evaluation and key computation. A project that hits can still supply imports for evaluation. Fetching only the 19 versions needed by graph checks in a nine-node experiment gave nine hits, then a subsequent `dotnet build --no-restore` failed with `NETSDK1064`. Skipping restore can also skip [NuGet audit](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages). In an offline advisory test on SDKs 10 and 11, both the first attempt and the retry failed with `NU1904`. Removing the advisory allowed the next restore to pass.

## Pool results

The table shows BenchmarkDotNet medians on the eight-processor pool. Each command starts in a clean checkout at the same path with zero installed packages and an empty HTTP cache. Both MIDA cases read the same filled build-output cache. For the SDK installation control, the harness creates one empty subdirectory in the package folder. The initial writer, checkout and validation are outside the timer.

| Workload | Versions | Plain .NET | MIDA with SDK installation | MIDA default | Build hits |
| --- | ---: | ---: | ---: | ---: | ---: |
| MIDA | 107 | 25.15 s | 6.65 s | 3.80 s | 9/9 |
| 270-project framework | 679 | 86.99 s | 41.26 s | 33.85 s | 797/797 |
| 227-project web CMS | 387 | 141.65 s | 42.43 s | 42.66 s | 441/448 |

The .NET 11 tool loaded SDK 10 for the framework and SDK 11 for the other solutions. Each case ran seven times per job. The MIDA and framework medians combine two jobs each, giving 14 samples per case. The CMS ran once. These runs predate the change that isolates retries between stores. A separate seven-run check on the framework with the revised cache key measured 43.88 s with SDK installation and 34.56 s with the snapshot. Each snapshot reader hit all 797 nodes and downloaded no packages from NuGet.

With the same build outputs available, package hits cut the median by 43% for MIDA and 18% for the framework. Both avoided all package downloads from NuGet. The framework read 1.56 GiB from the cache at the median, up from 0.94 GiB when the SDK installed packages. Those figures include build outputs and exclude traffic to NuGet.

The CMS reads `RestoreUseStaticGraphEvaluation` in `Directory.Build.props`. MIDA requires SDK installation when a project reads this property during evaluation. Both MIDA cases fetched all 387 packages from the feed and missed the same seven build nodes.

All hit keys matched the writer. The harness compared every output that stayed constant across plain builds. They all matched, including in a separate CMS check that ran the plain builds last. Installed package files and Unix modes also matched, apart from the original downloads omitted on hits.

### Save and read costs

The first fixture adds .NET runtime downloads to MIDA's solution, giving 115 versions and 4,806 installed files. The framework has 679 versions and 16,813 files. Each fixture ran twice in opposite orders, giving 22 samples per operation for the smaller fixture and 14 for the framework.

| Versions | Strategy | Compressed | Save and upload | Download and extract |
| ---: | --- | ---: | ---: | ---: |
| 115 | One tar.zst via command line | 326.48 MiB | 3.48 s | 2.74 s |
| 115 | .NET 11, four archives | 327.68 MiB | 2.49 s | 1.72 s |
| 115 | .NET 11, eight archives | 327.65 MiB | 2.23 s | 1.51 s |
| 679 | One tar.zst via command line | 637.32 MiB | 6.96 s | 7.25 s |
| 679 | .NET 11, four archives | 634.74 MiB | 5.10 s | 5.52 s |
| 679 | .NET 11, eight archives | 634.77 MiB | 4.12 s | 4.75 s |

All cases exclude the original downloads. The reference pipes tar into `zstd -T0 -3`, uses the same remote store and buffers the download before extraction. MIDA includes descriptor lookup or publication, hashing and verification. Each upload uses a fresh destination. The harness checks directories, file contents and modes after every read. The times exclude SDK restore and compilation.

### Cold writer

For the 115-version fixture, each MIDA command started with empty build, package and HTTP caches. All nine build nodes missed. Every run downloaded 115 versions and produced the same outputs. Two trials in opposite order gave 14 measurements per case.

The median was 28.62 s without saving a package snapshot, 31.43 s when compilation waited for uploads and 30.36 s when they overlapped. Based on the unrounded medians, overlapping uploads saved 1.07 s and brought the cost of saving a snapshot to 1.73 s. The controls ran in a separate benchmark harness.

A separate test varied when uploads start. Uploading each archive as soon as it was ready beat waiting for all eight in both run orders. Median save time fell from 2.50 s to 2.08 s for 115 versions (26 samples per strategy) and from 4.77 s to 3.90 s for 679 versions (14 samples per strategy). On the smaller fixture, full commands took 30.89 s with the wait and 30.46 s with immediate uploads (14 samples per strategy). Each strategy won one trial, so the full-build difference is inconclusive.

### Packaged tool

On both SDKs, clean Linux jobs ran the packaged tool with a relocated checkout and no network. The reader had no feed. All keys and installed files and modes matched except the omitted originals. A subsequent no-restore build and no-build publish succeeded. In a separate self-test, the reader reused two test passes and `--all` reran both with nine build hits. Both tool runtimes also shared one store while targeting SDK 10 with locked restore, XML documentation disabled and a user-level feed. Each reader found its own format after the feed went offline. Editing one embedded resource rebuilt just its project. These are correctness checks.

### Repeating the comparison

In the real-world workflow, select the two NuGet comparisons listed in the input description. The default matrix stays unchanged. For another solution, run `RealWorld.LocalNuGetCache` on the pool with `MIDA_LOCAL_REPO`, `MIDA_LOCAL_SOLUTION`, optional `MIDA_LOCAL_BRANCH` and `MIDA_BENCH_ITERATIONS=7`. See [benchmark conventions](benchmarks.md).

### Adversarial review

Gemini 4 Neon and GPT-6.3 Astra reviewed the design and implementation. The checks covered a race with build targets, retries after a failed audit and cache collisions between formats. A local test held uploads open while a build target edited an installed file. The reader received the original file. A rejected upload left no descriptor and the next job fetched the packages normally. A writer that lost the race to store a graph uploaded no package archives.
