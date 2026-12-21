using System.Text.Json;
using Mida.Store;

namespace Mida;

internal static class ProjectOutputs
{
    private static readonly System.Text.UnicodeEncoding Utf16 = new(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);

    /// <summary>What a hit needs of a finished project. Run after it has finished.</summary>
    // Nothing for an outer node: the files in its directories are its inner nodes', and a miss would clear them away.
    public static List<string> Scan(ProjectModel project, Dictionary<string, (long Length, long Time)> before)
    {
        if (project.CrossTargeting)
        {
            return [];
        }

        var written = Written(project);
        return
        [
            .. project.OutputDirectories
                .Where(Directory.Exists)
                .SelectMany(d => new DirectoryInfo(d).EnumerateFiles("*", SearchOption.AllDirectories))
                .Where(f => IsCached(project, f.FullName) && (written.Contains(f.FullName) || (project.Owns(f.FullName)
                    && (!before.TryGetValue(f.FullName, out var was) || was != (f.Length, f.LastWriteTimeUtc.Ticks)))))
                .Select(f => f.FullName)
                .Distinct(StringComparer.Ordinal),
            .. project.GeneratedCopies,
        ];
    }

    /// <summary>
    /// The empty directories under bin/ and obj/, which a hit must make too: a test project that makes bin/.../wwwroot
    /// for a web host it starts needs it, or the host has no web root. Outside them a directory can be the repo's own.
    /// Also an outer node's and outside the output directories: an outer build makes $(OutputPath)wwwroot in bin/Debug/.
    /// Nothing deletes a directory, so one an earlier build left is harmless.
    /// </summary>
    public static List<string> EmptyDirectories(ProjectModel project)
    {
        if (project.CrossTargeting)
        {
            var inner = project.References.Where(r => r.Path == project.Path).ToList();
            return
            [
                .. project.OwnedRoots
                    .Where(Directory.Exists)
                    .SelectMany(d => Directory.EnumerateDirectories(d, "*", SearchOption.AllDirectories))
                    .Where(d => !inner.Any(n => n.Outputs(KeyComputer.WithSeparator(d))) && !Directory.EnumerateFileSystemEntries(d).Any())
                    .Distinct(StringComparer.Ordinal),
            ];
        }

        var roots = project.TargetFramework.Length > 0
            ? project.OutputDirectories.Where(project.Owns)
            : project.OwnedRoots;
        return
        [
            .. roots
                .Where(Directory.Exists)
                .SelectMany(d => Directory.EnumerateDirectories(d, "*", SearchOption.AllDirectories))
                .Where(d => !Directory.EnumerateFileSystemEntries(d).Any())
                .Distinct(StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// What the project's directory holds outside <paramref name="skipped"/> and .git: each file with its size and last
    /// write time, each directory with -1. A build that changes it writes into the source tree, which a hit would not.
    /// The project's own output directories outside bin/ and obj/ are looked at: BuildPrediction takes the destination
    /// of any Copy for one, such as a Localization/ that a target copies translations into. So are its bin/ and obj/
    /// outside every output directory: a hit restores output directories only, so a file a target writes beside them is lost.
    /// </summary>
    public static Dictionary<string, (long Length, long Time)> SourceTree(ProjectModel project, IReadOnlySet<string> skipped, bool beforeBuild = false)
    {
        var own = project.OutputDirectories.Where(d => !project.Owns(d)).Concat(project.OwnedRoots).ToHashSet(StringComparer.FromComparison(KeyComputer.PathComparison));
        var tree = new Dictionary<string, (long Length, long Time)>(StringComparer.FromComparison(KeyComputer.PathComparison));
        // shortcut: a bin/ or obj/ outside the project's directory is not read, walk those roots too when a repo with an artifacts layout loses a file on a hit.
        var pending = new Stack<DirectoryInfo>([new DirectoryInfo(project.Directory)]);
        if (beforeBuild && !project.CrossTargeting)
        {
            foreach (var output in project.OutputDirectories.Where(project.Owns).Where(Directory.Exists))
            {
                pending.Push(new DirectoryInfo(output));
            }
        }

        while (pending.TryPop(out var directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry is FileInfo file)
                {
                    tree[file.FullName] = (file.Length, file.LastWriteTimeUtc.Ticks);
                }
                else if (entry.Name != ".git" && KeyComputer.WithSeparator(entry.FullName) is var path && (!skipped.Contains(path) || own.Contains(path)))
                {
                    tree[entry.FullName] = (-1, -1);
                    if (entry.LinkTarget is null)
                    {
                        pending.Push((DirectoryInfo)entry);
                    }
                }
            }
        }

        return tree;
    }

    /// <summary>
    /// The first path the build wrote into the source tree that neither MidaSourceOutputs names nor <paramref name="stored"/>
    /// holds: a new or changed file, or a new empty directory. A new directory with something in it is told by what is in it.
    /// In bin/ and obj/ only a file no entry leaves out by name: restore and incremental builds write there, and an empty
    /// directory is harmless.
    /// </summary>
    public static string? UndeclaredWrite(
        ProjectModel project,
        Dictionary<string, (long Length, long Time)> before,
        Dictionary<string, (long Length, long Time)> after,
        IReadOnlySet<string> stored)
    {
        // On a rebuild MSBuild skips up-to-date targets. Their files still need to be accounted for.
        var rebuilding = before.Keys.Any(project.Outputs);
        return after.Where(e => !project.DeclaresSource(e.Key)
                && !stored.Contains(e.Key)
                && (!before.TryGetValue(e.Key, out var was) || was != e.Value || (rebuilding && project.Owns(e.Key)))
                && (project.Owns(e.Key)
                    ? e.Value.Length >= 0 && IsCached(Path.GetFileName(e.Key))
                    : e.Value.Length >= 0 || !Directory.EnumerateFileSystemEntries(e.Key).Any()))
            .Select(e => e.Key)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>The files the project's last build says it wrote, in the list MSBuild's incremental clean reads.</summary>
    public static HashSet<string> Written(ProjectModel project)
    {
        var written = new HashSet<string>(StringComparer.FromComparison(KeyComputer.PathComparison));
        var directory = Path.GetDirectoryName(project.Path)!;
        var name = $"{Path.GetFileName(project.Path)}.FileListAbsolute.txt";
        foreach (var list in project.OutputDirectories.Select(d => Path.Combine(d, name)).Where(File.Exists))
        {
            written.UnionWith(File.ReadLines(list).Where(line => line.Length > 0).Select(line => Path.GetFullPath(line, directory)));
        }

        return written;
    }

    /// <summary>
    /// Static web asset manifests name their content roots absolutely, and an app reads them at startup, so the store
    /// holds them with tokens for the roots. See docs/notes/static-web-assets.md
    /// </summary>
    public static Relocation Relocation(PathTokens tokens) => new(
        (path, content) => Tokenize(path, content, tokens),
        content =>
        {
            if (!tokens.Plain)
            {
                throw new InvalidDataException("this checkout's paths hold characters JSON escapes");
            }

            return RewriteText(content, tokens, restore: true);
        });

    internal static byte[] TokenizeCoverageMap(ReadOnlySpan<byte> content, PathTokens tokens) =>
        RewriteText(content, tokens, restore: false);

    private static byte[] RewriteText(ReadOnlySpan<byte> content, PathTokens tokens, bool restore)
    {
        if (!content.StartsWith(Utf16.Preamble))
        {
            return (restore ? tokens.Detokenize(content) : tokens.Tokenize(content))
                ?? throw new InvalidDataException("Invalid UTF-8 in a relocatable output");
        }

        try
        {
            var text = Utf16.GetString(content[Utf16.Preamble.Length..]);
            var rewritten = restore ? tokens.Detokenize(text) : tokens.Tokenize(text);
            return [.. Utf16.Preamble, .. Utf16.GetBytes(rewritten)];
        }
        catch (ArgumentException e)
        {
            throw new InvalidDataException("Invalid UTF-16 in a relocatable output", e);
        }
    }

    /// <summary>
    /// Chosen by name, never by content: a PDB holds the root too, and a binary does not survive a text replace.
    /// WebApplicationFactory takes the host's content root from MvcTestingAppManifest.json, without checking it exists.
    /// </summary>
    public static bool IsTokenized(string fileName) => IsCoverageMap(fileName) || fileName.EndsWith(".staticwebassets.runtime.json", StringComparison.Ordinal)
        || fileName is "staticwebassets.build.json" or "staticwebassets.development.json" or "staticwebassets.pack.json" or "MvcTestingAppManifest.json";

    internal static bool IsCoverageMap(string name) => name.StartsWith(".msCoverageExtensionSourceRootsMapping_", StringComparison.Ordinal);

    // Every static web asset manifest is checked, so one that names a path no token covers is never stored.
    private static byte[]? Tokenize(string path, byte[] content, PathTokens tokens)
    {
        var name = Path.GetFileName(path);
        if (IsCoverageMap(name))
        {
            return TokenizeCoverageMap(content, tokens);
        }

        if (!IsTokenized(name) && !(name.Contains("staticwebassets", StringComparison.Ordinal) && Path.GetExtension(name) == ".json"))
        {
            return null;
        }

        var tokenized = IsTokenized(name) ? tokens.Tokenize(content) ?? throw new InvalidDataException($"{path} is not UTF-8") : content;
        if (FullPath(tokenized) is { } full)
        {
            throw new InvalidDataException($"{path} names {full}, which no token covers");
        }

        return IsTokenized(name) ? tokenized : null;
    }

    // What these manifests name exists once the build wrote them, and a hash in base64 that starts with a slash does not.
    // "/" alone is a base path.
    private static string? FullPath(byte[] json)
    {
        ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];
        var reader = new Utf8JsonReader(json.AsSpan().StartsWith(bom) ? json.AsSpan(bom.Length) : json);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 1 } value && Path.IsPathFullyQualified(value) && Path.Exists(value))
            {
                return value;
            }
        }

