using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Release;
using Shoko.Abstractions.Video.Services;

namespace Shoko.Plugin.ReleaseExporter;

/// <summary>
/// Responsible for exporting releases to the file system and moving or deleting the releases when the video files are moved or deleted, or when the release for the video is deleted.
/// </summary>
public class ReleaseExporter : IHostedService
{
    private readonly ILogger<ReleaseExporter> _logger;

    private readonly IApplicationPaths _applicationPaths;

    private readonly IVideoReleaseService _videoReleaseService;

    private readonly IVideoService _videoService;

    private readonly ConfigurationProvider<Configuration> _configProvider;

    private int _isRunningBulkOperation;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReleaseExporter"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="videoReleaseService">The video release service.</param>
    /// <param name="videoService">The video service.</param>
    /// <param name="configProvider">The configuration provider.</param>
    public ReleaseExporter(ILogger<ReleaseExporter> logger, IApplicationPaths applicationPaths, IVideoReleaseService videoReleaseService, IVideoService videoService, ConfigurationProvider<Configuration> configProvider)
    {
        _logger = logger;
        _applicationPaths = applicationPaths;
        _videoReleaseService = videoReleaseService;
        _videoService = videoService;
        _configProvider = configProvider;
    }

    /// <summary>
    /// Disposing of the service.
    /// </summary>
    ~ReleaseExporter()
    {
        _videoReleaseService.ReleaseSaved -= OnVideoReleaseSaved;
        _videoReleaseService.ReleaseDeleted -= OnVideoReleaseDeleted;
        _videoService.VideoFileDeleted -= OnVideoDeleted;
        _videoService.VideoFileRelocated -= OnVideoRelocated;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _videoReleaseService.ReleaseSaved += OnVideoReleaseSaved;
        _videoReleaseService.ReleaseDeleted += OnVideoReleaseDeleted;
        _videoService.VideoFileDeleted += OnVideoDeleted;
        _videoService.VideoFileRelocated += OnVideoRelocated;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _videoReleaseService.ReleaseSaved -= OnVideoReleaseSaved;
        _videoReleaseService.ReleaseDeleted -= OnVideoReleaseDeleted;
        _videoService.VideoFileDeleted -= OnVideoDeleted;
        _videoService.VideoFileRelocated -= OnVideoRelocated;
        return Task.CompletedTask;
    }

    private void OnVideoReleaseSaved(object? sender, VideoReleaseSavedEventArgs eventArgs)
    {
        var config = _configProvider.Load();
        if (!config.IsExporterEnabled)
            return;

        if (eventArgs.Video.Files is not { Count: > 0 } locations)
            return;
        var releaseLocations = locations.SelectMany(l => config.GetReleaseFilePaths(_applicationPaths, l.ManagedFolder, eventArgs.Video, l.RelativePath)).ToHashSet();
        var releaseInfo = JsonConvert.SerializeObject(new ReleaseInfoWithProvider(eventArgs.ReleaseInfo));
        foreach (var releasePath in releaseLocations)
        {
            try
            {
                if (File.Exists(releasePath))
                {
                    var textData = File.ReadAllText(releasePath);
                    if (string.Equals(textData, releaseInfo, StringComparison.Ordinal))
                    {
                        _logger.LogInformation("Release info for {VideoID} already exists at {Path}", eventArgs.Video.LocalID, releasePath);
                        continue;
                    }
                }

                var releaseDirectory = Path.GetDirectoryName(releasePath);
                if (!string.IsNullOrEmpty(releaseDirectory) && !Directory.Exists(releaseDirectory))
                    Directory.CreateDirectory(releaseDirectory);

                _logger.LogInformation("Saving release info for {VideoID} at {Path}", eventArgs.Video.LocalID, releasePath);
                File.WriteAllText(releasePath, releaseInfo);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Encountered an error saving release file: {ReleasePath}", releasePath);
            }
        }
    }

