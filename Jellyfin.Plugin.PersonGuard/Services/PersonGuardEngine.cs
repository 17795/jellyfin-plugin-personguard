using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.PersonGuard.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonGuard.Services;

/// <summary>
/// Core engine for PersonGuard: protection checks, mismatch scanning, repair, and actor merging.
/// </summary>
public class PersonGuardEngine : IDisposable
{
    private const int LockStripeCount = 256;
    private const int MaxCooldownCacheEntries = 1024;
    private static readonly TimeSpan ReentrancyCooldown = TimeSpan.FromSeconds(5);

    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem _fileSystem;
    private readonly IPersonGuardConfigProvider _configProvider;
    private readonly ILogger<PersonGuardEngine> _logger;
    private readonly ConcurrentDictionary<Guid, DateTime> _recentlyUpdated = new();
    private readonly SemaphoreSlim[] _lockStripes = Enumerable.Range(0, LockStripeCount)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="PersonGuardEngine"/> class.
    /// </summary>
    public PersonGuardEngine(
        ILibraryManager libraryManager,
        IFileSystem fileSystem,
        IPersonGuardConfigProvider configProvider,
        ILogger<PersonGuardEngine> logger)
    {
        _libraryManager = libraryManager;
        _fileSystem = fileSystem;
        _configProvider = configProvider;
        _logger = logger;
    }

    /// <summary>
    /// Returns whether real-time Person protection events should be processed.
    /// </summary>
    public bool ShouldHandlePersonEvents() => _configProvider.GetConfiguration().EnableAutoGuard;

    /// <summary>
    /// Returns whether real-time media People remapping events should be processed.
    /// </summary>
    public bool ShouldHandleMediaRemapEvents() =>
        _configProvider.GetConfiguration().AutoRemapOnImport &&
        _configProvider.HasMergeRemapRules();

    /// <summary>
    /// Handles a Person add/update event from ILibraryManager.
    /// </summary>
    public Task HandlePersonEventAsync(Person person, CancellationToken cancellationToken) =>
        HandlePersonEventByIdAsync(person.Id, cancellationToken);

    /// <summary>
    /// Handles a Person add/update event by Person ID under a striped lock.
    /// </summary>
    public async Task HandlePersonEventByIdAsync(Guid personId, CancellationToken cancellationToken)
    {
        var config = _configProvider.GetConfiguration();
        if (!config.EnableAutoGuard)
        {
            return;
        }

        var gate = GetLockForItem(personId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsInCooldown(personId))
            {
                return;
            }

            if (_libraryManager.GetItemById(personId) is not Person latestPerson)
            {
                return;
            }

            if (!IsProtectedPerson(latestPerson, config))
            {
                return;
            }

            await GuardPersonInternalAsync(
                latestPerson,
                config,
                _configProvider.GetNameMappingRulesSnapshot(),
                forceLock: config.AutoLockProtectedPersons,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Checks whether a Person is protected by ProviderIds or associated media path prefixes.
    /// </summary>
    public bool IsProtectedPerson(Person person, PluginConfiguration? config = null)
    {
        config ??= _configProvider.GetConfiguration();

        if (HasProtectedProvider(person, config))
        {
            return true;
        }

        var prefixes = GetNormalizedPrefixes(config);
        if (prefixes.Length == 0)
        {
            return false;
        }

        var linkedItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            PersonIds = [person.Id],
            Recursive = true
        });

        return linkedItems.Any(item => MatchesAnyPrefix(item.Path, prefixes));
    }

    /// <summary>
    /// Applies persistent MergeRemapRules to a non-Person media item's People list.
    /// </summary>
    public Task<bool> RemapItemPeopleAsync(BaseItem item, CancellationToken cancellationToken) =>
        RemapItemPeopleByIdAsync(item.Id, cancellationToken);

    /// <summary>
    /// Applies persistent MergeRemapRules to a non-Person media item by ID under a striped lock.
    /// </summary>
    public async Task<bool> RemapItemPeopleByIdAsync(Guid itemId, CancellationToken cancellationToken)
    {
        var config = _configProvider.GetConfiguration();
        var rules = _configProvider.GetMergeRemapRulesSnapshot();
        if (!config.AutoRemapOnImport || rules.Count == 0)
        {
            return false;
        }

        HashSet<string>? remappedSources = null;
        var gate = GetLockForItem(itemId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsInCooldown(itemId))
            {
                return false;
            }

            var latestItem = _libraryManager.GetItemById(itemId);
            if (latestItem == null)
            {
                return false;
            }

            var people = _libraryManager.GetPeople(latestItem);
            if (people.Count == 0 || !TryRemapPeopleList(people, rules, out var updatedPeople, out var triggeredSources))
            {
                return false;
            }

            MarkRecentlyUpdated(latestItem.Id);
            await _libraryManager.UpdatePeopleAsync(latestItem, updatedPeople, cancellationToken).ConfigureAwait(false);
            await SaveItemToRepositoryAsync(latestItem, cancellationToken).ConfigureAwait(false);
            MarkRecentlyUpdated(latestItem.Id);

            remappedSources = triggeredSources;
            _logger.LogInformation("PersonGuard remapped People on item {ItemName} ({ItemId})", latestItem.Name, latestItem.Id);
        }
        finally
        {
            gate.Release();
        }

