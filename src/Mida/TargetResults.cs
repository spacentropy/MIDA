using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.ProjectCache;
using Microsoft.Build.Utilities;
using Mida.Store;

namespace Mida;

/// <summary>
/// Replayed on a hit so no target runs. Items hold absolute paths, which <c>{RepoRoot}</c> makes relocatable, and
/// <c>{NuGetPackageRoot}</c> for another machine's package folder: <c>InitializeSourceRootMappedPaths</c> returns it.
/// </summary>
internal sealed class TargetResults(string repoRoot)
{
    private readonly (string Path, string Token) repo = (Path.TrimEndingDirectorySeparator(repoRoot), "{RepoRoot}");

    public List<ManifestTarget> Capture(BuildResult result, IEnumerable<string> targets, ProjectModel project)
    {
        var roots = Roots(project.PackageRoot);
        return [.. targets.Order(StringComparer.Ordinal).Select(target => new ManifestTarget(target, [.. result[target].Items.Select(i => Capture(i, roots))]))];
    }

    public List<PluginTargetResult> Replay(IEnumerable<ManifestTarget> targets, ProjectModel project)
    {
        var roots = Roots(project.PackageRoot);
        return [.. targets.Select(target => new PluginTargetResult(target.Name, [.. target.Items.Select(i => Replay(i, roots))], BuildResultCode.Success))];
    }

    private static ManifestItem Capture(ITaskItem item, (string Path, string Token)[] roots)
    {
        var metadata = item.CloneCustomMetadata();
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in metadata.Keys)
        {
            values[name] = Tokenize((string)metadata[name]!, roots);
        }

        return new ManifestItem(Tokenize(item.ItemSpec, roots), values);
    }

    // Read unescaped above, while TaskItem takes the escaped form.
    private static TaskItem Replay(ManifestItem stored, (string Path, string Token)[] roots)
    {
        var item = new TaskItem(ProjectCollection.Escape(Detokenize(stored.Spec, roots)));
        foreach (var (name, value) in stored.Metadata)
        {
            item.SetMetadata(name, ProjectCollection.Escape(Detokenize(value, roots)));
        }

        return item;
    }

    // A slash follows a stored token on every platform, as in the manifests of earlier versions. A root of one
    // character, such as /, names no path of its own: a web asset's base path is / too.
    internal static string Tokenize(string value, (string Path, string Token)[] roots) =>
        roots.Where(r => r.Path.Length > 1).Aggregate(value, (current, root) => PathTokens.Replace(current, root.Path, root.Token)
            .Replace(root.Token + Path.DirectorySeparatorChar, root.Token + "/", StringComparison.Ordinal));

    internal static string Detokenize(string value, (string Path, string Token)[] roots) =>
        roots.Aggregate(value, (current, root) => current
            .Replace(root.Token + "/", KeyComputer.WithSeparator(root.Path), StringComparison.Ordinal)
            .Replace(root.Token, root.Path, StringComparison.Ordinal));

    // The longest first: the package folder can be inside the repo.
    internal (string Path, string Token)[] Roots(string? packageRoot)
    {
        if (packageRoot is null)
        {
            return [repo];
        }

        var packages = (Path: Path.TrimEndingDirectorySeparator(KeyComputer.WithSeparator(packageRoot)), Token: "{NuGetPackageRoot}");
        return packages.Path.Length > repo.Path.Length ? [packages, repo] : [repo, packages];
    }
}
