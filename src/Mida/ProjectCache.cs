using System.Collections.Concurrent;
using System.Diagnostics;
using Mida.Store;

namespace Mida;

/// <summary>
/// Keys, hits and stored misses, with no MSBuild in it. <see cref="WalkAsync"/> serves the hits that need nothing built
/// before any build session exists, and <see cref="MidaCachePlugin"/> asks it for the rest while MSBuild builds.
/// </summary>
internal sealed class ProjectCache(
    GraphModel graph, KeyComputer computer, OutputCache cache, string repoRoot, bool readOnly,
    int maxConcurrentSaves = ProjectCache.DefaultMaxConcurrentSaves, Telemetry? telemetry = null) : IDisposable
{
    private const int DefaultMaxConcurrentSaves = 4;

    private static readonly Manifest NoOutputs = new([], [], []);

    // What MSBuild derives from an item's path, and refuses as metadata of a replayed item.
    private static readonly HashSet<string> DerivedMetadata = new(StringComparer.OrdinalIgnoreCase)
    {
        "FullPath", "RootDir", "Filename", "Extension", "RelativeDir", "Directory", "Identity", "ModifiedTime", "CreatedTime", "AccessedTime",
        "DefiningProjectFullPath", "DefiningProjectDirectory", "DefiningProjectName", "DefiningProjectExtension",
    };

    // What MSBuild reserves as XML element names, and refuses as metadata of a replayed item.
    private static readonly HashSet<string> ReservedMetadata = new(StringComparer.Ordinal)
    {
        "VisualStudioProject", "Target", "PropertyGroup", "Output", "ItemGroup", "UsingTask",
        "ProjectExtensions", "OnError", "ImportGroup", "Choose", "When", "Otherwise",
    };

    private readonly ConcurrentDictionary<string, CacheKey> keys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ProjectModel, Manifest> served = new();
    private readonly ConcurrentDictionary<ProjectModel, byte> absent = new();
    private readonly ConcurrentQueue<Task> saves = new();
    private readonly Dictionary<string, Task<bool>> shared = new(StringComparer.FromComparison(KeyComputer.PathComparison));
    private readonly ConcurrentBag<(string Directory, string Key)> pendingShared = [];
    private readonly ConcurrentDictionary<ProjectModel, Task> activeSaves = new();
    private readonly ConcurrentQueue<string> messages = new();
    private readonly ConcurrentDictionary<ProjectModel, long> missStarts = new();
    private readonly ConcurrentDictionary<ProjectModel, Dictionary<string, (long Length, long Time)>> sourceTrees = new();
    private readonly SemaphoreSlim? saveGate = maxConcurrentSaves > 0 ? new SemaphoreSlim(maxConcurrentSaves, maxConcurrentSaves) : null;
    private long keyTicks;
    private long savedTicks;
    private int failures;
    private int hits;
    private int misses;

    public IReadOnlyDictionary<string, CacheKey> Keys => keys;

    public TimeSpan KeyTime => Stopwatch.GetElapsedTime(0, Volatile.Read(ref keyTicks));

    /// <summary>The stored build times of the hits, summed over projects, so not wall-clock time.</summary>
    public TimeSpan TimeSaved => TimeSpan.FromTicks(Volatile.Read(ref savedTicks));

    public int Failures => Volatile.Read(ref failures);

    public int Hits => Volatile.Read(ref hits);

    public int Misses => Volatile.Read(ref misses);

    public void Dispose() => saveGate?.Dispose();

    // Any failure is a miss: failing the build would make the cache a new way to break CI. An allow-list let a store's
    // NotSupportedException or its own timeout fail the build with no message. Only the build's own cancellation passes.
    public static bool IsCacheFailure(Exception e, CancellationToken build) =>
        !(e is OperationCanceledException && build.IsCancellationRequested);

    /// <summary>
    /// Serves every hit whose dependencies all hit, dependencies first, so each reads the files of those before it.
    /// True when that was every project, and then nothing is left for MSBuild to do. Only the nodes in
    /// <paramref name="scope"/> when it is given, which must hold every node they reference.
    /// </summary>
    public async Task<bool> WalkAsync(IReadOnlySet<ProjectModel>? scope = null)
    {
        var nodes = scope is null ? graph.Projects : [.. graph.Projects.Where(scope.Contains)];
        foreach (var group in nodes.SelectMany(p => p.SharedBinPaths.Select(path => (Path: path, Project: p)))
            .GroupBy(pair => pair.Path, StringComparer.FromComparison(KeyComputer.PathComparison)))
        {
            shared[group.Key] = Task.Run(() => RestoreSharedAsync(group.Key, group.Select(pair => pair.Project)));
        }

        var ready = new Dictionary<ProjectModel, Task<bool>>(nodes.Count);
        var materialized = new Dictionary<ProjectModel, Task<bool>>(nodes.Count);
        var failed = new ConcurrentBag<(ProjectModel Project, bool RootFailure)>();

        foreach (var project in nodes)
        {
            var depReady = project.References.Select(d => ready[d]).ToArray();
            var depMaterialized = project.References.Select(d => materialized[d]).ToArray();
            var stage2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            materialized[project] = stage2.Task;

            ready[project] = Task.Run(async () =>
            {
                if (!(await Task.WhenAll(depReady)).All(hit => hit))
                {
                    stage2.TrySetResult(false);
                    return false;
                }

                PreparedHit? prepared;
                using (var lookup = telemetry?.CacheActivity("mida.cache.lookup", computer.Relative(project.Path), project.EvaluatedTargetFramework))
                {
                    prepared = await PrepareHitAsync(project, depMaterialized);
                    lookup?.SetTag("mida.cache.found", prepared is not null);
                }
                if (prepared is null)
                {
                    stage2.TrySetResult(false);
                    return false;
                }

                if (prepared.Value.AlreadyMaterialized)
                {
                    stage2.TrySetResult(true);
                    return true;
                }

                _ = Task.Run(async () =>
                {
                    using var restore = telemetry?.CacheActivity("mida.cache.materialize", computer.Relative(project.Path), project.EvaluatedTargetFramework);
                    var (ok, rootFailure) = await MaterializeHitAsync(project, prepared.Value, depMaterialized);
                    restore?.SetTag("mida.cache.restored", ok);
                    if (!ok)
                    {
                        failed.Add((project, rootFailure));
                    }

                    stage2.TrySetResult(ok);
                });
                return true;
            });
        }

        await Task.WhenAll(ready.Values);
        Phase.Mark("walk manifests");
        var allMaterialized = (await Task.WhenAll(materialized.Values)).All(hit => hit);
        await Task.WhenAll(shared.Values);
        foreach (var (project, _) in failed)
        {
            ClearRestored(project, messages.Enqueue);
            Revoke(project, messages.Enqueue);
        }

        foreach (var (project, rootFailure) in failed)
        {
            if (rootFailure)
            {
                absent[project] = 0;
            }
        }

        return allMaterialized;
    }

    private async Task<bool> SharedReadyAsync(ProjectModel project)
    {
        foreach (var path in project.SharedBinPaths)
        {
            if (!shared.TryGetValue(path, out var ready) || !await ready)
            {
                return false;
            }
        }

        return true;
    }

    private bool SafeSharedDirectory(string path)
    {
        var prefix = KeyComputer.WithSeparator(path);
        if (!path.StartsWith(KeyComputer.WithSeparator(repoRoot), KeyComputer.PathComparison)
            || Path.GetFileName(path) is ['.', ..]
            || !string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "bin", KeyComputer.PathComparison)
            || graph.Projects.Any(p => p.Directory.StartsWith(prefix, KeyComputer.PathComparison)
                || p.OwnedRoots.Concat(p.OutputDirectories).Any(root => root.StartsWith(prefix, KeyComputer.PathComparison)
                    || prefix.StartsWith(root, KeyComputer.PathComparison))))
        {
            return false;
        }

        for (var dir = new DirectoryInfo(path); dir is not null && dir.FullName.Length > repoRoot.Length; dir = dir.Parent)
        {
            if (dir.LinkTarget is not null)
            {
                return false;
            }
        }

        return true;
    }

    // Shared tools belong to the whole set of producers. Install once, atomically, before any of them hits.
    private async Task<bool> RestoreSharedAsync(string path, IEnumerable<ProjectModel> producers)
    {
        try
        {
            if (Path.Exists(path) || !SafeSharedDirectory(path))
            {
                return false;
            }

            var key = CacheKey.From([
                $"shared-bin-v1 {Name(path)}",
                .. producers.Select(p => computer.ComputeTest(p, []).Value),
            ]).Value;
            var staging = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                var outputs = cache.AtRoot(staging);
                if (await outputs.TryRestoreAsync(key, manifest =>
                    {
                        if (manifest.References.Count != 0 || manifest.Files.Count == 0 || manifest.Targets.Count != 0)
                        {
                            throw new InvalidDataException("Invalid shared output manifest");
                        }
                    }, allowLink: _ => false, CancellationToken.None) is not null)
                {
                    Directory.Move(staging, path);
                    Phase.Note($"restored shared directory {Name(path)}");
                    return true;
                }

                pendingShared.Add((path, key));
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
        }
        catch (Exception e) when (IsCacheFailure(e, CancellationToken.None))
        {
            Phase.Note($"shared directory {path} not restored: {e.Message}");
        }

        return false;
    }

    public async Task SaveSharedAsync()
    {
        foreach (var (path, key) in pendingShared)
        {
            try
            {
                if (!Directory.Exists(path) || !SafeSharedDirectory(path))
                {
                    continue;
                }

                List<string> files = [];
                List<string> empty = [];
                var pending = new Stack<DirectoryInfo>([new DirectoryInfo(path)]);
                while (pending.TryPop(out var directory))
                {
                    var entries = directory.GetFileSystemInfos();
                    if (entries.Length == 0)
                    {
                        empty.Add(directory.FullName);
                    }

                    foreach (var entry in entries)
                    {
                        if (entry.LinkTarget is not null || !ProjectOutputs.IsCached(entry.Name))
                        {
                            throw new InvalidDataException($"Cannot cache {entry.FullName}");
                        }

                        if (entry is DirectoryInfo child)
                        {
                            pending.Push(child);
                        }
                        else
                        {
                            files.Add(entry.FullName);
                        }
                    }
                }

                if (files.Count != 0)
                {
                    var stored = await cache.AtRoot(path).SaveAsync(key, files, empty, [], [], TimeSpan.Zero, CancellationToken.None);
                    Phase.Note(stored ? $"stored shared directory {Name(path)} ({files.Count} files)" : $"shared directory {Name(path)} differed between builds");
                }
            }
            catch (Exception e) when (IsCacheFailure(e, CancellationToken.None))
            {
                Phase.Note($"shared directory {path} not stored: {e.Message}");
            }
        }
    }

    private readonly record struct PreparedHit(Manifest Manifest, List<ManifestFile> RemainingFiles, bool AlreadyMaterialized, bool Recorded, bool Clean, long Start);

    private async Task<PreparedHit?> PrepareHitAsync(ProjectModel project, Task<bool>[] depMaterialized)
    {
        // A key that cannot be computed is left to the build session, which asks again and says why.
        if (!graph.IsKeyed(project) || !await SharedReadyAsync(project))
        {
            return null;
        }

        string? keyFailure = null;
        if (ComputeKey(project, project.Targets, project.Properties, warn: msg => keyFailure = msg) is not { } key)
        {
            // Do not count as a final failure here: MSBuild asks again if WalkAsync hands off.
            Interlocked.Decrement(ref failures);
            if (keyFailure is not null)
            {
                Phase.Note($"walk skipped {computer.Name(project)}: {keyFailure}");
            }

            return null;
        }

        try
        {
            var canPipeline = project.CrossTargeting || (!graph.Shares(project) && !Directory.Exists(project.OutDir));
            var clean = canPipeline && !graph.Shares(project) && (project.Record is null || !File.Exists(project.Record)) && ProjectOutputs.Written(project).Count == 0;
            Func<string, bool> allowLink = path => AllowLink(project, path);
            if (await cache.TryGetManifestAsync(
                    key.Value,
                    manifest => ValidateAccept(project, manifest),
                    priority: true,
                    CancellationToken.None) is not { } manifest)
            {
                Phase.Note($"walk miss {computer.Name(project)}");
                absent[project] = 0;
                return null;
            }

            var start = telemetry is null ? 0 : Stopwatch.GetTimestamp();
            if (!canPipeline)
            {
                RecordRestored(project, manifest);
                var filesTask = cache.RestoreFilesAsync(manifest.Files, allowLink, CancellationToken.None);
                var depsOk = (await Task.WhenAll(depMaterialized)).All(hit => hit);
                await filesTask;
                if (!depsOk)
                {
                    ClearRestored(project, messages.Enqueue);
                    return null;
                }

                await cache.RestoreReferencesAndDirectoriesAsync(manifest, allowLink, CancellationToken.None);
                Hit(project, manifest);
                telemetry?.Materialized(start);
                served[project] = manifest;
                return new PreparedHit(manifest, [], AlreadyMaterialized: true, Recorded: true, Clean: false, start);
            }

            List<ManifestFile>? immediate = null;
            var remaining = new List<ManifestFile>(manifest.Files.Count);
            foreach (var file in manifest.Files)
            {
                if (NeedsImmediateRestore(project, manifest, file))
                {
                    (immediate ??= []).Add(file);
                }
                else
                {
                    remaining.Add(file);
                }
            }

            var recorded = false;
            if (immediate is not null)
            {
                RecordRestored(project, manifest);
                recorded = true;
                await cache.RestoreFilesAsync(immediate, allowLink, CancellationToken.None);
            }

            computer.SeedHit(project, manifest, seedOutputNames: !project.CrossTargeting);
            return new PreparedHit(manifest, remaining, AlreadyMaterialized: false, Recorded: recorded, Clean: clean, start);
        }
        catch (Exception e) when (IsCacheFailure(e, CancellationToken.None))
        {
            messages.Enqueue($"Cache entry for {project.Path} not used: {e.Message}");
            ClearRestored(project, messages.Enqueue);
            absent[project] = 0;
            return null;
        }
    }

    private async Task<(bool Ok, bool RootFailure)> MaterializeHitAsync(
        ProjectModel project, PreparedHit prepared, Task<bool>[] depMaterialized)
    {
        try
        {
            var manifest = prepared.Manifest;
            var remainingFiles = prepared.RemainingFiles;
            if (!prepared.Recorded)
            {
                RecordRestored(project, manifest);
            }

            Func<string, bool> allowLink = path => AllowLink(project, path);
            var filesTask = remainingFiles.Count > 0
                ? cache.RestoreFilesAsync(remainingFiles, allowLink, CancellationToken.None)
                : Task.CompletedTask;
            var depsOk = (await Task.WhenAll(depMaterialized)).All(hit => hit);
            await filesTask;
            if (!depsOk)
            {
                return (false, false);
            }

            await cache.RestoreReferencesAndDirectoriesAsync(manifest, allowLink, CancellationToken.None);
            Hit(project, manifest, clean: prepared.Clean);
            telemetry?.Materialized(prepared.Start);
            served[project] = manifest;
            return (true, false);
        }
        catch (Exception e) when (IsCacheFailure(e, CancellationToken.None))
        {
            messages.Enqueue($"Cache entry for {project.Path} not used: {e.Message}");
            return (false, true);
        }
    }

    private bool NeedsImmediateRestore(ProjectModel project, Manifest manifest, ManifestFile file)
    {
        if (project.CrossTargeting)
        {
            return false;
        }

        var full = Path.GetFullPath(file.Path, repoRoot);
        if (manifest.ReferenceHash is null && project.TargetRefPath is { } targetRef && full.Equals(targetRef, KeyComputer.PathComparison))
        {
            return true;
        }

        if (project.TargetRefPath is null && file.Tokenized && project.TargetPath is { } targetPath && full.Equals(targetPath, KeyComputer.PathComparison))
        {
            return true;
        }

        return full.StartsWith(project.OutDir, KeyComputer.PathComparison)
            && (file.Tokenized || (manifest.AssetsHash is null && file.Path.EndsWith(".staticwebassets.endpoints.json", StringComparison.Ordinal)));
    }

    /// <summary>The node MSBuild asks about: an inner build has its path and the framework as a global property.</summary>
    public bool TryGetProject(string path, string targetFramework, out ProjectModel project) => graph.TryGetProject(path, targetFramework, out project);

    /// <summary>True for a hit the walk served, whose files are in place.</summary>
    public bool TryGetServed(ProjectModel project, out Manifest manifest) => served.TryGetValue(project, out manifest!);

    /// <summary>True when the walk looked and found nothing usable, so the session need not look again.</summary>
    public bool IsAbsent(ProjectModel project) => absent.ContainsKey(project);

    public bool HasKey(ProjectModel project) => keys.ContainsKey(computer.Name(project));

    /// <summary>
    /// Takes back a hit of the walk that MSBuild cannot replay, and clears every key, hit, miss and dependency cache
    /// computed from its restored files.
    /// </summary>
    public void Revoke(ProjectModel project, Action<string> warn)
    {
        foreach (var affected in graph.Dependents(project))
        {
            if (served.TryRemove(affected, out var manifest))
            {
                Interlocked.Decrement(ref hits);
                Interlocked.Add(ref savedTicks, -manifest.BuildTime.Ticks);
                ClearRestored(affected, warn);
            }

            absent.TryRemove(affected, out _);
            keys.TryRemove(computer.Name(affected), out _);
            computer.Invalidate(affected);
        }
    }

    /// <summary>Null when the key cannot be computed, which <paramref name="warn"/> hears unless it is null.</summary>
    public CacheKey? ComputeKey(ProjectModel project, IEnumerable<string> targets, IEnumerable<KeyValuePair<string, string>> properties, Action<string>? warn)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (project.GeneratedCopies.FirstOrDefault(f => File.Exists(f) && !Restored(project).Contains(f)) is { } existing)
            {
                throw new InvalidOperationException($"copy source {existing} existed before the build");
            }

            return keys[computer.Name(project)] = computer.Compute(project, targets, properties, keys);
        }
        catch (Exception e) when (IsCacheFailure(e, CancellationToken.None))
        {
            // A project without a key builds normally.
            if (warn is not null)
            {
                Interlocked.Increment(ref failures);
                warn($"No cache key for {project.Path}: {e.Message}");
            }

            return null;
        }
        finally
        {
            Interlocked.Add(ref keyTicks, Stopwatch.GetTimestamp() - start);
        }
    }

    /// <summary>Restores the outputs stored under the key. Null is a miss, and a failure throws.</summary>
    public async Task<Manifest?> TryRestoreAsync(ProjectModel project, CacheKey key, CancellationToken cancellationToken)
    {
        if (!await SharedReadyAsync(project))
        {
            return null;
        }

        long start = 0;
        var restored = await cache.TryRestoreAsync(key.Value, manifest =>
        {
            Accept(project, manifest);
            start = telemetry is null ? 0 : Stopwatch.GetTimestamp();
        }, path => AllowLink(project, path), cancellationToken);
        if (restored is not null)
        {
            telemetry?.Materialized(start);
        }
        return restored;
    }

    /// <summary>Counts a hit whose files <see cref="TryRestoreAsync"/> put in place, and removes what the entry does not list.</summary>
    public void Hit(ProjectModel project, Manifest manifest, bool clean = false)
    {
        // A hit skips MSBuild's incremental clean, so a file of another revision would outlive it.
        if (!clean && !graph.Shares(project))
        {
            var obsolete = Restored(project);
            obsolete.UnionWith(ProjectOutputs.Written(project));
            cache.RemoveObsolete(manifest, obsolete.Where(f => project.Deletes(f) && ProjectOutputs.IsCached(project, f) && File.Exists(f)));
            File.WriteAllLines(project.Record!, Paths(manifest).Where(project.Deletes));
        }

        computer.SeedHit(project, manifest, seedOutputNames: false);
        Interlocked.Increment(ref hits);
        Interlocked.Add(ref savedTicks, manifest.BuildTime.Ticks);
    }

    /// <summary>Waits for any background save of another node of the same project, which shares its folders.</summary>
    public Task WaitForSaveAsync(ProjectModel project, CancellationToken cancellationToken = default)
    {
        if (!project.CrossTargeting)
        {
            return activeSaves.TryGetValue(project, out var own) ? own.WaitAsync(cancellationToken) : Task.CompletedTask;
        }

        List<Task>? pending = null;
        if (activeSaves.TryGetValue(project, out var outer))
        {
            pending = [outer];
        }

        foreach (var inner in project.References)
        {
            if (inner.Path == project.Path && activeSaves.TryGetValue(inner, out var innerSave))
            {
                (pending ??= []).Add(innerSave);
            }
        }

        return pending is null ? Task.CompletedTask : Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    /// <summary>Counts a miss and clears the way for its build.</summary>
    public async Task MissAsync(ProjectModel project, Action<string> warn, CancellationToken cancellationToken = default)
    {
        if (readOnly)
        {
            Phase.Note($"build miss {computer.Name(project)}");
        }

        await WaitForSaveAsync(project, cancellationToken);
        ClearRestored(project, warn);

        // Without it the build is not stored, see SaveAsync.
        if (!readOnly)
        {
            try
            {
                sourceTrees[project] = ProjectOutputs.SourceTree(project, graph.NotSource, beforeBuild: true);
            }
            catch (Exception e) when (IsCacheFailure(e, CancellationToken.None))
            {
                warn($"Source tree of {project.Path} not read: {e.Message}");
            }
        }

        Interlocked.Increment(ref misses);
        // A graph build asks once its dependencies are built, so this times the project's own build.
        missStarts[project] = Stopwatch.GetTimestamp();
    }

    /// <summary>Stores what a project built. <paramref name="capture"/> reads the target results, which only MSBuild can.</summary>
    public Task StoreAsync(string path, string targetFramework, bool succeeded, Func<ProjectModel, List<ManifestTarget>> capture, Action<string> warn, CancellationToken cancellationToken)
    {
        if (readOnly
            || !succeeded
            || !graph.TryGetProject(path, targetFramework, out var project)
            || !keys.TryGetValue(computer.Name(project), out var key))
        {
            return Task.CompletedTask;
        }

        var buildTime = missStarts.TryGetValue(project, out var start) ? Stopwatch.GetElapsedTime(start) : TimeSpan.Zero;
        List<ManifestTarget> targets;
        try
        {
            // Now, not in the background: MSBuild merges later target results into this BuildResult.
            targets = capture(project);
        }
        catch (Exception e) when (IsCacheFailure(e, cancellationToken))
        {
            warn($"Outputs of {path} not stored: {e.Message}");
            return Task.CompletedTask;
        }

        // A dependent may already write to a shared directory, so the scan must happen before this hook returns.
        if (graph.Shares(project))
        {
            return SaveAsync(project, key, targets, buildTime, gate: false, cancellationToken);
        }

        // MSBuild waits for this hook holding its BuildManager lock, and the pool threads a save needs queue up
        // behind that lock, which stalled misses for up to a minute. See docs/notes/benchmarks.md
        // No token: MSBuild cancels it when the build ends, which is before the last saves do.
        var save = Task.Run(() => SaveAsync(project, key, targets, buildTime, gate: true, CancellationToken.None), CancellationToken.None);
        saves.Enqueue(save);
        activeSaves[project] = save;
        return Task.CompletedTask;
    }

    public void Warn(string message, Action<string> log)
    {
        telemetry?.CacheWarning("project outputs");
        log(message);
    }

    /// <summary>Waits for the saves still running, then hands over what there is to say about them and about the walk.</summary>
    public async Task FlushAsync(Action<string> warn)
    {
        await Task.WhenAll(saves);
        while (messages.TryDequeue(out var message))
        {
            Warn(message, warn);
        }
    }

    private async Task SaveAsync(ProjectModel project, CacheKey key, List<ManifestTarget> targets, TimeSpan buildTime, bool gate, CancellationToken cancellationToken)
    {
        var entered = false;
        try
        {
            if (gate && saveGate is not null)
            {
                await saveGate.WaitAsync(cancellationToken);
                entered = true;
            }
            // A hit makes only what the entry holds, so a build that wrote anywhere else in the source tree is not stored.
            // What MidaSourceOutputs names is stored whole, also what was there before: a checkout that built before
            // has it already, and a clean clone that hits needs it.
            if (!sourceTrees.TryRemove(project, out var before))
            {
                messages.Enqueue($"Outputs of {project.Path} not stored: its source tree was not read before the build");
                return;
            }

            var after = ProjectOutputs.SourceTree(project, graph.NotSource);
            var outputs = ProjectOutputs.Scan(project, before);
            if (ProjectOutputs.UndeclaredWrite(project, before, after, outputs.ToHashSet(StringComparer.FromComparison(KeyComputer.PathComparison))) is { } written)
            {
                messages.Enqueue($"Outputs of {project.Path} not stored: its build wrote {written}, outside {(project.Owns(written) ? "its output directories" : "bin/ and obj/")}. Name it in MidaSourceOutputs to store it");
                return;
            }

            var pathComparer = StringComparer.FromComparison(KeyComputer.PathComparison);
            var declared = after.Keys.Where(project.DeclaresSource).ToList();
            var copies = computer.DependencyCopies(project, outputs.Where(f => !project.DeclaresSource(f)));
            var stored = await cache.SaveAsync(
                key.Value,
                outputs.Where(f => !copies.ContainsKey(f)).Union(declared.Where(File.Exists), pathComparer),
                ProjectOutputs.EmptyDirectories(project).Union(declared.Where(d => Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()), pathComparer),
                // In a shared directory a dependency's file is its own source, and a restore would delete it before copying.
                [.. copies.Where(c => !c.Key.Equals(c.Value, KeyComputer.PathComparison)).Select(c => new ManifestReference(Name(c.Key), Name(c.Value))).OrderBy(r => r.Path, StringComparer.Ordinal)],
                targets,
                buildTime,
                computer.TryComputeReferenceHash(project),
                computer.TryComputeAssetsHash(project),
                cancellationToken);
            if (!stored)
            {
                messages.Enqueue($"Outputs of {project.Path} not stored: another build stored different outputs for this key, so the build is not deterministic");
            }
        }
        catch (Exception e) when (IsCacheFailure(e, cancellationToken))
        {
            messages.Enqueue($"Outputs of {project.Path} not stored: {e.Message}");
        }
        finally
        {
            if (entered)
            {
                saveGate!.Release();
            }
        }
    }

    private string Name(string path) => computer.Relative(path);

    private IEnumerable<string> Paths(Manifest manifest) =>
        manifest.Files.Select(f => f.Path).Concat(manifest.References.Select(r => r.Path)).Select(p => Path.GetFullPath(p, repoRoot));

    /// <summary>
    /// Before any file of a hit moves: it may write only into the project's output directories, and what it writes is
    /// noted first, so a restore that fails halfway leaves nothing behind that a miss would not take back.
    /// </summary>
    private void Accept(ProjectModel project, Manifest manifest)
    {
        ValidateAccept(project, manifest);
        RecordRestored(project, manifest);
    }

    private void ValidateAccept(ProjectModel project, Manifest manifest)
    {
        var paths = Paths(manifest).ToList();
        foreach (var file in project.GeneratedCopies)
        {
            if (!manifest.Files.Any(f => Path.GetFullPath(f.Path, repoRoot).Equals(file, KeyComputer.PathComparison)))
            {
                throw new InvalidDataException($"Cannot restore generated copy source {file}");
            }
        }

        // A directory is not in the record: a miss deletes files only, and an empty directory left is harmless. Nor is
        // what MidaSourceOutputs names, which can be a committed source, and a later narrower MidaSourceOutputs would delete it.
        // A directory may be anywhere under bin/ and obj/: see ProjectOutputs.EmptyDirectories.
        if ((paths.FirstOrDefault(p => !project.Outputs(p) && !project.DeclaresSource(p))
            ?? (manifest.Directories ?? []).Select(d => Path.GetFullPath(d, repoRoot)).FirstOrDefault(d => !AllowsDirectory(project, d))) is { } outside)
        {
            throw new InvalidDataException($"{outside} is outside the output directories of {project.Path} and what its MidaSourceOutputs names");
        }

        // An output that is also a checked-in file may have local edits.
        // shortcut: a tokenized file there always differs, so it always misses. Compare it detokenized if one turns up.
        if (manifest.References.Select(r => Path.GetFullPath(r.Path, repoRoot)).FirstOrDefault(project.DeclaresSource) is { } referencedDeclared)
        {
            throw new InvalidDataException($"{referencedDeclared} is a reference, and MidaSourceOutputs names it");
        }

        if (manifest.Files.Select(f => (Full: Path.GetFullPath(f.Path, repoRoot), f.Hash))
            .FirstOrDefault(f => project.DeclaresSource(f.Full) && File.Exists(f.Full) && OutputCache.Hash(f.Full) != f.Hash) is { Full: { } edited })
        {
            throw new InvalidDataException($"{edited} differs from what the entry holds, and MidaSourceOutputs names it");
        }

        // The walk has no MSBuild to ask, and MSBuild's own refusal comes as an ArgumentException with no message worth reading.
        if (manifest.Targets.Count == 0
            || manifest.Targets.Any(t => t.Items.Any(i => i.Spec.Length == 0 || i.Metadata.Keys.Any(IsInvalidMetadata))))
        {
            throw new InvalidDataException("MSBuild would not take its target results");
        }
    }

    private void RecordRestored(ProjectModel project, Manifest manifest)
    {
        if (!graph.Shares(project))
        {
            var record = project.Record!;
            Directory.CreateDirectory(Path.GetDirectoryName(record)!);
            File.WriteAllLines(record, Restored(project).Union(Paths(manifest).Where(project.Deletes), StringComparer.FromComparison(KeyComputer.PathComparison)));
        }
    }

    private static bool IsInvalidMetadata(string name) =>
        name.Length == 0 || DerivedMetadata.Contains(name) || ReservedMetadata.Contains(name);

    private bool AllowLink(ProjectModel project, string path) =>
        !project.CrossTargeting
        && !graph.Shares(project)
        && project.Deletes(path)
        && !project.OutDir.Equals(project.Directory, KeyComputer.PathComparison)
        && path.StartsWith(project.OutDir, KeyComputer.PathComparison)
        && project.TargetPath is { } target
        && !Path.GetFileName(path).StartsWith(Path.GetFileNameWithoutExtension(target) + ".", KeyComputer.PathComparison)
        && !project.OwnCopies.Contains(path[project.OutDir.Length..]);

    private static bool AllowsDirectory(ProjectModel project, string path) =>
        project.DeclaresSource(path)
        || (project.TargetFramework.Length > 0
            ? project.Owns(path) && project.Outputs(KeyComputer.WithSeparator(path))
            : project.Owns(path));

    private void ClearRestored(ProjectModel project, Action<string> warn)
    {
        try
        {
            // MSBuild's clean reads a file list that holds nothing a hit restored, which this build would then store.
            if (!graph.Shares(project) && project.Record is { } record && File.Exists(record))
            {
                cache.RemoveObsolete(NoOutputs, Restored(project).Where(File.Exists));
                File.Delete(record);
            }
        }
        catch (Exception e) when (IsCacheFailure(e, CancellationToken.None))
        {
            warn($"Outputs of {project.Path} not cleared: {e.Message}");
        }
    }

    /// <summary>The files hits restored for the project since a build last ran, as far as it may still delete them.</summary>
    private static HashSet<string> Restored(ProjectModel project) =>
        project.Record is { } record && File.Exists(record)
            ? File.ReadLines(record).Where(project.Deletes).ToHashSet(StringComparer.FromComparison(KeyComputer.PathComparison))
            : new HashSet<string>(StringComparer.FromComparison(KeyComputer.PathComparison));
}
