using System;
using System.Collections.Generic;
using System.Linq;
using MogDub.Models;

namespace MogDub.Core;

internal readonly record struct MergedTranslationSnapshotInputs(
    TranslationSource Source,
    Dictionary<string, TranslationEntry> Entries,
    List<PatternTranslationEntry> Patterns);

internal static class TranslationMergeEngine
{
    public static MergedTranslationSnapshotInputs ResolveMergedSnapshotInputs(
        TranslationFile? bundledFile,
        TranslationFile? userFile,
        TranslationPriorityMode priorityMode)
    {
        if (priorityMode == TranslationPriorityMode.BundledOnly)
        {
            return new MergedTranslationSnapshotInputs(
                bundledFile != null ? TranslationSource.Bundled : TranslationSource.None,
                MergeEntries(bundledFile, null, TranslationPriorityMode.BundledOnly),
                MergePatterns(bundledFile, null, TranslationPriorityMode.BundledOnly));
        }

        var source = (bundledFile != null, userFile != null) switch
        {
            (true, true) => TranslationSource.Merged,
            (true, false) => TranslationSource.Bundled,
            (false, true) => TranslationSource.UserOverride,
            _ => TranslationSource.None,
        };

        return new MergedTranslationSnapshotInputs(
            source,
            MergeEntries(bundledFile, userFile, priorityMode),
            MergePatterns(bundledFile, userFile, priorityMode));
    }

    public static string ResolvePluginVersion(
        string? bundledVersion,
        string? userVersion,
        TranslationPriorityMode mode)
    {
        var bVer = bundledVersion?.Trim() ?? string.Empty;
        var uVer = userVersion?.Trim() ?? string.Empty;

        if (mode == TranslationPriorityMode.BundledOnly)
        {
            return bVer;
        }

        if (string.IsNullOrEmpty(bVer))
        {
            return uVer;
        }

        if (string.IsNullOrEmpty(uVer))
        {
            return bVer;
        }

        if (TryParseNormalizedVersion(bVer, out var parsedB) &&
            TryParseNormalizedVersion(uVer, out var parsedU))
        {
            var cmp = CompareNormalizedVersions(parsedB, parsedU);
            if (cmp > 0)
            {
                return bVer;
            }

            if (cmp < 0)
            {
                return uVer;
            }
        }

        return mode == TranslationPriorityMode.LocalFirst ? uVer : bVer;
    }

    public static Dictionary<string, PatternTranslationEntry> BuildPatternMap(
        IReadOnlyList<PatternTranslationEntry>? patterns)
    {
        var map = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);
        if (patterns is null)
        {
            return map;
        }

        for (var i = 0; i < patterns.Count; i++)
        {
            var p = patterns[i];
            var key = p?.EffectiveKey ?? string.Empty;
            if (p is null || string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            map[key] = p.Clone();
        }

        return map;
    }

    public static Dictionary<string, TranslationEntry> FilterDeltaEntries(
        Dictionary<string, TranslationEntry> userEntries,
        TranslationFile? bundledFile)
    {
        if (bundledFile?.Entries is null || bundledFile.Entries.Count == 0)
        {
            return userEntries;
        }

        var delta = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        foreach (var (key, entry) in userEntries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                continue;
            }

            if (bundledFile.Entries.TryGetValue(key, out var bundledEntry) &&
                bundledEntry != null &&
                !string.IsNullOrWhiteSpace(bundledEntry.Translation))
            {
                if ((!entry.Pinned || bundledEntry.Pinned) &&
                    (string.IsNullOrWhiteSpace(entry.Translation) ||
                     TranslationTextPolicy.AreTranslationsEquivalent(entry.Translation, bundledEntry.Translation)))
                {
                    continue;
                }
            }

            delta[key] = entry;
        }

