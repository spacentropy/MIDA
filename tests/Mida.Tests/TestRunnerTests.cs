using System.Collections.Concurrent;
using Mida.Store;

namespace Mida.Tests;

public sealed class TestRunnerTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("mida-tests-").FullName;
    private readonly string repo;
    private readonly FileSystemStore store;
    private readonly PathTokens tokens;

    public TestRunnerTests()
    {
        repo = Path.Combine(temp, "repo");
        Directory.CreateDirectory(repo);
        store = new FileSystemStore(Path.Combine(temp, "cache"));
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

    private SnapshotProject Node(
        string relativeDir,
        string name,
        string? test = "mtp",
        string[]? categories = null,
        bool storePasses = true,
        bool crossTargeting = false,
        string targetFramework = "",
        string? targetPath = null,
        int[]? references = null)
    {
        var dir = Path.Combine(repo, relativeDir);
        var props = targetFramework.Length > 0
            ? new Dictionary<string, string> { ["TargetFramework"] = targetFramework }
            : new Dictionary<string, string>();
        return new SnapshotProject(
            tokens.TokenizePath(Path.Combine(dir, $"{name}.csproj")),
            ["Build"],
            props,
            [tokens.TokenizePath(Path.Combine(dir, $"{name}.cs"))],
            null,
            references ?? [],
            [],
            crossTargeting,
            null,
            test,
            categories ?? [],
            storePasses,
            null,
            targetPath is null ? tokens.TokenizePath(Path.Combine(dir, "bin", $"{name}.dll")) : tokens.TokenizePath(targetPath),
            tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(dir, "bin"))),
            [tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(dir, "bin")))],
            [tokens.TokenizePath(KeyComputer.WithSeparator(Path.Combine(dir, "bin")))],
            [],
            [],
            null,
            tokens.TokenizePath(Path.Combine(dir, "obj")),
            targetFramework);
    }

    [Test]
    public async Task SelectFiltersByTestKindCrossTargetingGlobsAndCategories()
    {
        var graph = new GraphModel(
            ["sdk 1"],
            [
                Node("src/Lib", "Lib", test: null),
                Node("tests/Unit/A", "A", test: "mtp", categories: ["Fast", "Core"]),
                Node("tests/Unit/B", "B", test: "mtp", categories: ["Slow"]),
                Node("tests/Integration/C", "C", test: "vstest", categories: ["Fast"]),
                Node("tests/Multi/M", "M", test: "mtp", targetFramework: "net10.0"),
                Node("tests/Multi/M", "M", test: "mtp", crossTargeting: true, references: [4]),
            ],
            tokens);

        var unfiltered = new TestRun(false, [], [], [], []);
        await Assert.That(unfiltered.Filtered).IsFalse();
        await Assert.That(unfiltered.Select(graph.Projects, repo).Select(p => Path.GetFileNameWithoutExtension(p.Path)))
            .IsEquivalentTo(["A", "B", "C", "M"]);

        var included = new TestRun(false, [], [@"tests\Unit\*"], ["*/B.csproj"], []);
        await Assert.That(included.Filtered).IsTrue();
        await Assert.That(included.Select(graph.Projects, repo).Select(p => Path.GetFileNameWithoutExtension(p.Path)))
            .IsEquivalentTo(["A"]);

        var byCategory = new TestRun(false, [], [], [], ["fast"]);
        await Assert.That(byCategory.Filtered).IsTrue();
        await Assert.That(byCategory.Select(graph.Projects, repo).Select(p => Path.GetFileNameWithoutExtension(p.Path)))
            .IsEquivalentTo(["A", "C"]);
    }

    [Test]
    public async Task RefusesVsTestAndMissingAssemblyWithoutInvokingRunner()
    {
        Write("tests/Vs/Vs.cs", "class Vs {}");
        Write("tests/Missing/Missing.cs", "class Missing {}");
        var vsAssembly = Write("tests/Vs/bin/Vs.dll", "vs");

        var graph = new GraphModel(
            ["sdk 1"],
            [
                Node("tests/Vs", "Vs", test: "vstest", targetPath: vsAssembly),
                Node("tests/Missing", "Missing", test: "mtp"),
            ],
            tokens);

        var invoked = 0;
        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var run = new TestRun(false, [], [], [], []);
        var runner = new TestRunner([.. graph.Projects], computer, store, run, readOnly: false, temp, (_, _, _) =>
        {
            Interlocked.Increment(ref invoked);
            return Task.FromResult((0, string.Empty, string.Empty));
        });

        await Assert.That(await runner.RunAsync(Token)).IsEqualTo(1);
        await Assert.That(invoked).IsEqualTo(0);
    }

    [Test]
    public async Task CachesPassingRunRespectsAllReadOnlyAndStoreTestPasses()
    {
        Write("tests/A/A.cs", "class A {}");
        Write("tests/NoStore/NoStore.cs", "class NoStore {}");
        var aDll = Write("tests/A/bin/A.dll", "a");
        var noStoreDll = Write("tests/NoStore/bin/NoStore.dll", "ns");

        var graph = new GraphModel(
            ["sdk 1"],
            [
                Node("tests/A", "A", targetPath: aDll),
                Node("tests/NoStore", "NoStore", storePasses: false, targetPath: noStoreDll),
            ],
            tokens);

        var ran = new ConcurrentBag<string>();
        Task<(int, string, string)> FakeRun(string assembly, IReadOnlyList<string> args, CancellationToken ct)
        {
            ran.Add(Path.GetFileName(assembly));
            return Task.FromResult((0, string.Empty, string.Empty));
        }

        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));

        // Read-only runs both and stores neither.
        await Assert.That(await new TestRunner([.. graph.Projects], computer, store, new TestRun(false, ["--filter", "x"], [], [], []), readOnly: true, temp, FakeRun).RunAsync(Token)).IsEqualTo(0);
        await Assert.That(ran.Count).IsEqualTo(2);

        // Writable run stores A, never stores NoStore.
        ran.Clear();
        await Assert.That(await new TestRunner([.. graph.Projects], computer, store, new TestRun(false, ["--filter", "x"], [], [], []), readOnly: false, temp, FakeRun).RunAsync(Token)).IsEqualTo(0);
        await Assert.That(ran.Count).IsEqualTo(2);

        // Second run skips A (cached pass) and runs NoStore again.
        ran.Clear();
        await Assert.That(await new TestRunner([.. graph.Projects], computer, store, new TestRun(false, ["--filter", "x"], [], [], []), readOnly: false, temp, FakeRun).RunAsync(Token)).IsEqualTo(0);
        await Assert.That(ran).IsEquivalentTo(["NoStore.dll"]);

        // --all runs both again despite cached pass.
        ran.Clear();
        await Assert.That(await new TestRunner([.. graph.Projects], computer, store, new TestRun(true, ["--filter", "x"], [], [], []), readOnly: false, temp, FakeRun).RunAsync(Token)).IsEqualTo(0);
        await Assert.That(ran.Count).IsEqualTo(2);
    }

    [Test]
    public async Task SelectionRejectsSharedOrMissingTestsAndOnlyAPassIsCached()
    {
        Write("tests/One/One.cs", "class One {}");
        Write("tests/Two/Two.cs", "class Two {}");
        Write("tests/Fail/Fail.cs", "class Fail {}");
        var sharedDll = Write("tests/Shared/Shared.dll", "shared");
        var failDll = Write("tests/Fail/bin/Fail.dll", "fail");

        var graph = new GraphModel(
            ["sdk 1"],
            [
                Node("tests/One", "One", targetPath: sharedDll),
                Node("tests/Two", "Two", targetPath: sharedDll),
                Node("tests/Fail", "Fail", targetPath: failDll),
            ],
            tokens);

        var runs = 0;
        Task<(int, string, string)> FakeRun(string assembly, IReadOnlyList<string> args, CancellationToken ct)
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(assembly == failDll ? (8, "no tests", string.Empty) : (0, string.Empty, string.Empty));
        }

        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var run = new TestRun(false, [], [], [], []);

        await Assert.That(run.SelectionProblem(graph.Projects)).Contains(sharedDll);
        await Assert.That(run.SelectionProblem([])).Contains("no test projects");

        var tests = new List<ProjectModel> { graph.Projects[0], graph.Projects[2] };
        await Assert.That(run.SelectionProblem(tests)).IsNull();
        await Assert.That(await new TestRunner(tests, computer, store, run, readOnly: false, temp, FakeRun).RunAsync(Token)).IsEqualTo(8);
        await Assert.That(runs).IsEqualTo(2);

        runs = 0;
        await Assert.That(await new TestRunner(tests, computer, store, run, readOnly: false, temp, FakeRun).RunAsync(Token)).IsEqualTo(8);
        await Assert.That(runs).IsEqualTo(1);
    }

    private sealed class FailingStore : IObjectStore
    {
        public Task<bool> TryCreateAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            Task.FromException<bool>(new IOException("write failed"));

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
            Task.FromException<byte[]?>(new IOException("read failed"));

        public Task<bool> TryGetFileAsync(string key, string destinationFile, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    [Test]
    public async Task NoBuildIgnoresPassesEvenWhenPlannedFirst()
    {
        Write("tests/A/A.cs", "class A {}");
        var dll = Write("tests/A/bin/A.dll", "a");
        var graph = new GraphModel(["sdk 1"], [Node("tests/A", "A", targetPath: dll)], tokens);
        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        var run = new TestRun(false, [], [], [], []);
        var calls = 0;
        TestRunner Runner(TestRun options) => new([.. graph.Projects], computer, store, options, false, temp, (_, _, _) =>
        {
            calls++;
            return Task.FromResult((0, string.Empty, string.Empty));
        });

        await Assert.That(await Runner(run).RunAsync(Token)).IsEqualTo(0);
        await Assert.That(await Runner(run).PendingAsync(Token)).IsEmpty();
        var runner = Runner(run with { NoBuild = true });
        await Assert.That(await runner.PendingAsync(Token)).IsNotEmpty();
        await Assert.That(await runner.RunAsync(Token)).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task StoreFailuresFallBackToRunningTests()
    {
        Write("tests/A/A.cs", "class A {}");
        var aDll = Write("tests/A/bin/A.dll", "a");
        var graph = new GraphModel(["sdk 1"], [Node("tests/A", "A", targetPath: aDll)], tokens);
        var computer = new KeyComputer(tokens, graph.Environment, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));

        var invoked = 0;
        var runner = new TestRunner([.. graph.Projects], computer, new FailingStore(), new TestRun(false, [], [], [], []), readOnly: false, temp, (_, _, _) =>
        {
            Interlocked.Increment(ref invoked);
            return Task.FromResult((0, string.Empty, string.Empty));
        });

        await Assert.That(await runner.RunAsync(Token)).IsEqualTo(0);
        await Assert.That(invoked).IsEqualTo(1);
    }
}
