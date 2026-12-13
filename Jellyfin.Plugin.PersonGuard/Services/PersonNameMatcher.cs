using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.PersonGuard.Configuration;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.PersonGuard.Services;

/// <summary>
/// Handles Jellyfin-compatible filename sanitization and substantial mismatch detection for Person names.
/// </summary>
public static class PersonNameMatcher
{
    /// <summary>
    /// Extracts the last directory segment from a Person's metadata path.
    /// </summary>
    /// <param name="personPath">The Person.Path value.</param>
    /// <returns>The folder name, or empty string if unavailable.</returns>
    public static string ExtractFolderName(string? personPath)
    {
        if (string.IsNullOrWhiteSpace(personPath))
        {
            return string.Empty;
        }

        var trimmed = personPath.TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        var lastSlash = trimmed.LastIndexOfAny(['/', '\\']);
        var folderName = lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed;
        return folderName.Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Determines whether a Person's current Name substantially differs from its metadata folder name.
    /// </summary>
    /// <param name="personName">Current Person.Name.</param>
    /// <param name="folderName">Extracted folder name from Person.Path.</param>
    /// <returns>True if there is a substantial mismatch; false if equal or only filesystem-sanitized.</returns>
    public static bool IsSubstantialMismatch(
        string? personName,
        string? folderName)
    {
        if (string.IsNullOrWhiteSpace(personName) || string.IsNullOrWhiteSpace(folderName))
        {
            return false;
        }

        var normName = personName.Normalize(NormalizationForm.FormC);
        var normFolder = folderName.Normalize(NormalizationForm.FormC);

        if (string.Equals(normName, normFolder, StringComparison.Ordinal))
        {
            return false;
        }

        // Jellyfin hashes the original spelling for long names, so normalize after generating the folder name.
        var sanitizedName = BaseItem.GetItemByNameFolderName(personName).Normalize(NormalizationForm.FormC);
        return !string.Equals(sanitizedName, normFolder, StringComparison.Ordinal);
    }

    /// <summary>
    /// Checks whether a media item path matches a protected directory prefix on a clean directory boundary.
    /// </summary>
    /// <param name="itemPath">Media item full path.</param>
    /// <param name="prefix">Configured directory prefix.</param>
    /// <returns>True if the item resides under the configured prefix.</returns>
    public static bool MatchesPathPrefix(string? itemPath, string? prefix)
    {
        if (string.IsNullOrWhiteSpace(itemPath) || string.IsNullOrWhiteSpace(prefix))
        {
            return false;
        }

        var normPath = itemPath.Trim().Replace('\\', '/');
        var normPrefix = prefix.Trim().Replace('\\', '/');

        if (string.IsNullOrEmpty(normPath) || string.IsNullOrEmpty(normPrefix))
        {
            return false;
        }

        if (normPrefix == "/")
        {
            return normPath.StartsWith("/", StringComparison.Ordinal);
        }

        normPrefix = normPrefix.TrimEnd('/');
        if (string.IsNullOrEmpty(normPrefix))
        {
            return false;
        }

        return normPath.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase) &&
               (normPath.Length == normPrefix.Length || normPath[normPrefix.Length] == '/');
    }

    /// <summary>
    /// Finds a matching target name from custom entity name restoration rules.
    /// </summary>
    /// <param name="personName">Current Person.Name.</param>
    /// <param name="folderName">Extracted folder name.</param>
    /// <param name="rules">Configured custom mapping rules.</param>
    /// <returns>Matched target name, or null if no rule applies.</returns>
    public static string? FindRuleTargetName(
        string? personName,
        string? folderName,
        IEnumerable<PersonMappingRule>? rules)
    {
        if (rules == null)
        {
            return null;
        }

        var normPerson = string.IsNullOrWhiteSpace(personName) ? string.Empty : personName.Trim().Normalize(NormalizationForm.FormC);
        var normFolder = string.IsNullOrWhiteSpace(folderName) ? string.Empty : folderName.Trim().Normalize(NormalizationForm.FormC);

        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.SourceName) || string.IsNullOrWhiteSpace(rule.TargetName))
            {
                continue;
            }

            var normSrc = rule.SourceName.Trim().Normalize(NormalizationForm.FormC);
            var normDst = rule.TargetName.Trim().Normalize(NormalizationForm.FormC);

            if (string.Equals(normSrc, normDst, StringComparison.Ordinal))
            {
                continue;
            }

            if ((!string.IsNullOrEmpty(normPerson) &&
                 string.Equals(normPerson, normSrc, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(normFolder) &&
                 string.Equals(normFolder, normSrc, StringComparison.OrdinalIgnoreCase)))
            {
                return normDst;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the expected target name for a Person, checking custom mapping rules first,
    /// and falling back to the folder name.
    /// </summary>
    /// <param name="personName">Current Person.Name.</param>
    /// <param name="folderName">Extracted folder name.</param>
    /// <param name="rules">Configured custom mapping rules.</param>
    /// <returns>The expected target name.</returns>
    public static string ResolveExpectedName(
        string? personName,
        string folderName,
        IEnumerable<PersonMappingRule>? rules)
    {
        return FindRuleTargetName(personName, folderName, rules) ?? folderName;
    }
}
