using System.IO.Enumeration;

namespace Mida;

/// <summary>
/// A graph node as keys and the cache read it, with this checkout's paths. It comes from a <see cref="SnapshotProject"/>
/// whether MSBuild evaluated the graph in this run or an earlier one did, so both read the same thing.
/// </summary>
internal sealed class ProjectModel(SnapshotProject stored, PathTokens tokens, IReadOnlyList<ProjectModel> references)
{
    public string Path { get; } = tokens.DetokenizePath(stored.Path);

    public IReadOnlyList<string> Targets => stored.Targets;

    public IReadOnlyDictionary<string, string> Properties { get; } = new Dictionary<string, string>(stored.Properties, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Inputs { get; } = [.. stored.Inputs.Select(tokens.DetokenizePath)];

    public string? AssetsFile { get; } = Place(stored.AssetsFile, tokens);

    /// <summary>The nodes this one references, each of them before it in the graph.</summary>
    public IReadOnlyList<ProjectModel> References => references;

    public HashSet<string> BuildTimeReferences { get; } = stored.BuildTimeReferences.Select(tokens.DetokenizePath).ToHashSet(StringComparer.Ordinal);

    public bool CrossTargeting => stored.CrossTargeting;

    public string? NoKey => stored.NoKey;

    /// <summary>How a test project runs, as <see cref="SnapshotProject.Test"/> says. Null for any other project.</summary>
    public string? Test => stored.Test;

    public IReadOnlyList<string> TestCategories => stored.TestCategories;

    public bool StoreTestPasses => stored.StoreTestPasses;

    /// <summary>The global property that tells an inner build from its outer build. Empty when not set.</summary>
    public string TargetFramework => Properties.GetValueOrDefault("TargetFramework", string.Empty);

    /// <summary>The evaluated TargetFramework property, also set on single-targeted projects. Empty on an outer node.</summary>
    public string EvaluatedTargetFramework => stored.EvaluatedTargetFramework;

    public string? TargetRefPath { get; } = Place(stored.TargetRefPath, tokens);

    public string? TargetPath { get; } = Place(stored.TargetPath, tokens);

    public string OutDir { get; } = tokens.DetokenizePath(stored.OutDir);

    public IReadOnlyList<string> OutputDirectories { get; } = [.. stored.OutputDirectories.Select(tokens.DetokenizePath)];

    public IReadOnlyList<string> OwnedRoots { get; } = [.. stored.OwnedRoots.Select(tokens.DetokenizePath)];

    public IReadOnlyList<string> GeneratedCopies { get; } = [.. (stored.GeneratedCopies ?? []).Select(tokens.DetokenizePath)];

    public IReadOnlyList<string> SharedBinPaths { get; } = [.. (stored.SharedBinPaths ?? []).Select(tokens.DetokenizePath)];

    public HashSet<string> OwnCopies { get; } = stored.OwnCopies.ToHashSet(StringComparer.FromComparison(KeyComputer.PathComparison));

    public string? PackageRoot { get; } = Place(stored.PackageRoot, tokens);

    public string? ExtensionsPath { get; } = Place(stored.ExtensionsPath, tokens);

    /// <summary>Where mida notes the files a hit restored, the only ones besides MSBuild's own that it deletes again.</summary>
    public string? Record => ExtensionsPath is null ? null
        : System.IO.Path.Combine(ExtensionsPath, $"{System.IO.Path.GetFileName(Path)}{(TargetFramework.Length > 0 ? $".{TargetFramework}" : string.Empty)}.v3.mida-restored.txt");

    /// <summary>True for an output directory's contents or an exact generated copy source.</summary>
    public bool Outputs(string path) => OutputDirectories.Any(d => path.StartsWith(d, KeyComputer.PathComparison))
        || (GeneratedCopies.Count != 0 && GeneratedCopies.Contains(path, StringComparer.FromComparison(KeyComputer.PathComparison)));

    /// <summary>
    /// True for an output that mida may delete. What MidaSourceOutputs names can be a committed source, also in an
    /// output directory, as one BuildPrediction takes from a Copy into it.
    /// </summary>
    public bool Deletes(string path) => Outputs(path) && !DeclaresSource(path);

    /// <summary>True for a path in the project's bin/ or obj/ tree.</summary>
    public bool Owns(string path) => OwnedRoots.Any(o => path.StartsWith(o, KeyComputer.PathComparison));

    /// <summary>The project's directory, with a separator at the end.</summary>
    public string Directory { get; } = KeyComputer.WithSeparator(System.IO.Path.GetDirectoryName(tokens.DetokenizePath(stored.Path))!);

    /// <summary>
    /// True for a path under the project's directory that MidaSourceOutputs names, or that is under one it names. A
    /// pattern goes through FileSystemName, where * matches / too. It cannot name anything outside the directory.
    /// </summary>
    public bool DeclaresSource(string path) => DeclaresSource(path, Directory, stored.SourceOutputs);

    public static bool DeclaresSource(string path, string directory, IReadOnlyList<string> patterns)
    {
        if (patterns.Count == 0 || !path.StartsWith(directory, KeyComputer.PathComparison))
        {
            return false;
        }

        var relative = path[directory.Length..].Replace('\\', '/');
        var ignoreCase = KeyComputer.PathComparison == StringComparison.OrdinalIgnoreCase;
        return patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, relative, ignoreCase)
            || relative.StartsWith(p + "/", KeyComputer.PathComparison));
    }

    private static string? Place(string? path, PathTokens tokens) => path is null ? null : tokens.DetokenizePath(path);
}

