using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.YouTube.Helpers;

/// <summary>
/// Releases an already acquired semaphore slot on dispose.
/// </summary>
internal readonly struct SlotLease(SemaphoreSlim slots) : IDisposable
{
    public void Dispose() => slots.Release();
}

/// <summary>
/// Caps on the resources a single request can make the server spend.
/// </summary>
internal static partial class ResourceLimits
{
    public const int MaxCacheEntries = 1000;

    public static readonly TimeSpan SlotTimeout = TimeSpan.FromSeconds(30);

    public static readonly SemaphoreSlim YtDlpSlots = new(4, 4);

    public static readonly SemaphoreSlim FfmpegSlots = new(2, 2);

    public static bool IsVideoId(string? id) => id != null && VideoIdRegex().IsMatch(id);

    public static bool IsPlaylistId(string? id) => id != null && PlaylistIdRegex().IsMatch(id);

    // shortcut: a full cache is emptied rather than evicted entry by entry; use an LRU if hit rates suffer.
    public static void SetBounded<TKey, TValue>(this ConcurrentDictionary<TKey, TValue> cache, TKey key, TValue value)
        where TKey : notnull
    {
        if (cache.Count >= MaxCacheEntries && !cache.ContainsKey(key))
        {
            cache.Clear();
        }

        cache[key] = value;
    }

    public static void KillIfRunning(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceWarning("YouTube plugin: cannot kill process: {0}", ex.Message);
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{11}\z")]
    private static partial Regex VideoIdRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{2,100}\z")]
    private static partial Regex PlaylistIdRegex();
}