        if (remappedSources == null)
        {
            return false;
        }

        if (config.DeleteEmptyRemappedSources)
        {
            var targetSet = new HashSet<string>(
                rules
                    .Where(r => !string.IsNullOrWhiteSpace(r.TargetName))
                    .Select(r => r.TargetName.Trim().Normalize(NormalizationForm.FormC)),
                StringComparer.OrdinalIgnoreCase);

            foreach (var sourceName in remappedSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (targetSet.Contains(sourceName))
                {
                    continue;
                }

                await TryDeleteEmptySourcePersonAsync(sourceName, cancellationToken).ConfigureAwait(false);
            }
        }

        return true;
    }

    /// <summary>
    /// Scans all Person entities for name/folder mismatches or entity mapping rule matches.
    /// </summary>
    public List<PersonMismatchDto> ScanMismatches(CancellationToken cancellationToken = default)
    {
        var config = _configProvider.GetConfiguration();
        var nameRules = _configProvider.GetNameMappingRulesSnapshot();
        var prefixes = GetNormalizedPrefixes(config);

        var persons = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Person],
            Recursive = true
        }).OfType<Person>().ToList();

        var existingPersonNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in persons)
        {
            if (!string.IsNullOrWhiteSpace(p.Name))
            {
                existingPersonNames.Add(p.Name.Normalize(NormalizationForm.FormC));
            }
        }

        var results = new List<PersonMismatchDto>();

        foreach (var person in persons)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var folderName = PersonNameMatcher.ExtractFolderName(person.Path);
            var ruleTarget = PersonNameMatcher.FindRuleTargetName(person.Name, folderName, nameRules);
            var normName = person.Name?.Normalize(NormalizationForm.FormC) ?? string.Empty;

            var isMismatch = ruleTarget != null
                ? !string.Equals(normName, ruleTarget, StringComparison.Ordinal)
                : PersonNameMatcher.IsSubstantialMismatch(person.Name, folderName, _fileSystem.GetValidFilename);

            if (!isMismatch)
            {
                continue;
            }

            var linkedItems = _libraryManager.GetItemList(new InternalItemsQuery
            {
                PersonIds = [person.Id],
                Recursive = true
            });

            IReadOnlyList<BaseItem> folderLinkedItems = [];
            if (!string.IsNullOrEmpty(folderName) && !existingPersonNames.Contains(folderName))
            {
                folderLinkedItems = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    Person = folderName,
                    IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video, BaseItemKind.Series],
                    Recursive = true
                });
            }

            var isProtected = HasProtectedProvider(person, config) ||
                              (prefixes.Length > 0 &&
                               (linkedItems.Any(i => MatchesAnyPrefix(i.Path, prefixes)) ||
                                folderLinkedItems.Any(i => MatchesAnyPrefix(i.Path, prefixes))));

            var isLocked = person.LockedFields?.Contains(MetadataField.Name) == true;
            var suggestedName = ruleTarget ?? folderName;

            results.Add(new PersonMismatchDto
            {
                Id = person.Id,
                CurrentName = person.Name ?? string.Empty,
                FolderName = folderName,
                SuggestedName = suggestedName,
                Path = person.Path ?? string.Empty,
                IsLocked = isLocked,
                IsProtected = isProtected,
                Providers = person.ProviderIds?.Keys.ToArray() ?? [],
                AffectedItemCount = linkedItems.Count,
                UnlinkedFolderItemCount = folderLinkedItems.Count
            });
        }

        return results
            .OrderByDescending(r => r.IsProtected)
            .ThenBy(r => r.CurrentName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Scans media items for actor names that do not have a matching Person entity in BaseItems.
    /// </summary>
    public List<UnlinkedActorDto> ScanUnlinkedActors(CancellationToken cancellationToken = default)
    {
        var persons = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Person],
            Recursive = true
        }).OfType<Person>();

        var existingPersonNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in persons)
        {
            if (!string.IsNullOrWhiteSpace(p.Name))
            {
                existingPersonNames.Add(p.Name.Normalize(NormalizationForm.FormC));
            }
        }

        var mediaItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video, BaseItemKind.Series],
            Recursive = true
        });

        var missingMap = new Dictionary<string, (int Count, List<string> Samples)>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in mediaItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var people = _libraryManager.GetPeople(item);
            if (people.Count == 0)
            {
                continue;
            }

            var seenInItem = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var personInfo in people)
            {
                if (string.IsNullOrWhiteSpace(personInfo.Name))
                {
                    continue;
                }

                var normName = personInfo.Name.Normalize(NormalizationForm.FormC);
                if (existingPersonNames.Contains(normName) || !seenInItem.Add(normName))
                {
                    continue;
                }

                if (!missingMap.TryGetValue(normName, out var entry))
                {
                    entry = (0, new List<string>());
                }

                entry.Count++;
                if (entry.Samples.Count < 5 && !string.IsNullOrEmpty(item.Name))
                {
                    entry.Samples.Add(item.Name);
                }

                missingMap[normName] = entry;
            }
        }

        return missingMap
            .Select(kvp => new UnlinkedActorDto
            {
                ActorName = kvp.Key,
                ItemCount = kvp.Value.Count,
                SampleItems = kvp.Value.Samples
            })
            .OrderByDescending(x => x.ItemCount)
            .ThenBy(x => x.ActorName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Repairs a single Person by restoring its Name and locking MetadataField.Name.
    /// </summary>
    public async Task<RepairPersonResultDto> RepairPersonAsync(Guid personId, string? targetName, CancellationToken cancellationToken)
    {
        var gate = GetLockForItem(personId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_libraryManager.GetItemById(personId) is not Person person)
            {
                return new RepairPersonResultDto
                {
                    Repaired = false,
                    Status = nameof(RepairStatus.NotFound),
                    Message = $"Person entity '{personId}' was not found."
                };
            }

            var folderName = PersonNameMatcher.ExtractFolderName(person.Path);
            var hasExplicitTarget = !string.IsNullOrWhiteSpace(targetName);
            string? resolvedName;
            bool isExplicitOrRule;

            if (hasExplicitTarget)
            {
                resolvedName = targetName!.Trim().Normalize(NormalizationForm.FormC);
                isExplicitOrRule = true;
            }
            else
            {
                var ruleTarget = PersonNameMatcher.FindRuleTargetName(
                    person.Name,
                    folderName,
                    _configProvider.GetNameMappingRulesSnapshot());
                resolvedName = ruleTarget ?? folderName;
                isExplicitOrRule = ruleTarget != null;
            }

            if (string.IsNullOrWhiteSpace(resolvedName))
            {
                return new RepairPersonResultDto
                {
                    Repaired = false,
                    Status = nameof(RepairStatus.NoChange),
                    Message = "Target name is empty; skipped."
                };
            }

            return await ApplyPersonUpdateAsync(
                person,
                resolvedName,
                lockName: true,
                ignoreSanitizationDifference: !isExplicitOrRule,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Repairs mismatched Persons (protected-only by default unless includeUnprotected, explicit items, or explicit personIds is supplied).
    /// </summary>
    public async Task<RepairAllResultDto> RepairAllAsync(
        bool includeUnprotected = false,
        IReadOnlyCollection<Guid>? personIds = null,
        IReadOnlyCollection<RepairTargetItem>? items = null,
        CancellationToken cancellationToken = default)
    {
        var result = new RepairAllResultDto();

        if (items != null && items.Count > 0)
        {
            var seenIds = new HashSet<Guid>();
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!seenIds.Add(item.PersonId))
                {
                    continue;
                }

                var single = await RepairPersonAsync(item.PersonId, item.TargetName, cancellationToken).ConfigureAwait(false);
                AccumulateRepairResult(result, single);
            }

            return result;
        }

        if (personIds != null && personIds.Count > 0)
        {
            foreach (var personId in personIds.Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var single = await RepairPersonAsync(personId, null, cancellationToken).ConfigureAwait(false);
                AccumulateRepairResult(result, single);
            }

            return result;
        }

        var mismatches = ScanMismatches(cancellationToken);
        foreach (var mismatch in mismatches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!includeUnprotected && !mismatch.IsProtected)
            {
                result.SkippedUnprotectedCount++;
                continue;
            }

            var single = await RepairPersonAsync(mismatch.Id, mismatch.SuggestedName, cancellationToken).ConfigureAwait(false);
            AccumulateRepairResult(result, single);
        }

        return result;
    }

    /// <summary>
    /// Runs the scheduled guard pass over all protected Persons without N+1 per-person library queries.
    /// </summary>
    public async Task<int> RunScheduledGuardAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = _configProvider.GetConfiguration();
        var nameRules = _configProvider.GetNameMappingRulesSnapshot();
        var (protectedActorNames, protectedPersonIds) = CollectProtectedPathActors(config, cancellationToken);

        var persons = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Person],
            Recursive = true
        }).OfType<Person>().ToList();

        var total = persons.Count;
        var updated = 0;

        for (var i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var person = persons[i];

            var folderName = PersonNameMatcher.ExtractFolderName(person.Path);
            var isProtected = HasProtectedProvider(person, config) ||
                              protectedPersonIds.Contains(person.Id) ||
                              IsNameInSet(person.Name, protectedActorNames) ||
                              IsNameInSet(folderName, protectedActorNames);

            if (isProtected && NeedsGuardCheck(person, folderName, nameRules, config.AutoLockProtectedPersons))
            {
                var gate = GetLockForItem(person.Id);
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_libraryManager.GetItemById(person.Id) is Person latestPerson)
                    {
                        var latestResult = await GuardPersonInternalAsync(
                            latestPerson,
                            config,
                            nameRules,
                            forceLock: config.AutoLockProtectedPersons,
                            cancellationToken).ConfigureAwait(false);
                        if (latestResult.Repaired)
                        {
                            updated++;
                        }
                    }
                }
                finally
                {
                    gate.Release();
                }
            }

            if (total > 0)
            {
                progress.Report((double)(i + 1) / total * 100.0);
            }
        }

        if (config.AutoRemapOnImport && config.DeleteEmptyRemappedSources)
        {
            var mergeRules = _configProvider.GetMergeRemapRulesSnapshot();
            if (mergeRules.Count > 0)
            {
                var targetSet = new HashSet<string>(
                    mergeRules
                        .Where(r => !string.IsNullOrWhiteSpace(r.TargetName))
                        .Select(r => r.TargetName.Trim().Normalize(NormalizationForm.FormC)),
                    StringComparer.OrdinalIgnoreCase);

                var sourceCandidates = mergeRules
                    .Where(r => !string.IsNullOrWhiteSpace(r.SourceName) && !string.IsNullOrWhiteSpace(r.TargetName))
                    .Select(r => new
                    {
                        Source = r.SourceName.Trim().Normalize(NormalizationForm.FormC),
                        Target = r.TargetName.Trim().Normalize(NormalizationForm.FormC)
                    })
                    .Where(r => !string.Equals(r.Source, r.Target, StringComparison.OrdinalIgnoreCase) && !targetSet.Contains(r.Source))
                    .Select(r => r.Source)
                    .Distinct(StringComparer.OrdinalIgnoreCase);

                var cleaned = 0;
                foreach (var src in sourceCandidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (await TryDeleteEmptySourcePersonAsync(src, cancellationToken).ConfigureAwait(false))
                    {
                        cleaned++;
                    }
                }

                if (cleaned > 0)
                {
                    _logger.LogInformation("PersonGuard scheduled cleanup removed {Count} empty remapped source Person(s).", cleaned);
                }
            }
        }

        return updated;
    }

    /// <summary>
    /// Previews which media items will be affected when merging/replacing sourceName with targetName.
    /// </summary>
    public MergePreviewDto PreviewMerge(string sourceName, string targetName)
    {
        var normSource = sourceName.Trim().Normalize(NormalizationForm.FormC);
        var normTarget = targetName.Trim().Normalize(NormalizationForm.FormC);

        var items = FindItemsByPersonName(normSource);
        var sourcePerson = FindPersonByName(normSource);
        var targetPerson = FindPersonByName(normTarget);

        return new MergePreviewDto
        {
            SourceName = normSource,
            TargetName = normTarget,
            SourcePersonId = sourcePerson?.Id,
            TargetPersonId = targetPerson?.Id,
            AffectedItems = items.Select(i => new AffectedItemDto
            {
                Id = i.Id,
                Name = i.Name ?? string.Empty,
                Path = i.Path ?? string.Empty,
                Type = i.GetBaseItemKind().ToString()
            }).ToList()
        };
    }

    /// <summary>
    /// Remaps all media items from sourceName to targetName, optionally deleting the empty source Person
    /// and saving a persistent merge/remap rule.
    /// </summary>
    public async Task<MergeResultDto> ExecuteMergeAsync(
        string sourceName,
        string targetName,
        bool deleteEmptySource,
        bool saveMappingRule,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceName) || string.IsNullOrWhiteSpace(targetName))
        {
            throw new ArgumentException("SourceName and TargetName are required.");
        }

        var normSource = sourceName.Trim().Normalize(NormalizationForm.FormC);
        var normTarget = targetName.Trim().Normalize(NormalizationForm.FormC);

        if (string.Equals(normSource, normTarget, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("SourceName and TargetName cannot be identical.");
        }

        var mergeRules = new[]
        {
            new PersonMappingRule
            {
                SourceName = normSource,
                TargetName = normTarget
            }
        };

        var items = FindItemsByPersonName(normSource);
        var updatedItems = 0;

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var gate = GetLockForItem(item.Id);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var latestItem = _libraryManager.GetItemById(item.Id) ?? item;
                var people = _libraryManager.GetPeople(latestItem);
                if (people.Count == 0 || !TryRemapPeopleList(people, mergeRules, out var newPeople, out _))
                {
                    continue;
                }

                MarkRecentlyUpdated(latestItem.Id);
                await _libraryManager.UpdatePeopleAsync(latestItem, newPeople, cancellationToken).ConfigureAwait(false);
                await SaveItemToRepositoryAsync(latestItem, cancellationToken).ConfigureAwait(false);
                MarkRecentlyUpdated(latestItem.Id);
                updatedItems++;
            }
            finally
            {
                gate.Release();
            }
        }

        var deletedSource = deleteEmptySource &&
            await TryDeleteEmptySourcePersonAsync(normSource, cancellationToken).ConfigureAwait(false);

        if (saveMappingRule)
        {
            _configProvider.AddOrUpdateMergeRemapRule(normSource, normTarget);
        }

        return new MergeResultDto
        {
            UpdatedItemCount = updatedItems,
            DeletedSourcePerson = deletedSource,
            SavedMappingRule = saveMappingRule
        };
    }

    /// <summary>
    /// Persists item metadata changes to repository/NFO. Virtual for unit test isolation.
    /// </summary>
    protected virtual Task SaveItemToRepositoryAsync(BaseItem item, CancellationToken cancellationToken) =>
        item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken);

    private async Task<bool> TryDeleteEmptySourcePersonAsync(string sourceName, CancellationToken cancellationToken)
    {
        var normSource = sourceName.Trim().Normalize(NormalizationForm.FormC);
        if (string.IsNullOrEmpty(normSource))
        {
            return false;
        }

        var sourcePerson = FindPersonByName(normSource);
        if (sourcePerson == null)
        {
            return false;
        }

        var personGate = GetLockForItem(sourcePerson.Id);
        await personGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_libraryManager.GetItemById(sourcePerson.Id) is not Person latestSource)
            {
                return false;
            }

            if (!string.Equals(latestSource.Name?.Trim().Normalize(NormalizationForm.FormC), normSource, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var remainingById = _libraryManager.GetItemList(new InternalItemsQuery
            {
                PersonIds = [latestSource.Id],
                Recursive = true
            });

            if (remainingById.Count > 0)
            {
                return false;
            }

            var remainingByName = FindItemsByPersonName(normSource);
            if (remainingByName.Count > 0)
            {
                return false;
            }

            _libraryManager.DeleteItem(latestSource, new DeleteOptions { DeleteFileLocation = false }, false);
            _logger.LogInformation("PersonGuard deleted empty remapped source Person '{PersonName}' ({PersonId})", latestSource.Name, latestSource.Id);
            return true;
        }
        finally
        {
            personGate.Release();
        }
    }

    private static bool TryRemapPeopleList(
        IReadOnlyList<PersonInfo> people,
        IReadOnlyList<PersonMappingRule> rules,
        out List<PersonInfo> updatedPeople,
        out HashSet<string> triggeredSources)
    {
        var activeRules = rules
            .Where(r => !string.IsNullOrWhiteSpace(r.SourceName) && !string.IsNullOrWhiteSpace(r.TargetName))
            .Select(r => new
            {
                Source = r.SourceName.Trim().Normalize(NormalizationForm.FormC),
                Target = r.TargetName.Trim().Normalize(NormalizationForm.FormC)
            })
            .Where(r => !string.Equals(r.Source, r.Target, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (activeRules.Count == 0)
        {
            updatedPeople = [];
            triggeredSources = [];
            return false;
        }

        triggeredSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var triggeredTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mappedEntries = new List<(PersonInfo Person, string FinalName, bool WasMapped)>(people.Count);

        foreach (var p in people)
        {
            var currentName = p.Name?.Trim().Normalize(NormalizationForm.FormC) ?? string.Empty;
            string? mappedTarget = null;

            foreach (var rule in activeRules)
            {
                if (string.Equals(currentName, rule.Source, StringComparison.OrdinalIgnoreCase))
                {
                    mappedTarget = rule.Target;
                    triggeredSources.Add(rule.Source);
                    break;
                }
            }

            if (mappedTarget != null)
            {
                triggeredTargets.Add(mappedTarget);
                mappedEntries.Add((p, mappedTarget, true));
            }
            else
            {
                mappedEntries.Add((p, currentName, false));
            }
        }

        if (triggeredTargets.Count == 0)
        {
            updatedPeople = [];
            return false;
        }

        var existingUnmappedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in mappedEntries)
        {
            if (!entry.WasMapped && triggeredTargets.Contains(entry.FinalName))
            {
                existingUnmappedKeys.Add($"{entry.FinalName}|{entry.Person.Type}");
            }
        }

        updatedPeople = new List<PersonInfo>(people.Count);
        var seenMapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in mappedEntries)
        {
            if (entry.WasMapped)
            {
                var dedupKey = $"{entry.FinalName}|{entry.Person.Type}";
                if (existingUnmappedKeys.Contains(dedupKey) || !seenMapped.Add(dedupKey))
                {
                    continue;
                }

                updatedPeople.Add(new PersonInfo
                {
                    Name = entry.FinalName,
                    Role = entry.Person.Role,
                    Type = entry.Person.Type,
                    SortOrder = entry.Person.SortOrder
                });
            }
            else
            {
                updatedPeople.Add(entry.Person);
            }
        }

        return true;
    }

    private async Task<RepairPersonResultDto> GuardPersonInternalAsync(
        Person person,
        PluginConfiguration config,
        IReadOnlyList<PersonMappingRule> nameRules,
        bool forceLock,
        CancellationToken cancellationToken)
    {
        var folderName = PersonNameMatcher.ExtractFolderName(person.Path);
        if (string.IsNullOrEmpty(folderName))
        {
            return new RepairPersonResultDto
            {
                Repaired = false,
                Status = nameof(RepairStatus.NoChange)
            };
        }

        var ruleTarget = PersonNameMatcher.FindRuleTargetName(person.Name, folderName, nameRules);
        var targetName = ruleTarget ?? folderName;

        return await ApplyPersonUpdateAsync(
            person,
            targetName,
            lockName: forceLock,
            ignoreSanitizationDifference: ruleTarget == null,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<RepairPersonResultDto> ApplyPersonUpdateAsync(
        Person person,
        string targetName,
        bool lockName,
        bool ignoreSanitizationDifference,
        CancellationToken cancellationToken)
    {
        var normTarget = targetName.Trim().Normalize(NormalizationForm.FormC);
        var currentName = person.Name ?? string.Empty;
        var normCurrent = currentName.Normalize(NormalizationForm.FormC);

        var nameChanged = ignoreSanitizationDifference
            ? PersonNameMatcher.IsSubstantialMismatch(normCurrent, normTarget, _fileSystem.GetValidFilename)
            : !string.Equals(normCurrent, normTarget, StringComparison.Ordinal);

        if (nameChanged)
        {
            var conflict = FindConflictingPerson(normTarget, person.Id);
            if (conflict != null)
            {
                var msg = $"Target name \"{normTarget}\" is already used by another Person entity (Id: {conflict.Id}). Use Merge / Replace instead to avoid duplicate entries.";
                _logger.LogWarning(
                    "PersonGuard skipped renaming '{OldName}' ({PersonId}) -> '{NewName}': conflict with existing Person {ConflictId}",
                    currentName,
                    person.Id,
                    normTarget,
                    conflict.Id);

                return new RepairPersonResultDto
                {
                    Repaired = false,
                    Status = nameof(RepairStatus.Conflict),
                    Message = msg,
                    ConflictPersonId = conflict.Id
                };
            }
        }

        var lockedFields = person.LockedFields?.ToList() ?? [];
        var lockAdded = lockName && !lockedFields.Contains(MetadataField.Name);

        if (!nameChanged && !lockAdded)
        {
            return new RepairPersonResultDto
            {
                Repaired = false,
                Status = nameof(RepairStatus.NoChange)
            };
        }

        MarkRecentlyUpdated(person.Id);

        if (nameChanged)
        {
            _logger.LogWarning(
                "PersonGuard restoring Person '{OldName}' -> '{NewName}' (Id: {PersonId}, Path: {Path})",
                currentName,
                normTarget,
                person.Id,
                person.Path);

            person.Name = normTarget;
            if (!string.IsNullOrEmpty(person.ForcedSortName) &&
                string.Equals(person.ForcedSortName.Normalize(NormalizationForm.FormC), normCurrent, StringComparison.OrdinalIgnoreCase))
            {
                person.ForcedSortName = null;
            }
        }

        if (lockAdded)
        {
            lockedFields.Add(MetadataField.Name);
            person.LockedFields = lockedFields.ToArray();
        }

        await _libraryManager.UpdateItemAsync(
            person,
            person.GetParent(),
            ItemUpdateType.MetadataEdit,
            cancellationToken).ConfigureAwait(false);
        MarkRecentlyUpdated(person.Id);

        return new RepairPersonResultDto
        {
            Repaired = true,
            Status = nameof(RepairStatus.Repaired)
        };
    }

    private (HashSet<string> Names, HashSet<Guid> PersonIds) CollectProtectedPathActors(
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var personIds = new HashSet<Guid>();
        var prefixes = GetNormalizedPrefixes(config);
        if (prefixes.Length == 0)
        {
            return (names, personIds);
        }

        var mediaItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video, BaseItemKind.Series],
            Recursive = true
        });

        foreach (var item in mediaItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!MatchesAnyPrefix(item.Path, prefixes))
            {
                continue;
            }

            var people = _libraryManager.GetPeople(item);
            foreach (var p in people)
            {
                if (!string.IsNullOrWhiteSpace(p.Name))
                {
                    names.Add(p.Name.Trim().Normalize(NormalizationForm.FormC));
                }

                if (p.Id != Guid.Empty)
                {
                    personIds.Add(p.Id);
                }
            }
        }

        return (names, personIds);
    }

    private bool NeedsGuardCheck(
        Person person,
        string folderName,
        IReadOnlyList<PersonMappingRule> nameRules,
        bool autoLock)
    {
        if (string.IsNullOrEmpty(folderName))
        {
            return false;
        }

        if (autoLock && person.LockedFields?.Contains(MetadataField.Name) != true)
        {
            return true;
        }

        var ruleTarget = PersonNameMatcher.FindRuleTargetName(person.Name, folderName, nameRules);
        if (ruleTarget != null)
        {
            var normName = person.Name?.Normalize(NormalizationForm.FormC) ?? string.Empty;
            return !string.Equals(normName, ruleTarget, StringComparison.Ordinal);
        }

        return PersonNameMatcher.IsSubstantialMismatch(person.Name, folderName, _fileSystem.GetValidFilename);
    }

    private static bool HasProtectedProvider(Person person, PluginConfiguration config)
    {
        if (config.ProtectedProviders == null || config.ProtectedProviders.Length == 0 || person.ProviderIds == null)
        {
            return false;
        }

        foreach (var provider in config.ProtectedProviders)
        {
            if (string.IsNullOrWhiteSpace(provider))
            {
                continue;
            }

            if (person.ProviderIds.Keys.Any(k => string.Equals(k, provider.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] GetNormalizedPrefixes(PluginConfiguration config) =>
        (config.ProtectedPathPrefixes ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .ToArray();

    private static bool MatchesAnyPrefix(string? path, string[] prefixes) =>
        prefixes.Any(prefix => PersonNameMatcher.MatchesPathPrefix(path, prefix));

    private static bool IsNameInSet(string? name, HashSet<string> nameSet) =>
        !string.IsNullOrWhiteSpace(name) && nameSet.Contains(name.Trim().Normalize(NormalizationForm.FormC));

    private static void AccumulateRepairResult(RepairAllResultDto summary, RepairPersonResultDto single)
    {
        switch (single.Status)
        {
            case nameof(RepairStatus.Repaired):
                summary.RepairedCount++;
                break;
            case nameof(RepairStatus.Conflict):
                summary.ConflictCount++;
                if (!string.IsNullOrEmpty(single.Message))
                {
                    summary.Conflicts.Add(single.Message);
                }
                break;
            default:
                summary.NoChangeCount++;
                break;
        }
    }

    private SemaphoreSlim GetLockForItem(Guid itemId)
    {
        var index = (uint)itemId.GetHashCode() % LockStripeCount;
        return _lockStripes[index];
    }

    private void MarkRecentlyUpdated(Guid itemId)
    {
        var now = DateTime.UtcNow;
        _recentlyUpdated[itemId] = now;

        if (_recentlyUpdated.Count > MaxCooldownCacheEntries)
        {
            foreach (var kvp in _recentlyUpdated)
            {
                if (now - kvp.Value >= ReentrancyCooldown)
                {
                    _recentlyUpdated.TryRemove(kvp.Key, out _);
                }
            }
        }
    }

    private bool IsInCooldown(Guid itemId)
    {
        if (_recentlyUpdated.TryGetValue(itemId, out var lastUpdated))
        {
            if (DateTime.UtcNow - lastUpdated < ReentrancyCooldown)
            {
                return true;
            }

            _recentlyUpdated.TryRemove(itemId, out _);
        }

        return false;
    }

    private Person? FindPersonByName(string name)
    {
        return (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Person],
            Name = name,
            Recursive = true
        }) ?? []).OfType<Person>().FirstOrDefault();
    }

    private Person? FindConflictingPerson(string name, Guid excludePersonId)
    {
        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Person],
            Name = name,
            Recursive = true
        }).OfType<Person>().FirstOrDefault(p => p.Id != excludePersonId);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases resources held by the engine.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (disposing)
        {
            foreach (var gate in _lockStripes)
            {
                gate.Dispose();
            }
        }
    }

    private List<BaseItem> FindItemsByPersonName(string personName)
    {
        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            Person = personName,
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video, BaseItemKind.Series],
            Recursive = true
        }).ToList();
    }
}

