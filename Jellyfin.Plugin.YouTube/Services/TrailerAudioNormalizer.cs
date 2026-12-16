using System.Collections.Concurrent;
using System.Diagnostics;
using Jellyfin.Plugin.YouTube.Helpers;
using Jellyfin.Plugin.YouTube.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Services;

/// <summary>
/// Remuxes and loudness-normalizes YouTube trailers (-23 LUFS) into cached seekable MKV files.
/// </summary>
public static class TrailerAudioNormalizer
{
    private const int MaxCachedTrailers = 25;
    private const long MaxTrailerSeconds = 15 * 60;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.Ordinal);
    private static readonly string CacheDir = Path.Combine(Path.GetTempPath(), "yt-trailers");

    public static async Task<string?> EnsureNormalizedTrailerAsync(
        string videoId,
        YouTubeStreamInfoDto info,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // Longer videos are not trailers: the caller streams them instead of downloading them whole.
        if (!ResourceLimits.IsVideoId(videoId) || info.DurationSeconds > MaxTrailerSeconds)
        {
            return null;
        }

        Directory.CreateDirectory(CacheDir);
        var finalPath = Path.Combine(CacheDir, $"{videoId}.mkv");
        if (File.Exists(finalPath) && new FileInfo(finalPath).Length > 10_000)
        {
            return finalPath;
        }

        var gate = Locks.GetOrAdd(videoId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(finalPath) && new FileInfo(finalPath).Length > 10_000)
            {
                return finalPath;
            }

            var candidates = new List<(string VideoUrl, string? AudioUrl)>();
            if (!string.IsNullOrWhiteSpace(info.DirectStreamUrl))
            {
                candidates.Add((info.DirectStreamUrl, info.AudioStreamUrl));
            }

            if (!string.IsNullOrWhiteSpace(info.HlsManifestUrl))
            {
                candidates.Add((info.HlsManifestUrl, null));
            }

            if (candidates.Count == 0)
            {
                return null;
            }

            var lastExit = 0;
            var lastErr = string.Empty;
            foreach (var (inputUrl, audioUrl) in candidates)
            {
                var tmpPath = Path.Combine(CacheDir, $"{videoId}.{Guid.NewGuid():N}.tmp.mkv");
                var args = new List<string>
                {
                    "-y", "-loglevel", "error",
                    "-user_agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36",
                    "-i", inputUrl
                };
                if (!string.IsNullOrWhiteSpace(audioUrl))
                {
                    args.Add("-user_agent");
                    args.Add("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                    args.Add("-i");
                    args.Add(audioUrl);
                    args.AddRange(new[] { "-map", "0:v:0", "-map", "1:a:0" });
                }

                args.AddRange(new[]
                {
                    "-c:v", "copy",
                    "-af", "volume=-9dB",
                    "-c:a", "aac",
                    "-b:a", "128k",
                    "-f", "matroska",
                    tmpPath
                });

                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "ffmpeg",
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };
                foreach (var a in args)
                {
                    proc.StartInfo.ArgumentList.Add(a);
                }

                if (!await ResourceLimits.FfmpegSlots.WaitAsync(ResourceLimits.SlotTimeout, cancellationToken).ConfigureAwait(false))
                {
                    logger.LogWarning("ffmpeg is busy, not normalizing trailer {VideoId}", videoId);
                    return null;
                }

                using var slot = new SlotLease(ResourceLimits.FfmpegSlots);
                proc.Start();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(90));
                var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    ResourceLimits.KillIfRunning(proc);
                    await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    File.Delete(tmpPath);
                    throw;
                }

                if (proc.ExitCode == 0 && File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 10_000)
                {
                    File.Move(tmpPath, finalPath, overwrite: true);
                    PruneCache();
                    return finalPath;
                }

                lastExit = proc.ExitCode;
                lastErr = await stderrTask.ConfigureAwait(false);
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }

            var sanitizedErr = System.Text.RegularExpressions.Regex.Replace(lastErr, @"https://[^\s'""]+", "<url>");
            if (sanitizedErr.Length > 300)
            {
                sanitizedErr = sanitizedErr[..300] + "...";
            }

            logger.LogWarning("Trailer loudnorm ffmpeg failed for {VideoId} (exit={Code}): {Err}", videoId, lastExit, sanitizedErr);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Trailer normalization error for {VideoId}", videoId);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private static void PruneCache()
    {
        try
        {
            var files = new DirectoryInfo(CacheDir)
                .GetFiles("*.mkv")
                .Where(f => !f.Name.EndsWith(".tmp.mkv", StringComparison.Ordinal))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxCachedTrailers)
                .ToList();
            foreach (var f in files)
            {
                f.Delete();
            }
        }
        catch (Exception)
        {
            // Best-effort cache pruning
        }
    }
}
