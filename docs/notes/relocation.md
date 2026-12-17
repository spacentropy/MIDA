# Relocating build outputs between checkouts

Status: spike result, 2026-11-06. Answers [plan milestone 1](../plan.md#1-relocation-spike-half-a-day). Run on macOS arm64, checkouts at different paths: three chained projects (App → LibA → LibB) on SDK 11.0.100-rc.3, then a real repo of 49 projects on the .NET 8 SDK ([results](#real-repo)).

## Answer

Outputs built at one path work at another, and across commits. On CI a hit takes two steps:

1. Run restore in the target checkout. Restore-owned files stay out of the cache.
2. Materialize the cached files.

`mida build` injects two properties, and later CI steps use `--no-build`. On the real repo, `dotnet test --no-build` then ran the unit tests on the relocated binaries with the same outcomes as on the writer. No file contents are rewritten and no timestamps are changed.

MIDA targets CI build and test time. Local incremental builds already work, so making a plain `dotnet build` a no-op after `mida build` is not a goal. A plain build after a hit recompiled 49 of 49 projects, in 19.1 s, which is why CI must use `--no-build`.

## What goes in the manifest

Everything in each project's predicted output directories under `bin/` and `obj/`, such as `bin/Release/net10.0/` and `obj/Release/net10.0/`, except:

| Excluded | Why |
|---|---|
| `project.assets.json`, `*.nuget.*`, `project.nuget.cache` | Owned by restore, hold absolute paths |
| `*.assets.cache`, `*AssemblyReference.cache` | Incremental-build caches, not needed on a hit |
| `*.FileListAbsolute.txt` | Holds the writer's absolute paths. Only `dotnet clean` and incremental clean read it |
| `*.CoreCompileInputs.cache`, `*.GeneratedMSBuildEditorConfig.editorconfig` | Added in [milestone 4](local-store.md): differ per checkout, and only an incremental build reads them |
| `*.dswa.cache.json`, `staticwebassets.build.json.cache`, `swae.build.ex.cache` | Added for [static web assets](static-web-assets.md): differ per checkout, and only an incremental build reads them |
| `*.OpenApiFiles.cache` | Written into `obj/` by ASP.NET Core's OpenAPI document generation. Holds the document's absolute path. An incremental build reads it, and so does the `OpenApiGetDocuments` target, which fails after a hit: a project that takes the document through that target is not covered |
| `browser-tools-key.private.json`, `browser-tools-key.public.json` | SDK 11 makes a new key pair on every Debug build of a Web SDK project, and only `dotnet watch` reads it. A private key does not belong in a shared bucket |

**Generated copy sources.** A dependent that misses may need the original file from `obj/Debug/Scripts/` even when its producer hits. For a single-node project, mida saves each exact `CopyToOutputDirectory` source under its own `bin/` or `obj/` outside the predicted output directories. A hit must restore every such file. Siblings left by previous builds stay out of the manifest. An existing source without a restore record prevents a key. Shared paths, excluded files and multi-node producers still force a build. Items created inside targets remain invisible at evaluation. See `HitRestoresGeneratedCopySourceForRebuiltDependent`.

**What a build writes into its own project's directory, outside `bin/` and `obj/`, since 2026-11-21.** A web app can make `wwwroot/` and `Localization/` in its own directory and copy translation files from packages into `Localization/`, 2,415 of them in the real repo that showed it. A hit ran no target, so a clean clone that hit had neither. Now mida reads the project's directory before a miss builds and again before it stores, skipping `.git`, every project's `bin/` and `obj/`, every other project's directory and every other project's output directory. A new or changed file, or a new empty directory, that the entry would not hold keeps the build from being stored, with a warning that names it. What the project's `MidaSourceOutputs` names, a `;` list of paths or patterns under its directory such as `Localization;wwwroot`, is stored whole, also what was there before the build, and a hit writes it. Neither a hit nor a miss deletes there. It is left out of the key, so a checkout that built before keys as a clean clone does (`KeyComputer.OwnLines`). Only a build that finds the path not there yet can tell an undeclared write: a checkout that built before stores without it, under a key that holds it when it is an item of the project. CI builds in clean clones. Test: `BuildThatWritesIntoItsSourceTreeIsStoredOnlyWhenItSaysWhere`.

**What a build writes into `bin/` or `obj/` outside the output directories, since 2026-12-17.** A web app whose build runs it to write an OpenAPI document puts the document in `obj/` by default. A hit restores output directories only, so a clean clone that hit had no document and a later publish step failed. The entry was stored with no warning. Now the same two reads cover the project's `bin/` and `obj/` when they are inside its directory, outside every project's output directories. A `bin/` or `obj/` somewhere else, as with an artifacts layout, is not read, so such a file is still lost there without a warning. A new or changed file there keeps the build from being stored, with a warning that names it. A file the table above excludes does not count, nor does an empty directory. To store the project, move the file into an output directory, for example `$(BaseIntermediateOutputPath)$(Configuration)/$(TargetFramework)/openapi`, or name its path in `MidaSourceOutputs`, for example `obj/openapi`. The document comes from running the app, and the key holds only the reference assemblies of dependencies, so a body edit in a dependency that changes the document still hits the stored one. Test: `BuildThatWritesIntoObjOutsideItsOutputsIsStoredOnlyWhenItSaysWhere`.

A hit never writes over a file that `MidaSourceOutputs` names and that differs from the stored one: the project builds instead (`HitDoesNotWriteOverAnEditedFileThatMidaSourceOutputsNames`). A named path is out of the key, so a source there that was edited would otherwise go back to the stored version. This holds also when a `Copy` into the path makes it a predicted output directory. Nor does such a file go into the list of what a hit restored, which the next miss or hit deletes, so it survives a hit to an entry without it and a later `MidaSourceOutputs` that no longer names it (`MissAfterAHitKeepsTheSourceFilesThatMidaSourceOutputsNames`, `HitToAnEntryWithoutASourceFileKeepsIt`).

**Assemblies that name the checkout, a known limit since 2026-11-21.** A repo's own targets can put an assembly attribute with the value `Areas\<module>\<file>|<absolute path>` into each of its modules, from `%(FullPath)`, which `PathMap` does not touch. A hit brings the writer's paths. The app that showed it reads them only in the Development environment, to serve views and assets from the source tree, and falls back to the embedded copy when the path is missing, so on CI nothing changes. On a machine where the writer's checkout still exists, a Development run of a hit serves that checkout's files. A binary cannot take tokens, since each string carries its length. Not done: keying such a project by its checkout path, found when it is stored. The attribute is also in the reference assembly, so a module built at another path changes its dependents' keys.

**Not restored either, by design for now:** what a target writes outside every project's directories. A hit runs no target. A project can run a file-based app, a script in its repo, from a target, and that app builds into `artifacts/bin/<script>.cs/`, so after a hit those files, 20 in the real repo that showed it, are missing. They are the script's own build, not what it writes for the project, which lands in the project's `obj/` and is restored. A repo whose later steps read such files would see the difference. The real-world test does not compare that directory.

**Correction, milestone 4:** "No file contents are rewritten" holds only without static web assets. Their manifests hold absolute content roots. Until 2026-11-12 such a project was not stored. Since then these files, and `MvcTestingAppManifest.json`, which gives `WebApplicationFactory` its content root, are stored with tokens for the roots, and a restore puts this checkout's back: see [static-web-assets.md](static-web-assets.md). No other file is rewritten. The real repo's unit tests did not surface this, because the writer's checkout still existed and they do not start the web apps.

## Injected properties

`mida build` passes these as global properties on every run, on CI and on laptops:

```
ContinuousIntegrationBuild=true
IncludeSourceRevisionInInformationalVersion=false
```

Nothing is added to the repo, so plain `dotnet build`, Rider and local debugging keep their defaults. They are injected on every run, so every run computes the same keys for the same inputs: global properties are in the key.

At the same commit, 1,624 of 1,624 DLLs and PDBs were byte-identical between injected properties and the same properties in `Directory.Build.props`. Neither property needs to be set by hand. `Deterministic` is on by default and `ContinuousIntegrationBuild` produces `PathMap`.

- **`ContinuousIntegrationBuild`.** Without it, implementation DLLs and PDBs differ between checkouts and a relocated DLL reports the writer's path in stack traces (`/home/runner/...` on a laptop, for example). With it, every compared file (DLLs, PDBs, apphost, `deps.json`, `runtimeconfig.json`) is byte-identical across checkouts, and paths read `/_/LibB/B.cs`.
- **`IncludeSourceRevisionInInformationalVersion=false`.** The SDK writes the commit SHA into `AssemblyInformationalVersion`, and that attribute is emitted into the reference assembly. So a recompile on a new commit changes `obj/ref` even with no API change. Since `obj/ref` is in dependents' keys, the early cutoff from reference assemblies would be lost: a body-only edit compiled 3 projects with the SHA and 1 without.

Cost of the second property: `InformationalVersion` reads `1.0.0` with no commit. That is wrong for pack and publish, which must not inject it when those commands exist.

## Real repo

A private monorepo: 49 projects in the solution, five of them `Microsoft.NET.Sdk.Web`, 3.8 GB of outputs, 3,558 unit tests. B one commit ahead at a different path, same NuGet root.

| Check, restore and copy only | Result |
|---|---|
| Unit tests with `--no-build` in B | 3,441 passed, 117 skipped, 0 failed, same outcomes as the writer per test name |
| Plain `dotnet build` afterwards | 49 of 49 recompile, 19.1 s |

Time per phase, in seconds:

| Phase | Cold build | Hit |
|---|---|---|
| Restore | Included in build | 2.0 |
| Build | 21.6 and 27.7 in two runs | None |
| Materialize | None | 18.0 and 18.9 with `rsync`, 0.9 with `cp -c` |

A hit totals about 3 s with clones, against 22 to 28 s cold. That is a sum of phases, because the clone was timed separately. A plain copy took about as long as the compile, so **a local hit needs copy-on-write materialization**. A compile on this machine is fast, so the gain should be larger on slower CI runners, but that was not measured.

The outputs hold 1,234 unique blobs in 3,766 files: 480 MB of unique content in 3.8 GB, a 7.9x saving, because the same DLLs land in many `bin/` folders. Per-file content addressing is therefore worth it for both store size and download time. No output landed outside `bin/` and `obj/`.

Cross-commit hits keep the writer's embedded SourceLink commit. The sources behind a hit are identical by key, so the links resolve to the same content. The commit is why outputs built at different commits differ: it reaches PDBs and so the DLLs' debug info, but not reference assemblies.

## Not needed: making a plain build a no-op

This was the spike's original target. It is recorded so nobody rediscovers it, or for if the goal returns.

It works: restore, materialize, a refresh pass, then one shared timestamp on every file. The refresh runs target `Compile` with `SkipCompilerExecution=true;BuildingProject=true;BuildProjectReferences=false`. On the real repo that gave 0 of 49 recompiles, a second build matching a true no-op at 491 targets, and 3,403 files identical to the writer's. The refresh cost 4.0 s, about one no-op build. Later edits rebuilt exactly the right projects, checked as a set against the project graph: 1 for a method body, 14 for a public type, the library's transitive dependents.

Why it is needed: `CoreCompile` lists `*.CoreCompileInputs.cache` as an input. That file is a hash of `@(Compile)`, `@(ReferencePath)` and a few properties, and `ReferencePath` holds absolute paths, so the hash differs per checkout for any project with a project reference, and for every project on a different NuGet root. `GeneratedMSBuildEditorConfig.editorconfig` and `sourcelink.json` are also inputs and hold paths or the commit.

Traps: `Hash` is order-sensitive, so a hand-picked target list produced a wrong hash and made things worse. Under a bare `-t:` the target's `BuildingProject` condition is false, so it silently does nothing. `Microsoft.Build.Tasks.Hash` is public and reproduced a real build's hash from a captured item list, while a Python reimplementation did not match.

## Not tested

- Hits through the plugin. This spike copied files and ran `dotnet test` by hand. [Milestone 2](project-cache-plugin.md) covered that, including a project that misses while its dependencies hit.
- Windows. Linux is covered by a small repo in [milestone 4](local-store.md).
- Release configuration on the real repo, whose runs were Debug. The toy repo has hit in Release since plan 4b.
- Copy-on-write outside APFS. ext4 has no reflinks, so a plain copy may dominate there.
- `/_/` source paths in a debugger, for someone debugging `mida build` outputs. Plain `dotnet build` is unaffected.
- Different NuGet roots with packages used at runtime. The real repo shared one root. Since milestone 5 a toy clone on another root hits and its tests pass, but its package is referenced, not called.
- Integration tests of the real repo, which need external services.
- The nine real-repo projects outside the solution.

## Shared tools

Some builds install tools under `bin/tools` beside `bin/ProjectName`. The installer runs after `Build`, so a project hit would skip it. When an `Exec` takes its environment from a target-local item list containing `NAME=$(DirectoryProperty)`, mida checks whether that property names a sibling under the same `bin`. This only covers this specific pattern. Conditions can keep a command from running.

For a newly created directory inside the checkout, mida saves a separate manifest after all producers finish successfully. Its key includes the directory's relative name and the inputs of each participating project and its dependencies. The whole tree goes into the same store as the projects, so keep credentials out of these build outputs. Directories that overlap project outputs, contain symbolic links or contain excluded files are ineligible. Arbitrary binary files keep their original bytes, including any embedded paths.

In a clean clone the directory downloads alongside project outputs. A producer can hit only after the shared manifest restores successfully into a temporary sibling and that sibling moves into place. An existing directory, a missing blob or a failed restore leaves installation to the build. See `SharedBinRestoresOnceAndFallsBackWhenAlreadyPresent`.