internal sealed class GraphModel
{
    private readonly Dictionary<(string Path, string TargetFramework), ProjectModel> keyed = new(NodeKeyComparer.Instance);
    private readonly List<(ProjectModel Project, string Why)> unkeyed = [];
    private readonly HashSet<ProjectModel> sharing;

    public GraphModel(IReadOnlyList<string> environment, IReadOnlyList<SnapshotProject> stored, PathTokens tokens)
    {
        Environment = environment;
        var projects = new List<ProjectModel>(stored.Count);
        foreach (var project in stored)
        {
            // An index at or past its own would make a cycle, which no graph MSBuild evaluated has.
            if (project.References.Any(r => r < 0 || r >= projects.Count))
            {
                throw new InvalidDataException($"The stored graph references a project out of order from {project.Path}");
            }

            projects.Add(new ProjectModel(project, tokens, [.. project.References.Select(r => projects[r])]));
        }

        Projects = projects;

        foreach (var nodes in projects.GroupBy(p => p.Path, StringComparer.Ordinal).Select(g => g.ToList()))
        {
            var outer = nodes.Count(p => p.CrossTargeting);
            var inner = nodes.Where(p => !p.CrossTargeting).ToList();

            var why = nodes.Select(p => p.NoKey).FirstOrDefault(n => n is not null)
                ?? (nodes.Any(n => n.GeneratedCopies.Any(file => nodes.Count != 1
                    || !n.Owns(file) || !ProjectOutputs.IsCached(Path.GetFileName(file))
                    || projects.Any(other => other != n && (other.Owns(file) || other.Outputs(file)))))
                    ? "copies a file it writes outside its outputs" : null)
                ?? (nodes.Count == 1 && outer == 0 ? null
                : outer == 1 && inner.Count >= 1 && DistinctFrameworks(inner)
                    ? (OverlappingOutputs(inner) ? "shares output directories across target frameworks" : null)
                : "built with several sets of properties");
            foreach (var node in nodes)
            {
                if (why is null)
                {
                    keyed.Add((node.Path, node.TargetFramework), node);
                }
                else
                {
                    unkeyed.Add((node, why));
                }
            }
        }

        // A scan sees everything under a project's directories, so another project's outputs there are not obsolete.
        // Sorted, every directory under another follows it, which spares comparing each pair of projects.
        // Not an outer node's: it writes nothing, and its directories are those of its inner nodes.
        var directories = projects
            .Where(p => !p.CrossTargeting)
            .SelectMany(p => p.OutputDirectories.Select(d => (Directory: d, Project: p)))
            .OrderBy(d => d.Directory, StringComparer.FromComparison(KeyComputer.PathComparison))
            .ToArray();
        sharing = [];
        for (var i = 0; i < directories.Length; i++)
        {
            var (own, project) = directories[i];
            for (var j = i + 1; j < directories.Length && directories[j].Directory.StartsWith(own, KeyComputer.PathComparison); j++)
            {
                if (directories[j].Project != project)
                {
                    sharing.Add(project);
                    if (directories[j].Directory.Length == own.Length)
                    {
                        sharing.Add(directories[j].Project);
                    }
                }
            }
        }
    }

