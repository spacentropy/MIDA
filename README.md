# MIDA - .NET Monorepo Multi Tool

MIDA caches .NET builds and test results for CI. `mida build` restores project outputs to any checkout path. `mida test` checks for previous passes first and builds only the tests that need to run and their dependencies.

Status: MVP. See [the measured workloads](docs/notes/benchmarks.md) and [known risks](docs/plan.md).

## Install

```sh
dotnet tool install -g mida
```

It needs .NET SDK 10 or 11, and it loads MSBuild from the SDK your `global.json` selects. mida must run on that SDK's runtime, because a runtime cannot load a newer SDK's MSBuild. If it cannot, it stops with an error.

## Use

```sh
mida build [<solution>] [-c <configuration>] [-p:<name>=<value>] [--cache <dir>|gs://<bucket>[/<prefix>]] [--read-only] [--evaluate]
```

- `<solution>` defaults to the only `.sln` or `.slnx` in the current directory.
- `-p` takes one property each. Unlike `dotnet build`, it does not split on `;`.
- `--cache <dir>` is the local store, `~/.mida/cache` by default. Nothing evicts it.
- `--cache gs://<bucket>[/<prefix>]` uses a bucket as the only cache. Give `--cache` once. On Linux, MIDA temporarily stages eligible immutable files for hard links and removes the staging directory on exit. Other downloads go directly to their destinations.
- `--read-only` prevents publishing new cache entries.
- `--evaluate` restores and evaluates every project, even when the store holds a graph that fits.

It first looks in the store for an evaluated graph of the solution. When one fits the checkout and the packages are on disk, it skips restore and evaluation, and when every project then hits, it never loads MSBuild. Otherwise it restores, then builds. It ends with a summary such as `47 hits, 2 misses, 312.4 s of project build time saved`. The time saved is the stored build time of each hit, summed over projects, so it is not wall-clock time. A key that cannot be computed and any store failure are misses with a warning: the cache never fails a build.

`mida build` always sets `ContinuousIntegrationBuild=true` and `IncludeSourceRevisionInInformationalVersion=false`, which make outputs the same at every checkout path and keep the commit SHA out of reference assemblies. A `-p` for either wins, at the cost of hits.

It restores with NuGet's static graph evaluation, which is faster and which NuGet calls experimental. `-p:RestoreUseStaticGraphEvaluation=false` restores the default way.

## Test

```sh
mida test [<solution>] [the options of mida build] [--all] [--include <glob>] [--exclude <glob>] [--category <name>] [-- <runner arguments>]
```

MIDA checks stored passes after resolving the solution graph. A pass covers the test project and everything it references, including sources, packages, properties, SDK and runner arguments. Only pending tests and their dependencies need build outputs. If every test already passed, the build summary reports `0 hits, 0 misses`. Run `mida build` separately if later steps need the full solution or if CI must catch build errors in projects outside the test graph. A failing test returns the first failing project's exit code.

- What follows `--` goes to every test project's runner, such as `-- --report-trx`.
- `--all` runs every test project, also one that passed before.
- `--read-only` stores no pass either.
- `--include` and `--exclude` choose test projects by their path from the repo root, such as `--include 'tests/Unit/*' --exclude '*.Integration.Tests.csproj'`. `*` matches `/` too. `--category` chooses those whose `MidaTestCategory` property names it, a `;` list such as `<MidaTestCategory>slow;db</MidaTestCategory>`. Each can be given more than once, and all three must agree. A filter that selects no tests fails.
- `<MidaStoreTestPasses>false</MidaStoreTestPasses>` in a project runs it every time and stores none of its passes. To store passes only for some projects, set it to `false` in `Directory.Build.props` and to `true` in those.
- Test projects must use Microsoft.Testing.Platform, as TUnit does and as xUnit v3, NUnit and MSTest can. A VSTest project counts as failed. Each runs as its own application, as many at once as the machine has processors. Only a failed test project's output is shown. `RunArguments`, a `.runsettings` file named in the project and launch profiles are not applied.

A test that depends on something outside its inputs, such as the clock, the network, a database or an environment variable, is not run again when only that changed. Give such a project `MidaStoreTestPasses` false, or run with `--all`. See [docs/notes/mida-test.md](docs/notes/mida-test.md).

## OpenTelemetry

Set `OTEL_EXPORTER_OTLP_ENDPOINT` to send logs, metrics and traces for `mida build` and `mida test` to one collector. For OTLP over HTTP, run

```sh
export OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4318
export OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
mida build
```

The service name defaults to `mida`. Traces cover the build phases and each test project. Metrics report command duration, cache hits and misses, test results and time saved. Logs summarize results without raw output or command arguments. Child tools inherit the environment and may export their own telemetry.

