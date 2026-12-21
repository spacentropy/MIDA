using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mida.Store;

namespace Mida;

internal sealed partial class KeyComputer(PathTokens tokens, IReadOnlyList<string> environment, ConcurrentDictionary<string, string> fileHashes)
{
    public static StringComparison PathComparison => StorePath.PathComparison;

    // Say which solution started the build, not what to build. CurrentSolutionConfigurationContents lists every
    // project, so keeping it would invalidate the whole repo whenever a project joins the solution.
    private static readonly HashSet<string> IgnoredProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "BuildingSolutionFile",
        "CurrentSolutionConfigurationContents",
        "SolutionDir",
        "SolutionExt",
        "SolutionFileName",
        "SolutionName",
        "SolutionPath",
    };

    private readonly ConcurrentDictionary<string, string> referenceHashes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> inputLines = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> packageFingerprints = new(StringComparer.FromComparison(PathComparison));
    private readonly ConcurrentDictionary<ProjectModel, HashSet<string>> outputNames = new();
    private readonly ConcurrentDictionary<ProjectModel, string> outputNameHashes = new();
    private readonly ConcurrentDictionary<ProjectModel, string?> assetHashes = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string[]>> sharedSiblingLines = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> referenceSources = new(StringComparer.FromComparison(PathComparison));

    // Once per node, not once per test above it: a node's lines read and hash its project.assets.json.
    private readonly ConcurrentDictionary<ProjectModel, string> nodeHashes = new();
    private readonly string repoPrefix = WithSeparator(tokens.RepoRoot);

    /// <summary>True for a global property that a key holds.</summary>
    public static bool IsKeyed(string property) => !IgnoredProperties.Contains(property);

    public static string PropertyValue(string name, string value, PathTokens tokens) =>
        name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase) ? value : CacheKey.Hash(tokens.Tokenize(value));

    /// <summary>Drops what was cached from a dependency's outputs, so a later key reads what its rebuild wrote.</summary>
    public void Invalidate(ProjectModel project)
    {
        outputNames.TryRemove(project, out _);
        outputNameHashes.TryRemove(project, out _);
        assetHashes.TryRemove(project, out _);
        sharedSiblingLines.TryRemove(project.Path, out _);
        if (project.TargetRefPath is { } reference)
        {
            referenceHashes.TryRemove(reference, out _);
            fileHashes.TryRemove(reference, out _);
        }

        if (project.TargetPath is { } target)
        {
            fileHashes.TryRemove(target, out _);
        }

        foreach (var (path, _) in fileHashes)
        {
            if (project.Outputs(path))
            {
                fileHashes.TryRemove(path, out _);
            }
        }

        foreach (var (path, _) in referenceSources)
        {
            if (project.Outputs(path))
            {
                referenceSources.TryRemove(path, out _);
            }
        }
    }

    /// <summary>Seeds known output hashes and file names from a restored manifest so dependents skip disk scans and re-hashing.</summary>
    public void SeedHit(ProjectModel project, Manifest manifest, bool seedOutputNames)
    {
        if (project.TargetRefPath is { } refPath && manifest.ReferenceHash is { } refHash)
        {
            referenceHashes[refPath] = refHash;
        }

        if (manifest.AssetsHash is { } assetsHash)
        {
            assetHashes[project] = assetsHash;
        }

        var outDir = project.OutDir;
        HashSet<string>? names = seedOutputNames ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var file in manifest.Files)
        {
            var full = Path.GetFullPath(file.Path, tokens.RepoRoot);
            if (!file.Tokenized)
            {
                fileHashes[full] = file.Hash;
            }
            else if (full.StartsWith(outDir, PathComparison) && File.Exists(full))
            {
                HashFile(full);
            }

            if (names is not null && full.StartsWith(outDir, PathComparison) && ProjectOutputs.IsCached(project, full))
            {
                names.Add(Path.GetRelativePath(outDir, full));
            }
        }

        foreach (var reference in manifest.References)
        {
            var full = Path.GetFullPath(reference.Path, tokens.RepoRoot);
            var source = Path.GetFullPath(reference.Source, tokens.RepoRoot);
            referenceSources[full] = referenceSources.GetValueOrDefault(source, source);
            if (fileHashes.TryGetValue(source, out var hash))
            {
                fileHashes[full] = hash;
            }

            if (names is not null && full.StartsWith(outDir, PathComparison) && ProjectOutputs.IsCached(project, full))
            {
                names.Add(Path.GetRelativePath(outDir, full));
            }
        }

        if (names is not null)
        {
            outputNames[project] = names;
        }
    }

    /// <summary>Must run after every dependency has finished: it reads their reference assemblies.</summary>
    public CacheKey Compute(
        ProjectModel project,
        IEnumerable<string> targets,
        IEnumerable<KeyValuePair<string, string>> globalProperties,
        IReadOnlyDictionary<string, CacheKey> dependencyKeys)
    {
        // Such a directory holds the project's sources, and at the repo's root its .git, which a hit would write over.
        var projectDirectory = WithSeparator(Path.GetDirectoryName(project.Path)!);
        if (project.OutputDirectories.FirstOrDefault(d => projectDirectory.StartsWith(d, PathComparison)) is { } holding)
        {
            throw new InvalidOperationException($"its output directory {holding} holds the project itself");
        }

        if (project.Record is null)
        {
            throw new InvalidOperationException("it has no obj/ to note what a hit restores");
        }

        var lines = new List<string>(environment);
        lines.AddRange(OwnLines(project, targets, globalProperties));
        var seen = new HashSet<ProjectModel>();
        AddDependencies(project, lines, dependencyKeys, seen);
        AddSharedSiblingOutputs(lines, seen);
        foreach (var group in CopyProducers(Dependencies(project)))
        {
            if (project.OwnCopies.Contains(group.Key) || !MultipleProjects(group))
            {
                continue;
            }

            // The consumer stores the winning file. Generated copies may have no source input in its key.
            foreach (var owner in group.Where(d => OutputNames(d).Contains(group.Key)))
            {
                lines.Add($"dependency-copy {Name(owner)} {group.Key} {HashFile(Path.Combine(owner.OutDir, group.Key))}");
            }
        }

        return CacheKey.From(lines);
    }

    /// <summary>
    /// The key of a test run: what the test node and every node it reaches are built from, and what its runner is
    /// given. No reference assemblies, because a body edit below must run the test again, and no outputs, so a node
    /// without a build key counts too. See docs/notes/mida-test.md
    /// </summary>
    public CacheKey ComputeTest(ProjectModel test, IEnumerable<string> arguments)
    {
        var closure = new HashSet<ProjectModel> { test };
        AddClosure(test, closure);
        return CacheKey.From(
        [
            .. environment,
            $"test {Name(test)}",
            // One line per node: a key sorts its lines, and those of two nodes could then not be told apart.
            .. closure.Select(node => $"node {Name(node)} {NodeHash(node)}"),
            // Numbered for the same reason: their order is part of what the runner is told.
            .. arguments.Select((argument, index) => $"argument {index} {argument}"),
        ]);
    }

    /// <summary>What a key holds of the node itself, with nothing of its dependencies.</summary>
    private List<string> OwnLines(ProjectModel project, IEnumerable<string> targets, IEnumerable<KeyValuePair<string, string>> globalProperties)
    {
        var lines = new List<string> { $"project {Relative(project.Path)}" };
        if (project.Test == "mtp")
        {
            // Older test outputs can hold the writer's checkout and package paths in coverage maps.
            lines.Add("coverage-map 1");
        }

        foreach (var file in project.GeneratedCopies)
        {
            lines.Add($"generated-copy {Relative(file)}");
        }

        lines.AddRange(targets.Select(t => $"target {t}"));
        lines.AddRange(globalProperties.Select(p => $"property {p.Key}={p.Value}"));
        lines.AddRange(project.Inputs.Select(f => inputLines.GetOrAdd(f, InputLine)));

        // Restore completes before KeyComputer is created, so project.assets.json is fixed for this run.
        if (project.AssetsFile is { } assets && File.Exists(assets))
        {
            lines.Add($"packages {packageFingerprints.GetOrAdd(assets, static path => PackageFingerprint.Compute(File.ReadAllBytes(path)))}");
        }

        return lines;
    }

    public string SolutionKey(string graphKey, IReadOnlyList<ProjectModel> projects, TestRun? test)
    {
        var nodes = new string[projects.Count];
        Parallel.For(0, projects.Count, i =>
        {
            var node = projects[i];
            nodes[i] = $"node {Name(node)} {NodeHash(node)}";
        });
        return CacheKey.From([
            .. environment,
            $"graph {graphKey}",
            test is null ? "build" : "test",
            .. nodes,
            .. (test?.Arguments ?? []).Select((arg, i) => $"argument {i} {arg}"),
        ]).Value;
    }

    private string NodeHash(ProjectModel node) =>
        nodeHashes.GetOrAdd(node, n => CacheKey.From(OwnLines(n, n.Targets, n.Properties)).Value);

    /// <summary>
    /// Maps files of a finished project's <c>bin/</c> to the dependency file they copy. Same relative path and same
    /// bytes: bytes alone would tie together unrelated files that happen to match, such as two empty ones.
    /// </summary>
    public Dictionary<string, string> DependencyCopies(ProjectModel project, IEnumerable<string> outputs)
    {
        var directory = project.OutDir;
        var framework = project.EvaluatedTargetFramework.Length > 0 ? project.EvaluatedTargetFramework : project.TargetFramework;
        var dependencies = Dependencies(project)
            .Where(d => !d.CrossTargeting)
            .OrderByDescending(d => framework.Length > 0 && (d.EvaluatedTargetFramework.Length > 0 ? d.EvaluatedTargetFramework : d.TargetFramework).Equals(framework, StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.Path, StringComparer.Ordinal)
            .ThenBy(d => d.EvaluatedTargetFramework, StringComparer.Ordinal)
            .ThenBy(d => d.TargetFramework, StringComparer.Ordinal)
            .ToList();

        // MSBuild lets the project's own item win a path, so a match there is a coincidence that a later edit can break.
        var comparer = StringComparer.FromComparison(PathComparison);
        var producers = CopyProducers(dependencies);
        var copies = new Dictionary<string, string>(comparer);
        foreach (var output in outputs.Where(o => o.StartsWith(directory, PathComparison)))
        {
            var name = Path.GetRelativePath(directory, output);
            var owners = producers[name];
            if (project.OwnCopies.Contains(name) || producers.Contains(name) && MultipleProjects(owners))
            {
                continue;
            }

            // A project can generate a same-named file for itself without copying it to consumers.
            var producer = owners.FirstOrDefault()?.Path;
            var source = dependencies
                .Where(d => (producer is null || comparer.Equals(d.Path, producer)) && OutputNames(d).Contains(name))
                .Select(d => Path.Combine(d.OutDir, name))
                .FirstOrDefault(file => HashFile(file) == HashFile(output));
            if (source is not null)
            {
                copies[output] = source;
            }
        }

        return copies;
    }

    private static ILookup<string, ProjectModel> CopyProducers(IEnumerable<ProjectModel> dependencies) =>
        dependencies.Where(d => !d.CrossTargeting).SelectMany(d => d.OwnCopies, (d, name) => (name, Project: d))
            .ToLookup(c => c.name, c => c.Project, StringComparer.FromComparison(PathComparison));

    private static bool MultipleProjects(IEnumerable<ProjectModel> owners) =>
        owners.DistinctBy(d => d.Path, StringComparer.FromComparison(PathComparison)).Skip(1).Any();

    private static HashSet<ProjectModel> Dependencies(ProjectModel project)
    {
        var closure = new HashSet<ProjectModel>();
        AddClosure(project, closure);
        return closure;
    }

    private static void AddClosure(ProjectModel project, HashSet<ProjectModel> closure)
    {
        foreach (var dependency in project.References)
        {
            if (closure.Add(dependency))
            {
                AddClosure(dependency, closure);
            }
        }
    }

    private HashSet<string> OutputNames(ProjectModel project) => outputNames.GetOrAdd(project, static p =>
    {
        var directory = p.OutDir;
        return !Directory.Exists(directory)
            ? []
            :
            [
                .. Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                    .Where(f => ProjectOutputs.IsCached(p, f))
                    .Select(f => Path.GetRelativePath(directory, f)),
            ];
    });

    // Without the times, which are the sources' and so differ in every checkout. Without SDK 11's hot reload script
    // either: it holds the key pair every Debug build makes anew, see docs/notes/static-web-assets.md
    private string? AssetsHash(ProjectModel project)
    {
        var endpoints = OutputNames(project).Where(n => n.EndsWith(".staticwebassets.endpoints.json", StringComparison.Ordinal)).ToList();
        return endpoints.Count == 0 ? null : CacheKey.From(endpoints.Select(n =>
        {
            var full = Path.Combine(project.OutDir, n);
            var readable = referenceSources.GetValueOrDefault(full, full);
            return $"{n} {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(LastModified().Replace(WithoutBrowserTools(File.ReadAllText(readable)), string.Empty))))}";
        })).Value;
    }

    private static string WithoutBrowserTools(string json)
    {
        if (!json.Contains(BrowserTools, StringComparison.Ordinal) || JsonNode.Parse(json) is not JsonObject manifest || manifest["Endpoints"] is not JsonArray endpoints)
        {
            return json;
        }

        foreach (var endpoint in endpoints.Where(e => e?["Route"]?.GetValue<string>().StartsWith(BrowserTools, StringComparison.Ordinal) == true).ToList())
        {
            endpoints.Remove(endpoint);
        }

        return manifest.ToJsonString();
    }

    private const string BrowserTools = "_framework/Microsoft.NET.Sdk.BlazorWeb.HotReload.BrowserTools.Config.";

    [GeneratedRegex("\"Last-Modified\",\"Value\":\"[^\"]*\"")]
    private static partial Regex LastModified();

    public static string WithSeparator(string path)
    {
        var normalized = path.Replace('\\', Path.DirectorySeparatorChar);
        return Path.EndsInDirectorySeparator(normalized) ? normalized : normalized + Path.DirectorySeparatorChar;
    }

    private void AddSharedSiblingOutputs(List<string> lines, HashSet<ProjectModel> seen)
    {
        foreach (var siblings in seen.Where(d => !d.CrossTargeting).GroupBy(d => d.Path, StringComparer.Ordinal))
        {
            var nodes = siblings.ToList();
            if (nodes.Count < 2)
            {
                continue;
            }

            nodes.Sort((a, b) => string.CompareOrdinal(a.TargetFramework, b.TargetFramework));
            var groupKey = string.Join('\0', nodes.Select(n => n.TargetFramework));
            var perProject = sharedSiblingLines.GetOrAdd(siblings.Key, static _ => new ConcurrentDictionary<string, string[]>(StringComparer.Ordinal));
            var computed = perProject.GetOrAdd(groupKey, _ => ComputeSharedSiblingLines(nodes));
            lines.AddRange(computed);
        }
    }

    private string[] ComputeSharedSiblingLines(List<ProjectModel> nodes)
    {
        var byName = new Dictionary<string, List<ProjectModel>>(StringComparer.FromComparison(PathComparison));
        foreach (var node in nodes)
        {
            foreach (var name in OutputNames(node))
            {
                (byName.TryGetValue(name, out var list) ? list : byName[name] = []).Add(node);
            }
        }

        List<string>? result = null;
        foreach (var (name, candidates) in byName)
        {
            if (candidates.Count < 2)
            {
                continue;
            }

            var paths = candidates.Select(d => (Node: d, Path: Path.Combine(d.OutDir, name))).ToList();
            IEnumerable<IGrouping<string, (ProjectModel Node, string Path)>> groups;
            if (paths.All(p => fileHashes.ContainsKey(p.Path)))
            {
                groups = paths.GroupBy(p => fileHashes[p.Path], StringComparer.Ordinal);
            }
            else
            {
                // Only hash files whose sizes match at least one sibling: DLLs and PDBs almost always differ across TFMs.
                var byLength = paths.GroupBy(p => new FileInfo(p.Path).Length).Where(g => g.Count() > 1);
                groups = byLength.SelectMany(g => g.GroupBy(p => HashFile(p.Path), StringComparer.Ordinal));
            }

            foreach (var sameBytes in groups)
            {
                var matches = sameBytes.ToList();
                if (matches.Count > 1)
                {
                    var normalized = name.Replace('\\', '/');
                    var hash = sameBytes.Key;
                    if (ProjectOutputs.IsCoverageMap(Path.GetFileName(name)))
                    {
                        var canonical = ProjectOutputs.TokenizeCoverageMap(File.ReadAllBytes(matches[0].Path), tokens);
                        hash = Convert.ToHexStringLower(SHA256.HashData(canonical));
                    }

                    result ??= [];
                    foreach (var (node, _) in matches)
                    {
                        result.Add($"dependency-shared {Name(node)} {normalized} {hash}");
                    }
                }
            }
        }

        return result is null ? [] : [.. result];
    }

    private void AddDependencies(
        ProjectModel project,
        List<string> lines,
        IReadOnlyDictionary<string, CacheKey> dependencyKeys,
        HashSet<ProjectModel> seen)
    {
        foreach (var dependency in project.References)
        {
            var name = Name(dependency);
            if (project.BuildTimeReferences.Contains(dependency.Path))
            {
                // Its behaviour shapes this project's output, so its API alone says too little. Its key covers its own dependencies.
                // Before the seen check: a normal reference reached earlier must not hide this edge.
                lines.Add($"dependency-key {name} {KeyOf(name)}");

                // An outer node's key has only the API of its inner node, whose behaviour is what counts here.
                lines.AddRange(dependency.References
                    .Where(inner => dependency.CrossTargeting && inner.Path == dependency.Path)
                    .Select(inner => $"dependency-key {Name(inner)} {KeyOf(Name(inner))}"));

                foreach (var reachable in Dependencies(dependency))
                {
                    lines.Add($"dependency-node {Name(reachable)} {NodeHash(reachable)}");
                }

                continue;
            }

            if (!seen.Add(dependency))
            {
                continue;
            }

            if (dependency.CrossTargeting)
            {
                // An outer build has no assembly, its inner builds do. All of them, which saves resolving the framework this project picks.
                AddDependencies(dependency, lines, dependencyKeys, seen);
                continue;
            }

            lines.Add($"dependency-ref {name} {ReferenceHash(dependency)}");

            // A file joining a dependency's bin/, such as a new satellite assembly, leaves its reference assembly alone.
            lines.Add($"dependency-files {name} {outputNameHashes.GetOrAdd(dependency, d => CacheKey.From(OutputNames(d)).Value)}");

            // A host's manifests hold each static web asset's fingerprint and integrity, which change on a body edit of a
            // library's asset while its API and file names stay. See docs/notes/static-web-assets.md
            if (assetHashes.GetOrAdd(dependency, AssetsHash) is { } assets)
            {
                lines.Add($"dependency-assets {name} {assets}");
            }

            AddDependencies(dependency, lines, dependencyKeys, seen);
        }

        // A multi-targeted project, or one whose key failed, has none, and then nothing stands for its behaviour.
        string KeyOf(string name) => dependencyKeys.TryGetValue(name, out var key)
            ? key.Value
            : throw new InvalidOperationException($"its build-time reference {name} has no key");
    }

    private string ReferenceHash(ProjectModel project)
    {
        // Projects with ProduceReferenceAssembly off have no ref: then the implementation is all there is.
        if (project.TargetRefPath is not { } full)
        {
            return HashFile(project.TargetPath ?? throw new InvalidOperationException($"No reference assembly path for {project.Path}"));
        }

        return referenceHashes.GetOrAdd(full, file =>
        {
            try
            {
                return ReferenceAssemblyHash.Compute(file);
            }
            catch (BadImageFormatException)
            {
                return HashFile(file);
            }
        });
    }

    // The graph holds full paths, and none under the SDK, the package folder or a project's outputs.
    private string InputLine(string full)
    {
        var name = full.StartsWith(repoPrefix, PathComparison) ? Relative(full) : Path.GetFileName(full);
        if (!File.Exists(full))
        {
            return $"missing {name}";
        }

        var mode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(full);
        return $"input {name} {mode} {HashFile(full)}";
    }

    /// <summary>Null for no path, which is how MSBuild says a property is not set.</summary>
    public static string? AbsolutePath(string directory, string path) =>
        path.Length == 0 ? null : Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), directory);

    /// <summary>The name a project or file has in keys, manifests and <c>--print-keys</c>.</summary>
    public string Relative(string path) => Path.GetRelativePath(tokens.RepoRoot, path).Replace('\\', '/');

    /// <summary>The name of a graph node: an inner build shares its path with its outer build.</summary>
    public string Name(ProjectModel project) =>
        project.TargetFramework.Length == 0 ? Relative(project.Path) : $"{Relative(project.Path)} ({project.TargetFramework})";

    public string? TryComputeReferenceHash(ProjectModel project) =>
        !project.CrossTargeting && project.TargetRefPath is { } full && File.Exists(full) ? ReferenceHash(project) : null;

    public string? TryComputeAssetsHash(ProjectModel project) =>
        !project.CrossTargeting ? assetHashes.GetOrAdd(project, AssetsHash) : null;

    private string HashFile(string path) => fileHashes.GetOrAdd(path, OutputCache.Hash);
}
