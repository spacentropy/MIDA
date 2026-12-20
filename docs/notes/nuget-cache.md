# NuGet caching on a fresh runner

Proposal for MIDA `c30644c` on .NET SDKs 10 and 11. The [experiments](#local-experiments) checked correctness and request counts. Pool performance is unknown.

**Cache packages individually, fetch missing archives in parallel and run one normal solution restore.** Prototype that path first. Compare it with a compressed snapshot of the installed folder before committing to a format.

In MIDA's own solution, NuGet.org served **107 archives for 95 resolved versions**. Preloading the 95 still left 12 downloads. Matching lock files eliminated those 12. In a [parallel installation trial](#parallel-installation-and-fallback), NuGet fetched only the two archives that the cache failed to deliver.

**A build hit can still need packages.** Installing only the 19 packages behind MIDA's graph checks gave nine hits, then `dotnet build --no-restore` failed with `NETSDK1064`. A `mida test` job that reuses every pass is a better candidate for zero downloads.

## Where to save work

| Case | First implementation | Later, if proven |
| --- | --- | --- |
| Filled build cache, empty package folder | Install known packages once, then let NuGet restore and audit | Replay the generated restore files when policy permits |
| Partly warm folder or one missing object | Keep complete installs, fetch only the difference, let NuGet fill gaps | Tune how many small archives share a request |
| New package version or no usable graph | Ordinary restore, record the cost | Match current restore inputs independently of the build graph. Use lock files for partial matches. |
| Every selected test passed before | Same restore rules as a build | Verify test keys without installing packages or writing `obj` |
| Test must run or project must build | Support full solution evaluation | Narrow only after proving the smaller evaluation is equivalent |

### Why build misses cannot drive restore

Restore resolves versions, installs packages and generates build inputs. MIDA caches the generated files. It only discovers build misses later.

1. `MSBuildHost.Restore` (60–79) already requests one solution restore with [static graph evaluation](https://learn.microsoft.com/en-us/nuget/reference/msbuild-targets#restoring-with-msbuild-static-graph-evaluation). Restoring each project separately repeats work across shared references.
2. `GraphStore.CaptureAsync` (148–225) saves relocatable `project.assets.json`, `.nuget.g.props` and `.nuget.g.targets`. It flattens NuGet's `expectedPackageFiles` into a solution-wide list. `CanSkipRestore` (64–65) checks that every path exists. One absent file can require restore even if the [stored graph](stored-graph.md) fits.
3. `KeyComputer.OwnLines` (184–202) reads the [package fingerprint](cache-key.md) for build, solution and test keys. A dependent's build key may also need a reference assembly that has yet to be built. `ProjectCache.WalkAsync` (75–149) writes outputs and can revoke a hit.
4. On a miss, `BuildRunner.Run` (94–119) chooses the remaining projects and their dependencies. **`MSBuildHost.Build` (107–155) evaluates the whole solution before `Narrow`.** A hit outside that scope can still import [package props and targets](https://learn.microsoft.com/en-us/nuget/concepts/msbuild-props-and-targets). Later `dotnet test --no-build` or `publish --no-build` can evaluate the projects again.

Suppose A's private package sets a property through an import guarded by `Exists`. B has no packages and is the only miss. Fetching packages for B alone silently removes A's property.

## First implementation

The proposed `--nuget-cache` switch would use the existing `--cache` store and honor `--read-only`. MIDA would handle restore without a separate CI step, project changes or a new server. Keep today's behavior without the switch.

### Contract

Treat the result like a warm NuGet folder. An installed package can remain usable after its source goes offline. Jobs requiring fresh feed authorization or availability should stay cold.

- Require a job-exclusive folder, either the default or `NUGET_PACKAGES`. Allow absent, empty and trusted same-policy warm folders. Never clear one or replace a version. All store readers must be authorized for the packages and all writers trusted. A prefix alone gives no isolation.
- Start with one approved immutable source and no fallback folder. Use NuGet's [effective settings](https://learn.microsoft.com/en-us/nuget/consume-packages/configuring-nuget-behavior), including machine, user and project configuration, enabled sources, mappings, trusted signers, signature verification and extraction settings such as `NUGET_XMLDOC_MODE`.
- `GraphEvaluation.AskSolution` (613–629) checks the solution's config path and ancestors. Also capture per-project properties with `ExcludeRestorePackageImports=true`, config files and absent candidates above each project, environment expansions, CLI properties and source, fallback, lock and audit overrides. Verify these before installation. If uncertain, obtain current restore inputs or bypass prefetch.
- A preinstalled package can bypass [source mapping](https://learn.microsoft.com/en-us/nuget/consume-packages/package-source-mapping). An extra [local feed](https://learn.microsoft.com/en-us/nuget/concepts/package-installation-process) would change source selection. Keep the original sources and trust scope. Mixed feeds need separate proof of per-package provenance.

Check existing versions in the plan before prefetch and every version before publication. Verify origin, `.nupkg.metadata.source`, identity, content hash and installed files. Unknown provenance, conflicting bytes or incomplete installs disqualify a folder from acceleration and publication. Warn, leave existing files alone and defer to NuGet. A successful restore cannot prove repair.

### Read path

**Decide whether NuGet must run before checking package presence.** For the first experiment, call `MSBuildHost.Restore` once even on a warm retry after a failed audit. Let NuGet decide its own no-op behavior. Preserve [audit](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages), [locked mode](https://learn.microsoft.com/en-us/nuget/consume-packages/package-references-in-project-files#locking-dependencies), warnings and errors.

```text
check SDK, restore policy and current checkout
    eligible package plan  → install verified missing archives in parallel
    otherwise              → no package downloads from the store
drain installers → one normal Restore → stop on failure
    matching imports and probes → reuse graph
    otherwise                   → evaluate
compute keys → select pending tests → walk hits → build remaining scope
```

1. In `BuildRunner.FindStoredGraph` (222–288), consider one plan after `ChangedSource` passes. Keep the existing restore-reuse and path checks. Bypass prefetch on `--evaluate`, forced reevaluation, uncertain or floating versions, custom restore targets and unsupported layouts. If all expected files exist, a read-only job can skip lookup and let NuGet fetch any extras.
2. Check independent listings early. A new file can pass `ChangedSource` and fail `ChangedProbe`. Defer mixed listings involving `obj` or the package root. **Fetch no generated restore files before a real restore.** This avoids up to three redundant reads per group.
3. Install verified missing packages. Keep completed installations if another archive fails. Drain all writes before calling NuGet.
4. Check `RestoredSameImports` and `ChangedProbe` against NuGet's real outputs. Keep `restored=true` across the graph chain and use real answers for `NextKey`. Never seed twice or overwrite real outputs. If no graph fits, evaluate. Only then create `KeyComputer`.

A failed restore fails the command. A cache outage skips the optimization. Propagate cancellation and observe every outstanding operation.

### Objects and recovery

| Proposed immutable object | Contents |
| --- | --- |
| `v1/nuget/<scope>/archive/<sha256>` | Original `.nupkg` bytes. Reusable across builds within one trust scope. |
| `v1/nuget/<scope>/plan/<graph-digest>/<policy-digest>` | One compressed index of packages, with lists of indexes per restore group. Bind it to the exact compressed graph read from the store. |

- After successful restore, group by project, extensions directory and assets path across frameworks and runtimes. Reconcile `libraries`, download dependencies and `project.nuget.cache.expectedPackageFiles` into the **expected set**. Reject malformed metadata, ambiguous shared outputs and conflicting identities.
- Keep additional packages used during resolution separate. On a clean isolated writer, take the folder difference across restore before the build starts. Verify provenance and integrity. Test prefetching these extras only on unchanged, unlocked inputs. Never require them for replay or upload unrelated folder contents.
- Use NuGet's normalized ID/version and path resolver. Store the content hash, raw archive SHA-256, lengths, entry count and non-secret source identity. A `PackageDownload` can lack an assets hash. Require exact identity and verified installation metadata or leave it to NuGet. A partial list can help warm a folder but cannot justify skipping restore.
- Hash a versioned, canonical policy including the SDK, platform, relevant properties and source settings. Resolve the original source locally. Keep credentials, raw config, URLs, environment values and `.nupkg.metadata` out of the index and logs. Exclude sources containing secrets.
- Store the graph independently. A writable producer uploads distinct archives before publishing the matching plan. Use [conditional creation](https://cloud.google.com/storage/docs/request-preconditions), await writes before exit and tolerate lost races. A losing graph writer cannot attach its plan to different bytes. Readers never write to the remote store.
- `BuildRunner` (208–210, 314–317) schedules storage only on a new graph. Budget one plan lookup per writable matched run. Backfill an absent plan only after matching tokenized assets, imports, identities and policy. Repair only observed missing archives with the pinned digest. Avoid probing every object on a warm run. Corrupt create-only objects need expiry or a namespace version change.

### Transfer and installation

Use one GET per distinct missing archive, with no list or metadata request first. Deduplicate across the run. `TieredStore` (12, 131–165) coalesces only overlapping reads. Share its 192 ordinary download slots, leaving priority requests responsive.

**Stream directly into NuGet's temporary file.** `GcsStore.TryGetFileAsync` (74–83) buffers a whole object today. Add a bounded copy-to-stream operation. In the [installer's copy callback](https://github.com/NuGet/NuGet.Client/blob/92e2a371f586918210b19c9114f9f2a047260ba0/src/NuGet.Core/NuGet.Packaging/PackageExtractor.cs#L379-L575), check length and hash while copying. Verify identity, expansion limits and paths before extraction. Reject traversal, links, duplicates and case collisions. Do not spool a second archive.

Stage on the destination filesystem. Use NuGet's current [signature policy](https://learn.microsoft.com/en-us/dotnet/core/tools/nuget-signed-package-verification), original source and extraction settings. Check the NuGet content hash, raw hash sidecar and [completion marker](https://learn.microsoft.com/en-us/nuget/consume-packages/managing-the-global-packages-and-cache-folders). Rename each complete ID/version directory into place without replacement. Validate a concurrent winner before counting a hit. Never overwrite a conflict. Clean up only MIDA's staging directories.

Keep the SDK adapter isolated from `Mida.Store`. [NuGet client APIs](https://learn.microsoft.com/en-us/nuget/reference/nuget-client-sdk) can change. Test binding, signature enforcement and trimming in the packaged tool on both SDKs.

Start with 32 transfers and four installers on eight processors. Release the network permit at EOF before waiting for an install permit. Bound callbacks, streams, buffered bytes and expanded disk use. Start large packages early. Sweep 8/16/32/64 transfers and 1/2/4/8 installers. Cap transient retries with jitter, slow down on [throttling](https://cloud.google.com/storage/docs/request-rate) and stop on sustained outages.

Count the upload preflight above 4 KiB. `IObjectStore.TryCreateAsync` takes a complete buffer. Reserve memory before reading and skip oversized uploads until they can stream.

## How to fetch less

### When the build graph changes

Measure two kinds of misses separately. Adding a file can invalidate the build graph without changing restore inputs. A central version bump can change restore inputs while leaving 499 of 500 packages unchanged.

**Unchanged restore inputs.** Prototype a second lookup keyed by the current `GenerateRestoreGraphFile` result. After a real restore, derive the same key from the union of `*.nuget.dgspec.json` project records. Include entry points, SDK, platform, policy, properties and lock contents. Canonicalize ordering and known root paths only. If either representation is incomplete or disagrees, skip reuse. This key can select a package list even on an uncacheable build graph. It can never authorize graph or output reuse.

**Changed restore inputs.** For locked builds, intersect current locked ID, version and content hash with descriptors from a previous same-policy plan. Ignore unmatched entries. Never apply a branch's old list blindly. For unlocked changes, leave resolution to NuGet.

Both variants run real restore. Avoid a second evaluation if hooks could run twice or evaluation costs more than the downloads saved.

### When a real restore can be skipped

Defer this shortcut. Require full graph validation, a complete plan, matching policy and proof that no fresh audit, lock check, forced resolution or custom restore step is required. When uncertain, run NuGet.

- **Normal build.** Install the full expected set. Only then let `GraphStore.MaterializeAsync` replay the restore files and validate all probes. If anything is missing or differs, run the real restore once before computing keys. Retain verified packages under the warm-folder contract.
- **Tests with every pass reusable.** Try a read-only check before installation. Compute the same package fingerprints from in-memory restore files. Check live inputs and answer generated-file questions without writing `obj`. For an absent package root, answer supported presence checks from a verified inventory, including negative answers and directories. Prove at capture that those answers match the recorded questions.
- `GraphEvaluation` (129–135, 260–268) filters package paths from predicted inputs. Record relevant reads **before** filtering. Any unaccounted read, unsupported listing, uncertain ancestor search, key input under a skipped root or pre-existing package folder disqualifies this shortcut.
- Use the same selection, arguments, key computation and pass lookup as `TestRunner.PendingAsync`. Only return early for a valid selection with every pass confirmed. Any miss, `--all`, disabled pass caching, change or uncertainty discards the speculative state and resumes the full path. Never expose incomplete `obj` files or reuse tentative keys after a fallback.

An eventual artifacts-only build would need evaluation packages plus the union for **unserved nodes and their dependency closure**, including hits, generators and unkeyed nodes. Pending tests need runtime packages too. First prove narrower evaluation preserves properties, imports and targets. Plan hits without writing files. A late restore after today's mutating walk could invalidate earlier hits.

## Local experiments

These macOS probes checked behavior and byte counts. They do not establish pool speed or cross-platform parity.

### What NuGet actually downloaded

MIDA's three projects used SDK 11.0.101, both target frameworks, Release properties, static graph restore, NuGet.org v3 as the only source and audit enabled. Each run started with a clean checkout, fresh HTTP cache and the indicated preinstalled versions. The counts are distinct successful `.nupkg` requests in NuGet's log.

| Initial package folder | Resolution | Archive GETs | Versions on disk afterwards |
| --- | --- | ---: | ---: |
| Empty | Unlocked | 107 | 107 |
| 95 expected | Unlocked | 12 | 107 |
| All 107 from the cold restore | Unlocked | 0 | 107 |
| 95 expected | Three matching lock files, locked mode | 0 | 95 |

All four runs resolved the same package identities and content hashes per project. The cold run downloaded 146.9 MiB of archives. Of the 12 extra downloads (6.1 MiB), 11 were lower versions of selected packages and one was another ID. Both zero-archive runs also avoided all version-index GETs and still made three advisory GETs. Keep each repository's lock policy unchanged.

### Parallel installation and fallback

A temporary harness served the 107 public archives by SHA-256 over loopback. The SDK 11 installer streamed them with limits of 32 downloads and four installations, staged each version separately and then ran the ordinary NuGet.org restore with a fresh HTTP cache.

| Object responses | Versions installed before restore | NuGet.org archive GETs | Final package tree |
| --- | ---: | ---: | --- |
| All valid | 107 | 0 | Matched cold restore |
| One 404 and one wrong digest at the correct length | 105 | 2 | Matched cold restore |

Both final trees matched all **3,524 file paths, contents and Unix modes**. Neither failed version appeared in the package folder before fallback. This tested the SDK and transfer sequence independently. GCS, the packaged tool and pool throughput remain untested.

### Could NuGet install everything itself?

In a separate trial, only the archive entries from the cold run went into a private [NuGet HTTP cache](https://learn.microsoft.com/en-us/nuget/consume-packages/managing-the-global-packages-and-cache-folders#http-cache). All 107 matched the installed archives byte for byte. The package folder started empty. NuGet handled installation and verification.

| Archive entries in the HTTP cache | NuGet.org archive GETs | Version-index GETs |
| --- | ---: | ---: |
| 107 fresh | 0 | 78 |
| 106 fresh, one absent | 1 | 78 |
| 106 dated one day earlier, one absent | 107 | 78 |
| 95 fresh, locked mode | 0 | 77 |

All four runs matched the corresponding installed tree and resolved hashes. This avoids calling the SDK installer directly. It depends on NuGet's internal layout and expiry, writes a second archive copy and leaves version lookups on the critical path. Keep it as a comparison. Never refresh timestamps to extend trust or copy cached version lists and advisories.

### What could be reused

After normalizing checkout paths, `GenerateRestoreGraphFile` project records matched the union of the three unlocked restore specifications. Adding a text file or editing a project description kept them identical. Changing a central package version or redirecting a project's source changed them. This was one solution.

| Probe | Outcome |
| --- | --- |
| The 95 expected versions alone | 129 project-level occurrences, **140.8 MiB** of archives, **641.8 MiB in 3,194 installed files** including archives. A tar compressed with Zstandard level 3 was **249.2 MiB**. |
| Package sizes | The five largest archives held 41% of the bytes. The 34 below 256 KiB held under 4%. This motivates a small-object packing experiment. |
| Hashes of the 95 signed archives | All assets `sha512` values matched `.nupkg.metadata.contentHash`. None matched raw SHA-512, which matched `.nupkg.sha512`. [NuGet separates these hashes](https://github.com/NuGet/NuGet.Client/blob/92e2a371f586918210b19c9114f9f2a047260ba0/src/NuGet.Core/NuGet.Packaging/PackageExtractor.cs#L512-L524). |
| SDK installer on 10.0.405 and 11.0.101 | The stream callback with NuGet.Packaging 7.9.1.0 and 8.0.1.0 reproduced all 3,194 paths, bytes and Unix modes using the same source and default v3 layout. A separate unsigned fixture was rejected with verification enabled and signatures required. |
| Two-project local feed on both SDKs | Only the imported package appeared in `libraries` and the lock file. `PackageDownload` appeared in the expected files and `GenerateRestoreGraphFile` output. Reinstalling both let a clean clone skip restore, hit both nodes, build without restore and publish without build with the feed removed. Hiding packages removed a property and failed the publish check. |
| Feed has 1.2, warm folder also has 1.1, minimum request 1.0 | SDK 10 chose 1.1 warm and 1.2 cold. SDK 11 chose 1.2 in both cases, as [documented](https://learn.microsoft.com/en-us/dotnet/core/compatibility/sdk/11/restore-global-packages-folder-version-search). An exact `[1.1.0]` succeeded warm and failed cold with `NU1102` on both SDKs. |
| Same ID/version, different bytes on two mapped sources | Both SDKs reused the first source's installed package after switching to the second. A clean folder got the second. In a separate check, removing an imported props file while retaining both markers left it missing after a successful restore. |

**Build simulation.** A disposable graph's expected list was shortened to the 19 packages behind positive checks (45.5 MiB). All nine nodes hit but a subsequent no-restore build failed. Stock MIDA requires all 95.

**Test simulation.** The offline fixture ran only `PackageFingerprintTests` on both frameworks with audit off. Both passes were reusable with the same 19 packages. The assets inventory and parent directories reproduced all 60 package presence checks, including 12 negatives. After independent validation, the simulation removed those checks and the expected list from a disposable graph. Both passes were reused with zero packages and zero builds. This still wrote restore files. In-memory validation remains unimplemented.

## What would justify shipping

**Measure coverage first.** `RealWorld.Source` (227–234) pre-restores packages today. Add a truly package-cold variant. Count graph misses with identical and changed restore inputs, policy eligibility, root state, expected and resolution-only bytes, fallback reasons and the frequency of each job type. Prioritize the second lookup if graph churn dominates.

Use `scripts/pool.sh` on `mida-8` and [BenchmarkDotNet through Timed.Run](benchmarks.md). Compare plain .NET and today's MIDA with the following variants on identical inputs.

| Variant | What it isolates |
| --- | --- |
| Warm package volume, real restore | Cost remaining after package installation disappears |
| Local archives through the installer, real restore | Whether removing most transfer latency is enough to win |
| Remote archives, same installer | Request, transfer and scheduling costs |
| Archive entries in the HTTP cache | Cost of letting NuGet schedule installation and query versions |
| One streamed, compressed installed-folder snapshot | Fewer GETs against extra bytes, coarser invalidation and platform-specific layout. Only compare under equivalent trust and verification rules. |
| Stable packs of small archives | Try if request latency dominates. Measure bytes wasted on a single version edit. |

Isolate tool installation, global packages and HTTP cache per iteration. Prime remote entries separately. Include writes on producers. Cross cold and warm packages with empty and filled output caches. Cover body and API edits, an added file, a central version change, an unstorable graph, all passes and one pending test. Keep default audit on. Test replay separately where allowed.

The compressed snapshot of the 95 expected packages was 108.4 MiB larger than their archives. It has to save enough requests and installation work to offset those bytes. Track wasted transfers and feed requests after prefetch drains.

Measure wall time and spread, restore, transfer, verification, extraction and walk spans, request counts, bytes, retries, CPU, peak memory and temporary disk. Do not sum overlapping spans. If local archives plus restore cannot win, investigate avoiding installation before raising concurrency.

**Proposed gate.** Run at least seven samples per side on two package-heavy solutions. Reverse order for noisy cases. Require equivalent behavior, a median at least 20% lower than current MIDA on cold packages with filled outputs, at most 5% regression on warm and first-writer runs, and a net win across the observed job mix including ineligible runs and failures. Also compare equivalent audit policies.

**Correctness gates.** On both SDKs, compare clean and relocated checkouts with ordinary restore/build and `--evaluate`. Assert keys, imports, outputs, test counts, exit codes and subsequent no-restore build, no-build test and representative publish. Cover multiple frameworks and runtimes, changed policy, lock failure, audit failure followed by a warm retry, signature rejection and download-only packages.

Inject missing or corrupt archives, wrong source or identity, unsafe paths, valid markers with missing files, cancellation, disk full, competing writers, expiry, failed plan publication and late probe changes. Assert at most one restore, complete installs retained, no partial installs created by MIDA, no stale passes and no remote writes from a reader. Keep `StoredGraphTests.EmptyPackageFolderIsRestoredAndTheGraphStillFits` as a control.

## Decisions from adversarial review

Gemini 4 Neon and GPT-6.3 Astra reviewed two drafts. Both recommended prototyping package prefetch first and holding back restore skipping.

| Challenge | Decision |
| --- | --- |
| Both reviewers found redundant work before a mandatory restore. | Split the paths before fetching generated files. Check audit and lock requirements even on a warm retry. |
| A graph change or an expired object could waste all package work. | Keep verified installs. Test a separate restore-input key. Repair exact missing bytes. |
| A failed initial upload could strand a valid graph indefinitely. | Backfill on matched writable restores, outside the new-graph-only branch. |
| An all-hit run might leave an unusable checkout. | Keep the normal build complete. Limit speculative pass reuse to tests with no partial outputs. |
| A valid marker could conceal a different source or broken install. | Verify provenance and inventory before publication. Never treat a successful restore as proof of repair. |
| The final graph might omit downloads needed for resolution. | Verified against NuGet.org. Record those archives separately and test the cost of preloading them. |