/// <summary>
/// Explicit repair target entry carrying a Person ID and optional target name override.
/// </summary>
public class RepairTargetItem
{
    /// <summary>Gets or sets the Person ID.</summary>
    public Guid PersonId { get; set; }

    /// <summary>Gets or sets an optional target name override.</summary>
    public string? TargetName { get; set; }
}

/// <summary>
/// Outcome status of repairing a single Person.
/// </summary>
public enum RepairStatus
{
    Repaired,
    NoChange,
    NotFound,
    Conflict
}

/// <summary>
/// Result of repairing a single Person.
/// </summary>
public class RepairPersonResultDto
{
    /// <summary>Gets or sets a value indicating whether the Person was modified.</summary>
    public bool Repaired { get; set; }

    /// <summary>Gets or sets the repair status (Repaired, NoChange, NotFound, Conflict).</summary>
    public string Status { get; set; } = nameof(RepairStatus.NoChange);

    /// <summary>Gets or sets an optional status or conflict message.</summary>
    public string? Message { get; set; }

    /// <summary>Gets or sets the conflicting existing Person ID if Status is Conflict.</summary>
    public Guid? ConflictPersonId { get; set; }
}

/// <summary>
/// Summary result of batch repairing mismatched Persons.
/// </summary>
public class RepairAllResultDto
{
    /// <summary>Gets or sets the count of repaired Persons.</summary>
    public int RepairedCount { get; set; }

