using System;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;

namespace Shoko.Plugin.ReleaseExporter;

/// <summary>
/// Exports the release of every video next to its files. No trigger by
/// default; run it by hand, or give it a schedule.
/// </summary>
/// <param name="exporter">The exporter.</param>
public class ExportReleasesAction(ReleaseExporter exporter) : IScheduledAction
{
    /// <inheritdoc />
    public string Name => "Export Releases";

    /// <inheritdoc />
    public string? Description => "Writes the release of every video next to each of its files, leaving files that already hold it alone.";

    /// <inheritdoc />
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc />
    public Task<ActionValidationResult?> Validate(CancellationToken token)
        => Task.FromResult(exporter.GetBulkOperationRefusal() is { } reason ? new ActionValidationResult(reason) : null);

    /// <inheritdoc />
    public Task Execute(IProgress<decimal> progress, CancellationToken token)
        => Task.Run(() => exporter.ExportAll(progress, token), token);
}
