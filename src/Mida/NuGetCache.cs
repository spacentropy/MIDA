using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Mida.Store;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Packaging;
using NuGet.Packaging.Signing;

namespace Mida;

internal sealed class NuGetCache(IObjectStore store, OutputCache blobs, Checkout checkout, BuildOptions options, string sdkVersion, Telemetry? telemetry)
{
    private const int MaxArchives = 8;

    private readonly PathTokens tokens = checkout.Tokens;
    private string? miss;
    private bool restored;

    internal static string Pending(Checkout checkout, BuildOptions options)
    {
        var storeName = options.CacheDirectory is { } directory ? Path.TrimEndingDirectorySeparator(directory) : $"{options.Bucket}/{options.BucketPrefix}";
        var key = CacheKey.Hash($"{storeName}\n{checkout.Tokens.TokenizePath(options.Solution)}");
        return Path.Combine(checkout.Tokens.PackageRoot, ".mida-restore-" + key);
    }

    // A failed SDK restore can leave installed packages behind, even when no snapshot was used.
    internal static bool BeginRestore(string pending)
    {
        try
        {
            Directory.CreateDirectory(pending);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Phase.Note("Cannot mark the pending NuGet restore");
            return false;
        }
    }

    internal static void Confirm(string pending)
    {
        if (Directory.Exists(pending))
        {
            try
            {
                Directory.Delete(pending);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Phase.Note("NuGet restore will run again because its pending marker could not be removed");
            }
        }
    }

