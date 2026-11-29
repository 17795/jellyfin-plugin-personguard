using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonGuard.Services;

/// <summary>
/// Scheduled task to scan and protect all Person entities against metadata overwrites.
/// </summary>
public class PersonGuardTask : IScheduledTask
{
    private readonly PersonGuardEngine _engine;
    private readonly ILogger<PersonGuardTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PersonGuardTask"/> class.
    /// </summary>
    public PersonGuardTask(PersonGuardEngine engine, ILogger<PersonGuardTask> logger)
    {
        _engine = engine;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "PersonGuard: Protect & Repair Person Metadata";

    /// <inheritdoc />
    public string Key => "PersonGuardTask";

    /// <inheritdoc />
    public string Description => "Scans protected Persons, restores original names from folder names if overwritten, and locks MetadataField.Name.";

    /// <inheritdoc />
    public string Category => "Library";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting PersonGuard scheduled task...");
        var updated = await _engine.RunScheduledGuardAsync(progress, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("PersonGuard scheduled task finished. Updated {Count} Person(s).", updated);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(12).Ticks
            }
        ];
    }
}
