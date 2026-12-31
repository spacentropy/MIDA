# MIDA - .NET Monorepo Multi Tool

**Make a .NET monorepo with hundreds of projects build and test in CI like a repo with one.**

MIDA caches NuGet packages, build outputs and test results for .NET monorepos. Even on a fresh CI runner, `mida build` can reuse unchanged projects and `mida test` can skip tests that already passed with the same inputs.

> **Status:** Early release (MVP). See [design](docs/design.md), [roadmap & known limits](docs/plan.md), and [full benchmarks](docs/notes/benchmarks.md).

## Why MIDA?

CI runners start clean on every push, so `dotnet build` and `dotnet test` recompile and rerun the entire solution—even for a one-line change. MIDA eliminates that redundant work without forcing you off standard .NET tooling:

- **Never build the same project twice.** Reference-assembly hashing gives early cutoff: changing a method body rebuilds only that project, not everything that depends on it.
- **Skip unchanged builds and tests completely.** When a stored project graph matches the checkout and packages are on disk, MIDA skips restore, evaluation, and MSBuild entirely on all-hit runs. `mida test` resolves cached passes first and builds only the dependencies of tests that actually need to run.
- **Zero project changes.** Your `.csproj`, `.slnx`, and `Directory.Packages.props` stay untouched. `dotnet build`, Rider, and Visual Studio keep working as before.
- **No cache server to run.** Use a local directory or Google Cloud Storage.
- **One `dotnet` tool.** Installs in seconds for .NET SDK 10 and 11 on Linux, macOS, and Windows.

## Benchmarks

Measured with BenchmarkDotNet (medians of 3 runs) on an 8-vCPU Linux runner (`c3-highcpu-8`, 16 GB RAM). These measurements exclude package downloads. Warm runs use a clean clone at a different path and a read-only GCS cache. Build outputs are verified file-by-file against `dotnet build`.

| Workload | Command | Plain `dotnet` | `mida` (cold) | `mida` (warm GCS) | Speedup |
|---|---|---:|---:|---:|---:|
| Distributed app framework (483 projects) | `build` | 381.8 s | 238.0 s | **30.7 s** | **12.4×** |
| SDK monorepo (167 projects) | `test` | 429.8 s | 422.4 s | **16.3 s** | **26.4×** |
| Synthetic monorepo (128 projects) | `test` | 22.7 s | — | **1.0 s** | **22.7×** |

- **Distributed app framework:** 622/622 graph nodes restored from GCS with zero misses.
- **SDK monorepo:** 79/80 test projects served from cache; only the failing test project and its dependencies were restored and rerun.
- **Web CMS (227 projects):** 0.08× build time and 0.07× test time on the same 8-vCPU runner with a warm local cache.

