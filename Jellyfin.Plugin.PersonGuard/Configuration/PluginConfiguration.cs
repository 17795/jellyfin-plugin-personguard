using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.PersonGuard.Configuration;

/// <summary>
/// Custom name mapping rule (e.g., WrongName => OriginalName or OldAlias => CanonicalName).
/// </summary>
public class PersonMappingRule
{
    /// <summary>
    /// Gets or sets the source actor name to match.
    /// </summary>
    public string SourceName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target actor name to restore/remap to.
    /// </summary>
    public string TargetName { get; set; } = string.Empty;
}

/// <summary>
/// Plugin configuration for PersonGuard.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether real-time event guarding is enabled.
    /// </summary>
    public bool EnableAutoGuard { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether protected persons should have MetadataField.Name automatically locked.
    /// </summary>
    public bool AutoLockProtectedPersons { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether persistent merge remap rules should auto-remap people on item add/update.
    /// </summary>
    public bool AutoRemapOnImport { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether empty source Person entities matched by MergeRemapRules should be deleted after auto-remapping.
    /// </summary>
    public bool DeleteEmptyRemappedSources { get; set; } = true;

    /// <summary>
    /// Gets or sets the provider IDs that mark a Person as protected.
    /// </summary>
    public string[] ProtectedProviders { get; set; } = [];

    /// <summary>
    /// Gets or sets the media library path prefixes that mark associated Persons as protected.
    /// </summary>
    public string[] ProtectedPathPrefixes { get; set; } = [];

    /// <summary>
    /// Gets or sets custom entity name restoration rules applied to Person entities only (e.g., WrongName => OriginalName).
    /// </summary>
    public List<PersonMappingRule> NameMappingRules { get; set; } = [];

    /// <summary>
    /// Gets or sets persistent actor merge/remap rules applied to media item People lists only (e.g., OldAlias => CanonicalName).
    /// </summary>
    public List<PersonMappingRule> MergeRemapRules { get; set; } = [];
}
