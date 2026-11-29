using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonGuard.Services;

/// <summary>
/// Hosted service that subscribes to ILibraryManager events and processes them through a bounded queue.
/// </summary>
public sealed class PersonGuardHostedService : IHostedService, IDisposable
{
    private const int EventQueueCapacity = 4096;

    private readonly ILibraryManager _libraryManager;
    private readonly PersonGuardEngine _engine;
    private readonly ILogger<PersonGuardHostedService> _logger;
    private readonly Channel<(Guid ItemId, bool IsPerson)> _channel =
        Channel.CreateBounded<(Guid, bool)>(new BoundedChannelOptions(EventQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    private CancellationTokenSource? _cts;
    private Task? _workerTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="PersonGuardHostedService"/> class.
    /// </summary>
    public PersonGuardHostedService(
        ILibraryManager libraryManager,
        PersonGuardEngine engine,
        ILogger<PersonGuardHostedService> logger)
    {
        _libraryManager = libraryManager;
        _engine = engine;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _workerTask = ProcessEventsAsync(_cts.Token);

        _libraryManager.ItemAdded += OnItemChanged;
        _libraryManager.ItemUpdated += OnItemChanged;
        _logger.LogInformation("PersonGuard real-time metadata guard started.");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemChanged;
        _libraryManager.ItemUpdated -= OnItemChanged;
        _channel.Writer.TryComplete();

        if (_cts != null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        if (_workerTask != null)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await _workerTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts?.Dispose();
        _cts = null;
        _logger.LogInformation("PersonGuard real-time metadata guard stopped.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _cts?.Dispose();
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Person person)
        {
            if (_engine.ShouldHandlePersonEvents())
            {
                _channel.Writer.TryWrite((person.Id, true));
            }

            return;
        }

        if (e.Item is BaseItem item &&
            item.GetBaseItemKind() is BaseItemKind.Movie or BaseItemKind.Episode or BaseItemKind.Video or BaseItemKind.Series &&
            _engine.ShouldHandleMediaRemapEvents())
        {
            _channel.Writer.TryWrite((item.Id, false));
        }
    }

    private async Task ProcessEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var (itemId, isPerson) in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    if (isPerson)
                    {
                        await _engine.HandlePersonEventByIdAsync(itemId, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _engine.RemapItemPeopleByIdAsync(itemId, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing {Kind} event for Item {ItemId}", isPerson ? "Person" : "Media", itemId);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
