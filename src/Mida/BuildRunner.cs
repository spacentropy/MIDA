using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using Google.Apis.Auth.OAuth2;
using Mida.Store;

namespace Mida;

/// <param name="sdkProblem">Says why the loaded SDK is the wrong one, or null. Nothing is written before it has answered.</param>
internal sealed class BuildRunner(BuildOptions options, string sdkVersion, string sdkPath, Task<string?> sdkProblem, Telemetry? telemetry)
{
    // A graph that does not fit sends the search to one more key. Checkouts that differ in this many ways have no stored graph.
    private const int MaxGraphs = 8;

    // Portable PDB paths, and no commit SHA in reference assemblies. See docs/notes/relocation.md
    private static readonly Dictionary<string, string> InjectedProperties = new()
    {
        ["ContinuousIntegrationBuild"] = "true",
        ["IncludeSourceRevisionInInformationalVersion"] = "false",
    };

    private static readonly SocketsHttpHandler HttpHandler = new()
    {
        EnableMultipleHttp2Connections = true,
        InitialHttp2StreamWindowSize = 4 * 1024 * 1024,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 256,
    };

    private static readonly HttpClient Http = new(HttpHandler)
    {
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    // The user's -p wins over an injected one: global properties are in the key, so that costs hits, never correctness.
    private readonly Dictionary<string, string> globalProperties = PropertiesFor(options);

    internal static Dictionary<string, string> PropertiesFor(BuildOptions options) => InjectedProperties
        .Where(p => !options.Properties.ContainsKey(p.Key))
        .Concat(options.Properties)
        .ToDictionary(StringComparer.OrdinalIgnoreCase);

    public int Run()
    {
        var checkout = Checkout.Of(options.Solution, sdkPath);
        if (options.Test is { NoBuild: true } run)
        {
            return RunWithoutBuild(checkout, run);
        }

        var (repoRoot, tokens) = (checkout.RepoRoot, checkout.Tokens);
        using var scratch = options.CacheDirectory is null ? new EphemeralDirectory() : null;
        var store = Store(scratch?.Path);
        var outputs = new OutputCache(store, repoRoot, ProjectOutputs.Relocation(tokens));
        var graphs = new GraphStore(store, outputs, checkout);
        var packages = NuGetCache.IsEmpty(tokens.PackageRoot)
            ? new NuGetCache(store, outputs, checkout, options, sdkVersion, telemetry)
            : null;

        IBuildHost? host = null;
        ProjectCache? cache = null;
        Task<string?>? storing = null;
        try
        {
            Phase.Mark("start");
            if (ResolveGraph(checkout, graphs, packages, ref host) is not { } resolved)
            {
                return 1;
            }

            var graph = resolved.Graph;
            var source = resolved.Source;
            (var captured, storing) = StartPublication(resolved, graphs, packages);
            var computer = new KeyComputer(tokens, graph.Environment, checkout.Hashes);
            var bundleTests = options.BuildAll ? null : options.Test;
            if (store is TieredStore remote && !options.Evaluate && bundleTests is not { Filtered: true })
            {
                try
                {
                    var key = computer.SolutionKey(graphs.FirstKey(options.Solution, globalProperties, sdkVersion), graph.Projects, bundleTests);
                    var count = remote.OpenSolutionAsync(key, bundleTests is not null, options.ReadOnly).GetAwaiter().GetResult();
                    Phase.Note($"solution entries: {count}");
                }
                catch (Exception e) when (ProjectCache.IsCacheFailure(e, CancellationToken.None))
                {
                    Console.WriteLine($"warning: solution entries unavailable: {e.Message}");
                    telemetry?.CacheWarning("read solution");
                }
            }

            TestRunner? runner = null;
            HashSet<ProjectModel>? scope = null;
            if (options.Test is { } test)
            {
                using var selection = telemetry?.StartActivity("mida.test.select");
                if (SelectTests(test, graph.Projects, repoRoot, selection) is not { } tests)
                {
                    return 1;
                }

                runner = new TestRunner(tests, computer, store, test, options.ReadOnly, checkout.DotnetRoot, telemetry: telemetry);
                var pending = runner.PendingAsync().GetAwaiter().GetResult();
                scope = options.BuildAll ? null : graph.Closure(pending);
                selection?.SetTag("mida.test.pending", pending.Count);
                Console.WriteLine($"mida: {tests.Count} test nodes selected, building {scope?.Count ?? graph.Projects.Count} of {graph.Projects.Count} graph nodes");
                Phase.Mark("test passes");
            }

            cache = new ProjectCache(graph, computer, outputs, repoRoot, options.ReadOnly, telemetry: telemetry);
            bool succeeded;
            using (var walk = telemetry?.StartActivity("mida.cache.walk"))
            {
                succeeded = cache.WalkAsync(scope).GetAwaiter().GetResult();
                walk?.SetTag("mida.cache.complete", succeeded);
            }

            Phase.Mark("hits");
            if (!succeeded)
            {
                // Once the archives are in memory, build targets can change package files while uploads finish.
                captured.GetAwaiter().GetResult();

                using var build = telemetry?.StartActivity("mida.msbuild");
                // MSBuild needs only the outstanding nodes and their dependencies, including hits it must replay.
                var remaining = scope ?? graph.Closure(graph.Projects.Where(p => !cache.TryGetServed(p, out _)));
                build?.SetTag("mida.build.nodes", remaining.Count);
                Phase.Note($"MSBuild needs {remaining.Count} of {graph.Projects.Count} nodes");
                succeeded = (host ??= CreateHost(checkout)).Build(cache, remaining.Count == graph.Projects.Count ? null : remaining);
                if (!succeeded)
                {
                    telemetry?.Failed(build, "build");
                }
            }

            Phase.Mark("build");

            // Ends the build session, which waits for the saves and says what they have to say.
            var ending = host;
            host = null;
            ending?.Dispose();
            Phase.Mark("end of the build session");
            cache.FlushAsync(text => Console.WriteLine($"warning: {text}")).GetAwaiter().GetResult();
            if (succeeded && !options.ReadOnly)
            {
                cache.SaveSharedAsync().GetAwaiter().GetResult();
            }

            if (storing?.GetAwaiter().GetResult() is { } failure)
            {
                source += $". Not stored: {failure}";
                telemetry?.CacheWarning("store graph");
            }

            Phase.Mark("storing the graph");
            if (store is TieredStore tiered)
            {
                Phase.Note(tiered.DownloadSummary);
            }

            foreach (var (project, why) in graph.Unkeyed)
            {
                Phase.Note($"unkeyed {computer.Name(project)}: {why}");
            }

            Phase.End();
            Report(cache, graph, source, scope);

            // Not after a failed build, which leaves the assemblies of an earlier one for a test to pass on.
            var exitCode = !succeeded ? 1 : runner?.RunAsync().GetAwaiter().GetResult() ?? 0;
            if (exitCode == 0 && store is TieredStore writer)
            {
                try
                {
                    writer.SaveSolutionAsync().GetAwaiter().GetResult();
                }
                catch (Exception e) when (ProjectCache.IsCacheFailure(e, CancellationToken.None))
                {
                    Console.WriteLine($"warning: solution entries not stored: {e.Message}");
                    telemetry?.CacheWarning("store solution");
                }
            }

            return exitCode;
        }
        finally
        {
            try
            {
                try
                {
                    host?.Dispose();
                }
                finally
                {
                    cache?.FlushAsync(_ => { }).GetAwaiter().GetResult();
                }
            }
            finally
            {
                cache?.Dispose();
                storing?.GetAwaiter().GetResult();
            }
        }
    }

    private int RunWithoutBuild(Checkout checkout, TestRun test)
    {
        if (!CheckSdk())
        {
            return 1;
        }

        TestRunner runner;
        using (var selection = telemetry?.StartActivity("mida.test.select"))
        {
            var projects = MSBuildHost.EvaluateForTests(options.Solution, globalProperties, checkout.Tokens, out var error);
            if (error is not null)
            {
                telemetry?.Failed(selection, "test discovery");
                Console.Error.WriteLine($"mida: {error}");
                return 1;
            }
            if (SelectTests(test, projects, checkout.RepoRoot, selection) is not { } tests)
            {
                return 1;
            }

            selection?.SetTag("mida.test.pending", tests.Count);
            var computer = new KeyComputer(checkout.Tokens, [], checkout.Hashes);
            runner = new TestRunner(tests, computer, null, test, true, checkout.DotnetRoot, telemetry: telemetry);
        }
        return runner.RunAsync().GetAwaiter().GetResult();
    }

    private List<ProjectModel>? SelectTests(TestRun test, IEnumerable<ProjectModel> projects, string repoRoot, Activity? selection)
    {
        var tests = test.Select(projects, repoRoot);
        selection?.SetTag("mida.test.selected", tests.Count);
        if (test.SelectionProblem(tests) is not { } problem)
        {
            return tests;
        }

        telemetry?.Failed(selection, "test selection");
        Console.Error.WriteLine($"mida: {problem}");
        return null;
    }

    private sealed record ResolvedGraph(
        GraphModel Graph, string Source, GraphSnapshot? Snapshot = null, (string Key, Evaluated Graph)? Save = null);

    private (Task Captured, Task<string?>? Stored) StartPublication(ResolvedGraph resolved, GraphStore graphs, NuGetCache? packages)
    {
        if (options.ReadOnly || resolved.Save is null && (resolved.Snapshot is null || packages is null))
        {
            return (Task.CompletedTask, null);
        }

        var packed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stored = Task.Run(async () =>
        {
            try
            {
                var (snapshot, failure) = resolved.Save is { } save
                    ? await graphs.TryStoreAsync(save.Key, save.Graph, CancellationToken.None)
                    : (resolved.Snapshot, null);
                if (packages is not null && snapshot is not null)
                {
                    await packages.PublishAsync(snapshot, packed.SetResult, CancellationToken.None);
                }

                return failure;
            }
            finally
            {
                packed.TrySetResult();
            }
        });
        return (packages is null ? Task.CompletedTask : packed.Task, stored);
    }

    private ResolvedGraph? ResolveGraph(Checkout checkout, GraphStore graphs, NuGetCache? packages, ref IBuildHost? host)
    {
        using var activity = telemetry?.StartActivity("mida.graph");
        var (graph, free, restored, why, failed) = FindStoredGraph(checkout, graphs, packages, ref host);
        if (failed)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            return null;
        }

        Phase.Mark("restore outputs and the stored graph's questions");
        var result = graph ?? EvaluateGraph(checkout, free, restored, why, ref host);
        if (result is null)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            return null;
        }

