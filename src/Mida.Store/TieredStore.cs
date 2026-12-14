using System.Collections.Concurrent;

namespace Mida.Store;

/// <summary>A remote store behind a local one. Everything read from remote lands in local first, so every hit restores by cloning.</summary>
public sealed class TieredStore(IObjectStore local, IObjectStore remote) : IObjectStore
{
    private static readonly SemaphoreSlim RemoteGate = new(192, 192);
    private static readonly SemaphoreSlim LocalWriteGate = new(64, 64);

    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> fetches = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Task> backgroundWrites = new();
    private readonly bool measure = Environment.GetEnvironmentVariable("MIDA_TIMINGS") is { Length: > 0 };
    private int active;
    private int peak;
    private long bytes;
    private int downloads;

    internal string DownloadSummary => $"remote reads: {downloads} objects, {bytes} bytes, peak {peak} concurrent GETs";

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

    // Local only once remote took it: a manifest another writer won must reach local from remote, or it could not be compared.
    public async Task<bool> TryCreateAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        if (!await remote.TryCreateAsync(key, content, cancellationToken))
        {
            return false;
        }

        await local.TryCreateAsync(key, content, cancellationToken);
        return true;
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        if (await local.GetAsync(key, cancellationToken) is { } content)
        {
            return content;
        }

        return await FetchAsync(key, validate: null, cancellationToken);
    }

    public async Task<bool> TryGetFileAsync(string key, string destinationFile, CancellationToken cancellationToken)
    {
        if (await local.TryGetFileAsync(key, destinationFile, cancellationToken))
        {
            return true;
        }

        return await FetchAsync(key, validate: null, cancellationToken) is not null && await local.TryGetFileAsync(key, destinationFile, cancellationToken);
    }

    internal Task<bool> TryGetLocalFileAsync(string key, string destinationFile, CancellationToken cancellationToken) =>
        local.TryGetFileAsync(key, destinationFile, cancellationToken);

    internal string? LocalPathIfExists(string key) =>
        local is FileSystemStore fs ? fs.LocalPathIfExists(key) : null;

    internal bool HasFileSystemLocal => local is FileSystemStore;

    internal bool TryLinkLocalFile(string key, string destinationFile, bool executable) =>
        local is FileSystemStore fs && fs.TryLinkFile(key, destinationFile, executable);

    internal Task<byte[]?> FetchRemoteAsync(string key, Func<byte[], bool>? validate, CancellationToken cancellationToken) =>
        FetchAsync(key, validate, cancellationToken);

    internal async Task<byte[]?> GetPriorityAsync(string key, CancellationToken cancellationToken)
    {
        if (await local.GetAsync(key, cancellationToken) is { } content)
        {
            return content;
        }

        if (await ReadRemoteAsync(key, cancellationToken) is not { } fetched)
        {
            return null;
        }

        // Persist to local tier without blocking critical-path manifest discovery behind blob disk flushes.
        backgroundWrites.Enqueue(PersistLocalAsync(key, fetched));
        return fetched;
    }

    internal async Task FlushLocalWritesAsync()
    {
        List<Task>? pending = null;
        while (backgroundWrites.TryDequeue(out var write))
        {
            (pending ??= []).Add(write);
        }

        if (pending is not null)
        {
            await Task.WhenAll(pending);
        }
    }

    private async Task PersistLocalAsync(string key, byte[] content)
    {
        await LocalWriteGate.WaitAsync(CancellationToken.None);
        try
        {
            await local.TryCreateAsync(key, content, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            LocalWriteGate.Release();
        }
    }
    /// <summary>
    /// One download per key: on a fresh runner many projects want the same blob at once. It runs on no caller's token,
    /// which ends when any file of that caller's restore fails. Removed when done, so a failure is not reused.
    /// </summary>
    private Task<byte[]?> FetchAsync(string key, Func<byte[], bool>? validate, CancellationToken cancellationToken)
    {
        Lazy<Task<byte[]?>>? created = null;
        var fetch = fetches.GetOrAdd(key, k =>
        {
            created = new Lazy<Task<byte[]?>>(() =>
            {
                var task = DownloadAsync(k, created!, validate);
                _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return task;
            });
            return created;
        });
        return fetch.Value.WaitAsync(cancellationToken);
    }

    private async Task<byte[]?> DownloadAsync(string key, Lazy<Task<byte[]?>> entry, Func<byte[], bool>? validate)
    {
        try
        {
            if (await local.GetAsync(key, CancellationToken.None) is { } existing)
            {
                if (validate is not null && !validate(existing))
                {
                    throw new InvalidDataException($"Blob {key} is corrupt");
                }

                return existing;
            }

            byte[]? fetched;
            await RemoteGate.WaitAsync(CancellationToken.None);
            try
            {
                fetched = await ReadRemoteAsync(key, CancellationToken.None);
            }
            finally
            {
                RemoteGate.Release();
            }

            if (fetched is null)
            {
                return null;
            }

            if (validate is not null && !validate(fetched))
            {
                throw new InvalidDataException($"Blob {key} is corrupt");
            }

            await LocalWriteGate.WaitAsync(CancellationToken.None);
            try
            {
                await local.TryCreateAsync(key, fetched, CancellationToken.None);
            }
            finally
            {
                LocalWriteGate.Release();
            }

            return fetched;
        }
        finally
        {
            fetches.TryRemove(new KeyValuePair<string, Lazy<Task<byte[]?>>>(key, entry));
        }
    }
}
