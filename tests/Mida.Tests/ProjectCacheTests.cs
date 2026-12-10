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
        var computer = new KeyComputer(repo, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);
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
        var writerComputer = new KeyComputer(repo, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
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

        var computer = new KeyComputer(repo, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);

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

        var writerComputer = new KeyComputer(repo, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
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

        var computer = new KeyComputer(repo, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var cache = new ProjectCache(graph, computer, outputs, repo, readOnly: false);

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
        var computer = new KeyComputer(repo, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var cache = new ProjectCache(graph, computer, blockingOutputs, repo, readOnly: false);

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
}
