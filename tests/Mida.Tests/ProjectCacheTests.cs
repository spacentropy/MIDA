using System.Collections.Concurrent;
using Mida.Store;

namespace Mida.Tests;

public sealed class ProjectCacheTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("mida-tests-").FullName;
    private readonly string repo;
    private readonly OutputCache outputs;
    private readonly PathTokens tokens;

    public ProjectCacheTests()
    {
        repo = Path.Combine(temp, "repo");
        Directory.CreateDirectory(repo);
        outputs = new OutputCache(new FileSystemStore(Path.Combine(temp, "cache")), repo);
        tokens = new PathTokens(repo, Path.Combine(temp, "packages"), Path.Combine(temp, "dotnet"), Path.Combine(temp, "home"));
    }

    private static CancellationToken Token => TestContext.Current!.Execution.CancellationToken;

    public void Dispose() => Directory.Delete(temp, recursive: true);

    private string Write(string relative, string content)
    {
        var full = Path.Combine(repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    private SnapshotProject Node(string name, int[] references, bool hasRef = true) => new(
        tokens.TokenizePath(Path.Combine(repo, name, $"{name}.csproj")),
        ["Build"],
        new Dictionary<string, string>(),
        [tokens.TokenizePath(Path.Combine(repo, name, $"{name}.cs"))],
        null,
        references,
        [],
        false,
        null,
        null,
        [],
        true,
        hasRef ? tokens.TokenizePath(Path.Combine(repo, name, "obj", "ref", $"{name}.dll")) : null,
        tokens.TokenizePath(Path.Combine(repo, name, "bin", $"{name}.dll")),
        tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, name, "bin"))),
        [
            tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, name, "bin"))),
            tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, name, "obj"))),
        ],
        [
            tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, name, "bin"))),
            tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, name, "obj"))),
        ],
        [],
        [],
        null,
        tokens.TokenizePath(Path.Combine(repo, name, "obj")));

    private static ManifestTarget[] ValidTargets(string spec) =>
        [new("Build", [new ManifestItem(spec, new Dictionary<string, string> { ["Custom"] = "ok" })])];

    [Test]
    public async Task IdenticalBytesDoNotMakeAnotherProjectTheCopySource()
    {
        var graph = new GraphModel([], [Node("A", []), Node("B", []) with { OwnCopies = ["data.txt"] }, Node("App", [0, 1])], tokens);
        Write("A/bin/data.txt", "same");
        var source = Write("B/bin/data.txt", "same");
        var copy = Write("App/bin/data.txt", "same");
        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));

        await Assert.That(computer.DependencyCopies(graph.Projects[2], [copy])[copy]).IsEqualTo(source);
    }

    [Test]
    public async Task SharedGeneratedCopySourceIsNotCacheable()
    {
        var file = tokens.TokenizePath(Path.Combine(repo, "Lib", "obj", "generated.txt"));
        var first = Node("Lib", []) with { GeneratedCopies = [file] };
        var second = Node("Other", []) with { OwnedRoots = first.OwnedRoots };
        var graph = new GraphModel([], [first, second], tokens);
        await Assert.That(graph.IsKeyed(graph.Projects[0])).IsFalse();
        await Assert.That(graph.IsKeyed(graph.Projects[1])).IsTrue();
    }

    [Test]
    public async Task MissingGeneratedCopyRejectsManifestBeforeRestoringAnything()
    {
        var source = tokens.TokenizePath(Path.Combine(repo, "Lib", "obj", "generated.txt"));
        var node = Node("Lib", []) with { GeneratedCopies = [source] };
        var graph = new GraphModel([], [node], tokens);
        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        using var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);
        var lib = graph.Projects[0];
        var key = cache.ComputeKey(lib, lib.Targets, lib.Properties, warn: null)!;
        var dll = Write("Lib/bin/Lib.dll", "dll");
        await outputs.SaveAsync(key.Value, [dll], [], [], ValidTargets(dll), TimeSpan.Zero, Token);
        File.Delete(dll);

        await Assert.That(() => cache.TryRestoreAsync(lib, key, Token)).Throws<InvalidDataException>();
        await Assert.That(File.Exists(dll)).IsFalse();
        await Assert.That(File.Exists(lib.Record!)).IsFalse();
    }

    [Test]
    [Arguments("")]
    [Arguments("FullPath")]
    [Arguments("fullpath")]
    [Arguments("ItemGroup")]
    [Arguments("Target")]
    [Arguments("Output")]
    public async Task TryRestoreRejectsInvalidMetadataNameBeforeWritingOutputs(string metadataName)
    {
        Write("Lib/Lib.cs", "class Lib {}");
        var graph = new GraphModel(["sdk 1"], [Node("Lib", [])], tokens);
        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        using var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);
        var lib = graph.Projects[0];
        var key = cache.ComputeKey(lib, lib.Targets, lib.Properties, warn: null)!;

        var dll = Write("Lib/bin/Lib.dll", "dll");
        var badTargets = new ManifestTarget[] { new("Build", [new ManifestItem("Lib.dll", new Dictionary<string, string> { [metadataName] = "x" })]) };
        await outputs.SaveAsync(key.Value, [dll], [], [], badTargets, TimeSpan.FromSeconds(1), Token);
        File.Delete(dll);

        await Assert.That(() => cache.TryRestoreAsync(lib, key, Token)).Throws<InvalidDataException>();
        await Assert.That(File.Exists(dll)).IsFalse();
        await Assert.That(File.Exists(lib.Record!)).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RevokeClearsAbsentKeysAndDependencyCachesForDependents(bool hasRef)
    {
        Write("Lib/Lib.cs", "class Lib {}");
        Write("Mid/Mid.cs", "class Mid {}");
        Write("App/App.cs", "class App {}");
        Write("Other/Other.cs", "class Other {}");
        var graph = new GraphModel(
            ["sdk 1"],
            [Node("Lib", [], hasRef), Node("Mid", [0]), Node("App", [1]), Node("Other", [])],
            tokens);
        var (lib, mid, app, other) = (graph.Projects[0], graph.Projects[1], graph.Projects[2], graph.Projects[3]);

        // Populate cache entries for Lib and Other; Mid misses in WalkAsync so it becomes absent.
        var writerComputer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var libKey = writerComputer.Compute(lib, lib.Targets, lib.Properties, new Dictionary<string, CacheKey>());
        var otherKey = writerComputer.Compute(other, other.Targets, other.Properties, new Dictionary<string, CacheKey>());

        var libDll = Write("Lib/bin/Lib.dll", "cached-dll");
        var libAssets = Write("Lib/bin/Lib.staticwebassets.endpoints.json", """{"Endpoints":[{"Route":"a.css"}]}""");
        var libFiles = new List<string> { libDll, libAssets };
        if (hasRef)
        {
            libFiles.Add(Write("Lib/obj/ref/Lib.dll", "cached-ref"));
        }

        await outputs.SaveAsync(libKey.Value, libFiles, [], [], ValidTargets("Lib.dll"), TimeSpan.FromSeconds(2), Token);

        var otherDll = Write("Other/bin/Other.dll", "other-dll");
        var otherRef = Write("Other/obj/ref/Other.dll", "other-ref");
        await outputs.SaveAsync(otherKey.Value, [otherDll, otherRef], [], [], ValidTargets("Other.dll"), TimeSpan.FromSeconds(3), Token);

        Directory.Delete(Path.Combine(repo, "Lib", "bin"), recursive: true);
        if (hasRef)
        {
            Directory.Delete(Path.Combine(repo, "Lib", "obj"), recursive: true);
        }

        Directory.Delete(Path.Combine(repo, "Other", "bin"), recursive: true);
        Directory.Delete(Path.Combine(repo, "Other", "obj"), recursive: true);

        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        using var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);

        await Assert.That(await cache.WalkAsync()).IsFalse();
        await Assert.That(cache.TryGetServed(lib, out _)).IsTrue();
        await Assert.That(cache.TryGetServed(other, out _)).IsTrue();
        await Assert.That(cache.IsAbsent(mid)).IsTrue();
        await Assert.That(cache.Hits).IsEqualTo(2);
        await Assert.That(cache.TimeSaved).IsEqualTo(TimeSpan.FromSeconds(5));
        var staleMidKey = cache.Keys[computer.Name(mid)];

        cache.Revoke(lib, _ => { });

        await Assert.That(cache.TryGetServed(lib, out _)).IsFalse();
        await Assert.That(cache.IsAbsent(mid)).IsFalse();
        await Assert.That(cache.IsAbsent(app)).IsFalse();
        await Assert.That(cache.Keys.ContainsKey(computer.Name(lib))).IsFalse();
        await Assert.That(cache.Keys.ContainsKey(computer.Name(mid))).IsFalse();
        await Assert.That(cache.Keys.ContainsKey(computer.Name(app))).IsFalse();
        await Assert.That(File.Exists(libDll)).IsFalse();
        await Assert.That(File.Exists(lib.Record!)).IsFalse();

        // Unrelated sibling keeps its served hit, key, and counters.
        await Assert.That(cache.TryGetServed(other, out _)).IsTrue();
        await Assert.That(cache.Keys.ContainsKey(computer.Name(other))).IsTrue();
        await Assert.That(cache.Hits).IsEqualTo(1);
        await Assert.That(cache.TimeSaved).IsEqualTo(TimeSpan.FromSeconds(3));

        // Simulate Lib rebuilding with different outputs (ref/dll, extra file, updated static web assets).
        Write("Lib/bin/Lib.dll", "rebuilt-dll");
        Write("Lib/bin/Lib.staticwebassets.endpoints.json", """{"Endpoints":[{"Route":"b.css"}]}""");
        Write("Lib/bin/extra.txt", "extra");
        if (hasRef)
        {
            Write("Lib/obj/ref/Lib.dll", "rebuilt-ref");
        }

        var freshMidKey = cache.ComputeKey(mid, mid.Targets, mid.Properties, warn: null)!;
        await Assert.That(freshMidKey.Value).IsNotEqualTo(staleMidKey.Value);
        foreach (var prefix in new[] { "dependency-ref ", "dependency-files ", "dependency-assets " })
        {
            var staleLine = staleMidKey.Lines.Single(l => l.StartsWith(prefix, StringComparison.Ordinal));
            var freshLine = freshMidKey.Lines.Single(l => l.StartsWith(prefix, StringComparison.Ordinal));
            await Assert.That(freshLine).IsNotEqualTo(staleLine).Because(prefix);
        }
    }

    [Test]
    public async Task RevokeAlsoRevokesServedDependentsAndTransitiveAbsentDependents()
    {
        Write("Lib/Lib.cs", "class Lib {}");
        Write("Mid/Mid.cs", "class Mid {}");
        Write("App/App.cs", "class App {}");
        var graph = new GraphModel(["sdk 1"], [Node("Lib", []), Node("Mid", [0]), Node("App", [1])], tokens);
        var (lib, mid, app) = (graph.Projects[0], graph.Projects[1], graph.Projects[2]);

        var writerComputer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var writerKeys = new Dictionary<string, CacheKey>();
        var libKey = writerKeys[writerComputer.Name(lib)] = writerComputer.Compute(lib, lib.Targets, lib.Properties, writerKeys);
        var libDll = Write("Lib/bin/Lib.dll", "cached-lib");
        var libRef = Write("Lib/obj/ref/Lib.dll", "cached-lib-ref");
        await outputs.SaveAsync(libKey.Value, [libDll, libRef], [], [], ValidTargets("Lib.dll"), TimeSpan.FromSeconds(2), Token);

        var midKey = writerKeys[writerComputer.Name(mid)] = writerComputer.Compute(mid, mid.Targets, mid.Properties, writerKeys);
        var midDll = Write("Mid/bin/Mid.dll", "cached-mid");
        var midRef = Write("Mid/obj/ref/Mid.dll", "cached-mid-ref");
        await outputs.SaveAsync(midKey.Value, [midDll, midRef], [], [], ValidTargets("Mid.dll"), TimeSpan.FromSeconds(4), Token);

        foreach (var dir in new[] { "Lib/bin", "Lib/obj", "Mid/bin", "Mid/obj" })
        {
            Directory.Delete(Path.Combine(repo, dir), recursive: true);
        }

        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        using var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);

        // Lib and Mid both hit in WalkAsync; App misses and becomes absent.
        await Assert.That(await cache.WalkAsync()).IsFalse();
        await Assert.That(cache.TryGetServed(lib, out _)).IsTrue();
        await Assert.That(cache.TryGetServed(mid, out _)).IsTrue();
        await Assert.That(cache.IsAbsent(app)).IsTrue();
        await Assert.That(cache.Hits).IsEqualTo(2);
        await Assert.That(cache.TimeSaved).IsEqualTo(TimeSpan.FromSeconds(6));
        var staleAppKey = cache.Keys[computer.Name(app)];

        cache.Revoke(lib, _ => { });

        await Assert.That(cache.TryGetServed(lib, out _)).IsFalse();
        await Assert.That(cache.TryGetServed(mid, out _)).IsFalse();
        await Assert.That(cache.IsAbsent(app)).IsFalse();
        await Assert.That(cache.Keys).IsEmpty();
        await Assert.That(cache.Hits).IsEqualTo(0);
        await Assert.That(cache.TimeSaved).IsEqualTo(TimeSpan.Zero);
        await Assert.That(File.Exists(midDll)).IsFalse();
        await Assert.That(File.Exists(mid.Record!)).IsFalse();

        // After Lib and Mid rebuild with different outputs, App computes a fresh key.
        Write("Lib/bin/Lib.dll", "rebuilt-lib");
        Write("Lib/obj/ref/Lib.dll", "rebuilt-lib-ref");
        Write("Mid/bin/Mid.dll", "rebuilt-mid");
        Write("Mid/obj/ref/Mid.dll", "rebuilt-mid-ref");

        var freshAppKey = cache.ComputeKey(app, app.Targets, app.Properties, warn: null)!;
        await Assert.That(freshAppKey.Value).IsNotEqualTo(staleAppKey.Value);
    }

    private sealed class BlockingStore(TaskCompletionSource started, TaskCompletionSource release) : IObjectStore
    {
        public async Task<bool> TryCreateAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await release.Task;
            return true;
        }

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);

        public Task<bool> TryGetFileAsync(string key, string destinationFile, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    [Test]
    public async Task OuterNodeMissWaitsForInnerNodeBackgroundSave()
    {
        Write("Lib/Lib.cs", "class Lib {}");
        var innerSnapshot = Node("Lib", []) with { Properties = new Dictionary<string, string> { ["TargetFramework"] = "net10.0" } };
        var outerSnapshot = Node("Lib", [0]) with { CrossTargeting = true, TargetRefPath = null, TargetPath = null };
        var graph = new GraphModel(["sdk 1"], [innerSnapshot, outerSnapshot], tokens);
        var (inner, outer) = (graph.Projects[0], graph.Projects[1]);

        var saveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingOutputs = new OutputCache(new BlockingStore(saveStarted, releaseSave), repo);
        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        using var cache = new ProjectCache(graph, computer, blockingOutputs, repo, readOnly: false);

        cache.ComputeKey(inner, inner.Targets, inner.Properties, warn: null);
        await cache.MissAsync(inner, _ => { }, Token);
        Write("Lib/bin/Lib.dll", "dll");
        await cache.StoreAsync(inner.Path, inner.TargetFramework, succeeded: true, _ => [.. ValidTargets("Lib.dll")], _ => { }, Token);
        await saveStarted.Task;

        var outerMiss = cache.MissAsync(outer, _ => { }, Token);
        await Task.Delay(50, Token);
        await Assert.That(outerMiss.IsCompleted).IsFalse();

        releaseSave.SetResult();
        await outerMiss;
        await cache.FlushAsync(_ => { });
    }

    [Test]
    public async Task MultiTargetedSiblingSharedOutputInvalidatesKeyOnDivergenceAndPrefersMatchingFramework()
    {
        Write("Lib/Lib.cs", "class Lib {}");
        Write("App/App.cs", "class App {}");

        SnapshotProject Inner(string tfm) => Node("Lib", []) with
        {
            Properties = new Dictionary<string, string> { ["TargetFramework"] = tfm },
            TargetRefPath = tokens.TokenizePath(Path.Combine(repo, "Lib", "obj", tfm, "ref", "Lib.dll")),
            TargetPath = tokens.TokenizePath(Path.Combine(repo, "Lib", "bin", tfm, "Lib.dll")),
            OutDir = tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "bin", tfm))),
            OutputDirectories =
            [
                tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "bin", tfm))),
                tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "obj", tfm))),
            ],
        };

        var outer = Node("Lib", [0, 1]) with { CrossTargeting = true, TargetRefPath = null, TargetPath = null };
        var appSingle = Node("App", [2]);
        var appNet10 = Node("App", [2]) with { Properties = new Dictionary<string, string> { ["TargetFramework"] = "net10.0" } };
        var appNs20 = Node("App", [2]) with { Properties = new Dictionary<string, string> { ["TargetFramework"] = "netstandard2.0" } };
        var graph = new GraphModel(["sdk 1"], [Inner("net10.0"), Inner("netstandard2.0"), outer, appSingle, appNet10, appNs20], tokens);
        var (app, innerNet10, innerNs20) = (graph.Projects[3], graph.Projects[4], graph.Projects[5]);

        Write("Lib/obj/net10.0/ref/Lib.dll", "ref-10");
        Write("Lib/obj/netstandard2.0/ref/Lib.dll", "ref-ns");
        Write("Lib/bin/net10.0/Lib.dll", "dll-10");
        Write("Lib/bin/netstandard2.0/Lib.dll", "dll-ns");
        var dataNet10 = Write("Lib/bin/net10.0/data.txt", "same");
        var dataNs20 = Write("Lib/bin/netstandard2.0/data.txt", "same");
        var appData = Write("App/bin/data.txt", "same");

        CacheKey Compute() => new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal))
            .Compute(app, app.Targets, app.Properties, new Dictionary<string, CacheKey>());

        var initialKey = Compute();
        await Assert.That(initialKey.Lines.Count(l => l.StartsWith("dependency-shared ", StringComparison.Ordinal) && l.Contains("data.txt", StringComparison.Ordinal))).IsEqualTo(2);
        await Assert.That(initialKey.Lines.Any(l => l.StartsWith("dependency-shared ", StringComparison.Ordinal) && l.Contains("Lib.dll", StringComparison.Ordinal))).IsFalse();

        // When inner nodes share bytes, an inner dependent picks its own framework's copy.
        var copyComputer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        await Assert.That(copyComputer.DependencyCopies(innerNet10, [appData])[appData]).IsEqualTo(dataNet10);
        await Assert.That(copyComputer.DependencyCopies(innerNs20, [appData])[appData]).IsEqualTo(dataNs20);

        // A body edit to one framework's DLL keeps early cutoff intact.
        Write("Lib/bin/net10.0/Lib.dll", "dll-10-edited");
        await Assert.That(Compute().Value).IsEqualTo(initialKey.Value);

        // Changing only one framework's shared file changes the dependent's key.
        Write("Lib/bin/net10.0/data.txt", "net10-only");
        var divergedKey = Compute();
        await Assert.That(divergedKey.Value).IsNotEqualTo(initialKey.Value);

        // Once diverged, DependencyCopies identifies the matching framework and later edits to it hit.
        Write("App/bin/data.txt", "net10-only");
        var divergedCopies = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal))
            .DependencyCopies(app, [appData]);
        await Assert.That(divergedCopies[appData]).IsEqualTo(dataNet10);

        Write("Lib/bin/net10.0/data.txt", "net10-v2");
        await Assert.That(Compute().Value).IsEqualTo(divergedKey.Value);
    }

    private sealed class ConcurrencyTrackingStore(Func<string, Task> onManifest) : IObjectStore
    {
        public async Task<bool> TryCreateAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            if (key.StartsWith("v3/ac/", StringComparison.Ordinal))
            {
                await onManifest(key);
            }

            return true;
        }

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);

        public Task<bool> TryGetFileAsync(string key, string destinationFile, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    [Test]
    public async Task BackgroundSavesRespectConcurrencyCapWhileSharedProjectSavesImmediately()
    {
        for (var i = 0; i < 4; i++)
        {
            Write($"P{i}/P{i}.cs", $"class P{i} {{}}");
        }

        Write("SharedA/SharedA.cs", "class SharedA {}");
        Write("SharedB/SharedB.cs", "class SharedB {}");
        var sharedDir = tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "SharedBin")));
        SnapshotProject SharedNode(string name) => Node(name, []) with
        {
            OutDir = sharedDir,
            OutputDirectories = [sharedDir, tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, name, "obj")))],
        };

        var graph = new GraphModel(
            ["sdk 1"],
            [Node("P0", []), Node("P1", []), Node("P2", []), Node("P3", []), SharedNode("SharedA"), SharedNode("SharedB")],
            tokens);

        var active = 0;
        var peak = 0;
        var twoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sharedKey = string.Empty;
        var tracking = new ConcurrencyTrackingStore(async key =>
        {
            if (key == $"v3/ac/{sharedKey}")
            {
                return;
            }

            var current = Interlocked.Increment(ref active);
            int observed;
            do
            {
                observed = Volatile.Read(ref peak);
            }
            while (current > observed && Interlocked.CompareExchange(ref peak, current, observed) != observed);

            if (current == 2)
            {
                twoEntered.TrySetResult();
            }

            try
            {
                await release.Task;
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });

        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        using var cache = new ProjectCache(graph, computer, new OutputCache(tracking, repo), repo, readOnly: false, maxConcurrentSaves: 2);

        for (var i = 0; i < 4; i++)
        {
            var project = graph.Projects[i];
            cache.ComputeKey(project, project.Targets, project.Properties, warn: null);
            await cache.MissAsync(project, _ => { }, Token);
            Write($"P{i}/bin/P{i}.dll", $"dll-{i}");
            await cache.StoreAsync(project.Path, project.TargetFramework, succeeded: true, _ => [.. ValidTargets($"P{i}.dll")], _ => { }, Token);
        }

        await twoEntered.Task;
        await Task.Delay(50, Token);
        await Assert.That(Volatile.Read(ref peak)).IsEqualTo(2);

        var shared = graph.Projects[4];
        sharedKey = cache.ComputeKey(shared, shared.Targets, shared.Properties, warn: null)!.Value;
        await cache.MissAsync(shared, _ => { }, Token);
        Write("SharedBin/SharedA.dll", "shared-a");
        await cache.StoreAsync(shared.Path, shared.TargetFramework, succeeded: true, _ => [.. ValidTargets("SharedA.dll")], _ => { }, Token);

        release.SetResult();
        await cache.FlushAsync(_ => { });
        await Assert.That(Volatile.Read(ref peak)).IsEqualTo(2);
    }

    [Test]
    public async Task DependencyCopiesPrefersEvaluatedTargetFrameworkForSingleTargetedConsumer()
    {
        Write("Lib/Lib.cs", "class Lib {}");
        Write("App/App.cs", "class App {}");

        SnapshotProject Inner(string tfm) => Node("Lib", []) with
        {
            Properties = new Dictionary<string, string> { ["TargetFramework"] = tfm },
            EvaluatedTargetFramework = tfm,
            OutDir = tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "bin", tfm))),
            OutputDirectories =
            [
                tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "bin", tfm))),
                tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "obj", tfm))),
            ],
        };

        var outer = Node("Lib", [0, 1]) with { CrossTargeting = true, TargetRefPath = null, TargetPath = null };
        var appSingleNet8 = Node("App", [2]) with { EvaluatedTargetFramework = "net8.0" };
        var graph = new GraphModel(["sdk 1"], [Inner("net10.0"), Inner("net8.0"), outer, appSingleNet8], tokens);

        Write("Lib/bin/net10.0/data.txt", "same");
        var dataNet8 = Write("Lib/bin/net8.0/data.txt", "same");
        var appData = Write("App/bin/data.txt", "same");

        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var copies = computer.DependencyCopies(graph.Projects[3], [appData]);
        await Assert.That(copies[appData]).IsEqualTo(dataNet8);
    }

    [Test]
    public async Task OverlappingOutDirAndMidaSourceOutputsSavesValidManifestAndProtectsLocalEdits()
    {
        Write("Lib/Lib.cs", "class Lib {}");
        Write("App/App.cs", "class App {}");

        var libNode = Node("Lib", []);
        var appOutDir = Path.Combine(repo, "App", "published");
        var appNode = Node("App", [0]) with
        {
            OutDir = tokens.TokenizePath(KeyComputer.WithSeparator(appOutDir)),
            OutputDirectories =
            [
                tokens.TokenizePath(KeyComputer.WithSeparator(appOutDir)),
                tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "App", "obj"))),
            ],
            SourceOutputs = ["published"],
        };
        var graph = new GraphModel(["sdk 1"], [libNode, appNode], tokens);
        var (lib, app) = (graph.Projects[0], graph.Projects[1]);

        Write("Lib/bin/Lib.dll", "shared-dll");
        Write("Lib/obj/ref/Lib.dll", "ref");
        Write("App/obj/App.csproj.FileListAbsolute.txt", Path.Combine(appOutDir, "Lib.dll"));

        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        using var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);
        var appKey = cache.ComputeKey(app, app.Targets, app.Properties, warn: null)!;
        await cache.MissAsync(app, _ => { }, Token);

        var declaredCopy = Write("App/published/Lib.dll", "shared-dll");
        var warnings = new List<string>();
        await cache.StoreAsync(app.Path, app.TargetFramework, succeeded: true, _ => [.. ValidTargets("Lib.dll")], warnings.Add, Token);
        await cache.FlushAsync(warnings.Add);
        await Assert.That(warnings).IsEmpty();

        File.Delete(declaredCopy);
        var restored = await cache.TryRestoreAsync(app, appKey, Token);
        await Assert.That(restored).IsNotNull();
        await Assert.That(restored!.References).IsEmpty();
        await Assert.That(File.ReadAllText(declaredCopy)).IsEqualTo("shared-dll");

        File.WriteAllText(declaredCopy, "local-edit");
        await Assert.That(() => cache.TryRestoreAsync(app, appKey, Token)).Throws<InvalidDataException>();
        await Assert.That(File.ReadAllText(declaredCopy)).IsEqualTo("local-edit");

        await outputs.SaveAsync(
            "legacy-ref-key",
            [],
            [],
            [new ManifestReference("App/published/Lib.dll", "Lib/bin/Lib.dll")],
            ValidTargets("Lib.dll"),
            TimeSpan.Zero,
            Token);
        await Assert.That(() => cache.TryRestoreAsync(app, new CacheKey("legacy-ref-key", []), Token)).Throws<InvalidDataException>();
        await Assert.That(File.ReadAllText(declaredCopy)).IsEqualTo("local-edit");
    }

    [Test]
    public async Task KeyComputerFallsBackToFullFileHashForMetadataLessReferenceAssembly()
    {
        Write("Lib/Lib.cs", "class Lib {}");
        Write("App/App.cs", "class App {}");
        var graph = new GraphModel(["sdk 1"], [Node("Lib", []), Node("App", [0])], tokens);
        var app = graph.Projects[1];

        var refPath = Path.Combine(repo, "Lib", "obj", "ref", "Lib.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(refPath)!);
        var nativePe = ReferenceAssemblyHashTests.CreateMetadataLessPe();
        await File.WriteAllBytesAsync(refPath, nativePe, Token);
        Write("Lib/bin/Lib.dll", "dll");

        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var key = computer.Compute(app, app.Targets, app.Properties, new Dictionary<string, CacheKey>());
        await Assert.That(key.Lines).Contains($"dependency-ref Lib/Lib.csproj {OutputCache.Hash(refPath)}");
    }

    [Test]
    public async Task DuplicateTargetFrameworkInnerNodesAreLeftUnkeyed()
    {
        SnapshotProject Inner(string tfm, string platform) => Node("Lib", []) with
        {
            Properties = new Dictionary<string, string> { ["TargetFramework"] = tfm, ["Platform"] = platform },
            OutDir = tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "bin", platform, tfm))),
            OutputDirectories =
            [
                tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "bin", platform, tfm))),
                tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "obj", platform, tfm))),
            ],
        };

        var outer = Node("Lib", [0, 1]) with { CrossTargeting = true, TargetRefPath = null, TargetPath = null };
        var graph = new GraphModel(["sdk 1"], [Inner("net10.0", "x64"), Inner("net10.0", "arm64"), outer], tokens);

        await Assert.That(graph.Projects.All(p => !graph.IsKeyed(p))).IsTrue();
        await Assert.That(graph.Unkeyed.Select(u => u.Why)).IsEquivalentTo(["built with several sets of properties", "built with several sets of properties", "built with several sets of properties"]);
    }

    [Test]
    public async Task MultiTargetedInnerEmptyDirectoriesStayWithinOwnBoundary()
    {
        SnapshotProject Inner(string tfm) => Node("Lib", []) with
        {
            Properties = new Dictionary<string, string> { ["TargetFramework"] = tfm },
            OutDir = tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "bin", tfm))),
            OutputDirectories =
            [
                tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "bin", tfm))),
                tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(repo, "Lib", "obj", tfm))),
            ],
        };

        var outer = Node("Lib", [0, 1]) with { CrossTargeting = true, TargetRefPath = null, TargetPath = null };
        var graph = new GraphModel(["sdk 1"], [Inner("net10.0"), Inner("netstandard2.0"), outer], tokens);
        var (innerNet10, innerNs20, outerNode) = (graph.Projects[0], graph.Projects[1], graph.Projects[2]);

        var net10Empty = Path.Combine(repo, "Lib", "bin", "net10.0", "wwwroot");
        var ns20Empty = Path.Combine(repo, "Lib", "bin", "netstandard2.0", "wwwroot");
        var outerEmpty = Path.Combine(repo, "Lib", "bin", "wwwroot");
        Directory.CreateDirectory(net10Empty);
        Directory.CreateDirectory(ns20Empty);
        Directory.CreateDirectory(outerEmpty);

        await Assert.That(ProjectOutputs.EmptyDirectories(innerNet10)).IsEquivalentTo([net10Empty]);
        await Assert.That(ProjectOutputs.EmptyDirectories(innerNs20)).IsEquivalentTo([ns20Empty]);
        await Assert.That(ProjectOutputs.EmptyDirectories(outerNode)).IsEquivalentTo([outerEmpty]);

        // An inner manifest attempting to create a sibling's empty directory is rejected before writing anything.
        await outputs.SaveAsync("cross-dir", [], [ns20Empty], [], ValidTargets("Lib.dll"), TimeSpan.Zero, Token);
        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        using var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);
        await Assert.That(() => cache.TryRestoreAsync(innerNet10, new CacheKey("cross-dir", []), Token)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task PipelinedWalkRevokesDependentWhenStage2BlobIsMissing()
    {
        Write("Lib/Lib.cs", "class Lib {}");
        Write("App/App.cs", "class App {}");
        var graph = new GraphModel(["sdk 1"], [Node("Lib", []), Node("App", [0])], tokens);
        var (lib, app) = (graph.Projects[0], graph.Projects[1]);

        var writerComputer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var libKey = writerComputer.Compute(lib, lib.Targets, lib.Properties, new Dictionary<string, CacheKey>());
        var libDll = Write("Lib/bin/Lib.dll", "lib-dll");
        var libRef = Write("Lib/obj/ref/Lib.dll", "lib-ref");
        await outputs.SaveAsync(libKey.Value, [libDll, libRef], [], [], ValidTargets("Lib.dll"), TimeSpan.FromSeconds(1), Token);

        var appKey = writerComputer.Compute(app, app.Targets, app.Properties, new Dictionary<string, CacheKey>());
        var appDll = Write("App/bin/App.dll", "app-dll");
        await outputs.SaveAsync(appKey.Value, [appDll], [], [new ManifestReference("App/bin/Lib.dll", "Lib/bin/Lib.dll")], ValidTargets("App.dll"), TimeSpan.FromSeconds(1), Token);

        // Delete Lib's implementation blob (Stage 2) while leaving its ref blob (Stage 1) intact.
        var libDllHash = OutputCache.Hash(libDll);
        File.Delete(Path.Combine(temp, "cache", "v1", "cas", libDllHash[..2], libDllHash));
        Directory.Delete(Path.Combine(repo, "Lib", "bin"), recursive: true);
        Directory.Delete(Path.Combine(repo, "Lib", "obj"), recursive: true);
        Directory.Delete(Path.Combine(repo, "App", "bin"), recursive: true);

        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        using var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);

        await Assert.That(await cache.WalkAsync()).IsFalse();
        await Assert.That(cache.TryGetServed(lib, out _)).IsFalse();
        await Assert.That(cache.TryGetServed(app, out _)).IsFalse();
        await Assert.That(cache.IsAbsent(lib)).IsTrue();
        await Assert.That(cache.IsAbsent(app)).IsFalse();
        await Assert.That(cache.Hits).IsEqualTo(0);
        await Assert.That(File.Exists(libRef)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OnlyRemoteDependencyArtifactsCanBeReadOnly(bool remote)
    {
        Write("Lib/Lib.cs", "class Lib {}");
        var node = Node("Lib", []) with { OwnCopies = ["content.js"] };
        var graph = new GraphModel(["sdk 1"], [node], tokens);
        var lib = graph.Projects[0];
        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var reader = remote
            ? new OutputCache(new TieredStore(new FileSystemStore(Path.Combine(temp, "links")), new FileSystemStore(Path.Combine(temp, "cache"))), repo)
            : outputs;
        using var cache = new ProjectCache(graph, computer, reader, repo, readOnly: true);

        var key = cache.ComputeKey(lib, lib.Targets, lib.Properties, warn: null)!;
        string[] writable =
        [
            Write("Lib/obj/Lib.dll", "lib-dll"),
            Write("Lib/obj/HotReload/tools.js", "js"),
            Write("Lib/bin/Lib.dll", "lib-dll"),
            Write("Lib/bin/Lib.pdb", "symbols"),
            Write("Lib/bin/Lib.xml", "docs"),
            Write("Lib/bin/Lib.deps.json", "{}"),
            Write("Lib/bin/content.js", "js"),
        ];
        var package = Write("Lib/bin/Package.dll", "pkg-dll");
        await outputs.SaveAsync(key.Value, [.. writable, package], [], [], ValidTargets("Lib.dll"), TimeSpan.Zero, Token);
        Directory.Delete(lib.OutDir, recursive: true);
        Directory.Delete(Path.Combine(repo, "Lib", "obj"), recursive: true);

        await Assert.That(await cache.TryRestoreAsync(lib, key, Token)).IsNotNull();
        if (!OperatingSystem.IsWindows())
        {
            foreach (var file in writable)
            {
                await Assert.That(File.GetUnixFileMode(file).HasFlag(UnixFileMode.UserWrite)).IsTrue().Because(file);
            }

            await Assert.That(File.GetUnixFileMode(package).HasFlag(UnixFileMode.UserWrite)).IsEqualTo(!remote || !OperatingSystem.IsLinux());
        }
    }
}
