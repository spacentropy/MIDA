using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;

namespace Mida.Store;

/// <summary>In ephemeral mode the local store is scratch space for hard links only.</summary>
public sealed class TieredStore(FileSystemStore links, IObjectStore remote) : IObjectStore
{
    internal FileSystemStore Links => links;
    internal OnceCache<string, bool> Staged { get; } = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim RemoteGate = new(192, 192);
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> fetches = new(StringComparer.Ordinal);
    private readonly bool measure = Environment.GetEnvironmentVariable("MIDA_TIMINGS") is { Length: > 0 };
    private int active;
    private int peak;
    private long bytes;
    private int downloads;

    internal string DownloadSummary => $"remote reads: {downloads} objects, {bytes} bytes, peak {peak} concurrent GETs";
    private string? solution;
    private string? entryPrefix;
    private readonly ConcurrentDictionary<string, byte[]> entries = new(StringComparer.Ordinal);

    internal async Task<int> OpenSolutionAsync(string hash, bool tests, bool readOnly)
    {
        var key = $"v1/solution/{hash}";
        var prefix = tests ? "v1/test/" : OutputCache.ManifestPrefix;
        if (await ReadRemoteAsync(key, CancellationToken.None) is { } packed)
        {
            using var gzip = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress);
            var batch = await JsonSerializer.DeserializeAsync(gzip, ManifestJson.Default.SolutionEntries);
            if (batch is not null)
            {
                foreach (var (name, value) in batch)
                {
                    if (name.StartsWith(prefix, StringComparison.Ordinal) && value is not null)
                    {
                        entries[name] = value;
                    }
                }
            }
        }
        else if (!readOnly)
        {
            solution = key;
            entryPrefix = prefix;
        }

        return entries.Count;
    }

    internal async Task SaveSolutionAsync()
    {
        if (solution is null || entries.IsEmpty)
        {
            return;
        }

        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            await JsonSerializer.SerializeAsync(gzip, new Dictionary<string, byte[]>(entries), ManifestJson.Default.SolutionEntries);
        }

        await remote.TryCreateAsync(solution, packed.ToArray(), CancellationToken.None);
    }

    private async Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        if (entries.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var content = await ReadRemoteAsync(key, cancellationToken);
        if (content is not null && entryPrefix is not null && key.StartsWith(entryPrefix, StringComparison.Ordinal))
        {
            entries[key] = content;
        }

        return content;
    }

    private async Task<byte[]?> ReadRemoteAsync(string key, CancellationToken cancellationToken)
    {
        if (!measure)
        {
            return await remote.GetAsync(key, cancellationToken);
        }

        var concurrent = Interlocked.Increment(ref active);
        try
        {
            var prior = Volatile.Read(ref peak);
            while (concurrent > prior && Interlocked.CompareExchange(ref peak, concurrent, prior) != prior)
            {
                prior = Volatile.Read(ref peak);
            }

            var content = await remote.GetAsync(key, cancellationToken);
            if (content is not null)
            {
                Interlocked.Add(ref bytes, content.Length);
                Interlocked.Increment(ref downloads);
            }

            return content;
        }
        finally
        {
            Interlocked.Decrement(ref active);
        }
    }

    public async Task<bool> TryCreateAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var created = await remote.TryCreateAsync(key, content, cancellationToken);
        if (created && entryPrefix is not null && key.StartsWith(entryPrefix, StringComparison.Ordinal))
        {
            entries[key] = content.ToArray();
        }

        return created;
    }

    public Task<bool> TryGetFileAsync(string key, string destinationFile, CancellationToken cancellationToken) =>
        remote.TryGetFileAsync(key, destinationFile, cancellationToken);

    internal Task<byte[]?> GetPriorityAsync(string key, CancellationToken cancellationToken) =>
        ReadAsync(key, cancellationToken);

    /// <summary>
    /// One download per key: on a fresh runner many projects want the same blob at once. It runs on no caller's token,
    /// which ends when any file of that caller's restore fails. Removed when done, so a failure is not reused.
    /// </summary>
    public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        Lazy<Task<byte[]?>>? created = null;
        var fetch = fetches.GetOrAdd(key, k =>
        {
            created = new Lazy<Task<byte[]?>>(() =>
            {
                var task = DownloadAsync(k, created!);
                _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return task;
            });
            return created;
        });
        return fetch.Value.WaitAsync(cancellationToken);
    }

    private async Task<byte[]?> DownloadAsync(string key, Lazy<Task<byte[]?>> entry)
    {
        await RemoteGate.WaitAsync(CancellationToken.None);
        try
        {
            return await ReadAsync(key, CancellationToken.None);
        }
        finally
        {
            RemoteGate.Release();
            fetches.TryRemove(new KeyValuePair<string, Lazy<Task<byte[]?>>>(key, entry));
        }
    }
}