    private void OnVideoReleaseDeleted(object? sender, VideoReleaseDeletedEventArgs eventArgs)
    {
        var config = _configProvider.Load();
        if (!config.IsExporterEnabled)
            return;

        if (!config.DeletePhysicalReleaseFiles)
            return;

        if (eventArgs.Video?.Files is not { Count: > 0 } locations)
            return;

        var stops = new HashSet<string>([
            _applicationPaths.DataPath,
            .. _videoService.GetAllManagedFolders().Select(m => m.Path)
        ]);
        var releaseLocations = locations.SelectMany(l => config.GetReleaseFilePaths(_applicationPaths, l.ManagedFolder, eventArgs.Video, l.RelativePath)).ToHashSet();
        foreach (var releasePath in releaseLocations)
        {
            try
            {
                if (!File.Exists(releasePath))
                    continue;

                _logger.LogInformation("Deleting release info for {VideoID} at {Path}", eventArgs.Video.LocalID, releasePath);
                File.Delete(releasePath);

                var releaseDirectory = Path.GetDirectoryName(releasePath);
                while (!string.IsNullOrEmpty(releaseDirectory) && !stops.Contains(releaseDirectory) && Directory.Exists(releaseDirectory) && !Directory.EnumerateFileSystemEntries(releaseDirectory).Any())
                {
                    Directory.Delete(releaseDirectory);
                    releaseDirectory = Path.GetDirectoryName(releaseDirectory);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Encountered an error deleting release file: {ReleasePath}", releasePath);
            }
        }
    }

    private void OnVideoRelocated(object? sender, VideoFileRelocatedEventArgs eventArgs)
    {
        var config = _configProvider.Load();
        if (!config.IsExporterEnabled || !config.IsRelocationEnabled)
            return;

        var otherLocations = eventArgs.Video.Files
            .ExceptBy([eventArgs.File.ID], l => l.ID)
            .SelectMany(l => config.GetReleaseFilePaths(_applicationPaths, l.ManagedFolder, eventArgs.Video, l.RelativePath))
            .ToHashSet();
        var oldReleasePaths = otherLocations.Concat(config.GetReleaseFilePaths(_applicationPaths, eventArgs.PreviousManagedFolder, eventArgs.Video, eventArgs.PreviousRelativePath)).ToHashSet();
        var newReleasePaths = otherLocations.Concat(config.GetReleaseFilePaths(_applicationPaths, eventArgs.File.ManagedFolder, eventArgs.Video, eventArgs.File.RelativePath)).ToHashSet();
        var removedPaths = oldReleasePaths.Except(newReleasePaths).ToList();
        var addedPaths = newReleasePaths.Except(oldReleasePaths).ToList();
        var overlapPaths = oldReleasePaths.Intersect(newReleasePaths).ToList();

        var releaseInfo = (string?)null;
        if (eventArgs.Video.ReleaseInfo is { } r)
        {
            _logger.LogTrace("Found release info in database. (Video={VideoID})", eventArgs.Video.LocalID);
            releaseInfo = JsonConvert.SerializeObject(new ReleaseInfoWithProvider(r));
        }
        else
        {
            var lastUpdated = (DateTime?)null;
            foreach (var releasePath in overlapPaths.Concat(removedPaths))
            {
                try
                {
                    if (!File.Exists(releasePath))
                        continue;

                    if (lastUpdated is null || (File.GetLastWriteTime(releasePath) > lastUpdated))
                    {
                        var newReleaseInfo = File.ReadAllText(releasePath);
                        if (!string.IsNullOrEmpty(newReleaseInfo))
                        {
                            if (lastUpdated is null)
                                _logger.LogTrace("Found release info at {Path}. (Video={VideoID})", releasePath, eventArgs.Video.LocalID);
                            else
                                _logger.LogTrace("Found newer release info at {Path}. (Video={VideoID})", releasePath, eventArgs.Video.LocalID);

                            lastUpdated = File.GetLastWriteTime(releasePath);
                            releaseInfo = newReleaseInfo;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Encountered an error reading release file: {ReleasePath} (Video={VideoID})", releasePath, eventArgs.Video.LocalID);
                }
            }
        }

        var stops = new HashSet<string>([
            _applicationPaths.DataPath,
            .. _videoService.GetAllManagedFolders().Select(m => m.Path)
        ]);
        foreach (var releasePath in removedPaths)
        {
            try
            {
                if (!File.Exists(releasePath))
                    continue;

                _logger.LogInformation("Deleting release info for {VideoID} at {Path}", eventArgs.Video.LocalID, releasePath);
                File.Delete(releasePath);

                var releaseDirectory = Path.GetDirectoryName(releasePath);
                while (!string.IsNullOrEmpty(releaseDirectory) && !stops.Contains(releaseDirectory) && Directory.Exists(releaseDirectory) && !Directory.EnumerateFileSystemEntries(releaseDirectory).Any())
                {
                    Directory.Delete(releaseDirectory);
                    releaseDirectory = Path.GetDirectoryName(releaseDirectory);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Encountered an error deleting release file: {ReleasePath}", releasePath);
            }
        }

        foreach (var releasePath in overlapPaths.Concat(addedPaths))
        {
            if (string.IsNullOrEmpty(releaseInfo))
                continue;

            try
            {
                if (File.Exists(releasePath))
                {
                    var textData = File.ReadAllText(releasePath);
                    if (string.Equals(textData, releaseInfo, StringComparison.Ordinal))
                    {
                        _logger.LogInformation("Release info for {VideoID} already exists at {Path}", eventArgs.Video.LocalID, releasePath);
                        continue;
                    }
                }

                var releaseDirectory = Path.GetDirectoryName(releasePath);
                if (!string.IsNullOrEmpty(releaseDirectory) && !Directory.Exists(releaseDirectory))
                    Directory.CreateDirectory(releaseDirectory);

                _logger.LogInformation("Saving release info for {VideoID} at {Path}", eventArgs.Video.LocalID, releasePath);
                File.WriteAllText(releasePath, releaseInfo);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Encountered an error saving release file: {ReleasePath}", releasePath);
            }
        }
    }

    private void OnVideoDeleted(object? sender, VideoFileEventArgs eventArgs)
    {
        var config = _configProvider.Load();
        if (!config.IsRelocationEnabled)
            return;

        var pathsToKeep = eventArgs.Video.Files
            .ExceptBy([eventArgs.File.ID], l => l.ID)
            .SelectMany(l => config.GetReleaseFilePaths(_applicationPaths, l.ManagedFolder, eventArgs.Video, l.RelativePath))
            .ToHashSet();
        var pathsToRemove = config.GetReleaseFilePaths(_applicationPaths, eventArgs.File.ManagedFolder, eventArgs.Video, eventArgs.File.RelativePath)
            .Except(pathsToKeep)
            .ToList();

        _logger.LogInformation(
            "Found {Count} release files to remove for video file at {Path} (Video={VideoID},ManagedFolder={ManagedFolder},RelativePath={RelativePath})",
            pathsToRemove.Count,
            eventArgs.File.Path,
            eventArgs.Video.LocalID,
            eventArgs.File.ManagedFolder,
            eventArgs.File.RelativePath
        );
        var stops = new HashSet<string>([
            _applicationPaths.DataPath,
            .. _videoService.GetAllManagedFolders().Select(m => m.Path)
        ]);
        foreach (var releasePath in pathsToRemove)
        {
            try
            {
                if (!File.Exists(releasePath))
                    continue;

                _logger.LogInformation("Deleting release info for {VideoID} at {Path}", eventArgs.Video.LocalID, releasePath);
                File.Delete(releasePath);

                var releaseDirectory = Path.GetDirectoryName(releasePath);
                while (!string.IsNullOrEmpty(releaseDirectory) && !stops.Contains(releaseDirectory) && Directory.Exists(releaseDirectory) && !Directory.EnumerateFileSystemEntries(releaseDirectory).Any())
                {
                    Directory.Delete(releaseDirectory);
                    releaseDirectory = Path.GetDirectoryName(releaseDirectory);
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Encountered an error deleting release file: {ReleasePath}", releasePath);
            }
        }
    }

    /// <summary>
    /// Why a bulk export or purge cannot start now, or <c>null</c> when it can.
    /// </summary>
    internal string? GetBulkOperationRefusal()
    {
        if (!_configProvider.Load().IsExporterEnabled)
            return "Exporting is disabled.";

        return Volatile.Read(ref _isRunningBulkOperation) switch
        {
            1 => "An export is already running.",
            2 => "A purge is already running.",
            _ => null,
        };
    }

    /// <summary>
    /// Exports the release of every video with one next to each of its files,
    /// leaving files that already hold the same release alone.
    /// </summary>
    /// <param name="progress">The share of the videos done, from 0 to 100.</param>
    /// <param name="token">Stops the export between two videos.</param>
    /// <exception cref="InvalidOperationException">Exporting is disabled, or another bulk operation is running.</exception>
    internal void ExportAll(IProgress<decimal> progress, CancellationToken token)
    {
        BeginBulkOperation(1);
        try
        {
            _logger.LogInformation("Started exporting release info for all videos.");
            var config = _configProvider.Load();
            var totalExported = 0;
            var totalSkipped = 0;
            var totalErrored = 0;
            var totalReadOnly = 0;
            var videos = _videoService.GetAllVideos().ToList();
            for (var index = 0; index < videos.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                progress.Report(index * 100m / videos.Count);
                var video = videos[index];
                if (video.ReleaseInfo is not { } releaseInfo)
                    continue;

                if (video.Files is not { Count: > 0 } locations)
                    continue;

                var releaseLocations = locations.SelectMany(l => config.GetReleaseFilePaths(_applicationPaths, l.ManagedFolder, video, l.RelativePath)).ToHashSet();
                var serializedReleaseInfo = JsonConvert.SerializeObject(new ReleaseInfoWithProvider(releaseInfo));
                foreach (var releasePath in releaseLocations)
                {
                    try
                    {
                        if (File.Exists(releasePath))
                        {
                            var textData = File.ReadAllText(releasePath);
                            if (string.Equals(textData, serializedReleaseInfo, StringComparison.Ordinal))
                            {
                                _logger.LogTrace("Release info for {VideoID} already exists at {Path}", video.LocalID, releasePath);
                                totalSkipped++;
                                continue;
                            }
                        }

                        var releaseDirectory = Path.GetDirectoryName(releasePath);
                        if (!string.IsNullOrEmpty(releaseDirectory) && !Directory.Exists(releaseDirectory))
                            Directory.CreateDirectory(releaseDirectory);

                        File.WriteAllText(releasePath, serializedReleaseInfo);
                        _logger.LogInformation("Saved release info for {VideoID} at {Path}", video.LocalID, releasePath);
                        totalExported++;
                    }
                    catch (IOException ex) when (ex.Message.StartsWith("Read-only file system", StringComparison.InvariantCultureIgnoreCase))
                    {
                        // Abort if this is a full or partial read-only file system.
                        if (totalReadOnly >= 50 && totalErrored == 0 && totalSkipped == 0)
                        {
                            _logger.LogWarning("Failed to save release files due to read-only file system.");
                            return;
                        }

                        totalReadOnly++;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Encountered an unexpected error saving release file: {ReleasePath}", releasePath);
                        totalErrored++;
                    }
                }
            }

            progress.Report(100);
            _logger.LogInformation("Export all completed. Exported: {Exported}, Skipped: {Skipped}, Errored: {Errored}, Read-Only Warnings: {ReadOnly}", totalExported, totalSkipped, totalErrored, totalReadOnly);
        }
        finally
        {
            Interlocked.Exchange(ref _isRunningBulkOperation, 0);
        }
    }

    /// <summary>
    /// Deletes every exported release file, and the folders it leaves empty up
    /// to the managed folder or the data folder.
    /// </summary>
    /// <param name="progress">The share of the videos done, from 0 to 100.</param>
    /// <param name="token">Stops the purge between two videos.</param>
    /// <exception cref="InvalidOperationException">Exporting is disabled, or another bulk operation is running.</exception>
    internal void PurgeAll(IProgress<decimal> progress, CancellationToken token)
    {
        BeginBulkOperation(2);
        try
        {
            _logger.LogInformation("Started purging release info for all videos.");
            var config = _configProvider.Load();
            var totalDeleted = 0;
            var totalSkipped = 0;
            var totalErrored = 0;
            var stops = new HashSet<string>([
                _applicationPaths.DataPath,
                .. _videoService.GetAllManagedFolders().Select(m => m.Path)
            ]);
            var videos = _videoService.GetAllVideos().ToList();
            for (var index = 0; index < videos.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                progress.Report(index * 100m / videos.Count);
                var video = videos[index];
                if (video.Files is not { Count: > 0 } locations)
                    continue;

                var releaseLocations = locations.SelectMany(l => config.GetReleaseFilePaths(_applicationPaths, l.ManagedFolder, video, l.RelativePath)).ToHashSet();
                foreach (var releasePath in releaseLocations)
                {
                    try
                    {
                        if (!File.Exists(releasePath))
                        {
                            totalSkipped++;
                            continue;
                        }

                        File.Delete(releasePath);
                        _logger.LogInformation("Deleted release info for {VideoID} at {Path}", video.LocalID, releasePath);
                        totalDeleted++;

                        var releaseDirectory = Path.GetDirectoryName(releasePath);
                        while (!string.IsNullOrEmpty(releaseDirectory) && !stops.Contains(releaseDirectory) && Directory.Exists(releaseDirectory) && !Directory.EnumerateFileSystemEntries(releaseDirectory).Any())
                        {
                            Directory.Delete(releaseDirectory);
                            releaseDirectory = Path.GetDirectoryName(releaseDirectory);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Encountered an unexpected error deleting release file: {ReleasePath}", releasePath);
                        totalErrored++;
                    }
                }
            }

            progress.Report(100);
            _logger.LogInformation("Purge all completed. Deleted: {Deleted}, Skipped: {Skipped}, Errored: {Errored}", totalDeleted, totalSkipped, totalErrored);
        }
        finally
        {
            Interlocked.Exchange(ref _isRunningBulkOperation, 0);
        }
    }

    /// <summary>
    /// Marks a bulk operation as running, one at a time.
    /// </summary>
    /// <param name="kind">1 for an export, 2 for a purge.</param>
    /// <exception cref="InvalidOperationException">Exporting is disabled, or another bulk operation is running.</exception>
    private void BeginBulkOperation(int kind)
    {
        if (!_configProvider.Load().IsExporterEnabled)
            throw new InvalidOperationException("Exporting is disabled.");

        var running = Interlocked.CompareExchange(ref _isRunningBulkOperation, kind, 0);
        if (running is not 0)
            throw new InvalidOperationException(running is 1 ? "An export is already running." : "A purge is already running.");
    }
}
