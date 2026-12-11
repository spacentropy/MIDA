using System.Collections.Concurrent;

namespace Mida.Store;

/// <summary>A remote store behind a local one. Everything read from remote lands in local first, so every hit restores by cloning.</summary>
public sealed class TieredStore(IObjectStore local, IObjectStore remote) : IObjectStore
{
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> fetches = new(StringComparer.Ordinal);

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

        return await FetchAsync(key, cancellationToken);
    }

    public async Task<bool> TryGetFileAsync(string key, string destinationFile, CancellationToken cancellationToken)
    {
        if (await local.TryGetFileAsync(key, destinationFile, cancellationToken))
        {
            return true;
        }

        return await FetchAsync(key, cancellationToken) is not null && await local.TryGetFileAsync(key, destinationFile, cancellationToken);
    }

    /// <summary>
    /// One download per key: on a fresh runner many projects want the same blob at once. It runs on no caller's token,
    /// which ends when any file of that caller's restore fails. Removed when done, so a failure is not reused.
    /// </summary>
    private Task<byte[]?> FetchAsync(string key, CancellationToken cancellationToken)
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
        try
        {
            if (await local.GetAsync(key, CancellationToken.None) is { } existing)
            {
                return existing;
            }

            if (await remote.GetAsync(key, CancellationToken.None) is not { } fetched)
            {
                return null;
            }

            await local.TryCreateAsync(key, fetched, CancellationToken.None);
            return fetched;
        }
        finally
        {
            fetches.TryRemove(new KeyValuePair<string, Lazy<Task<byte[]?>>>(key, entry));
        }
    }
}
