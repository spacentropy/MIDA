using System.Text;
using System.Text.Json;
using Mida.Store;

namespace Mida.Tests;

public sealed class OutputCacheTests : IDisposable
{
    private const string Key = "key";

    private readonly string temp = Directory.CreateTempSubdirectory("mida-tests-").FullName;
    private readonly FileSystemStore store;
    private readonly string repo;

    public OutputCacheTests()
    {
        store = new FileSystemStore(Path.Combine(temp, "cache"));
        repo = Path.Combine(temp, "repo");
    }

    private static CancellationToken Token => TestContext.Current!.Execution.CancellationToken;

    public void Dispose() => Directory.Delete(temp, recursive: true);

    private static string InRepo(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private Task<bool> Save(params string[] files) =>
        new OutputCache(store, repo).SaveAsync(Key, files, [], [], [], TimeSpan.Zero, Token);

    private string Blob(string hash) => Path.Combine(temp, "cache", "v1", "cas", hash[..2], hash);

    [Test]
    public async Task RestoresFilesModesAndReferencesAtAnotherRoot()
    {
        var file = InRepo(repo, "App/bin/app", "app");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        ManifestTarget[] targets = [new("Build", [new ManifestItem("{RepoRoot}/App/bin/app", new Dictionary<string, string> { ["A"] = "b" })])];
        await new OutputCache(store, repo).SaveAsync(Key, [file], [], [new ManifestReference("App/bin/lib.dll", "Lib/bin/lib.dll")], targets, TimeSpan.Zero, Token);

        var other = Path.Combine(temp, "other");
        InRepo(other, "Lib/bin/lib.dll", "current");
        var manifest = await new OutputCache(store, other).TryRestoreAsync(Key, null, Token);

        Assert.NotNull(manifest);
        await Assert.That(manifest.Targets[0].Items[0].Spec).IsEqualTo("{RepoRoot}/App/bin/app");
        await Assert.That(manifest.Targets[0].Items[0].Metadata["A"]).IsEqualTo("b");
        var restored = Path.Combine(other, "App", "bin", "app");
        await Assert.That(File.ReadAllText(restored)).IsEqualTo("app");
        await Assert.That(File.ReadAllText(Path.Combine(other, "App", "bin", "lib.dll"))).IsEqualTo("current");
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That(File.GetUnixFileMode(restored).HasFlag(UnixFileMode.UserExecute)).IsTrue();
        }
    }

