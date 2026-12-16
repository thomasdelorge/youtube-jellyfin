using Jellyfin.Plugin.YouTube.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.ScheduledTasks;

/// <summary>
/// Manual cleanup task to remove bulk .strm and .nfo files from StrmLibraryPath (/data/youtube)
/// and YouTubeMusicLibraryPath (/data/youtube-music) after switching to Virtual Mode.
/// </summary>
public sealed class PruneYouTubeStrmTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly IDirectoryService? _directoryService;
    private readonly ILogger<PruneYouTubeStrmTask> _logger;

    public PruneYouTubeStrmTask(ILibraryManager libraryManager, ILogger<PruneYouTubeStrmTask> logger, IDirectoryService? directoryService = null)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _directoryService = directoryService;
    }

    public string Name => "Prune Legacy YouTube .strm & .nfo Files";
    public string Key => "PruneYouTubeStrmTask";
    public string Description => "Deletes bulk YouTube and YouTube Music .strm/.nfo files after switching to Virtual Mode.";
    public string Category => "YouTube";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var removed = 0;

        foreach (var root in new[] { config.StrmLibraryPath, config.YouTubeMusicLibraryPath })
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;

            foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                    removed++;
                }
            }
        }

        _logger.LogInformation("Pruned {Count} legacy YouTube .strm/.nfo files", removed);
        if (removed > 0)
        {
            await SyncYouTubeStrmTask.QueueTargetedRefreshAsync(_libraryManager, _directoryService, _logger, new[] { config.StrmLibraryPath, config.YouTubeMusicLibraryPath }, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);
    }
}
