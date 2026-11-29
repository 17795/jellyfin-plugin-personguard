using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.PersonGuard.Configuration;

/// <summary>
/// Provides thread-safe access and snapshots for PersonGuard configuration.
/// </summary>
public interface IPersonGuardConfigProvider
{
    /// <summary>
    /// Gets the active plugin configuration.
    /// </summary>
    PluginConfiguration GetConfiguration();

    /// <summary>
    /// Gets a thread-safe snapshot of entity name restoration rules.
    /// </summary>
    IReadOnlyList<PersonMappingRule> GetNameMappingRulesSnapshot();

    /// <summary>
    /// Gets a thread-safe snapshot of media People merge/remap rules.
    /// </summary>
    IReadOnlyList<PersonMappingRule> GetMergeRemapRulesSnapshot();

    /// <summary>
    /// Returns whether any media People merge/remap rules are configured without allocating a snapshot.
    /// </summary>
    bool HasMergeRemapRules();

    /// <summary>
    /// Adds or updates a persistent merge/remap rule and saves configuration safely.
    /// </summary>
    void AddOrUpdateMergeRemapRule(string sourceName, string targetName);
}

/// <summary>
/// Default configuration provider backed by <see cref="Plugin.Instance"/>.
/// </summary>
public sealed class PluginConfigProvider : IPersonGuardConfigProvider
{
    private readonly object _syncRoot = new();
    private readonly PluginConfiguration _fallbackConfig = new();

    /// <inheritdoc />
    public PluginConfiguration GetConfiguration()
    {
        return Plugin.Instance?.Configuration ?? _fallbackConfig;
    }

    /// <inheritdoc />
    public IReadOnlyList<PersonMappingRule> GetNameMappingRulesSnapshot()
    {
        lock (_syncRoot)
        {
            var rules = GetConfiguration().NameMappingRules;
            return rules == null
                ? []
                : rules.Select(r => new PersonMappingRule
                {
                    SourceName = r.SourceName,
                    TargetName = r.TargetName
                }).ToList();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<PersonMappingRule> GetMergeRemapRulesSnapshot()
    {
        lock (_syncRoot)
        {
            var rules = GetConfiguration().MergeRemapRules;
            return rules == null
                ? []
                : rules.Select(r => new PersonMappingRule
                {
                    SourceName = r.SourceName,
                    TargetName = r.TargetName
                }).ToList();
        }
    }

    /// <inheritdoc />
    public bool HasMergeRemapRules()
    {
        var rules = GetConfiguration().MergeRemapRules;
        return rules != null && rules.Count > 0;
    }

    /// <inheritdoc />
    public void AddOrUpdateMergeRemapRule(string sourceName, string targetName)
    {
        lock (_syncRoot)
        {
            var config = GetConfiguration();
            var updatedList = (config.MergeRemapRules ?? [])
                .Select(r => new PersonMappingRule
                {
                    SourceName = r.SourceName,
                    TargetName = r.TargetName
                })
                .ToList();

            var existing = updatedList.FirstOrDefault(r =>
                string.Equals(r.SourceName, sourceName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.TargetName = targetName;
            }
            else
            {
                updatedList.Add(new PersonMappingRule
                {
                    SourceName = sourceName,
                    TargetName = targetName
                });
            }

            config.MergeRemapRules = updatedList;
            Plugin.Instance?.SaveConfiguration();
        }
    }
}