        return delta;
    }

    public static List<PatternTranslationEntry> FilterDeltaPatterns(
        IEnumerable<PatternTranslationEntry> userPatterns,
        TranslationFile? bundledFile)
    {
        var bundledMap = BuildPatternMap(bundledFile?.Patterns);
        var delta = new List<PatternTranslationEntry>();
        foreach (var p in userPatterns)
        {
            var key = p?.EffectiveKey ?? string.Empty;
            if (p is null || string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (bundledMap.TryGetValue(key, out var bundledPattern) && bundledPattern.HasTranslation)
            {
                if ((!p.Pinned || bundledPattern.Pinned) &&
                    (!p.HasTranslation ||
                     TranslationTextPolicy.AreTranslationsEquivalent(p.EffectiveTranslation, bundledPattern.EffectiveTranslation)))
                {
                    continue;
                }
            }

            delta.Add(p);
        }

        return delta;
    }

    public static Dictionary<string, TranslationEntry> MergeEntries(
        TranslationFile? bundledFile,
        TranslationFile? userFile,
        TranslationPriorityMode priorityMode = TranslationPriorityMode.BundledFirst)
    {
        var merged = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);

        if (bundledFile?.Entries != null)
        {
            foreach (var (key, entry) in bundledFile.Entries)
            {
                if (string.IsNullOrEmpty(key) || entry is null)
                {
                    continue;
                }

                merged[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = entry.Translation ?? string.Empty,
                    Pinned = entry.Pinned,
                };
            }
        }

        if (priorityMode == TranslationPriorityMode.BundledOnly || userFile?.Entries is null)
        {
            return merged;
        }

        var bundledFirst = priorityMode == TranslationPriorityMode.BundledFirst;
        foreach (var (key, entry) in userFile.Entries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                continue;
            }

            if (merged.TryGetValue(key, out var existing))
            {
                if (bundledFirst)
                {
                    if (string.IsNullOrWhiteSpace(existing.Translation) && !string.IsNullOrWhiteSpace(entry.Translation))
                    {
                        existing.Translation = entry.Translation;
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(entry.Translation))
                    {
                        existing.Translation = entry.Translation;
                    }
                }

                if (string.IsNullOrWhiteSpace(existing.Kind) && !string.IsNullOrWhiteSpace(entry.Kind))
                {
                    existing.Kind = entry.Kind;
                }

                if (entry.Pinned)
                {
                    existing.Pinned = true;
                }
            }
            else
            {
                merged[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = entry.Translation ?? string.Empty,
                    Pinned = entry.Pinned,
                };
            }
        }

        return merged;
    }

    public static List<PatternTranslationEntry> MergePatterns(
        TranslationFile? bundledFile,
        TranslationFile? userFile,
        TranslationPriorityMode priorityMode = TranslationPriorityMode.BundledFirst)
    {
        var merged = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);
        var hasBundled = bundledFile?.Patterns != null && bundledFile.Patterns.Count > 0;
        var hasUser = priorityMode != TranslationPriorityMode.BundledOnly &&
                      userFile?.Patterns != null &&
                      userFile.Patterns.Count > 0;

        var bundledTier = (hasBundled && hasUser && priorityMode == TranslationPriorityMode.LocalFirst) ? 1 : 0;

        if (bundledFile?.Patterns != null)
        {
            for (var i = 0; i < bundledFile.Patterns.Count; i++)
            {
                var entry = bundledFile.Patterns[i];
                var key = entry?.EffectiveKey ?? string.Empty;
                if (entry is null || string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                var cloned = entry.Clone();
                cloned.PriorityTier = bundledTier;
                merged[key] = cloned;
            }
        }

        if (priorityMode == TranslationPriorityMode.BundledOnly || userFile?.Patterns is null)
        {
            return merged.Count > 0 ? SortPatternsByKey(merged.Values) : new List<PatternTranslationEntry>();
        }

        var bundledFirst = priorityMode == TranslationPriorityMode.BundledFirst;
        var userOnlyTier = (hasBundled && hasUser && bundledFirst) ? 1 : 0;

        for (var i = 0; i < userFile.Patterns.Count; i++)
        {
            var entry = userFile.Patterns[i];
            var key = entry?.EffectiveKey ?? string.Empty;
            if (entry is null || string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (merged.TryGetValue(key, out var existing))
            {
                if (bundledFirst)
                {
                    if (!existing.HasTranslation && entry.HasTranslation)
                    {
                        if (existing.IsTemplate)
                        {
                            existing.Translation = entry.EffectiveTranslation;
                        }
                        else
                        {
                            existing.Replace = entry.EffectiveTranslation;
                        }

                        existing.PriorityTier = userOnlyTier;
                    }
                }
                else
                {
                    if (entry.HasTranslation)
                    {
                        if (existing.IsTemplate)
                        {
                            existing.Translation = entry.EffectiveTranslation;
                        }
                        else
                        {
                            existing.Replace = entry.EffectiveTranslation;
                        }

                        existing.PriorityTier = 0;
                    }
                }

                if (string.IsNullOrWhiteSpace(existing.Kind) && !string.IsNullOrWhiteSpace(entry.Kind))
                {
                    existing.Kind = entry.Kind;
                }

                if (entry.Pinned)
                {
                    existing.Pinned = true;
                }
            }
            else
            {
                var cloned = entry.Clone();
                cloned.PriorityTier = userOnlyTier;
                merged[key] = cloned;
            }
        }

        return merged.Count > 0 ? SortPatternsByKey(merged.Values) : new List<PatternTranslationEntry>();
    }

    public static Dictionary<string, TranslationEntry> SortEntriesByKey(Dictionary<string, TranslationEntry> source)
    {
        var sorted = new Dictionary<string, TranslationEntry>(source.Count, StringComparer.Ordinal);
        foreach (var kv in source.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            sorted[kv.Key] = kv.Value;
        }

        return sorted;
    }

    public static List<PatternTranslationEntry> SortPatternsByKey(IEnumerable<PatternTranslationEntry> source)
    {
        return source
            .OrderBy(static p => p.EffectiveKey, StringComparer.Ordinal)
            .ToList();
    }

    private static bool TryParseNormalizedVersion(string raw, out Version version)
    {
        var trimmed = raw.Trim().Trim('v', 'V');
        if (Version.TryParse(trimmed, out var parsed) && parsed is not null)
        {
            version = parsed;
            return true;
        }

        version = new Version(0, 0);
        return false;
    }

    private static int CompareNormalizedVersions(Version a, Version b)
    {
        var majorCmp = a.Major.CompareTo(b.Major);
        if (majorCmp != 0)
        {
            return majorCmp;
        }

        var minorCmp = a.Minor.CompareTo(b.Minor);
        if (minorCmp != 0)
        {
            return minorCmp;
        }

        var buildCmp = Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
        if (buildCmp != 0)
        {
            return buildCmp;
        }

        return Math.Max(0, a.Revision).CompareTo(Math.Max(0, b.Revision));
    }
}