    /// <summary>Gets or sets the count of Persons already in sync.</summary>
    public int NoChangeCount { get; set; }

    /// <summary>Gets or sets the count of unprotected Persons skipped.</summary>
    public int SkippedUnprotectedCount { get; set; }

    /// <summary>Gets or sets the count of Persons skipped due to target name conflicts.</summary>
    public int ConflictCount { get; set; }

    /// <summary>Gets or sets conflict descriptions.</summary>
    public List<string> Conflicts { get; set; } = [];
}

/// <summary>
/// Mismatch scan result item.
/// </summary>
public class PersonMismatchDto
{
    /// <summary>Gets or sets the Person item ID.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the current Person.Name in Jellyfin.</summary>
    public string CurrentName { get; set; } = string.Empty;

    /// <summary>Gets or sets the metadata folder name.</summary>
    public string FolderName { get; set; } = string.Empty;

    /// <summary>Gets or sets the suggested target name.</summary>
    public string SuggestedName { get; set; } = string.Empty;

    /// <summary>Gets or sets the metadata folder path.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether MetadataField.Name is locked.</summary>
    public bool IsLocked { get; set; }

    /// <summary>Gets or sets a value indicating whether the Person matches protection rules.</summary>
    public bool IsProtected { get; set; }

    /// <summary>Gets or sets the Provider IDs present on the Person.</summary>
    public string[] Providers { get; set; } = [];