See [how we measured builds and tests](docs/notes/benchmarks.md), [parallel publish benchmarks](docs/notes/benchmarks.md#publish-benchmarks) and [what NuGet caching saves on a fresh runner](docs/notes/nuget-cache.md#pool-results).

## Quick start

Requires .NET SDK 10 or 11 matching your `global.json`.

```sh
dotnet tool install -g mida --version 0.1.0-rc.10
```

### Build

```sh
mida build -c Release --cache gs://<bucket>/mida
```

- Defaults to the single `.sln` or `.slnx` in the current directory, and `~/.mida/cache` if `--cache` is omitted.
- Accepts `-c <configuration>`, `-p:<name>=<value>` (one property per `-p`), `--read-only`, and `--evaluate`.
- Injects `ContinuousIntegrationBuild=true` and `IncludeSourceRevisionInInformationalVersion=false` so outputs are deterministic and relocatable across checkout paths.
- Pass `--no-build` to any downstream `dotnet` step after `mida build`.
- On Linux with a remote cache, put `TMPDIR` on the same filesystem as the build outputs to hardlink shared dependencies. Treat linked files as read-only. See [the Cloud Build example](docs/notes/cloud-build-shutdown.md#shared-dependencies).

### Test

```sh
mida test -c Release --cache gs://<bucket>/mida
```

- Runs only test projects whose inputs (including transitive implementation dependencies and runner arguments) have not passed before, and builds only what those tests need.
- Use `mida test --build-all` to produce every solution output for a later publish step. Test selection and pass caching still apply.
- `mida test --no-build -c Release` runs the selected assemblies from an earlier Release build. Keep the generated NuGet files in `obj/` and the packages available for test discovery. MIDA skips restore, build and pass caching. Missing assemblies fail the run.
- Filter with `--include <glob>`, `--exclude <glob>`, `--category <name>` (via `<MidaTestCategory>`), force everything with `--all`, or forward runner flags after `--`.
- Exits with code 1 if no test projects are selected or two selected projects write the same assembly path.
- Requires **Microsoft.Testing.Platform** (TUnit, xUnit v3, NUnit, MSTest).
- Opt tests that depend on external state (clock, network, database, env vars) out of cached passes with `<MidaStoreTestPasses>false</MidaStoreTestPasses>`. See [docs/notes/mida-test.md](docs/notes/mida-test.md).

### Publish a web app

Run the frontend build alongside `mida build`, staging its files outside the .NET project. Tests can start as soon as the .NET build finishes. Once both builds finish, put the final frontend files in the app's `wwwroot` and publish to a new or empty directory.

```sh
mida build Repo.slnx -c Release
# Place the finished frontend in Web/wwwroot.
mida publish Web/Web.csproj -c Release -r linux-x64 -o .artifacts/web
```

`mida publish` refreshes the SDK's static web asset manifest and publishes the existing assemblies. It skips restore, compilation and cache access. Keep `bin`, `obj` and restored packages. Use matching `-c`, `-f` and `-p` values. Rerun `mida build` after backend changes.

This supports framework-dependent SDK web apps. The optional `-r` selects a runtime already restored via `RuntimeIdentifiers` and defaults to portable build paths and no app host. See [publish requirements](docs/plan.md#8-mida-publish).

Publish all eligible web apps in a built solution with one command. MIDA reads each project's `PublishDir` and SDK container properties. For example, set this in a web app's `.csproj` to produce a local image archive.

```xml
<PropertyGroup>
  <PublishDir>../artifacts/$(MSBuildProjectName)/</PublishDir>
  <PublishProfile>DefaultContainer</PublishProfile>
  <ContainerRepository>portal</ContainerRepository>
  <ContainerArchiveOutputPath>$(MSBuildProjectDirectory)/../artifacts/$(MSBuildProjectName).tar</ContainerArchiveOutputPath>
</PropertyGroup>
```

```sh
mida publish Repo.slnx -c Release -r linux-x64
```

`--jobs` limits concurrent publishers. It defaults to the processor count with a minimum of two. Use `--jobs 1` to serialize or `--jobs 50` to allow up to 50 simultaneous publishes. Web apps share one MSBuild session. Container publishes in a batch run in separate processes with private SDK image caches on Linux.

For individual projects, `-o` overrides `PublishDir`. Use `--next` for different options per app. Specify `--jobs` once before the first `--next`.

```sh
mida publish Web/Web.csproj -c Release -o .artifacts/web \
  --next Admin/Admin.csproj -c Release -o .artifacts/admin
```

Give each container image a distinct repository or archive path. The command waits for all workers and fails if any publish fails.

### NuGet packages on fresh runners

`mida build` and `mida test` [cache installed packages](docs/notes/nuget-cache.md#using-the-cache) automatically. NuGet still runs restore and fetches anything missing. You don't need a separate CI step.

Give each job its own empty package folder and use one feed with immutable package versions. Anyone who can read the cache can also read the private packages stored there.

### CI example (GitHub Actions + GCS)

Keep runners with different feeds or trust policies in separate caches. Pass `--read-only` on pull requests so only trusted builds populate the bucket.

```yaml
permissions:
  contents: read
  id-token: write
steps:
  - uses: actions/checkout@v4
  - uses: actions/setup-dotnet@v4
    with:
      global-json-file: global.json
  - uses: google-github-actions/auth@v2
    with:
      workload_identity_provider: projects/<number>/locations/global/workloadIdentityPools/<pool>/providers/<provider>
      service_account: <name>@<project>.iam.gserviceaccount.com
  - run: dotnet tool install -g mida --version 0.1.0-rc.10
  - run: mida test -c Release --cache gs://<bucket>/mida ${{ github.event_name == 'pull_request' && '--read-only' || '' }}
```

**Upgrading from a release candidate?** MIDA now writes graphs under `v5/graph` and output lists under `v3/ac`. Older caches may contain environment values, build properties or files left in `bin/`. Restrict access to old caches until they expire. Rotate any credentials shared with unintended readers.

GCS credentials use Application Default Credentials (`roles/storage.objectViewer` for readers, plus `roles/storage.objectCreator` for writers). MIDA never deletes objects, so configure a simple age-based lifecycle rule on your bucket:

```sh
echo '{"rule":[{"action":{"type":"Delete"},"condition":{"age":30}}]}' > lifecycle.json
gcloud storage buckets update gs://<bucket> --lifecycle-file=lifecycle.json
```

Cache failures and uncomputable keys fall back to a normal build with a warning—the cache never breaks CI. For details on source outputs (`<MidaSourceOutputs>`), static web assets, and edge cases, see [relocation notes](docs/notes/relocation.md) and [known limits](docs/plan.md#known-risks).

## OpenTelemetry

Set one environment variable to send logs, metrics and traces from `mida build`, `mida test` and `mida publish` to an OTLP collector. The default protocol is gRPC.

```sh
export OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317
mida build
```

For OTLP over HTTP, use the collector's HTTP endpoint (usually port 4318) and set `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`.

The service name defaults to `mida`. In the trace, expand `mida.cache.walk` to see per-project lookups and materialization, then `mida.msbuild` to see what ran. The latter records the number of cached results replayed and their combined replay time. A fully cached build can skip MSBuild entirely.

Each `mida.msbuild.project` span represents one MSBuild request with timed targets. Its child spans identify the project and target, including `CoreCompile`. MIDA records targets lasting at least 1 ms and all failed targets. Requests can overlap or revisit the same project. Use the trace timeline for elapsed time. Test projects have their own spans, and isolated publish workers share the parent publish trace.

Duration histograms record seconds, even when trace sampling is off.

| Histogram | One observation per |
| --- | --- |
| `mida.command.duration` | Top-level command, including a parallel publish |
| `mida.restore.duration` | NuGet restore that ran |
| `mida.compile.duration` | Completed `CoreCompile` target, including targets under 1 ms |
| `mida.cache.materialize.duration` | Successfully restored project, from manifest acceptance through output restoration and dependency waits |
| `mida.publish.duration` | App published by the coordinator, including time in an isolated worker |

Cache materialization uses `mida.cache.backend`. The other histograms use `mida.result` (`success` or `failure`). Project names stay off metric labels. Use command duration for wall time because projects can run in parallel.

Counters report cache hits and misses, test results and time saved. Logs summarize results without raw output or command arguments. Child tools inherit the environment and may export their own telemetry.

For local diagnostics, `MIDA_TIMINGS=1` prints phase times, replay totals and up to three slowest targets per project request during build and test. Trace export works with this setting unset.

MIDA waits up to five seconds for export and keeps the command’s exit code if the collector fails.

## Future work

Everything below builds on the project graph and content-addressed cache primitives already in place (see [docs/design.md](docs/design.md)):

- **More cache backends:** Amazon S3, Azure Blob Storage, and GitHub Actions cache.
- **Test sharding & finer selection:** Balance test projects across CI runners using recorded durations, and add test-level impact analysis.
- **Selective publishing:** Pack/push NuGet packages and OCI containers (`dotnet publish`) in dependency order only for changed release units, promoting already-cached artifacts instead of rebuilding.
- **OpenTelemetry & coverage:** Export nondeterminism alerts and merged PR coverage diffs to any OTEL backend.
- **NativeAOT** remains a goal once SDK resolvers support it. Keep the codebase AOT-clean for a native binary.

## Inspirations

MIDA stands on the shoulders of great build systems and .NET tooling:

- [Bazel](https://github.com/bazelbuild/bazel) — correctness-first builds, content-addressed remote caching, and treating the build graph as queryable data.
- [BuildXL](https://github.com/microsoft/buildxl) — large-scale caching and distribution on top of MSBuild's static graph.
- [MSBuildCache](https://github.com/microsoft/MSBuildCache) — the MSBuild project-cache plugin API and MSBuild-faithful input fingerprinting.
- [Nx](https://nx.dev/) — the monorepo CI experience (affected selection, remote cache, orchestration), without requiring Node.
- [dotnet-affected](https://github.com/leonardochaia/dotnet-affected), [delta-build](https://github.com/dotTrench/delta-build), and [Meziantou.DeltaBuild](https://github.com/meziantou/Meziantou.DeltaBuild) — change-based project selection for .NET.
- [depot.dev](https://depot.dev/) — fast remote container builds with persistent layer caching.

## Development

```sh
dotnet test --project tests/Mida.Tests -f net10.0 --treenode-filter "/*/*/<TestClass>/*"
dotnet test --project tests/Mida.Tests -f net11.0 --treenode-filter "/*/*/<TestClass>/*"
```

See [docs/plan.md](docs/plan.md) for architecture layout and test details.