    [Test]
    public async Task LocalStoreRestoresWritableExecutableArtifacts()
    {
        var dll = InRepo(repo, "App/bin/lib.dll", "dll-payload");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(dll, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }

        await new OutputCache(store, repo).SaveAsync(Key, [dll], [], [], [], TimeSpan.Zero, Token);

        var other = Path.Combine(temp, "other");
        await new OutputCache(store, other).TryRestoreAsync(Key, null, Token);
        var restored = Path.Combine(other, "App", "bin", "lib.dll");

        await Assert.That(File.ReadAllText(restored)).IsEqualTo("dll-payload");
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(restored);
            await Assert.That(mode.HasFlag(UnixFileMode.UserExecute)).IsTrue();
            await Assert.That(mode.HasFlag(UnixFileMode.UserWrite)).IsTrue();
        }
    }

    [Test]
    public async Task EmptyDirectoryIsRestoredAndLeftOutOfTheComparison()
    {
        var file = InRepo(repo, "bin/a", "a");
        var empty = Path.Combine(repo, "bin", "wwwroot");
        Directory.CreateDirectory(empty);
        var cache = new OutputCache(store, repo);
        await Assert.That(await cache.SaveAsync(Key, [file], [empty], [], [], TimeSpan.Zero, Token)).IsTrue();
        // A checkout whose earlier build left a directory empty stores the same entry.
        await Assert.That(await cache.SaveAsync(Key, [file], [empty, Path.Combine(repo, "obj", "stale")], [], [], TimeSpan.Zero, Token)).IsTrue();

        var other = Path.Combine(temp, "other");
        var manifest = await new OutputCache(store, other).TryRestoreAsync(Key, null, Token);

        await Assert.That(manifest?.Directories).IsEquivalentTo(["bin/wwwroot"]);
        await Assert.That(Directory.Exists(Path.Combine(other, "bin", "wwwroot"))).IsTrue();
    }

    private static Relocation Swap(string from, string to) => new(
        (path, content) => path.EndsWith(".json", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content).Replace(from, "{R}", StringComparison.Ordinal)) : null,
        content => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content).Replace("{R}", to, StringComparison.Ordinal)));

    [Test]
    public async Task MarkedFileIsStoredWithTokensAndRestoredWithThisCheckoutsPaths()
    {
        var other = Path.Combine(temp, "other");
        var json = InRepo(repo, "bin/a.json", $"[\"{repo}/wwwroot\"]");
        var plain = InRepo(repo, "bin/b", repo);
        await new OutputCache(store, repo, Swap(repo, "unused")).SaveAsync(Key, [json, plain], [], [], [], TimeSpan.Zero, Token);

        var manifest = await new OutputCache(store, other, Swap("unused", other)).TryRestoreAsync(Key, null, Token);

        Assert.NotNull(manifest);
        await Assert.That(manifest.Files.Select(f => f.Tokenized)).IsEquivalentTo([true, false]);
        await Assert.That(File.ReadAllText(Blob(manifest.Files.Single(f => f.Tokenized).Hash))).IsEqualTo("[\"{R}/wwwroot\"]");
        await Assert.That(File.ReadAllText(Path.Combine(other, "bin", "a.json"))).IsEqualTo($"[\"{other}/wwwroot\"]");
        await Assert.That(File.ReadAllText(Path.Combine(other, "bin", "b"))).IsEqualTo(repo);
    }

    [Test]
    public async Task ManifestWrittenBeforeTheTokenMarkRestores()
    {
        var hash = await new OutputCache(store, repo).SaveBlobAsync("a"u8.ToArray(), Token);
        await store.TryCreateAsync("v3/ac/" + Key, Encoding.UTF8.GetBytes($$"""{"files":[{"path":"bin/a","hash":"{{hash}}","mode":null}],"references":[],"targets":[]}"""), Token);

        var manifest = await new OutputCache(store, repo, Swap("a", "b")).TryRestoreAsync(Key, null, Token);

        await Assert.That(manifest?.Files[0].Tokenized).IsFalse();
        await Assert.That(File.ReadAllText(Path.Combine(repo, "bin", "a"))).IsEqualTo("a");
    }

    [Test]
    public async Task OlderManifestCannotRestoreUnownedFiles()
    {
        await store.TryCreateAsync("v2/ac/" + Key, """{"files":[],"references":[],"targets":[]}"""u8.ToArray(), Token);

        await Assert.That(await new OutputCache(store, repo).TryRestoreAsync(Key, null, Token)).IsNull();
    }

    [Test]
    public async Task CleanupUsesTheFileSystemsPathComparison()
    {
        var file = InRepo(repo, "bin/ReadMe.txt", "data");
        var current = new Manifest([new ManifestFile("bin/readme.txt", "", null)], [], []);
        new OutputCache(store, repo).RemoveObsolete(current, [file]);

        await Assert.That(File.Exists(file)).IsEqualTo(!OperatingSystem.IsLinux());
    }

    [Test]
    public async Task OverwritesAReadOnlyFile()
    {
        await Save(InRepo(repo, "bin/a", "new"));

        var other = Path.Combine(temp, "other");
        var existing = InRepo(other, "bin/a", "old");
        File.SetAttributes(existing, FileAttributes.ReadOnly);

        await new OutputCache(store, other).TryRestoreAsync(Key, null, Token);

        await Assert.That(File.ReadAllText(existing)).IsEqualTo("new");
    }

    [Test]
    public async Task UnknownKeyIsAMiss() =>
        await Assert.That(await new OutputCache(store, repo).TryRestoreAsync(Key, null, Token)).IsNull();

    [Test]
    public async Task MissingBlobThrows()
    {
        var file = InRepo(repo, "bin/a", "a");
        await Save(file);
        File.Delete(Blob(OutputCache.Hash(file)));

        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => new OutputCache(store, repo).TryRestoreAsync(Key, null, Token));
        await Assert.That(File.ReadAllText(file)).IsEqualTo("a");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CorruptBlobLeavesTheDestinationAsItWas(bool existing)
    {
        var file = InRepo(repo, "bin/a", "a");
        await Save(file);
        File.WriteAllText(Blob(OutputCache.Hash(file)), "tampered");
        if (!existing)
        {
            File.Delete(file);
        }

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new OutputCache(store, repo).TryRestoreAsync(Key, null, Token));

        await Assert.That(File.Exists(file) ? File.ReadAllText(file) : null).IsEqualTo(existing ? "a" : null);
    }

    [Test]
    public async Task FailedBlobCheckDoesNotStickForTheRun()
    {
        var file = InRepo(repo, "bin/a", "a");
        await Save(file);
        var blob = Blob(OutputCache.Hash(file));
        File.WriteAllText(blob, "tampered");
        var cache = new OutputCache(store, repo);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => cache.TryRestoreAsync(Key, null, Token));

        File.WriteAllText(blob, "a");

        await Assert.That(await cache.TryRestoreAsync(Key, null, Token)).IsNotNull();
        await Assert.That(File.ReadAllText(file)).IsEqualTo("a");
    }

    [Test]
    public async Task LargestBlobsRestoreFirstAndPathSortedManifestsStillMatch()
    {
        var a = InRepo(repo, "a", "a");
        var b = InRepo(repo, "b", "large");
        var c = InRepo(repo, "c", "small");
        await Save(c, b, a);
        var cache = new OutputCache(store, repo);
        var manifest = await cache.TryGetManifestAsync(Key, null, priority: true, Token);
        Assert.NotNull(manifest);
        await Assert.That(string.Join(",", manifest.Files.Select(f => f.Path))).IsEqualTo("b,c,a");

        var legacy = manifest with { Files = [.. manifest.Files.OrderBy(f => f.Path, StringComparer.Ordinal)] };
        await store.TryCreateAsync("v3/ac/legacy", JsonSerializer.SerializeToUtf8Bytes(legacy, ManifestJson.Default.Manifest), Token);
        await Assert.That(await cache.SaveAsync("legacy", [a, b, c], [], [], [], TimeSpan.Zero, Token)).IsTrue();
    }

    [Test]
    public async Task SecondWriterWithDifferentOutputsIsReportedAndLosesTheKey()
    {
        var file = InRepo(repo, "bin/a", "first");
        await Assert.That(await Save(file)).IsTrue();
        await Assert.That(await Save(file)).IsTrue();

        File.WriteAllText(file, "second");
        await Assert.That(await Save(file)).IsFalse();

        await new OutputCache(store, repo).TryRestoreAsync(Key, null, Token);
        await Assert.That(File.ReadAllText(file)).IsEqualTo("first");
    }

    [Test]
    public async Task SecondWriterWithAnotherBuildTimeKeepsTheFirst()
    {
        var file = InRepo(repo, "bin/a", "a");
        var cache = new OutputCache(store, repo);
        await Assert.That(await cache.SaveAsync(Key, [file], [], [], [], TimeSpan.FromSeconds(1), Token)).IsTrue();
        await Assert.That(await cache.SaveAsync(Key, [file], [], [], [], TimeSpan.FromSeconds(2), Token)).IsTrue();

        await Assert.That((await cache.TryRestoreAsync(Key, null, Token))?.BuildTime).IsEqualTo(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task SolutionBundleUsesOnlyExactKeysAndFallsBackForOtherEntries()
    {
        var writer = new TieredStore(new FileSystemStore(Path.Combine(temp, "links")), store);
        await writer.OpenSolutionAsync("solution", tests: false, readOnly: false);
        await writer.TryCreateAsync("v3/ac/a", "first"u8.ToArray(), Token);
        await writer.TryCreateAsync("v1/test/t", "other"u8.ToArray(), Token);
        await writer.SaveSolutionAsync();
        File.Delete(Path.Combine(temp, "cache/v3/ac/a"));
        File.Delete(Path.Combine(temp, "cache/v1/test/t"));
        await store.TryCreateAsync("v3/ac/b", "second"u8.ToArray(), Token);

        var reader = new TieredStore(new FileSystemStore(Path.Combine(temp, "links")), store);
        await Assert.That(await reader.OpenSolutionAsync("solution", tests: false, readOnly: true)).IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString((await reader.GetPriorityAsync("v3/ac/a", Token))!)).IsEqualTo("first");
        await Assert.That(Encoding.UTF8.GetString((await reader.GetAsync("v3/ac/b", Token))!)).IsEqualTo("second");
        await Assert.That(await reader.GetAsync("v1/test/t", Token)).IsNull();
    }

    [Test]
    public async Task EphemeralPublishesOnlyToRemoteAndStagesOnlyLinkableFiles()
    {
        var scratch = Path.Combine(temp, "scratch");
        var tiered = new TieredStore(new FileSystemStore(scratch), store);
        var dll = InRepo(repo, "bin/a.dll", "library");
        var config = InRepo(repo, "bin/config.json", repo);
        var mutable = InRepo(repo, "bin/data.txt", "data");
        await new OutputCache(tiered, repo, Swap(repo, "unused")).SaveAsync(Key, [dll, config, mutable], [], [], [], TimeSpan.Zero, Token);
        await Assert.That(Directory.Exists(scratch)).IsFalse();

        var other = Path.Combine(temp, "other");
        var cache = new OutputCache(tiered, other, Swap("unused", other));
        var manifest = await cache.TryGetManifestAsync(Key, null, priority: true, Token);
        Assert.NotNull(manifest);
        await cache.RestoreFilesAsync(manifest.Files, null, Token);
        await Assert.That(File.ReadAllText(Path.Combine(other, "bin/config.json"))).IsEqualTo(other);
        await Assert.That(File.ReadAllText(Path.Combine(other, "bin/data.txt"))).IsEqualTo("data");
        if (OperatingSystem.IsLinux())
        {
            var staged = Directory.EnumerateFiles(scratch, "*", SearchOption.AllDirectories).Single();
            await Assert.That(Path.GetFileName(staged)).IsEqualTo(OutputCache.Hash(dll));
            File.Delete(Blob(OutputCache.Hash(dll)));
            var second = Path.Combine(temp, "second");
            await new OutputCache(tiered, second).RestoreFilesAsync(manifest.Files.Where(f => f.Path == "bin/a.dll"), null, Token);
            await Assert.That(File.ReadAllText(Path.Combine(second, "bin/a.dll"))).IsEqualTo("library");
            var unlinked = Path.Combine(temp, "unlinked");
            await new OutputCache(tiered, unlinked).RestoreFilesAsync(manifest.Files.Where(f => f.Path == "bin/a.dll"), _ => false, Token);
            await Assert.That(File.ReadAllText(Path.Combine(unlinked, "bin/a.dll"))).IsEqualTo("library");
            await Assert.That(File.GetUnixFileMode(Path.Combine(unlinked, "bin/a.dll")).HasFlag(UnixFileMode.UserWrite)).IsTrue();
            Directory.Delete(scratch, recursive: true);
        }

        await Assert.That(Directory.Exists(scratch)).IsFalse();
        await Assert.That(File.ReadAllText(Path.Combine(other, "bin/a.dll"))).IsEqualTo("library");
    }

    [Test]
    public async Task RemoteLinksKeepExecutableAndNonExecutableCopiesSeparate()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var dll = InRepo(repo, "bin/a.dll", "same");
        var tool = InRepo(repo, "bin/b.dll", "same");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await Save(dll, tool);
        var scratch = Path.Combine(temp, "links");
        var other = Path.Combine(temp, "other");
        var cache = new OutputCache(new TieredStore(new FileSystemStore(scratch), store), other);
        await Assert.That(await cache.TryRestoreAsync(Key, null, Token)).IsNotNull();
        await Assert.That(Directory.GetFiles(scratch).Length).IsEqualTo(1);
        await Assert.That(File.GetUnixFileMode(Path.Combine(other, "bin/a.dll")).HasFlag(UnixFileMode.UserExecute)).IsFalse();
        var mode = File.GetUnixFileMode(Path.Combine(other, "bin/b.dll"));
        await Assert.That(mode.HasFlag(UnixFileMode.UserExecute)).IsTrue();
        await Assert.That(mode.HasFlag(UnixFileMode.UserWrite)).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SharedArtifactDownloadsOnceInEitherRestoreOrder(bool copyFirst)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var hash = OutputCache.Hash(InRepo(repo, "original", "library"));
        var remote = new CountingRemote(_ => Task.FromResult<byte[]?>("library"u8.ToArray()));
        var cache = new OutputCache(new TieredStore(store, remote), repo);
        var copy = new ManifestFile("obj/a.dll", hash, null);
        var link = copy with { Path = "bin/a.dll" };
        bool AllowLink(string path) => path == Path.Combine(repo, link.Path);
        await cache.RestoreFilesAsync([copyFirst ? copy : link], AllowLink, Token);
        await cache.RestoreFilesAsync([copyFirst ? link : copy], AllowLink, Token);

        await Assert.That(remote.Gets).IsEqualTo(1);
        await Assert.That(File.GetUnixFileMode(Path.Combine(repo, copy.Path)).HasFlag(UnixFileMode.UserWrite)).IsTrue();
        await Assert.That(File.GetUnixFileMode(Path.Combine(repo, link.Path)).HasFlag(UnixFileMode.UserWrite)).IsFalse();
    }

    [Test]
    public async Task ChangedLinkedOutputCannotSupplyAnIndependentCopy()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var hash = await new OutputCache(store, repo).SaveBlobAsync("original"u8.ToArray(), Token);
        var cache = new OutputCache(new TieredStore(new FileSystemStore(Path.Combine(temp, "links")), store), repo);
        var link = new ManifestFile("bin/a.dll", hash, null);
        var copy = link with { Path = "obj/a.dll" };
        await cache.RestoreFilesAsync([link], null, Token);
        await cache.RestoreFilesAsync([copy], _ => false, Token);

        var path = Path.Combine(repo, link.Path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(path, "tampered");
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => cache.RestoreFilesAsync([copy], _ => false, Token));
        await Assert.That(File.ReadAllText(Path.Combine(repo, copy.Path))).IsEqualTo("original");
    }

    [Test]
    public async Task MissingModeDoesNotInheritExecuteBitsFromAStagedTool()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var hash = await new OutputCache(store, repo).SaveBlobAsync("same"u8.ToArray(), Token);
        var cache = new OutputCache(new TieredStore(new FileSystemStore(Path.Combine(temp, "links")), store), repo);
        var data = new ManifestFile("data.txt", hash, null);
        var tool = new ManifestFile("bin/tool.dll", hash, (int)(UnixFileMode.UserRead | UnixFileMode.UserExecute));
        await cache.RestoreFilesAsync([data], null, Token);
        var original = File.GetUnixFileMode(Path.Combine(repo, data.Path));
        await cache.RestoreFilesAsync([tool], null, Token);
        var copy = data with { Path = "obj/copy.dll" };
        await cache.RestoreFilesAsync([data, copy], _ => false, Token);
        await Assert.That(File.GetUnixFileMode(Path.Combine(repo, data.Path))).IsEqualTo(original);
        await Assert.That(File.GetUnixFileMode(Path.Combine(repo, copy.Path)).HasFlag(UnixFileMode.UserExecute)).IsFalse();
    }

    [Test]
    public async Task EphemeralVerifiesEveryDirectDownload()
    {
        var file = InRepo(repo, "bin/data.txt", "data");
        await Save(file);
        var tiered = new TieredStore(new FileSystemStore(Path.Combine(temp, "scratch")), store);
        var cache = new OutputCache(tiered, Path.Combine(temp, "other"));
        await Assert.That(await cache.TryRestoreAsync(Key, null, Token)).IsNotNull();
        File.WriteAllText(Blob(OutputCache.Hash(file)), "corrupt");
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.TryRestoreAsync(Key, null, Token));
    }

    [Test]
    public async Task TieredWriterSeesTheManifestRemoteKept()
    {
        var remote = new FileSystemStore(Path.Combine(temp, "remote"));
        var file = InRepo(repo, "bin/a", "first");
        await new OutputCache(remote, repo).SaveAsync(Key, [file], [], [], [], TimeSpan.Zero, Token);

        File.WriteAllText(file, "second");
        var tiered = new OutputCache(new TieredStore(store, remote), repo);
        await Assert.That(await tiered.SaveAsync(Key, [file], [], [], [], TimeSpan.Zero, Token)).IsFalse();

        await tiered.TryRestoreAsync(Key, null, Token);
        await Assert.That(File.ReadAllText(file)).IsEqualTo("first");
    }

    private sealed class CountingCreateStore(Func<string, int, Task<bool>> create) : IObjectStore
    {
        private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);
        private readonly Lock gate = new();

        public int Calls(string key)
        {
            lock (gate)
            {
                return counts.GetValueOrDefault(key);
            }
        }

        public Task<bool> TryCreateAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            int call;
            lock (gate)
            {
                call = counts[key] = counts.GetValueOrDefault(key) + 1;
            }

            return create(key, call);
        }

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);

        public Task<bool> TryGetFileAsync(string key, string destinationFile, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    [Test]
    public async Task SavesDeduplicateSharedBlobUploadsAndWaitForInFlightUpload()
    {
        var blobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlob = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manifestWrittenBeforeBlobFinished = false;
        var blobDone = false;
        var counting = new CountingCreateStore(async (key, _) =>
        {
            if (key.StartsWith("v1/cas/", StringComparison.Ordinal))
            {
                blobStarted.TrySetResult();
                await releaseBlob.Task;
                Volatile.Write(ref blobDone, true);
            }
            else if (key.StartsWith("v3/ac/", StringComparison.Ordinal) && !Volatile.Read(ref blobDone))
            {
                manifestWrittenBeforeBlobFinished = true;
            }

            return true;
        });

        var fileA = InRepo(repo, "A/bin/shared.dll", "identical");
        var fileB = InRepo(repo, "B/bin/shared.dll", "identical");
        var blobKey = $"v1/cas/{OutputCache.Hash(fileA)[..2]}/{OutputCache.Hash(fileA)}";
        var cache = new OutputCache(counting, repo);

        var saveA = cache.SaveAsync("key-a", [fileA], [], [], [], TimeSpan.Zero, Token);
        await blobStarted.Task;
        var saveB = cache.SaveAsync("key-b", [fileB], [], [], [], TimeSpan.Zero, Token);
        await Task.Delay(50, Token);
        await Assert.That(saveB.IsCompleted).IsFalse();

        releaseBlob.SetResult();
        await Task.WhenAll(saveA, saveB);
        await cache.SaveAsync("key-c", [fileA], [], [], [], TimeSpan.Zero, Token);

        await Assert.That(manifestWrittenBeforeBlobFinished).IsFalse();
        await Assert.That(counting.Calls(blobKey)).IsEqualTo(1);
    }

    [Test]
    public async Task FailedBlobUploadIsNotCached()
    {
        var counting = new CountingCreateStore((key, call) =>
            key.StartsWith("v1/cas/", StringComparison.Ordinal) && call == 1
                ? Task.FromException<bool>(new HttpRequestException("transient"))
                : Task.FromResult(true));
        var file = InRepo(repo, "A/bin/a.dll", "payload");
        var blobKey = $"v1/cas/{OutputCache.Hash(file)[..2]}/{OutputCache.Hash(file)}";
        var cache = new OutputCache(counting, repo);

        await Assert.ThrowsAsync<HttpRequestException>(() => cache.SaveAsync("key-1", [file], [], [], [], TimeSpan.Zero, Token));
        await Assert.That(await cache.SaveAsync("key-2", [file], [], [], [], TimeSpan.Zero, Token)).IsTrue();
        await Assert.That(counting.Calls(blobKey)).IsEqualTo(2);
    }

    [Test]
    public async Task OnceCacheDeduplicatesConcurrentLoadsRetriesAfterFailureAndSurvivesCallerCancellation()
    {
        var cache = new OnceCache<string, string>(StringComparer.Ordinal);
        var calls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetOrAddAsync("k", () => throw new InvalidOperationException("sync"), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetOrAddAsync("k", () =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromException<string>(new InvalidOperationException("async"));
            }, Token));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = new CancellationTokenSource();

        var first = cache.GetOrAddAsync("k", () =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            return release.Task;
        }, cancelled.Token);
        await started.Task;
        var second = cache.GetOrAddAsync("k", () =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("unexpected");
        }, Token);

        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);

        release.SetResult("value");
        await Assert.That(await second).IsEqualTo("value");
        await Assert.That(await cache.GetOrAddAsync("k", () =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("again");
        }, Token)).IsEqualTo("value");
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task OnceCacheEvictsFaultAndKeepsSuccessAfterSoleCallerCancels()
    {
        var cache = new OnceCache<string, string>(StringComparer.Ordinal);
        var calls = 0;

        var faultRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelFault = new CancellationTokenSource();
        var abandonedFault = cache.GetOrAddAsync("fault", () =>
        {
            Interlocked.Increment(ref calls);
            return faultRelease.Task;
        }, cancelFault.Token);

        await cancelFault.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => abandonedFault);

        var pendingFault = cache.GetOrAddAsync("fault", () => Task.FromResult("unexpected"), Token);
        faultRelease.SetException(new InvalidOperationException("late fault"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pendingFault);

        await Assert.That(await cache.GetOrAddAsync("fault", () =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("recovered");
        }, Token)).IsEqualTo("recovered");
        await Assert.That(calls).IsEqualTo(2);

        var successRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelSuccess = new CancellationTokenSource();
        var abandonedSuccess = cache.GetOrAddAsync("ok", () =>
        {
            Interlocked.Increment(ref calls);
            return successRelease.Task;
        }, cancelSuccess.Token);

        await cancelSuccess.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => abandonedSuccess);

        var pendingSuccess = cache.GetOrAddAsync("ok", () => Task.FromResult("unexpected"), Token);
        successRelease.SetResult("settled");
        await Assert.That(await pendingSuccess).IsEqualTo("settled");

        await Assert.That(await cache.GetOrAddAsync("ok", () =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("unexpected");
        }, Token)).IsEqualTo("settled");
        await Assert.That(calls).IsEqualTo(3);
    }

    [Test]
    public async Task CancelledBlobUploadThatLaterFaultsDoesNotPoisonNextSave()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var counting = new CountingCreateStore((key, call) =>
        {
            if (key.StartsWith("v1/cas/", StringComparison.Ordinal) && call == 1)
            {
                started.TrySetResult();
                return release.Task;
            }

            return Task.FromResult(true);
        });

        var file = InRepo(repo, "A/bin/a.dll", "payload");
        var blobKey = $"v1/cas/{OutputCache.Hash(file)[..2]}/{OutputCache.Hash(file)}";
        var cache = new OutputCache(counting, repo);
        using var cancel = new CancellationTokenSource();

        var first = cache.SaveAsync("key-1", [file], [], [], [], TimeSpan.Zero, cancel.Token);
        await started.Task;
        await cancel.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);

        var pending = cache.SaveBlobAsync("payload"u8.ToArray(), Token);
        release.SetException(new HttpRequestException("late failure"));
        await Assert.ThrowsAsync<HttpRequestException>(() => pending);

        await Assert.That(await cache.SaveAsync("key-2", [file], [], [], [], TimeSpan.Zero, Token)).IsTrue();
        await Assert.That(counting.Calls(blobKey)).IsEqualTo(2);
    }

    [Test]
    public async Task ContainedAcceptsDifferentlyCasedRootOnCaseInsensitiveSystems()
    {
        if (OperatingSystem.IsLinux())
        {
            return;
        }

        var file = InRepo(repo, "bin/a.dll", "a");
        var altRepo = repo.EndsWith("repo", StringComparison.Ordinal) ? repo[..^4] + "REPO" : repo.ToUpperInvariant();
        var cache = new OutputCache(store, altRepo);

        await Assert.That(await cache.SaveAsync(Key, [file], [], [], [], TimeSpan.Zero, Token)).IsTrue();
    }

    [Test]
    public async Task RootedManifestPathInsideRepoIsRejected()
    {
        var rooted = Path.Combine(repo, "bin", "a").Replace("\\", "\\\\", StringComparison.Ordinal);
        var json = $$"""{"files":[{"path":"{{rooted}}","hash":"HASH","mode":null}],"references":[],"targets":[]}""";

        await AssertRejectedWithOutputsUntouched<InvalidDataException>(json);
    }

    private sealed class CountingRemote(Func<int, Task<byte[]?>> get) : IObjectStore
    {
        private int gets;

        public int Gets => gets;

        public Task<bool> TryCreateAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => get(Interlocked.Increment(ref gets));

        public Task<bool> TryGetFileAsync(string key, string destinationFile, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    [Test]
    public async Task TieredMissesOfOneKeyDownloadItOnce()
    {
        var download = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var remote = new CountingRemote(_ => download.Task);
        var tiered = new TieredStore(store, remote);

        var gets = Enumerable.Range(0, 8).Select(_ => tiered.GetAsync("k", Token)).ToList();
        download.SetResult([1]);
        await Task.WhenAll(gets);

        await Assert.That(remote.Gets).IsEqualTo(1);
    }

    [Test]
    public async Task TieredFailedDownloadIsNotReused()
    {
        var tiered = new TieredStore(store, new CountingRemote(n =>
            n == 1 ? Task.FromException<byte[]?>(new HttpRequestException("first")) : Task.FromResult<byte[]?>([1])));

        await Assert.ThrowsAsync<HttpRequestException>(() => tiered.GetAsync("k", Token));

        await Assert.That(await tiered.GetAsync("k", Token)).IsNotNull();
    }

    [Test]
    public async Task TieredCallerCancellingLeavesTheDownloadToOthers()
    {
        var download = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var remote = new CountingRemote(_ => download.Task);
        var tiered = new TieredStore(store, remote);
        using var cancel = new CancellationTokenSource();

        var cancelled = tiered.GetAsync("k", cancel.Token);
        var other = tiered.GetAsync("k", Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled);

        var joinedAfterCancel = tiered.GetAsync("k", Token);
        download.SetResult([1]);
        await Assert.That(await other).IsNotNull();
        await Assert.That(await joinedAfterCancel).IsNotNull();
        await Assert.That(remote.Gets).IsEqualTo(1);
    }

    [Test]
    [Arguments("""{"files":[{"path":"../evil","hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[],"references":[{"path":"../evil","source":"a"}],"targets":[]}""")]
    [Arguments("""{"files":[],"references":[{"path":"a","source":"../../secret"}],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"a","hash":"../../../secret","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[],"directories":["../evil"]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[],"directories":["."]}""")]
    public async Task ManifestCannotReachOutsideTheRepo(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        File.WriteAllText(Path.Combine(temp, "secret"), "secret");

        await AssertRejectedWithOutputsUntouched<InvalidDataException>(json);

        await Assert.That(File.Exists(Path.Combine(temp, "evil"))).IsFalse();
    }

    [Test]
    [Arguments("""{"files":[{"path":"a","hash":"a","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"a","hash":"HASHZ","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"a","hash":"HASH","mode":-1}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"a","hash":"HASH","mode":4096}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"a\u0000b","hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"","hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"a","hash":"HASH","mode":null},{"path":"a","hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"a","hash":"HASH","mode":null}],"references":[{"path":"a","source":"b"}],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"bin/a","hash":"HASH","mode":null},{"path":"bin/a/b","hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[null],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[],"references":[null],"targets":[]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[null]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[{"name":"","items":[]}]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[{"name":"Build","items":[]},{"name":"build","items":[]}]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[{"name":"Build","items":[null]}]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[{"name":"Build","items":[{"spec":"s","metadata":{"a":null}}]}]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[],"directories":[null]}""")]
    [Arguments("""{"files":[{"path":"bin/a","hash":"HASH","mode":null}],"references":[],"targets":[],"directories":["bin/a"]}""")]
    [Arguments("""{"files":[{"path":"bin/a/b","hash":"HASH","mode":null}],"references":[],"targets":[],"directories":["bin/a"]}""")]
    [Arguments("""{"files":[{"path":"bin/a","hash":"HASH","mode":null}],"references":[],"targets":[],"directories":["bin/a/sub"]}""")]
    [Arguments("""{"files":[{"path":"bin/a","hash":"HASH","mode":null},{"path":"bin/./a","hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"bin/a","hash":"HASH","mode":null},{"path":"bin/x/../a","hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"bin/a","hash":"HASH","mode":null},{"path":"bin//a","hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"bin/a","hash":"HASH","mode":null},{"path":"bin/a/","hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    public async Task MalformedEntryIsRejectedBeforeAnyOutputChanges(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        await AssertRejectedWithOutputsUntouched<InvalidDataException>(json);
    }

    [Test]
    [Arguments("""{}""")]
    [Arguments("""{"files":null,"references":[],"targets":[]}""")]
    [Arguments("""{"files":[],"references":null,"targets":[]}""")]
    [Arguments("""{"files":[],"references":[],"targets":null}""")]
    [Arguments("""{"files":[{"path":null,"hash":"HASH","mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[{"path":"a","hash":null,"mode":null}],"references":[],"targets":[]}""")]
    [Arguments("""{"files":[],"references":[{"path":null,"source":"a"}],"targets":[]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[{"name":"Build","items":null}]}""")]
    [Arguments("""{"files":[],"references":[],"targets":[{"name":"Build","items":[{"spec":"s","metadata":null}]}]}""")]
    public async Task NullPropertyIsRejectedBeforeAnyOutputChanges(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        await AssertRejectedWithOutputsUntouched<JsonException>(json);
    }

    private async Task AssertRejectedWithOutputsUntouched<TException>(string json)
        where TException : Exception
    {
        var existing = InRepo(repo, "a", "existing");
        var manifest = json.Replace("HASH", new string('a', 64), StringComparison.Ordinal);
        await store.TryCreateAsync("v3/ac/" + Key, Encoding.UTF8.GetBytes(manifest), Token);

        await Assert.ThrowsExactlyAsync<TException>(() => new OutputCache(store, repo).TryRestoreAsync(Key, null, Token));

        await Assert.That(File.ReadAllText(existing)).IsEqualTo("existing");
    }

    [Test]
    public async Task CreateOnlyKeepsTheFirstWriter()
    {
        await Assert.That(await store.TryCreateAsync("k", "first"u8.ToArray(), Token)).IsTrue();
        await Assert.That(await store.TryCreateAsync("k", "second"u8.ToArray(), Token)).IsFalse();

        await Assert.That(Encoding.UTF8.GetString((await store.GetAsync("k", Token))!)).IsEqualTo("first");
    }

    [Test]
    public async Task ConcurrentWritersLeaveOneWholeObject()
    {
        var content = Enumerable.Range(0, 32).Select(i => new string((char)('a' + (i % 26)), 100_000)).ToList();

        var results = await Task.WhenAll(content.Select(c =>
            Task.Run(() => store.TryCreateAsync("k", Encoding.UTF8.GetBytes(c), Token), Token)));

        await Assert.That(results).Contains(true);
        await Assert.That(content).Contains(Encoding.UTF8.GetString((await store.GetAsync("k", Token))!));
        var directory = Path.Combine(temp, "cache");
        await Assert.That(Directory.GetFiles(directory)).IsEquivalentTo([Path.Combine(directory, "k")]);
    }

    [Test]
    public async Task TieredReferenceFallbackCopyFromReadOnlySourceIsWritable()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var other = Path.Combine(temp, "other");
        var source = InRepo(other, "Lib/bin/lib.dll", "dll-payload");
        File.SetUnixFileMode(source, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var manifest = new Manifest([], [new ManifestReference("App/bin/lib.dll", "Lib/bin/lib.dll")], []);
        await store.TryCreateAsync("v3/ac/" + Key, JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJson.Default.Manifest), Token);

        var tiered = new TieredStore(new FileSystemStore(Path.Combine(temp, "links")), store);
        await new OutputCache(tiered, other).TryRestoreAsync(Key, null, allowLink: _ => false, Token);

        var restored = Path.Combine(other, "App", "bin", "lib.dll");
        await Assert.That(File.GetUnixFileMode(restored).HasFlag(UnixFileMode.UserWrite)).IsTrue();
    }
}
