using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace Mida.Store;

/// <summary>Stores and restores one project's outputs. Failures throw: the caller turns them into a miss.</summary>
public sealed class OutputCache(IObjectStore store, string repoRoot, Relocation? relocation = null)
{
    private const int MaxUnixFileMode = 0xFFF;
    private const int MaxConcurrentWrites = 64;
    private const int UnixExecuteMask = 0x49;
    private static readonly SemaphoreSlim WriteGate = new(MaxConcurrentWrites, MaxConcurrentWrites);
    private static readonly HashSet<string> ImmutableArtifactExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".pdb", ".xml", ".exe", ".so", ".dylib", ".a", ".lib", ".wasm",
        ".gz", ".br", ".js", ".css", ".map", ".nupkg", ".winmd", ".pri",
        ".resources", ".dat", ".pak", ".bin", ".woff", ".woff2", ".ttf",
        ".otf", ".eot", ".svg", ".png", ".jpg", ".jpeg", ".gif", ".ico", ".webp",
        ".mjs", ".cjs", ".html", ".htm", ".scss", ".less",
    };

    private readonly string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
    private readonly ConcurrentDictionary<string, byte> verified = new(StringComparer.Ordinal);
    private readonly OnceCache<string, byte> saved = new(StringComparer.Ordinal);

    internal OutputCache AtRoot(string directory) => new(store, directory, relocation);

    public static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>
    /// Null is a miss. A failure partway leaves restored files behind, which is safe: each is right for this key,
    /// and the miss builds over them.
    /// </summary>
    /// <param name="accept">Sees the manifest before any file moves, and throws to refuse it.</param>
    public Task<Manifest?> TryRestoreAsync(string key, Action<Manifest>? accept, CancellationToken cancellationToken) =>
        TryRestoreAsync(key, accept, allowLink: null, cancellationToken);

    internal async Task<Manifest?> TryRestoreAsync(string key, Action<Manifest>? accept, Func<string, bool>? allowLink, CancellationToken cancellationToken)
    {
        if (await TryGetManifestAsync(key, accept, priority: false, cancellationToken) is not { } manifest)
        {
            return null;
        }

        await RestoreFilesAsync(manifest.Files, allowLink, cancellationToken);
        await RestoreReferencesAndDirectoriesAsync(manifest, allowLink, cancellationToken);
        return manifest;
    }

    internal async Task<Manifest?> TryGetManifestAsync(string key, Action<Manifest>? accept, bool priority, CancellationToken cancellationToken)
    {
        var json = priority && store is TieredStore tiered
            ? await tiered.GetPriorityAsync(ManifestKey(key), cancellationToken)
            : await store.GetAsync(ManifestKey(key), cancellationToken);
        if (json is null)
        {
            return null;
        }

        var manifest = JsonSerializer.Deserialize(json, ManifestJson.Default.Manifest)
            ?? throw new InvalidDataException($"Manifest {key} is empty");
        Validate(key, manifest);
        accept?.Invoke(manifest);
        return manifest;
    }

    internal Task RestoreFilesAsync(IEnumerable<ManifestFile> files, Func<string, bool>? allowLink, CancellationToken cancellationToken) =>
        Parallel.ForEachAsync(
            files,
            new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = cancellationToken },
            (file, token) => new ValueTask(RestoreAsync(file, allowLink, token)));

    internal async Task RestoreReferencesAndDirectoriesAsync(Manifest manifest, Func<string, bool>? allowLink, CancellationToken cancellationToken)
    {
        if (manifest.References.Count > 0)
        {
            await Parallel.ForEachAsync(
                manifest.References,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(Environment.ProcessorCount, 8), CancellationToken = cancellationToken },
                (reference, _) =>
                {
                    var source = StorePath.Contained(repoRoot, reference.Source);
                    var destination = Replaceable(reference.Path);
                    if (!TryLinkReference(source, destination, reference.Path, allowLink))
                    {
                        File.Copy(source, destination);
                        if (store is TieredStore)
                        {
                            EnsureWritable(destination);
                        }
                    }

                    return ValueTask.CompletedTask;
                });
        }

        foreach (var directory in manifest.Directories ?? [])
        {
            Directory.CreateDirectory(StorePath.Contained(repoRoot, directory));
        }
    }

    /// <summary>Stores content that is no project output under its hash, which is returned.</summary>
    public async Task<string> SaveBlobAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(content.Span));
        await EnsureBlobAsync(hash, content, cancellationToken);
        return hash;
    }

    /// <summary>Null when the store has no such blob. One that does not match its hash throws.</summary>
    public async Task<byte[]?> GetBlobAsync(string hash, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (!IsHash(hash))
        {
            throw new InvalidDataException($"{hash} is no blob hash");
        }

        if (await store.GetAsync(BlobKey(hash), cancellationToken) is not { } content)
        {
            return null;
        }

        return Convert.ToHexStringLower(SHA256.HashData(content)) == hash ? content : throw new InvalidDataException($"Blob {hash} is corrupt");
    }

    /// <summary>Deletes each of the files that the manifest does not list.</summary>
    public void RemoveObsolete(Manifest manifest, IEnumerable<string> outputs)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(outputs);
        var current = manifest.Files.Select(f => f.Path).Concat(manifest.References.Select(r => r.Path))
            .ToHashSet(StringComparer.FromComparison(StorePath.PathComparison));
        foreach (var output in outputs.Where(o => !current.Contains(Relative(o))))
        {
            Delete(output);
        }
    }

    /// <summary>False means another writer stored a different manifest for this key, which stays: the build is not deterministic.</summary>
    public Task<bool> SaveAsync(
        string key,
        IEnumerable<string> files,
        IEnumerable<string> directories,
        IReadOnlyList<ManifestReference> references,
        IReadOnlyList<ManifestTarget> targets,
        TimeSpan buildTime,
        CancellationToken cancellationToken) =>
        SaveAsync(key, files, directories, references, targets, buildTime, referenceHash: null, assetsHash: null, cancellationToken);

    internal async Task<bool> SaveAsync(
        string key,
        IEnumerable<string> files,
        IEnumerable<string> directories,
        IReadOnlyList<ManifestReference> references,
        IReadOnlyList<ManifestTarget> targets,
        TimeSpan buildTime,
        string? referenceHash,
        string? assetsHash,
        CancellationToken cancellationToken)
    {
        var stored = new ConcurrentBag<(ManifestFile File, int Size)>();
        await Parallel.ForEachAsync(files, cancellationToken, async (file, token) =>
        {
            // One read, so the stored bytes are the hashed ones even if the file changes meanwhile.
            // shortcut: the whole file is in memory, and one over 2 GB fails. Stream through a hashing reader if outputs get that large.
            var content = await File.ReadAllBytesAsync(file, token);
            var relative = Relative(file);
            var tokenized = relocation?.Store(relative, content);
            content = tokenized ?? content;
            var hash = Convert.ToHexStringLower(SHA256.HashData(content));
            await EnsureBlobAsync(hash, content, token);
            var mode = OperatingSystem.IsWindows() ? (int?)null : (int)File.GetUnixFileMode(file);
            stored.Add((new ManifestFile(relative, hash, mode, tokenized is not null), content.Length));
        });

        // Restore starts the largest downloads first. Break ties by path for deterministic manifests.
        var ordered = stored.OrderByDescending(f => f.Size).ThenBy(f => f.File.Path, StringComparer.Ordinal);
        List<string> empty = [.. directories.Select(Relative).Order(StringComparer.Ordinal)];
        var entry = new Manifest([.. ordered.Select(f => f.File)], references, targets, buildTime, empty.Count > 0 ? empty : null, referenceHash, assetsHash);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(entry, ManifestJson.Default.Manifest);
        return await store.TryCreateAsync(ManifestKey(key), manifest, cancellationToken)
            || await store.GetAsync(ManifestKey(key), cancellationToken) is not { } existing
            // Every writer times its build differently, so the time is left out of the comparison. So are empty
            // directories: deleting files leaves theirs, so a checkout that built before has some a clean clone does not.
            || JsonSerializer.Deserialize(existing, ManifestJson.Default.Manifest) is { Files: not null } other
                && Comparable(other).AsSpan().SequenceEqual(Comparable(entry));

        // Earlier writers sorted by path.
        static byte[] Comparable(Manifest value) => JsonSerializer.SerializeToUtf8Bytes(value with
        {
            Files = [.. value.Files.OrderBy(f => f?.Path, StringComparer.Ordinal)],
            BuildTime = default,
            Directories = null,
        }, ManifestJson.Default.Manifest);
    }

    // A hash becomes a path in the store, so its shape is checked wherever one comes from outside.
    private static bool IsHash(string hash) => hash.Length == SHA256.HashSizeInBytes * 2 && hash.All(char.IsAsciiHexDigitLower);

    private static string BlobKey(string hash) => $"v1/cas/{hash[..2]}/{hash}";

    // Older entries can omit generated files or include application data.
    internal const string ManifestPrefix = "v3/ac/";

    private static string ManifestKey(string key) => ManifestPrefix + key;

    // Windows refuses to delete a read-only file.
    private static void Delete(string path)
    {
        if (OperatingSystem.IsWindows() && File.Exists(path))
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        File.Delete(path);
    }

    private Task<byte> EnsureBlobAsync(string hash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
        saved.GetOrAddAsync(hash, () => UploadBlobAsync(hash, content), cancellationToken);

    private async Task<byte> UploadBlobAsync(string hash, ReadOnlyMemory<byte> content)
    {
        await store.TryCreateAsync(BlobKey(hash), content, CancellationToken.None);
        return 0;
    }

    // Before the first file moves. The JSON options reject nulls in properties, which leaves those inside collections.
    private void Validate(string key, Manifest manifest)
    {
        var valid = manifest.Files.All(f => f is not null
                && IsHash(f.Hash)
                && f.Mode is null or >= 0 and <= MaxUnixFileMode)
            && manifest.References.All(r => r is not null)
            && manifest.Targets.All(t => t is not null
                && t.Name.Length > 0
                && t.Items.All(i => i is not null && i.Metadata.Values.All(v => v is not null)))
            // MSBuild hangs on a result that holds a target twice.
            && manifest.Targets.DistinctBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Count() == manifest.Targets.Count
            && (manifest.Directories ?? []).All(d => d is not null);
        if (!valid)
        {
            throw new InvalidDataException($"Manifest {key} is malformed");
        }

        var files = manifest.Files.Select(f => NormalizedManifestPath(f.Path))
            .Concat(manifest.References.Select(r => NormalizedManifestPath(r.Path)))
            .ToList();
        foreach (var reference in manifest.References)
        {
            NormalizedManifestPath(reference.Source);
        }

        var directories = (manifest.Directories ?? []).Select(NormalizedManifestPath).ToList();
        if (!DistinctFiles(files, directories))
        {
            throw new InvalidDataException($"Manifest {key} is malformed");
        }
    }

    private string NormalizedManifestPath(string path)
    {
        if (Path.IsPathRooted(path) || path.Split(['/', '\\']).Any(s => s is "." or ".."))
        {
            throw new InvalidDataException($"Manifest path {path} is not a normalized relative path");
        }

        return Path.TrimEndingDirectorySeparator(StorePath.Contained(fullRoot, path));
    }

    // A path written twice gets whichever copy lands last, and a path that is another's directory fails one of them. An
    // empty directory is neither a file nor above one.
    private bool DistinctFiles(List<string> files, List<string> directories)
    {
        var comparer = StringComparer.FromComparison(StorePath.PathComparison);
        var paths = new HashSet<string>(comparer);
        if (!files.All(paths.Add))
        {
            return false;
        }

        var parents = new HashSet<string>(comparer);
        foreach (var file in files)
        {
            foreach (var parent in Parents(file))
            {
                if (paths.Contains(parent))
                {
                    return false;
                }

                parents.Add(parent);
            }
        }

        return !directories.Any(d => paths.Contains(d) || parents.Contains(d) || Parents(d).Any(paths.Contains));
    }

    private IEnumerable<string> Parents(string path)
    {
        for (var parent = Path.GetDirectoryName(path); parent is not null && parent.Length > fullRoot.Length; parent = Path.GetDirectoryName(parent))
        {
            yield return parent;
        }
    }

    private async Task RestoreAsync(ManifestFile file, Func<string, bool>? allowLink, CancellationToken cancellationToken)
    {
        var destination = StorePath.Contained(repoRoot, file.Path);
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (!File.Exists(destination))
        {
            await RestoreFileAsync(file, destination, allowLink, cancellationToken);
            return;
        }

        // The destination can be checked in. Keep it intact until its replacement is verified.
        var temp = Path.Combine(directory.FullName, Path.GetRandomFileName());
        try
        {
            await RestoreFileAsync(file, temp, _ => allowLink?.Invoke(destination) ?? true, cancellationToken);
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(destination, FileAttributes.Normal);
            }

            File.Move(temp, destination, overwrite: true);
        }
        catch
        {
            Delete(temp);
            throw;
        }
    }

    private async Task RestoreFileAsync(ManifestFile file, string destination, Func<string, bool>? allowLink, CancellationToken cancellationToken)
    {
        if (store is TieredStore tiered && OperatingSystem.IsLinux() && !file.Tokenized && IsImmutableArtifact(file.Path))
        {
            var executable = (file.Mode.GetValueOrDefault() & UnixExecuteMask) != 0;
            var stagedExecutable = await tiered.Staged.GetOrAddAsync(file.Hash, async () =>
            {
                var content = await GetBlobAsync(file.Hash, CancellationToken.None)
                    ?? throw new FileNotFoundException($"Blob {file.Hash} is missing", file.Path);
                await WriteGate.WaitAsync(CancellationToken.None);
                try
                {
                    await tiered.Links.TryCreateAsync(file.Hash, content, CancellationToken.None);
                    return executable;
                }
                finally
                {
                    WriteGate.Release();
                }
            }, CancellationToken.None);

            if (executable == stagedExecutable && (allowLink?.Invoke(destination) ?? true)
                && tiered.Links.TryLinkFile(file.Hash, destination, executable))
            {
                return;
            }

            var source = tiered.Links.LocalPathIfExists(file.Hash) ?? throw new FileNotFoundException($"Missing staged blob {file.Hash}");
            await CopyFileGatedAsync(source, destination, file, cancellationToken);
        }
        else if (file.Tokenized || store is TieredStore)
        {
            var content = await GetBlobAsync(file.Hash, cancellationToken)
                ?? throw new FileNotFoundException($"Blob {file.Hash} is missing", file.Path);
            if (file.Tokenized)
            {
                var restore = relocation?.Restore ?? throw new InvalidDataException($"{file.Path} holds tokens and nothing here puts paths back");
                content = restore(content);
            }

            await WriteFileGatedAsync(destination, content, cancellationToken);
        }
        else
        {
            if (!await store.TryGetFileAsync(BlobKey(file.Hash), destination, cancellationToken))
            {
                throw new FileNotFoundException($"Blob {file.Hash} is missing", file.Path);
            }

            VerifyOnDisk(destination, file.Hash);
        }

        if (file.Mode is { } mode && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, (UnixFileMode)mode);
        }
    }

    private static void EnsureWritable(string path)
    {
        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(path) is var mode && !mode.HasFlag(UnixFileMode.UserWrite))
        {
            File.SetUnixFileMode(path, mode | UnixFileMode.UserWrite);
        }
    }

    private static async Task WriteFileGatedAsync(string destination, byte[] content, CancellationToken cancellationToken)
    {
        await WriteGate.WaitAsync(cancellationToken);
        try
        {
            await File.WriteAllBytesAsync(destination, content, cancellationToken);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    private static async Task CopyFileGatedAsync(string source, string destination, ManifestFile file, CancellationToken cancellationToken)
    {
        await WriteGate.WaitAsync(cancellationToken);
        try
        {
            File.Copy(source, destination, overwrite: true);
            VerifyCopy(destination, file.Hash);
            if (file.Mode is null && !OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(destination);
                File.SetUnixFileMode(destination, (mode | UnixFileMode.UserWrite) & ~(UnixFileMode)UnixExecuteMask);
            }
        }
        finally
        {
            WriteGate.Release();
        }
    }

    private bool TryLinkReference(string source, string destination, string relativePath, Func<string, bool>? allowLink)
    {
        if (!OperatingSystem.IsLinux() || store is not TieredStore || !IsImmutableArtifact(relativePath) || !(allowLink?.Invoke(destination) ?? true))
        {
            return false;
        }

        try
        {
            var mode = File.GetUnixFileMode(source);
            if ((mode & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            {
                return false;
            }

            return StorePath.TryCreateHardLink(destination, source);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsImmutableArtifact(string path) =>
        ImmutableArtifactExtensions.Contains(Path.GetExtension(path))
        || path.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".staticwebassets.endpoints.json", StringComparison.OrdinalIgnoreCase);

    private void VerifyOnDisk(string destination, string hash)
    {
        // The same DLL lands in many bin/ folders, so checking each blob once per run saves most of the hashing. Each check
        // reads its own copy and only a pass is kept: another project's copy may be gone, and a failure must not stick.
        if (!verified.ContainsKey(hash))
        {
            VerifyCopy(destination, hash);
            verified.TryAdd(hash, 0);
        }
    }

    private static void VerifyCopy(string destination, string hash)
    {
        if (Hash(destination) != hash)
        {
            Delete(destination);
            throw new InvalidDataException($"Blob {hash} is corrupt");
        }
    }

    // Deleted first: a build can leave a read-only file there.
    private string Replaceable(string path)
    {
        var full = StorePath.Contained(repoRoot, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (File.Exists(full))
        {
            Delete(full);
        }

        return full;
    }

    private string Relative(string file)
    {
        var relative = Path.GetRelativePath(repoRoot, StorePath.Contained(repoRoot, file));
        return relative.Replace('\\', '/');
    }
}