    internal static bool IsEmpty(string path)
    {
        try
        {
            var root = new DirectoryInfo(path);
            return root.LinkTarget is null && (!root.Exists || !root.EnumerateFileSystemInfos().Any());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Eligible(GraphSnapshot graph) =>
        graph.Digest is not null && graph.Restore is { Reusable: true, HasOverrides: false, Packages.Count: > 0 };

    private (string Key, string Source)? Match(GraphSnapshot graph)
    {
        if (!Eligible(graph) || !tokens.Plain
            || GraphEvaluation.RestoreOverrides.Any(name => options.Properties.ContainsKey(name) || checkout.Variables.ContainsKey(name))
            || checkout.Variables.ContainsKey("DOTNET_NUGET_SIGNATURE_VERIFICATION") || checkout.Variables.ContainsKey("NUGET_CERT_REVOCATION_MODE"))
        {
            return null;
        }

        var solution = Path.GetDirectoryName(options.Solution)!;
        var directories = GraphEvaluation.Ancestors(solution).ToHashSet(StringComparer.FromComparison(KeyComputer.PathComparison));
        foreach (var project in graph.Projects)
        {
            var directory = Path.GetDirectoryName(tokens.DetokenizePath(project.Path));
            while (directory is not null && directories.Add(directory))
            {
                if (GraphEvaluation.NuGetConfigNames.Any(name => File.Exists(Path.Combine(directory, name))))
                {
                    return null;
                }

                directory = Path.GetDirectoryName(directory);
            }
        }

        var settings = Settings.LoadDefaultSettings(solution, null, new XPlatMachineWideSetting());
        var policy = ClientPolicyContext.GetClientPolicy(settings, NullLogger.Instance);
        var sources = PackageSourceProvider.LoadPackageSources(settings).Where(s => s.IsEnabled).ToArray();
        if (policy.Policy != SignatureValidationMode.Accept || policy.AllowList.Count > 0
            || sources is not [var source] || source.Credentials is not null
            || !Path.IsPathFullyQualified(source.Source) && !SafeSource(source.Source)
            || SettingsUtility.GetFallbackPackageFolders(settings).Count != 0
            || !Path.TrimEndingDirectorySeparator(SettingsUtility.GetGlobalPackagesFolder(settings)).Equals(tokens.PackageRoot, KeyComputer.PathComparison))
        {
            return null;
        }

        string[] inputs =
        [
            $"graph {graph.Digest}", $"format {Format}", $"sdk {sdkVersion}", $"rid {RuntimeInformation.RuntimeIdentifier}",
            $"source {source.Source}", $"xmldoc {checkout.Variables.GetValueOrDefault("NUGET_XMLDOC_MODE")}",
            .. settings.GetConfigFilePaths().Select(file => $"config {tokens.TokenizePath(file)} {CacheKey.Hash(Environment.ExpandEnvironmentVariables(File.ReadAllText(file)))}"),
        ];
        return ($"v1/nuget/{CacheKey.From(inputs).Value}", source.Source);
    }

    private static bool SafeSource(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    public string? ChangedInput(GraphSnapshot graph)
    {
        if (!Eligible(graph))
        {
            return null;
        }

        var comparison = StringComparer.FromComparison(KeyComputer.PathComparison);
        var generated = graph.Restore.Files.Select(f => StorePath.Contained(checkout.RepoRoot, f.Path)).ToHashSet(comparison);
        var missing = new HashSet<string>(comparison);
        foreach (var file in generated)
        {
            var directory = Path.GetDirectoryName(file);
            while (directory is not null && !missing.Contains(directory) && !Directory.Exists(directory))
            {
                missing.Add(directory);
                directory = Path.GetDirectoryName(directory);
            }
        }

        var packages = KeyComputer.WithSeparator(tokens.PackageRoot);
        bool Independent(string path) => !path.Equals(tokens.PackageRoot, KeyComputer.PathComparison) && !path.StartsWith(packages, KeyComputer.PathComparison);

        // Only restore's own files and missing output directories are predictable. Other imports can change the feed.
        var questions = graph.Questions with
        {
            Exists = [.. graph.Questions.Exists.Where(e =>
            {
                var path = tokens.DetokenizePath(e.Path);
                return Independent(path) && !(e.Answer && (generated.Contains(path) || missing.Contains(path)));
            })],
            Lists = [.. graph.Questions.Lists.Where(l =>
            {
                var path = tokens.DetokenizePath(l.Path);
                return Independent(path) && !missing.Contains(path);
            })],
        };
        return Questions.ChangedProbe(questions, tokens, missing.ToLookup(d => Path.GetDirectoryName(d)!, comparison));
    }

    public async Task PrefetchAsync(GraphSnapshot graph, CancellationToken token)
    {
        using var activity = telemetry?.StartActivity("mida.nuget.restore");
        try
        {
            if (Match(graph) is not { } match)
            {
                Phase.Note("NuGet cache bypassed for this graph or policy");
                return;
            }

            if (await store.GetAsync(match.Key, token) is not { } descriptor)
            {
                miss = match.Key;
                return;
            }

            var lines = Encoding.ASCII.GetString(descriptor).Split('\n');
            if (lines.Length is < 2 or > MaxArchives + 1 || lines[0] != match.Key)
            {
                throw new InvalidDataException();
            }

            var root = tokens.PackageRoot;
            var staging = Directory.CreateDirectory(Path.Combine(root, $".mida-{Guid.NewGuid():N}"));
            try
            {
                await Task.WhenAll(lines.Skip(1).Select(async hash =>
                {
                    var archive = await blobs.GetBlobAsync(hash, token) ?? throw new InvalidDataException();
                    Extract(archive, staging.FullName);
                }));

                foreach (var marker in graph.Restore.Packages)
                {
                    var relative = Path.GetRelativePath(root, tokens.DetokenizePath(marker));
                    if (!File.Exists(StorePath.Contained(staging.FullName, relative)))
                    {
                        throw new InvalidDataException();
                    }
                }

                foreach (var package in staging.GetDirectories())
                {
                    Directory.Move(package.FullName, Path.Combine(root, package.Name));
                }

                restored = true;
                Console.WriteLine($"mida: NuGet cache restored {lines.Length - 1} archives");
            }
            finally
            {
                staging.Delete(recursive: true);
            }
        }
        catch (Exception e) when (ProjectCache.IsCacheFailure(e, token))
        {
            telemetry?.CacheWarning("read NuGet packages");
            Console.WriteLine($"warning: NuGet cache unavailable ({e.GetType().Name}), continuing with restore");
        }
    }

    public async Task PublishAsync(GraphSnapshot graph, Action captured, CancellationToken token)
    {
        if (restored)
        {
            return;
        }

        using var activity = telemetry?.StartActivity("mida.nuget.publish");
        try
        {
            if (Match(graph) is not { } match)
            {
                Phase.Note("NuGet cache publication bypassed for this graph or policy");
                return;
            }

            if (miss != match.Key && await store.GetAsync(match.Key, token) is not null)
            {
                return;
            }

            var root = new DirectoryInfo(tokens.PackageRoot);
            var packages = root.GetDirectories();
            if (root.LinkTarget is not null || graph.Restore.Packages.Any(p => !File.Exists(tokens.DetokenizePath(p))))
            {
                return;
            }

            var groups = Group(packages, match.Source);
            if (groups.Length == 0)
            {
                return;
            }

            var remaining = groups.Length;
            var hashes = await Task.WhenAll(groups.Select(async files =>
            {
                var archive = await Task.Run(() => Pack(root.FullName, files, token), token);
                if (Interlocked.Decrement(ref remaining) == 0)
                {
                    captured();
                }

                return await blobs.SaveBlobAsync(archive, token);
            }));

            var descriptor = Encoding.ASCII.GetBytes(match.Key + "\n" + string.Join('\n', hashes));
            if (await store.TryCreateAsync(match.Key, descriptor, token))
            {
                Phase.Note($"NuGet cache saved {groups.Length} archives");
            }
        }
        catch (Exception e) when (ProjectCache.IsCacheFailure(e, token))
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            telemetry?.CacheWarning("store NuGet packages");
            Console.WriteLine($"warning: NuGet packages not stored ({e.GetType().Name})");
        }
    }

    private static List<string>[] Group(DirectoryInfo[] packages, string source)
    {
        var sizes = new long[Math.Min(MaxArchives, packages.Length)];
        var groups = sizes.Select(_ => new List<string>()).ToArray();
        foreach (var package in packages.Select(Scan).OrderByDescending(p => p.Size))
        {
            var index = Array.IndexOf(sizes, sizes.Min());
            groups[index].AddRange(package.Files);
            sizes[index] += package.Size;
        }

        return [.. groups.Where(g => g.Count > 0)];

        (long Size, List<string> Files) Scan(DirectoryInfo package)
        {
            if (package.LinkTarget is not null || package.EnumerateFiles().Any())
            {
                throw new InvalidDataException();
            }

            var files = new List<string>();
            long bytes = 0;
            foreach (var version in package.EnumerateDirectories())
            {
                var marker = new FileInfo(Path.Combine(version.FullName, ".nupkg.metadata"));
                if (version.LinkTarget is not null || marker.LinkTarget is not null || NupkgMetadataFileFormat.Read(marker.FullName).Source != source)
                {
                    throw new InvalidDataException();
                }

                var original = Path.Combine(version.FullName, $"{package.Name}.{version.Name}.nupkg");
                foreach (var item in version.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
                {
                    if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new InvalidDataException();
                    }

                    if (!item.FullName.Equals(original, KeyComputer.PathComparison))
                    {
                        files.Add(item.FullName);
                        bytes += item is FileInfo file ? file.Length : 0;
                    }
                }
            }

            return (bytes, files);
        }
    }

    private static ReadOnlyMemory<byte> Pack(string root, List<string> files, CancellationToken token)
    {
        using var archive = new MemoryStream();
        using (var compressed = Compress(archive))
        using (var tar = new TarWriter(compressed, TarEntryFormat.Gnu))
        {
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                tar.WriteEntry(file, Path.GetRelativePath(root, file));
            }
        }

        return archive.GetBuffer().AsMemory(0, (int)archive.Length);
    }

    private static void Extract(byte[] archive, string directory)
    {
        using var input = new MemoryStream(archive, writable: false);
        using var decompressed = Decompress(input);
        TarFile.ExtractToDirectory(decompressed, directory, overwriteFiles: false);
    }

#if NET11_0_OR_GREATER
    private const string Format = "tar.zst";
    private static ZstandardStream Compress(Stream output) => new(output, CompressionLevel.Optimal, leaveOpen: true);
    private static ZstandardStream Decompress(Stream input) => new(input, CompressionMode.Decompress);
#else
    private const string Format = "tar.br";
    private static BrotliStream Compress(Stream output) => new(output, new BrotliCompressionOptions { Quality = 2 }, leaveOpen: true);
    private static BrotliStream Decompress(Stream input) => new(input, CompressionMode.Decompress);
#endif
}
