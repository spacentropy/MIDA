using System.Collections.Concurrent;

namespace Mida.Store;

/// <summary>
/// Shares one in-flight load per key, keeps a success, and drops a faulted or cancelled load so the next caller tries again.
/// </summary>
internal sealed class OnceCache<TKey, TValue>(IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
{
    private static readonly Entry CompletedDefault = new(Task.FromResult(default(TValue)!));

    private readonly ConcurrentDictionary<TKey, Entry> entries = new(comparer);

    public Task<TValue> GetOrAddAsync(TKey key, Func<Task<TValue>> load, CancellationToken cancellationToken)
    {
        Entry? created = null;
        var entry = entries.GetOrAdd(key, k =>
        {
            created = new Entry(() => ObserveFault(LoadAsync(k, load, created!)));
            return created;
        });
        return entry.Value.WaitAsync(cancellationToken);
    }

    private async Task<TValue> LoadAsync(TKey key, Func<Task<TValue>> load, Entry entry)
    {
        TValue value;
        try
        {
            value = await load();
        }
        catch
        {
            entries.TryRemove(new KeyValuePair<TKey, Entry>(key, entry));
            throw;
        }

        var completed = EqualityComparer<TValue>.Default.Equals(value, default)
            ? CompletedDefault
            : new Entry(Task.FromResult(value));
        entries.TryUpdate(key, completed, entry);
        return value;
    }

    private static Task<TValue> ObserveFault(Task<TValue> task)
    {
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private sealed class Entry
    {
        private readonly Lazy<Task<TValue>>? pending;
        private readonly Task<TValue>? completed;

        public Entry(Func<Task<TValue>> load) => pending = new Lazy<Task<TValue>>(load);

        public Entry(Task<TValue> completed) => this.completed = completed;

        public Task<TValue> Value => completed ?? pending!.Value;
    }
}