MIDA waits up to five seconds for export and keeps the command’s exit code if the collector fails.

## CI

- Run every later step with `--no-build` and the same configuration, such as `dotnet test -c Release --no-build`. A step without it rebuilds everything. `mida test` builds only what its pending tests need.
- Packages are not cached. Cache `~/.nuget/packages` with your CI's own cache: restore is skipped only when they are all on disk.
- Give PR runners `--read-only`, so only trusted builds write to the bucket.
- Credentials come from Application Default Credentials: `GOOGLE_APPLICATION_CREDENTIALS`, gcloud's, or the metadata server. From GitHub Actions, use Workload Identity Federation through `google-github-actions/auth`. Writers need `roles/storage.objectCreator` and `roles/storage.objectViewer` on the bucket, read-only runners only the viewer.
- Give the bucket one age-based lifecycle rule, since mida never deletes. Blobs are uploaded once and reused by newer manifests, so a long-lived blob ages out before the manifests that list it; entries that need it miss (about one near-full rebuild per cycle) until a writing build rebuilds and uploads it again. Add `"matchesPrefix": ["<prefix>/"]` to the condition to cover only mida's prefix.

  ```sh
  echo '{"rule":[{"action":{"type":"Delete"},"condition":{"age":30}}]}' > lifecycle.json
  gcloud storage buckets update gs://<bucket> --lifecycle-file=lifecycle.json
  ```

A GitHub Actions job:

```yaml
permissions:
  contents: read
  id-token: write
steps:
  - uses: actions/checkout@v4
  - uses: actions/setup-dotnet@v4
    with:
      global-json-file: global.json
  - uses: actions/cache@v4
    with:
      path: ~/.nuget/packages
      key: nuget-${{ runner.os }}-${{ hashFiles('**/*.csproj', '**/Directory.Packages.props') }}
  - uses: google-github-actions/auth@v2
    with:
      workload_identity_provider: projects/<number>/locations/global/workloadIdentityPools/<pool>/providers/<provider>
      service_account: <name>@<project>.iam.gserviceaccount.com
  - run: dotnet tool install -g mida
  - run: mida build -c Release --cache gs://<bucket>/mida ${{ github.event_name == 'pull_request' && '--read-only' || '' }}
  - run: dotnet test -c Release --no-build
```

To run only the tests that have not passed, replace the last two steps with `mida test` and the same options.

## Limits

- Multi-targeted projects need separate output directories per framework. Nodes without a key build on every run and appear separately from hits and misses.
- A post-build command may install tools into a shared directory under `bin/`. In a clean clone mida can cache that directory once for all producers. Existing directories are left to MSBuild. See [shared tools](docs/notes/relocation.md#shared-tools).
- A project that sets `GeneratePackageOnBuild` is not cached either, since a hit would not write its package. The same line counts it.
- A project that generates a file such as `obj/Debug/Scripts/Gen.txt` outside the predicted output directories and copies it to `bin/` can hit if it has one graph node and owns the file exclusively. See [relocation](docs/notes/relocation.md).
- A build that writes into its project's directory outside `bin/` and `obj/` is not stored, and the build names the file it wrote. If the project names what it writes in `<MidaSourceOutputs>Localization;wwwroot</MidaSourceOutputs>`, paths or patterns under its directory split on `;`, mida stores them and a hit writes them. Name only what the build makes: a named path is no longer an input of the key, and a hit that finds a file there that differs from the stored one builds instead. A build in a checkout that has built before cannot see such a write when the file was there already, so this check is for clean clones, as on CI. What a build writes outside its project's directory is not restored and not checked.
- A Web or Razor SDK project with a static web asset outside the repo, the package folder, the .NET install and the user profile is not cached, and the build says why. Static web assets on Windows have not been tested.
- Environment variables are not in the key.
- If the repo's build SDK moves the package folder into the checkout under `ContinuousIntegrationBuild`, which mida sets, set `NUGET_PACKAGES`.
- Tools that stamp a version from git cost the hits of every dependent whenever they change `AssemblyVersion`, which by default happens on a major, a minor or a patch version, depending on the tool. A hit can serve outputs stamped with an older version, which matters at pack and publish.

## Develop

```sh
dotnet test --project tests/Mida.Tests -f net10.0
dotnet test --project tests/Mida.Tests -f net11.0
```

Each run takes about 13 minutes and starts many MSBuild nodes, so name what you changed with `--treenode-filter "/*/*/<class>/*"`. The GCS tests use the bucket `MIDA_TEST_BUCKET` names, else fake-gcs-server through Testcontainers, and skip without either. The benchmarks and the real-repo builds are `[Explicit]` tests, see [docs/notes/benchmarks.md](docs/notes/benchmarks.md). A release is a `v<version>` tag, which packs the tool and pushes it to nuget.org.
