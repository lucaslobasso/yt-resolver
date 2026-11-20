using System.Collections.Concurrent;

namespace YtResolver;

/// <summary>
/// A small in-memory cache of tasks. Concurrent callers for the same key share one fetch, and a
/// failed fetch is forgotten so the next caller retries.
/// </summary>
public sealed class TtlCache<T>(int maxEntries, TimeProvider? clock = null)
{
    readonly ConcurrentDictionary<string, Entry> map = new();
    readonly TimeProvider time = clock ?? TimeProvider.System;

    sealed record Entry(Task<T> Task, DateTimeOffset Expires);

    /// <param name="ttl">How long a value lives, decided from the value (stream URLs carry their own expiry).</param>
    public Task<T> Get(string key, Func<Task<T>> fetch, Func<T, TimeSpan> ttl)
    {
        var now = time.GetUtcNow();
        if (map.TryGetValue(key, out var hit) && hit.Expires > now) return hit.Task;

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Placeholder expiry until the value is known. Long enough to dedupe concurrent callers.
        var entry = new Entry(tcs.Task, now.AddMinutes(5));
        if (hit is not null ? !map.TryUpdate(key, entry, hit) : !map.TryAdd(key, entry))
            return map.TryGetValue(key, out var raced) ? raced.Task : fetch();

        if (map.Count > maxEntries) Trim(now);
        _ = Run(key, entry, fetch, ttl, tcs);
        return tcs.Task;
    }

    async Task Run(string key, Entry entry, Func<Task<T>> fetch, Func<T, TimeSpan> ttl, TaskCompletionSource<T> tcs)
    {
        try
        {
            var value = await fetch();
            map.TryUpdate(key, entry with { Expires = time.GetUtcNow() + ttl(value) }, entry);
            tcs.SetResult(value);
        }
        catch (Exception e)
        {
            map.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            tcs.SetException(e);
        }
    }

    public void Forget(string key) => map.TryRemove(key, out _);

    public int Count => map.Count;

    void Trim(DateTimeOffset now)
    {
        foreach (var kv in map)
            if (kv.Value.Expires <= now) map.TryRemove(kv);
        // Still too big: drop the entries closest to expiring.
        var extra = map.Count - maxEntries;
        if (extra <= 0) return;
        foreach (var kv in map.OrderBy(kv => kv.Value.Expires).Take(extra).ToList()) map.TryRemove(kv);
    }
}