    public IReadOnlyList<string> Environment { get; }

    /// <summary>
    /// What a look at a project's source tree skips, each with a separator at the end: every project's directory, bin/,
    /// obj/ and output directories. Another project inside one writes there in parallel, and outputs are no source.
    /// </summary>
    public HashSet<string> NotSource => field ??= Projects
        .SelectMany(p => p.OutputDirectories.Concat(p.OwnedRoots).Append(p.Directory))
        .ToHashSet(StringComparer.FromComparison(KeyComputer.PathComparison));

    /// <summary>Every node, each after the nodes it references.</summary>
    public IReadOnlyList<ProjectModel> Projects { get; }

    /// <summary>Each node that gets no key whatever its inputs, with the reason, worded to follow a count.</summary>
    public IReadOnlyList<(ProjectModel Project, string Why)> Unkeyed => unkeyed;

    /// <summary>The nodes of the given projects, both inner and outer, and every node they reference.</summary>
    public HashSet<ProjectModel> Closure(IEnumerable<ProjectModel> projects)
    {
        var paths = projects.Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
        var closure = new HashSet<ProjectModel>();
        var pending = new Stack<ProjectModel>(Projects.Where(p => paths.Contains(p.Path)));
        while (pending.TryPop(out var project))
        {
            if (closure.Add(project))
            {
                foreach (var reference in project.References)
                {
                    pending.Push(reference);
                }
            }
        }

        return closure;
    }

    /// <summary>The node and every node that reaches it through references.</summary>
    public HashSet<ProjectModel> Dependents(ProjectModel project)
    {
        var dependents = new HashSet<ProjectModel> { project };
        foreach (var candidate in Projects)
        {
            if (candidate.References.Any(dependents.Contains))
            {
                dependents.Add(candidate);
            }
        }

        return dependents;
    }

    /// <summary>False for a path with no node or with several inner nodes, which then has no key.</summary>
    public bool TryGetProject(string path, string targetFramework, out ProjectModel project) => keyed.TryGetValue((path, targetFramework), out project!);

    public bool IsKeyed(ProjectModel project) => keyed.TryGetValue((project.Path, project.TargetFramework), out var only) && only == project;

    /// <summary>True when another project writes under one of this one's output directories.</summary>
    public bool Shares(ProjectModel project) => sharing.Contains(project);

    private static bool DistinctFrameworks(List<ProjectModel> inner)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return inner.All(n => n.TargetFramework.Length > 0 && seen.Add(n.TargetFramework));
    }

    private static bool OverlappingOutputs(List<ProjectModel> inner)
    {
        var directories = inner
            .SelectMany(n => n.OutputDirectories.Select(d => (Directory: d, Node: n)))
            .OrderBy(d => d.Directory, StringComparer.FromComparison(KeyComputer.PathComparison))
            .ToArray();
        for (var i = 0; i < directories.Length; i++)
        {
            for (var j = i + 1; j < directories.Length && directories[j].Directory.StartsWith(directories[i].Directory, KeyComputer.PathComparison); j++)
            {
                if (directories[j].Node != directories[i].Node)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private sealed class NodeKeyComparer : IEqualityComparer<(string Path, string TargetFramework)>
    {
        public static readonly NodeKeyComparer Instance = new();

        public bool Equals((string Path, string TargetFramework) x, (string Path, string TargetFramework) y) =>
            string.Equals(x.Path, y.Path, StringComparison.Ordinal)
            && string.Equals(x.TargetFramework, y.TargetFramework, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Path, string TargetFramework) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Path),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TargetFramework));
    }
}
