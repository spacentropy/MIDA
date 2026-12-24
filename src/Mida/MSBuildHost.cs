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
    private readonly DeferredPlugin deferred = new();
    private ProjectCollection? collection;
    private ProjectGraph? graph;
    private Task? nodes;
    private DirectoryInfo? nodesDirectory;

    private MSBuildHost(BuildOptions options, Dictionary<string, string> globalProperties, string sdkVersion, Checkout checkout)
    {
        this.options = options;
        this.globalProperties = globalProperties;
        this.sdkVersion = sdkVersion;
        this.checkout = checkout;
    }

    // Not inlined: the caller must not name an MSBuild type, or the JIT would load MSBuild for a run that needs none.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IBuildHost Create(BuildOptions options, Dictionary<string, string> globalProperties, string sdkVersion, Checkout checkout) =>
        new MSBuildHost(options, globalProperties, sdkVersion, checkout);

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
    public static bool Publish(string project, Dictionary<string, string> properties, string directory)
    {
        if (!project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("mida: publish takes one web app .csproj.");
            return false;
        }
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Console.Error.WriteLine($"mida: choose an empty output directory. Publishing over {directory} could leave stale assets.");
            return false;
        }

        using var projects = new ProjectCollection();
        properties["BuildProjectReferences"] = "false";
        properties["NoBuild"] = "false";
        var app = ProjectInstance.FromFile(project, new ProjectOptions { ProjectCollection = projects, GlobalProperties = properties });
        if (app.GetPropertyValue("TargetFramework").Length == 0)
        {
            Console.Error.WriteLine($"mida: specify the target framework of {project} with -f.");
            return false;
        }
        bool Enabled(string name) => app.GetPropertyValue(name).Equals("true", StringComparison.OrdinalIgnoreCase);
        if (!Enabled("UsingMicrosoftNETSdkWeb") || !Enabled("_IsExecutable") || !Enabled("IsPublishable")
            || Enabled("SelfContained") || Enabled("PublishSelfContained"))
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

        // NoBuild skips discovery of files added to wwwroot after the build. Refresh the manifest in a separate evaluation.
        Manager.BeginBuild(new BuildParameters(projects) { Loggers = Loggers(LoggerVerbosity.Minimal), DisableInProcNode = true, EnableNodeReuse = false });
        try
        {
            if (Manager.BuildRequest(new BuildRequestData(app, ["GenerateStaticWebAssetsManifest"])).OverallResult != BuildResultCode.Success)
            {
                return false;
            }
            properties["NoBuild"] = "true";
            properties["_IsPublishing"] = "true";
            properties["PublishDir"] = KeyComputer.WithSeparator(directory);
            var publish = new BuildRequestData(project, properties!, null, ["Publish"], null);
            return Manager.BuildRequest(publish).OverallResult == BuildResultCode.Success;
        }
        finally
        {
            Manager.EndBuild();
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

        deferred.Plugin = new MidaCachePlugin(cache, checkout.Tokens);
        nodes!.GetAwaiter().GetResult();
        var built = scope is null ? graph : Narrow(graph, scope);
        return Manager.BuildRequest(new GraphBuildRequestData(built, ["Build"])).OverallResult == BuildResultCode.Success;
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
        var parameters = new BuildParameters(projects)
        {
            // MSBuild takes its plugin when the session begins, and the real one needs the graph.
            ProjectCacheDescriptor = ProjectCacheDescriptor.FromInstance(deferred, new Dictionary<string, string>()),
            GlobalProperties = globalProperties,
            Loggers = Loggers(),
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
