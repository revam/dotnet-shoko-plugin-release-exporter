using System;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;

namespace Shoko.Plugin.ReleaseExporter;

/// <summary>
/// Deletes every exported release file. No trigger by default; run it by
/// hand, or give it a schedule.
/// </summary>
/// <param name="exporter">The exporter.</param>
public class PurgeReleasesAction(ReleaseExporter exporter) : IScheduledAction
{
    /// <inheritdoc />
    public string Name => "Purge Exported Releases";

    /// <inheritdoc />
    public string? Description => "Deletes the release file next to each video file, and the folders that leaves empty.";

    /// <inheritdoc />
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc />
    public bool RequiresConfirmation => true;

    /// <inheritdoc />
    public string? ConfirmationMessage => "This deletes every exported release file. The releases stored in Shoko are kept.";

    /// <inheritdoc />
    public Task<ActionValidationResult?> Validate(CancellationToken token)
        => Task.FromResult(exporter.GetBulkOperationRefusal() is { } reason ? new ActionValidationResult(reason) : null);

    /// <inheritdoc />
    public Task Execute(IProgress<decimal> progress, CancellationToken token)
        => Task.Run(() => exporter.PurgeAll(progress, token), token);
}
