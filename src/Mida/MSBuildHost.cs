using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Graph;
using Microsoft.Build.Logging;
using Microsoft.Build.ProjectCache;

namespace Mida;

/// <summary>What a build needs MSBuild for. A run that takes its graph from the store and hits every project asks for none of it.</summary>
internal interface IBuildHost : IDisposable
{
    bool Restore();

    /// <summary>Evaluates the graph and writes down what that depended on. Run after <see cref="Restore"/>.</summary>
    Evaluated Evaluate();

    /// <summary>
    /// Builds what <see cref="ProjectCache.WalkAsync"/> left, of the nodes in <paramref name="scope"/> only when it is
    /// given. False when the build failed.
    /// </summary>
    bool Build(ProjectCache cache, IReadOnlySet<ProjectModel>? scope);
}

/// <summary>
/// Hosts MSBuild in this process. Nothing outside this file, <see cref="GraphEvaluation"/> and the plugin names an
/// MSBuild type, so a run that needs none of them does not load MSBuild.
/// </summary>
// MSBuild 18.11 marks BuildManager trim-unsafe because it finds loggers and cache plugins by reflection. Mida passes both as instances. Not verified under AOT.
[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Loggers and the cache plugin are passed as instances.")]
internal sealed class MSBuildHost : IBuildHost
{
    private readonly BuildOptions options;
    private readonly Dictionary<string, string> globalProperties;
    private readonly string sdkVersion;
    private readonly Checkout checkout;
    private readonly Telemetry? telemetry;
    private readonly DeferredPlugin deferred = new();
    private MSBuildTimings? timings;
    private ProjectCollection? collection;
    private ProjectGraph? graph;
    private Task? nodes;
    private DirectoryInfo? nodesDirectory;

    private MSBuildHost(BuildOptions options, Dictionary<string, string> globalProperties, string sdkVersion, Checkout checkout, Telemetry? telemetry)
    {
        this.options = options;
        this.globalProperties = globalProperties;
        this.sdkVersion = sdkVersion;
        this.checkout = checkout;
        this.telemetry = telemetry;
    }

    // Not inlined: the caller must not name an MSBuild type, or the JIT would load MSBuild for a run that needs none.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IBuildHost Create(BuildOptions options, Dictionary<string, string> globalProperties, string sdkVersion, Checkout checkout, Telemetry? telemetry) =>
        new MSBuildHost(options, globalProperties, sdkVersion, checkout, telemetry);

    public bool Restore()
    {
        // Evaluated apart from the build: restore rewrites the imports the build must then see.
        using var restoring = new ProjectCollection();
        // The same properties as the build: a repo may condition its restore on ContinuousIntegrationBuild.
        var properties = new Dictionary<string, string?>(globalProperties!, StringComparer.OrdinalIgnoreCase)
        {
            ["MSBuildRestoreSessionId"] = Guid.NewGuid().ToString("D"),
            ["ExcludeRestorePackageImports"] = "true",
        };

        // NuGet then reads the projects in one process of its own, where the default has every worker node evaluate them:
        // restore of 128 projects took 2.2 s, not 2.9 s. NuGet calls it experimental, so -p:RestoreUseStaticGraphEvaluation=false turns it off.
        properties.TryAdd("RestoreUseStaticGraphEvaluation", "true");
        var request = new BuildRequestData(options.Solution, properties, null, ["Restore"], null, BuildRequestDataFlags.ClearCachesAfterBuild);
        var parameters = new BuildParameters(restoring)
        {
            Loggers = Loggers(), MaxNodeCount = Environment.ProcessorCount, EnableNodeReuse = false, DisableInProcNode = true,
        };
        return Manager.Build(parameters, request).OverallResult == BuildResultCode.Success;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int PublishProjects(List<BuildOptions> groups, Task<string?> sdkProblem, Telemetry? telemetry)
    {
        using var projects = new ProjectCollection();
        try
        {
            var jobs = CollectPublishProjects(groups, projects);
            if (jobs is null)
            {
                return 1;
            }
            if (sdkProblem.GetAwaiter().GetResult() is { } problem)
            {
                Console.Error.WriteLine(problem);
                return 1;
            }
            if (jobs.Any(job => !job.Isolated && !CanPublish(job.App, job.Options.PublishDirectory!)))
            {
                return 1;
            }
            return PublishBatch(projects, jobs, Math.Min(groups[0].PublishJobs, jobs.Count), telemetry);
        }
        catch (Microsoft.Build.Exceptions.InvalidProjectFileException e)
        {
            Console.Error.WriteLine($"mida: {e.Message}");
            return 1;
        }
    }

    private sealed record PublishJob(BuildOptions Options, ProjectInstance App, bool Isolated);

    private static List<PublishJob>? CollectPublishProjects(List<BuildOptions> groups, ProjectCollection projects)
    {
        var solution = groups.Any(g => !g.Solution.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
        if (solution && (groups[0].PublishDirectory != null || groups.Count > 1))
        {
            Console.Error.WriteLine("mida: use -o and --next only with individual projects. Set PublishDir per project in a solution.");
            return null;
        }

        var candidates = solution ? SolutionProjects(groups[0]).ToList() : groups;
        var seen = new HashSet<string>(StringComparer.FromComparison(KeyComputer.PathComparison));
        foreach (var candidate in candidates)
        {
            if (!seen.Add(candidate.Solution))
            {
                Console.Error.WriteLine($"mida: cannot publish {candidate.Solution} twice in parallel.");
                return null;
            }
        }

        var context = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
        var apps = new ProjectInstance[candidates.Count];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(groups[0].PublishJobs, Environment.ProcessorCount) };
        Parallel.ForAsync(0, candidates.Count, parallel, (i, _) =>
        {
            apps[i] = EvaluatePublish(candidates[i], projects, context);
            return ValueTask.CompletedTask;
        }).GetAwaiter().GetResult();

        var jobs = new List<PublishJob>();
        var globalJson = GlobalJson(groups[0].Solution);
        var destinations = new List<string>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var job = candidates[i];
            var app = apps[i];
            if (solution && (Enabled(app, "IsTestProject") || !Enabled(app, "UsingMicrosoftNETSdkWeb")
                || app.GetPropertyValue("IsPublishable").Equals("false", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            if (app.GetPropertyValue("TargetFramework").Length == 0)
            {
                Console.Error.WriteLine($"mida: specify the target framework of {job.Solution} with -f.");
                return null;
            }
            if (solution && !WebApp(app))
            {
                continue;
            }
            var directory = PublishDirectory(app);
            var archive = app.GetPropertyValue("ContainerArchiveOutputPath");
            if (!AddDestination(directory) || (archive.Length > 0 && !AddDestination(Path.GetFullPath(archive, app.Directory))))
            {
                return null;
            }
            var isolated = (solution || groups.Count > 1) && (archive.Length != 0
                || app.GetPropertyValue("PublishProfile").Equals("DefaultContainer", StringComparison.OrdinalIgnoreCase)
                || app.GetPropertyValue("WebPublishMethod").Equals("Container", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(GlobalJson(job.Solution), globalJson, KeyComputer.PathComparison));
            jobs.Add(new PublishJob(job with { PublishDirectory = directory }, app, isolated));
        }
        if (jobs.Count == 0)
        {
            Console.Error.WriteLine("mida: no publishable web apps in the selected solution configuration.");
            return null;
        }
        return jobs;

        bool AddDestination(string path)
        {
            var directory = KeyComputer.WithSeparator(path);
            if (destinations.Any(other => other.StartsWith(directory, KeyComputer.PathComparison)
                || directory.StartsWith(other, KeyComputer.PathComparison)))
            {
                Console.Error.WriteLine($"mida: parallel publish destinations overlap at {path}.");
                return false;
            }
            destinations.Add(directory);
            return true;
        }
    }

    private static IEnumerable<BuildOptions> SolutionProjects(BuildOptions options)
    {
        if (!options.Solution.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            && !options.Solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }
        var solution = Microsoft.Build.Construction.SolutionFile.Parse(options.Solution);
        var configuration = options.Properties.GetValueOrDefault("Configuration", solution.GetDefaultConfigurationName());
        var platform = options.Properties.GetValueOrDefault("Platform", solution.GetDefaultPlatformName());
        if (platform.Equals("AnyCPU", StringComparison.OrdinalIgnoreCase)
            && !solution.SolutionConfigurations.Any(c => c.PlatformName.Equals(platform, StringComparison.OrdinalIgnoreCase)))
        {
            platform = "Any CPU";
        }
        foreach (var project in solution.ProjectsInOrder)
        {
            if (!project.AbsolutePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || !project.ProjectConfigurations.TryGetValue($"{configuration}|{platform}", out var mapping)
                || !mapping.IncludeInBuild)
            {
                continue;
            }
            var properties = new Dictionary<string, string>(options.Properties, StringComparer.OrdinalIgnoreCase)
            {
                ["SolutionDir"] = KeyComputer.WithSeparator(Path.GetDirectoryName(options.Solution)!),
                ["Configuration"] = mapping.ConfigurationName,
                ["Platform"] = mapping.PlatformName,
            };
            yield return options with { Solution = project.AbsolutePath, Properties = properties };
        }
    }

    private static ProjectInstance EvaluatePublish(BuildOptions job, ProjectCollection projects, EvaluationContext context)
    {
        var properties = BuildRunner.PropertiesFor(job);
        properties["BuildProjectReferences"] = "false";
        properties["NoBuild"] = "true";
        properties["_IsPublishing"] = "true";
        if (job.PublishDirectory is { } directory)
        {
            properties["PublishDir"] = KeyComputer.WithSeparator(directory);
        }
        return ProjectInstance.FromFile(job.Solution, new ProjectOptions
        {
            ProjectCollection = projects, GlobalProperties = properties, EvaluationContext = context,
        });
    }

    private static bool Enabled(ProjectInstance app, string name) =>
        app.GetPropertyValue(name).Equals("true", StringComparison.OrdinalIgnoreCase);

    private static bool WebApp(ProjectInstance app) =>
        Enabled(app, "UsingMicrosoftNETSdkWeb") && Enabled(app, "_IsExecutable") && Enabled(app, "IsPublishable");

    private static string PublishDirectory(ProjectInstance app) =>
        Path.GetFullPath(app.GetPropertyValue("PublishDir"), app.Directory);

    private static string? GlobalJson(string path)
    {
        for (var directory = Path.GetDirectoryName(path); directory != null; directory = Path.GetDirectoryName(directory))
        {
            var file = Path.Combine(directory, "global.json");
            if (File.Exists(file))
            {
                return file;
            }
        }
        return null;
    }

    private static bool CanPublish(ProjectInstance app, string directory)
    {
        var project = app.FullPath;
        if (!WebApp(app) || Enabled(app, "SelfContained") || Enabled(app, "PublishSelfContained"))
        {
            Console.Error.WriteLine($"mida: {project} must be a publishable framework-dependent web app.");
            return false;
        }
        var assembly = app.GetPropertyValue("TargetPath");
        if (!File.Exists(assembly))
        {
            Console.Error.WriteLine($"mida: missing {assembly}. Run 'mida build' with matching properties first.");
            return false;
        }

        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Console.Error.WriteLine($"mida: choose an empty output directory. Publishing over {directory} could leave stale assets.");
            return false;
        }

        return true;
    }

    private static int PublishBatch(ProjectCollection projects, List<PublishJob> jobs, int limit, Telemetry? telemetry)
    {
        var failed = 0;
        var loggers = Loggers(LoggerVerbosity.Minimal);
        if (Telemetry.Current is { } publish)
        {
            loggers.Add(new MSBuildTimings(null) { Parent = publish });
        }
        Manager.BeginBuild(new BuildParameters(projects)
        {
            Loggers = loggers, MaxNodeCount = limit, DisableInProcNode = true, EnableNodeReuse = false,
        });
        try
        {
            Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = limit }, async (job, token) =>
            {
                var options = job.Options;
                var directory = options.PublishDirectory!;
                var start = telemetry is null ? 0 : Stopwatch.GetTimestamp();
                var success = job.Isolated
                    ? await Program.RunPublisherAsync(options, token) == 0
                    : await PublishAsync(options, directory);
                telemetry?.Published(start, success);
                if (!success)
                {
                    Interlocked.Exchange(ref failed, 1);
                }
            }).GetAwaiter().GetResult();
            return failed;
        }
        finally
        {
            Manager.EndBuild();
        }
    }

    private static async Task<bool> PublishAsync(BuildOptions options, string directory)
    {
        // NoBuild skips discovery of files added after the build. Publish must evaluate after the refresh completes.
        var properties = BuildRunner.PropertiesFor(options);
        properties["BuildProjectReferences"] = "false";
        properties["NoBuild"] = "false";
        if (!await SubmitAsync("GenerateStaticWebAssetsManifest"))
        {
            return false;
        }
        properties["NoBuild"] = "true";
        properties["_IsPublishing"] = "true";
        properties["PublishDir"] = KeyComputer.WithSeparator(directory);
        return await SubmitAsync("Publish");

        Task<bool> SubmitAsync(string target)
        {
            var request = new BuildRequestData(options.Solution, properties!, null, [target], null);
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Manager.PendBuildRequest(request).ExecuteAsync(
                submission => completion.SetResult(submission.BuildResult?.OverallResult == BuildResultCode.Success), null);
            return completion.Task;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static List<ProjectModel> EvaluateForTests(string solution, Dictionary<string, string> properties, PathTokens tokens, out string? error)
    {
        using var projects = new ProjectCollection(properties);
        var graph = EvaluateGraph(solution, properties, projects, EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared));
        var tests = new List<ProjectModel>();
        foreach (var node in graph.ProjectNodesTopologicallySorted)
        {
            var project = node.ProjectInstance;
            if (project.GetPropertyValue("IsCrossTargetingBuild") == "true")
            {
                continue;
            }
            if (project.GetItems("PackageReference").Count > 0 && !HasPackageImports(project))
            {
                error = $"Cannot discover tests in {project.FullPath}. Run restore and keep the generated NuGet imports and packages available.";
                return [];
            }
            if (GraphEvaluation.TestProject(project, tokens) is { } test)
            {
                tests.Add(test);
            }
        }
        error = null;
        return tests;
    }

    private static bool HasPackageImports(ProjectInstance project)
    {
        if (!project.GetPropertyValue("RestoreSuccess").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // NuGet guards package imports with Exists, so missing test metadata can otherwise look like a library.
        var directory = project.GetPropertyValue("MSBuildProjectExtensionsPath");
        var prefix = Path.Combine(project.Directory, directory, Path.GetFileName(project.FullPath) + ".nuget.g.");
        foreach (var file in new[] { prefix + "props", prefix + "targets" })
        {
            if (!File.Exists(file))
            {
                return false;
            }
            var document = XDocument.Load(file);
            foreach (var import in document.Descendants(document.Root!.Name.Namespace + "Import"))
            {
                if (import.Attribute("Project") is { } path && !File.Exists(project.ExpandString(path.Value)))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static ProjectGraph EvaluateGraph(string solution, Dictionary<string, string> globals, ProjectCollection collection, EvaluationContext context) =>
        new([new ProjectGraphEntryPoint(solution, globals)], collection,
            (path, properties, projects) => ProjectInstance.FromFile(
                path,
                new ProjectOptions { GlobalProperties = properties, ProjectCollection = projects, EvaluationContext = context }));

    public Evaluated Evaluate()
    {
        var questions = new Questions(checkout.DotnetRoot, checkout.Hashes, checkout.Variables);
        Begin(new ProjectCollection(globalProperties, [new EnvironmentLogger(questions)], ToolsetDefinitionLocations.Default));

        // The default factory with one change: the evaluation asks the disk through a file system that writes the questions down.
        var context = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared, new RecordingFileSystem(questions));
        graph = EvaluateGraph(options.Solution, globalProperties, collection!, context);
        Phase.Mark("graph evaluation");
        string[] environment =
        [
            FormattableString.Invariant($"sdk {sdkVersion}"),
            FormattableString.Invariant($"msbuild {ProjectCollection.Version}"),
            FormattableString.Invariant($"platform {RuntimeInformation.RuntimeIdentifier}"),
        ];
        var evaluated = GraphEvaluation.Read(graph, questions, checkout.Tokens, options.Solution, checkout.DotnetRoot, environment);
        Phase.Mark("prediction and questions");
        return evaluated;
    }

    public bool Build(ProjectCache cache, IReadOnlySet<ProjectModel>? scope)
    {
        if (graph is null)
        {
            // The graph came from the store, and MSBuild still has to evaluate what it builds.
            Begin(new ProjectCollection(globalProperties));
            graph = new ProjectGraph(new ProjectGraphEntryPoint(options.Solution, globalProperties), collection);
            Phase.Mark("graph evaluation");
        }

        timings?.Parent = Telemetry.Current;
        deferred.Plugin = new MidaCachePlugin(cache, checkout.Tokens, timings);
        nodes!.GetAwaiter().GetResult();
        var built = scope is null ? graph : Narrow(graph, scope);
        var result = Manager.BuildRequest(new GraphBuildRequestData(built, ["Build"]));
        timings?.ReportReplays();
        return result.OverallResult == BuildResultCode.Success;
    }

    /// <summary>
    /// The nodes of <paramref name="scope"/> and nothing else. Its entry points are the scoped roots and solution entry
    /// points in scope, and its nodes the instances the solution evaluated, so each node has the global properties and
    /// targets it has there, and so the same key. A node the solution does not have is evaluated, with a warning.
    /// </summary>
    private ProjectGraph Narrow(ProjectGraph solution, IReadOnlySet<ProjectModel> scope)
    {
        var wanted = scope.Select(p => (p.Path, p.TargetFramework)).ToHashSet();
        var instances = solution.ProjectNodes.Select(n => n.ProjectInstance).ToLookup(i => i.FullPath, StringComparer.Ordinal);
        bool InScope(ProjectGraphNode node) => wanted.Contains((
            node.ProjectInstance.FullPath,
            node.ProjectInstance.GlobalProperties.TryGetValue("TargetFramework", out var framework) ? framework : string.Empty));
        var inScope = solution.ProjectNodes.Where(InScope).ToHashSet();
        var referenced = inScope.SelectMany(n => n.ProjectReferences).ToHashSet();
        var entryPoints = inScope
            .Where(n => !referenced.Contains(n) || solution.EntryPointNodes.Contains(n))
            .Select(n => new ProjectGraphEntryPoint(n.ProjectInstance.FullPath, n.ProjectInstance.GlobalProperties));
        var narrowed = new ProjectGraph(
            entryPoints,
            collection,
            (path, properties, projects) =>
            {
                if (instances[path].FirstOrDefault(i => i.GlobalProperties.Count == properties.Count
                    && properties.All(p => i.GlobalProperties.TryGetValue(p.Key, out var value) && value == p.Value)) is { } evaluated)
                {
                    return evaluated;
                }

                Console.WriteLine($"warning: {path} is not a node of the solution with these properties, so it was evaluated again and may get another key");
                return ProjectInstance.FromFile(path, new ProjectOptions { GlobalProperties = properties, ProjectCollection = projects });
            });
        Phase.Mark("narrowing the graph");
        return narrowed;
    }

    public void Dispose()
    {
        try
        {
            if (nodesDirectory is not null)
            {
                try
                {
                    // A build that ends while the nodes still start would end under them.
                    nodes!.GetAwaiter().GetResult();
                }
                finally
                {
                    Manager.EndBuild();
                    try
                    {
                        // Deleted after the nodes exit: it is their working directory, and evaluation fails once it is gone.
                        nodesDirectory.Delete(recursive: true);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
        finally
        {
            collection?.Dispose();
        }
    }

    /// <summary>
    /// Begins the build session and starts the worker nodes, which goes on beside the evaluation that follows. Started
    /// after it, the nodes cost a build of 128 projects 0.3 s more.
    /// </summary>
    private void Begin(ProjectCollection projects)
    {
        collection = projects;
        var loggers = Loggers();
        if (Phase.On || telemetry is not null)
        {
            timings = new MSBuildTimings(KeyComputer.WithSeparator(checkout.RepoRoot), telemetry);
            loggers.Add(timings);
        }
        var parameters = new BuildParameters(projects)
        {
            // MSBuild takes its plugin when the session begins, and the real one needs the graph.
            ProjectCacheDescriptor = ProjectCacheDescriptor.FromInstance(deferred, new Dictionary<string, string>()),
            GlobalProperties = globalProperties,
            Loggers = loggers,
            MaxNodeCount = Environment.ProcessorCount,
            EnableNodeReuse = false,
            // Tasks in this process bind to mida's own copies, such as System.CodeDom 7.0 from Google.Apis.Auth, and fail.
            DisableInProcNode = true,
        };
        Manager.BeginBuild(parameters);
        nodesDirectory = Directory.CreateTempSubdirectory("mida-nodes-");
        var directory = nodesDirectory.FullName;
        nodes = Task.Run(() => StartNodes(parameters.MaxNodeCount, directory));
    }

    /// <summary>
    /// MSBuild starts worker nodes holding a lock, and on Unix their pipe handshake needs a pool thread. Started during
    /// a burst of hits, every pool thread waits on that lock, so the first misses after many hits stalled for up to a
    /// minute. Started here, before any hit, the nodes stay up for the graph build. See docs/notes/benchmarks.md
    /// </summary>
    private static void StartNodes(int count, string directory)
    {
        var project = Path.Combine(directory, "nodes.proj");
        // Distinct global properties make distinct requests, which the scheduler spreads over new nodes.
        var requests = string.Concat(Enumerable.Range(0, count).Select(i => $"""<Node Include="nodes.proj" AdditionalProperties="Node={i}" />"""));
        File.WriteAllText(project, $"""
            <Project>
              <ItemGroup>{requests}</ItemGroup>
              <Target Name="Start"><MSBuild Projects="@(Node)" Targets="Started" BuildInParallel="true" /></Target>
              <Target Name="Started" />
            </Project>
            """);
        Manager.BuildRequest(new BuildRequestData(project, new Dictionary<string, string?>(), null, ["Start"], null));
    }

    // The process's own, which this host does not own and so does not dispose.
    private static BuildManager Manager => BuildManager.DefaultBuildManager;

    private static List<ILogger> Loggers(LoggerVerbosity verbosity = LoggerVerbosity.Quiet)
    {
        List<ILogger> loggers = [new ConsoleLogger(verbosity)];
        if (Environment.GetEnvironmentVariable("MIDA_BINLOG") is { Length: > 0 } path)
        {
            loggers.Add(new BinaryLogger { Parameters = path });
        }

        return loggers;
    }
}

internal sealed class MSBuildTimings(string? root, Telemetry? telemetry = null) : ILogger
{
    private sealed record Request(string Project, string? Framework, DateTime Start)
    {
        public Dictionary<int, DateTime> Starts { get; } = [];
        public List<Target> Targets { get; } = [];
    }

    private readonly record struct Target(string Name, DateTime Start, DateTime End, bool Succeeded);

    private long replayTicks;
    private int replays;

    public Activity? Parent { get; set; }
    public LoggerVerbosity Verbosity { get; set; } = LoggerVerbosity.Normal;
    public string? Parameters { get; set; }

    public void Initialize(IEventSource eventSource)
    {
        ArgumentNullException.ThrowIfNull(eventSource);
        var requests = new Dictionary<(int Node, int Project), Request>();
        eventSource.ProjectStarted += (_, e) =>
        {
            if (e.BuildEventContext is { } id && e.ProjectFile is { } path
                && (root is null || path.StartsWith(root, KeyComputer.PathComparison)))
            {
                var project = root is null ? Path.GetFileName(path) : path[root.Length..].Replace('\\', '/');
                string? framework = null;
                e.GlobalProperties?.TryGetValue("TargetFramework", out framework);
                requests[(id.NodeId, id.ProjectContextId)] = new Request(project, framework, e.Timestamp);
            }
        };
        eventSource.TargetStarted += (_, e) =>
        {
            if (e.BuildEventContext is { } id && requests.TryGetValue((id.NodeId, id.ProjectContextId), out var request))
            {
                request.Starts[id.TargetId] = e.Timestamp;
            }
        };
        eventSource.TargetFinished += (_, e) =>
        {
            if (e.BuildEventContext is { } id && requests.TryGetValue((id.NodeId, id.ProjectContextId), out var request)
                && request.Starts.Remove(id.TargetId, out var start))
            {
                var elapsed = e.Timestamp - start;
                if (e.TargetName == "CoreCompile" && elapsed >= TimeSpan.Zero)
                {
                    telemetry?.Compiled(elapsed, e.Succeeded);
                }
                if (!e.Succeeded || elapsed >= TimeSpan.FromMilliseconds(1))
                {
                    request.Targets.Add(new Target(e.TargetName, start, e.Timestamp, e.Succeeded));
                }
            }
        };
        eventSource.ProjectFinished += (_, e) =>
        {
            if (e.BuildEventContext is { } id && requests.Remove((id.NodeId, id.ProjectContextId), out var request)
                && (!e.Succeeded || request.Targets.Count > 0))
            {
                Report(request, e.Timestamp, e.Succeeded);
            }
        };
    }

    public void Shutdown() { }

    public void Replayed(long start)
    {
        Interlocked.Add(ref replayTicks, Stopwatch.GetTimestamp() - start);
        Interlocked.Increment(ref replays);
    }

    public void ReportReplays()
    {
        if (replays > 0)
        {
            var elapsed = Stopwatch.GetElapsedTime(0, replayTicks);
            Parent?.SetTag("mida.cache.replays", replays);
            Parent?.SetTag("mida.cache.replay_seconds", elapsed.TotalSeconds);
            Phase.Note(FormattableString.Invariant($"cache replay: {replays} requests, {elapsed.TotalSeconds:F3} s total"));
        }
    }

    private void Report(Request request, DateTime end, bool succeeded)
    {
        using var project = Span(Parent, "mida.msbuild.project", request.Start, end, succeeded);
        project?.SetTag("mida.project", request.Project);
        project?.SetTag("mida.target_framework", request.Framework);
        if (project is not null)
        {
            foreach (var t in request.Targets)
            {
                using var target = Span(project, "mida.msbuild.target", t.Start, t.End, t.Succeeded);
                target?.SetTag("mida.project", request.Project);
                target?.SetTag("mida.target", t.Name);
            }
        }

        if (Phase.On)
        {
            var name = request.Framework is { Length: > 0 } tfm ? $"{request.Project} ({tfm})" : request.Project;
            var slowest = request.Targets.OrderByDescending(t => t.End - t.Start).Take(3)
                .Select(t => FormattableString.Invariant($"{t.Name}={(t.End - t.Start).TotalSeconds:F3}s"));
            Phase.Note(FormattableString.Invariant($"project {name} {(end - request.Start).TotalSeconds:F3} s | {string.Join(", ", slowest)}"));
        }
    }

    private static Activity? Span(Activity? parent, string name, DateTime start, DateTime end, bool succeeded)
    {
        var span = parent?.Source.StartActivity(name, ActivityKind.Internal, parent.Context, startTime: start);
        span?.SetEndTime(end.ToUniversalTime());
        if (!succeeded)
        {
            span?.SetStatus(ActivityStatusCode.Error);
        }
        return span;
    }
}