    /// <summary>Gets or sets the number of media items currently linked to this Person entity.</summary>
    public int AffectedItemCount { get; set; }

    /// <summary>Gets or sets the number of media items referencing FolderName without a matching Person entity.</summary>
    public int UnlinkedFolderItemCount { get; set; }
}

/// <summary>
/// Unlinked actor scan result item.
/// </summary>
public class UnlinkedActorDto
{
    /// <summary>Gets or sets the actor name missing from BaseItems.</summary>
    public string ActorName { get; set; } = string.Empty;

    /// <summary>Gets or sets the total number of media items referencing this actor.</summary>
    public int ItemCount { get; set; }

    /// <summary>Gets or sets sample media item names referencing this actor.</summary>
    public List<string> SampleItems { get; set; } = [];
}

/// <summary>
/// Preview result for actor merge/replace.
/// </summary>
public class MergePreviewDto
{
    /// <summary>Gets or sets the source actor name.</summary>
    public string SourceName { get; set; } = string.Empty;

    /// <summary>Gets or sets the target actor name.</summary>
    public string TargetName { get; set; } = string.Empty;

    /// <summary>Gets or sets the source Person entity ID if found.</summary>
    public Guid? SourcePersonId { get; set; }

    /// <summary>Gets or sets the target Person entity ID if found.</summary>
    public Guid? TargetPersonId { get; set; }

    /// <summary>Gets or sets the affected media items.</summary>
    public List<AffectedItemDto> AffectedItems { get; set; } = [];
}

/// <summary>
/// Affected media item summary.
/// </summary>
public class AffectedItemDto
{
    /// <summary>Gets or sets the item ID.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the item name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the item path.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets or sets the item kind.</summary>
    public string Type { get; set; } = string.Empty;
}

/// <summary>
/// Result of executing an actor merge/replace.
/// </summary>
public class MergeResultDto
{
    /// <summary>Gets or sets the number of media items updated.</summary>
    public int UpdatedItemCount { get; set; }

    /// <summary>Gets or sets a value indicating whether the empty source Person was deleted.</summary>
    public bool DeletedSourcePerson { get; set; }

    /// <summary>Gets or sets a value indicating whether a persistent mapping rule was saved.</summary>
    public bool SavedMappingRule { get; set; }
}