        return null;
    }

    public static bool IsCached(ProjectModel project, string path) =>
        IsCached(Path.GetFileName(path), path.StartsWith(project.OutDir, KeyComputer.PathComparison));

    /// <summary>
    /// Restore owns some files, and the rest hold absolute paths only incremental builds read, or a key pair that a build
    /// makes and dotnet watch reads. See docs/notes/relocation.md and docs/notes/static-web-assets.md
    /// </summary>
    public static bool IsCached(string fileName, bool inOutput = false) =>
        fileName is not ("browser-tools-key.private.json" or "browser-tools-key.public.json") && (inOutput || !IsIntermediate(fileName));

    private static bool IsIntermediate(string fileName) => IsRestored(fileName)
        || fileName == "project.nuget.cache"
        || fileName.EndsWith(".dswa.cache.json", StringComparison.Ordinal)
        || fileName is "staticwebassets.build.json.cache" or "swae.build.ex.cache"
        || fileName.EndsWith(".nuget.dgspec.json", StringComparison.Ordinal)
        || fileName.EndsWith(".assets.cache", StringComparison.Ordinal)
        || fileName.EndsWith("AssemblyReference.cache", StringComparison.Ordinal)
        || fileName.EndsWith(".CoreCompileInputs.cache", StringComparison.Ordinal)
        || fileName.EndsWith(".GeneratedMSBuildEditorConfig.editorconfig", StringComparison.Ordinal)
        || fileName.EndsWith(".FileListAbsolute.txt", StringComparison.Ordinal)
        || fileName.EndsWith(".OpenApiFiles.cache", StringComparison.Ordinal)
        || fileName.EndsWith(".mida-restored.txt", StringComparison.Ordinal);

    /// <summary>The restore outputs a build reads, which a stored graph brings back. See docs/notes/stored-graph.md</summary>
    public static bool IsRestored(string fileName) => fileName == "project.assets.json"
        || fileName.EndsWith(".nuget.g.props", StringComparison.Ordinal)
        || fileName.EndsWith(".nuget.g.targets", StringComparison.Ordinal);
}
