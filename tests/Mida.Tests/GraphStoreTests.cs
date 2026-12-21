using System.Collections.Concurrent;
using Mida.Store;

namespace Mida.Tests;

public sealed class GraphStoreTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("mida-tests-").FullName;

    public void Dispose() => Directory.Delete(temp, recursive: true);

    // No real build: of two projects that share obj/, NuGet restores one or the other each time it runs.
    [Test]
    public async Task TwoProjectsInOneFolderStoreTheirAssetsFileOnce()
    {
        var token = TestContext.Current!.Execution.CancellationToken;
        var repo = Path.Combine(temp, "repo");
        var dotnet = Path.Combine(temp, "dotnet");
        TestRepo.Write(repo, "Lib/obj/project.assets.json", "{}");
        TestRepo.Write(repo, "Lib/obj/project.nuget.cache", "{}");
        var store = new FileSystemStore(Path.Combine(temp, "cache"));
        var tokens = new PathTokens(repo, Path.Combine(temp, "packages"), dotnet, Path.Combine(temp, "profile"));
        var checkout = new Checkout(repo, dotnet, tokens, new ConcurrentDictionary<string, string>(StringComparer.Ordinal), new Dictionary<string, string>());
        var graphs = new GraphStore(store, new OutputCache(store, repo), checkout);
        string InLib(string relative) => tokens.TokenizePath(Path.Combine(repo, "Lib", relative));
        SnapshotProject Project(string file) => new(
            InLib(file), [], new Dictionary<string, string>(), [], InLib("obj/project.assets.json"), [], [], false, null, null, [], true, null, null,
            InLib("bin"), [], [], [], [], null, InLib("obj"));
        var questions = new SnapshotQuestions([], [], [], new Dictionary<string, string?>(), tokens.Depths, null);

        var evaluated = new Evaluated([], [Project("A.csproj"), Project("B.csproj")], questions, null, null);
        var (stored, failure) = await graphs.TryStoreAsync("key", evaluated, token);
        await Assert.That(failure).IsNull();
        Assert.NotNull(stored);
        Assert.NotNull(stored.Digest);
        var snapshot = (await graphs.GetAsync("key", token))!;
        await Assert.That(snapshot.Digest).IsEqualTo(stored.Digest);

        await Assert.That(string.Join(' ', snapshot.Restore.Files.Select(f => f.Path))).IsEqualTo("Lib/obj/project.assets.json");
        await Assert.That(graphs.RestoredSameImports(snapshot)).IsTrue();

        var duplicate = await graphs.TryStoreAsync("key", evaluated, token);
        await Assert.That(duplicate.Stored).IsNull();
        await Assert.That(duplicate.Failure).IsNull();
    }
}