        activity?.SetTag("mida.graph.source", graph is null ? "evaluated" : "stored");
        activity?.SetTag("mida.graph.nodes", result.Graph.Projects.Count);
        return result;
    }

    private (ResolvedGraph? Graph, string? Free, bool Restored, string Why, bool Failed) FindStoredGraph(
        Checkout checkout, GraphStore graphs, NuGetCache? packages, ref IBuildHost? host)
    {
        string? free = null;
        var restored = false;
        var retry = Directory.Exists(NuGetCache.Pending(checkout, options));
        var source = "Graph from the store, restore skipped";
        var why = options.Evaluate ? "--evaluate" : "none is stored";
        try
        {
            var key = options.Evaluate ? null : graphs.FirstKey(options.Solution, globalProperties, sdkVersion);
            for (var searched = 0; key is not null && searched < MaxGraphs; searched++)
            {
                if (graphs.GetAsync(key, CancellationToken.None).GetAwaiter().GetResult() is not { } candidate)
                {
                    free = key;
                    break;
                }

                var changed = graphs.ChangedSource(candidate);
                // A fresh writer and reader must follow the same graph chain before restore creates obj/ and packages.
                if (!restored)
                {
                    changed ??= packages?.ChangedInput(candidate);
                }

                if (changed is null)
                {
                    Phase.Mark("finding a stored graph");
                    if (!CheckSdk())
                    {
                        return (null, null, restored, why, Failed: true);
                    }

                    Phase.Mark("waiting for the SDK check");

                    // Once a restore has run, its outputs are the ones to keep.
                    if (restored || retry || !graphs.CanSkipRestore(candidate) || !graphs.MaterializeAsync(candidate, CancellationToken.None).GetAwaiter().GetResult())
                    {
                        if (!restored && !Restore(host ??= CreateHost(checkout), checkout, packages, candidate))
                        {
                            return (null, null, restored, why, Failed: true);
                        }

                        restored = true;
                        source = "Graph from the store";
                        changed = graphs.RestoredSameImports(candidate) ? null : "what restore generates";
                    }

                    changed ??= graphs.ChangedProbe(candidate);
                }

                if (changed is null)
                {
                    var graph = new GraphModel(candidate.Environment, candidate.Projects, checkout.Tokens);
                    return (new ResolvedGraph(graph, source, candidate), free, restored, why, Failed: false);
                }

                why = $"{Shown(changed, checkout.Tokens, checkout.RepoRoot)} changed";
                key = graphs.NextKey(key, candidate);
            }
        }
        catch (Exception e) when (ProjectCache.IsCacheFailure(e, CancellationToken.None))
        {
            // Like any failure of the cache: the build goes on without it.
            telemetry?.CacheWarning("read graph");
            (free, why) = (null, $"the stored graph could not be used, {e.Message}");
        }

        return (null, free, restored, why, Failed: false);
    }

    private ResolvedGraph? EvaluateGraph(
        Checkout checkout, string? free, bool restored, string why, ref IBuildHost? host)
    {
        if (!CheckSdk())
        {
            return null;
        }

        host ??= CreateHost(checkout);
        if (!restored && !Restore(host, checkout))
        {
            return null;
        }

        using var activity = telemetry?.StartActivity("mida.evaluate");
        var evaluated = host.Evaluate();
        var graph = new GraphModel(evaluated.Environment, evaluated.Projects, checkout.Tokens);
        var source = $"Graph evaluated: {why}";
        if (evaluated.NotStorable is { } reason)
        {
            return new ResolvedGraph(graph, $"{source}. Not stored: {reason}");
        }

        return new ResolvedGraph(graph, source, Save: free is not null ? (free, evaluated) : null);
    }

    private bool Restore(IBuildHost host, Checkout checkout, NuGetCache? packages = null, GraphSnapshot? candidate = null)
    {
        var pending = NuGetCache.Pending(checkout, options);
        Phase.Mark("prepare restore");
        if (NuGetCache.BeginRestore(pending) && candidate is not null && packages is not null)
        {
            packages.PrefetchAsync(candidate, CancellationToken.None).GetAwaiter().GetResult();
            Phase.Mark("NuGet prefetch");
        }

        using var activity = telemetry?.StartActivity("mida.restore");
        var start = telemetry is null ? 0 : Stopwatch.GetTimestamp();
        var restored = host.Restore();
        telemetry?.Restored(start, restored);
        Phase.Mark("restore");
        if (restored)
        {
            NuGetCache.Confirm(pending);
        }
        else
        {
            telemetry?.Failed(activity, "restore");
        }

        return restored;
    }

    private bool CheckSdk()
    {
        if (sdkProblem.GetAwaiter().GetResult() is { } problem)
        {
            telemetry?.Failed(null, "SDK selection");
            Console.Error.WriteLine(problem);
            return false;
        }

        return true;
    }

    // Not inlined, and the only place that names the host: Run must not load MSBuild for a build that needs none.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private IBuildHost CreateHost(Checkout checkout) => MSBuildHost.Create(options, globalProperties, sdkVersion, checkout, telemetry);

    private static string Shown(string question, PathTokens tokens, string repoRoot)
    {
        var path = tokens.DetokenizePath(question);
        return path.StartsWith(KeyComputer.WithSeparator(repoRoot), KeyComputer.PathComparison) ? Path.GetRelativePath(repoRoot, path) : path;
    }

    internal sealed class EphemeralDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("mida-").FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"warning: could not remove {Path}: {e.Message}");
            }
        }
    }

    private IObjectStore Store(string? scratch)
    {
        var local = new FileSystemStore(scratch ?? options.CacheDirectory!);
        if (options.Bucket is not { } bucket)
        {
            return local;
        }

        // The variable Google's client libraries read for an emulator, which needs no credentials.
        if (Environment.GetEnvironmentVariable("STORAGE_EMULATOR_HOST") is { Length: > 0 } emulator)
        {
            var endpoint = new Uri(emulator.Contains("://", StringComparison.Ordinal) ? emulator : "http://" + emulator);
            return new TieredStore(local, new GcsStore(Http, endpoint, bucket, options.BucketPrefix, _ => Task.FromResult<string?>(null)));
        }

        // Application Default Credentials: GOOGLE_APPLICATION_CREDENTIALS, gcloud's, or the metadata server. Found on first use,
        // so a run without them warns per project and builds.
        var scope = StorageScope(options.ReadOnly);
        var credentials = new OnceCache<byte, GoogleCredential>();
        return new TieredStore(local, new GcsStore(Http, new Uri("https://storage.googleapis.com/"), bucket, options.BucketPrefix, async token =>
            await ((ITokenAccess)await credentials.GetOrAddAsync(
                0,
                async () => (await GoogleCredential.GetApplicationDefaultAsync()).CreateScoped(scope),
                token)).GetAccessTokenForRequestAsync(cancellationToken: token)));
    }

    internal static string StorageScope(bool readOnly) =>
        readOnly ? "https://www.googleapis.com/auth/devstorage.read_only" : "https://www.googleapis.com/auth/devstorage.read_write";

    private void Report(ProjectCache cache, GraphModel graph, string source, HashSet<ProjectModel>? scope)
    {
        if (options.PrintKeys)
        {
            foreach (var (project, key) in cache.Keys.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                Console.WriteLine($"{key.Value} {project}");
            }
        }

        if (options.KeyDetailsDirectory is { } directory)
        {
            foreach (var (project, key) in cache.Keys)
            {
                // Mirrors the repo layout: flattening the path would let two projects share one file.
                var file = Path.Combine(directory, project + ".key");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllLines(file, key.Lines);
            }
        }

        Console.WriteLine(source);
        var seconds = cache.KeyTime.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture);
        Console.WriteLine($"{cache.Keys.Count} keys in {seconds} s, {cache.Failures} not computable");

        // These are built on every run and are in neither count below, so without this line such a run reads as all hits.
        var unkeyed = graph.Unkeyed.Where(u => scope?.Contains(u.Project) ?? true).Select(u => u.Why).ToList();
        if (unkeyed.Count > 0)
        {
            var kinds = unkeyed.GroupBy(why => why, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}");
            Console.WriteLine($"{unkeyed.Count} nodes without a key: {string.Join(", ", kinds)}");
        }

        var saved = cache.TimeSaved.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture);
        telemetry?.Cache(cache, unkeyed.Count);
        Console.WriteLine($"{cache.Hits} hits, {cache.Misses} misses, {saved} s of project build time saved");
    }
}
