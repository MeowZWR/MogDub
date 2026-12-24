using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Dalamud.Plugin.Services;
using MogDub.Models;

namespace MogDub.Core;

public sealed class TextRecorder
{
    private const int MaxSeenUtf8PerPlugin = 16384;
    private const ulong FnvOffset1 = 14695981039346656037UL;
    private const ulong FnvPrime1 = 1099511628211UL;
    private const ulong FnvOffset2 = 12638153115695167455UL;
    private const ulong FnvPrime2 = 1099511628211UL;

    private readonly record struct CapturedPatternRecord(string Kind, bool IsTemplate);

    private readonly record struct Utf8Fingerprint(ulong H1, ulong H2, int Length);

    private sealed class PluginSeenUtf8State
    {
        public readonly object SyncRoot = new();
        public TranslationSnapshot? EpochSnapshot;
        public long EpochPlayerNamesVersion;
        public readonly HashSet<Utf8Fingerprint> Seen = new();
    }

    private sealed class UntranslatedCountCacheEntry
    {
        public readonly long MutationVersion;
        public readonly TranslationSnapshot? Snapshot;
        public readonly int Count;

        public UntranslatedCountCacheEntry(long mutationVersion, TranslationSnapshot? snapshot, int count)
        {
            this.MutationVersion = mutationVersion;
            this.Snapshot = snapshot;
            this.Count = count;
        }
    }

    private readonly PlayerNameCache playerNameCache;
    private readonly DynamicSkeletonFolder skeletonFolder = new();
    private readonly ObservedActivityTracker activityTracker = new();

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> capturedByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, CapturedPatternRecord>> capturedPatternsByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, string> pluginVersions =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, PluginSeenUtf8State> seenUtf8ByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, UntranslatedCountCacheEntry> untranslatedCountCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, IReadOnlySet<string>> literalPoolFiltersByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private long captureMutationVersion;

    public TextRecorder(IObjectTable? objectTable = null)
    {
        this.playerNameCache = new PlayerNameCache(objectTable);
    }

    public static bool ContainsCjk(string? text)
        => TranslationTextPolicy.ContainsCjk(text);

    public static bool IsValidEntryKey(string key, string kind)
        => TranslationTextPolicy.IsValidEntryKey(key, kind);

    public static bool TryAnonymizeToPattern(
        string visibleText,
        IReadOnlyList<string>? cachedPlayerNames,
        out string pattern)
        => TextGeneralizer.TryAnonymizeToPattern(visibleText, cachedPlayerNames, preferTemplate: false, out pattern, out _);

    internal static bool TryAnonymizeToPattern(
        string visibleText,
        IReadOnlyList<string>? cachedPlayerNames,
        out string pattern,
        out bool isTemplate)
        => TextGeneralizer.TryAnonymizeToPattern(visibleText, cachedPlayerNames, preferTemplate: true, out pattern, out isTemplate);

    public void UpdatePlayerNameCache(bool isRecordingActive)
        => this.playerNameCache.Update(isRecordingActive);

    public void SetLiteralPoolFilter(string internalName, IReadOnlySet<string>? literalPool)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return;
        }

        if (literalPool is { Count: > 0 })
        {
            this.literalPoolFiltersByPlugin[internalName] = literalPool;
        }
        else
        {
            this.literalPoolFiltersByPlugin.TryRemove(internalName, out _);
        }

        this.seenUtf8ByPlugin.TryRemove(internalName, out _);
    }

    public bool HasLiteralPoolFilter(string internalName)
    {
        return !string.IsNullOrWhiteSpace(internalName) &&
            this.literalPoolFiltersByPlugin.ContainsKey(internalName);
    }

    public void RecordUtf8(
        string internalName,
        string pluginVersion,
        ReadOnlySpan<byte> rawUtf8,
        string kind,
        bool stripImGuiId,
        TranslationSnapshot? snapshot = null)
    {
        if (string.IsNullOrWhiteSpace(internalName) || rawUtf8.IsEmpty)
        {
            return;
        }

        if (stripImGuiId && ImGuiIdHelper.StartsWithDoubleHashUtf8(rawUtf8))
        {
            return;
        }

        if (GlyphGuard.ContainsPrivateUseIconUtf8(rawUtf8))
        {
            return;
        }

        ReadOnlySpan<byte> visibleUtf8;
        if (stripImGuiId)
        {
            var doubleHashIdx = ImGuiIdHelper.FindDoubleHashUtf8(rawUtf8);
            if (doubleHashIdx == 0)
            {
                return;
            }

            visibleUtf8 = doubleHashIdx > 0 ? rawUtf8[..doubleHashIdx] : rawUtf8;
        }
        else
        {
            visibleUtf8 = rawUtf8;
        }

        if (visibleUtf8.IsEmpty)
        {
            return;
        }

        if (!this.TryMarkUtf8Seen(internalName, visibleUtf8, snapshot))
        {
            return;
        }

        var visibleText = Encoding.UTF8.GetString(visibleUtf8);
        this.RecordVisibleText(internalName, pluginVersion, visibleText, kind, snapshot);
    }

    public void RecordPlainText(string pluginName, string text, string kind)
        => this.RecordPlainText(pluginName, text, kind, snapshot: null);

    internal void RecordPlainText(string pluginName, string text, string kind, TranslationSnapshot? snapshot)
    {
        if (string.IsNullOrWhiteSpace(pluginName) || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (TranslationTextPolicy.ContainsPrivateUseIcon(text))
        {
            return;
        }

        this.RecordVisibleText(pluginName, string.Empty, text, kind, snapshot);
    }

    public IReadOnlyList<string> GetRecordedPlugins()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in this.capturedByPlugin)
        {
            if (!kv.Value.IsEmpty)
            {
                names.Add(kv.Key);
            }
        }

        foreach (var kv in this.capturedPatternsByPlugin)
        {
            if (!kv.Value.IsEmpty)
            {
                names.Add(kv.Key);
            }
        }

        return names
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public int GetEntryCount(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return 0;
        }

        var entryCount = this.capturedByPlugin.TryGetValue(internalName, out var entries) ? entries.Count : 0;
        var patternCount = this.capturedPatternsByPlugin.TryGetValue(internalName, out var patterns) ? patterns.Count : 0;
        return entryCount + patternCount;
    }

    public int GetTotalEntryCount()
    {
        var total = 0;
        foreach (var kv in this.capturedByPlugin)
        {
            total += kv.Value.Count;
        }

        foreach (var kv in this.capturedPatternsByPlugin)
        {
            total += kv.Value.Count;
        }

        return total;
    }

    public IReadOnlyDictionary<string, string> GetCapturedEntries(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) ||
            !this.capturedByPlugin.TryGetValue(internalName, out var entries))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return new Dictionary<string, string>(entries, StringComparer.Ordinal);
    }

    public IReadOnlyList<PatternTranslationEntry> GetCapturedPatterns(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) ||
            !this.capturedPatternsByPlugin.TryGetValue(internalName, out var patterns) ||
            patterns.IsEmpty)
        {
            return Array.Empty<PatternTranslationEntry>();
        }

        return patterns
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => kv.Value.IsTemplate
                ? new PatternTranslationEntry
                {
                    Kind = kv.Value.Kind,
                    Template = kv.Key,
                    Translation = string.Empty,
                }
                : new PatternTranslationEntry
                {
                    Kind = kv.Value.Kind,
                    Pattern = kv.Key,
                    Replace = string.Empty,
                })
            .ToList();
    }

    public void ClearPlugin(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return;
        }

        this.capturedByPlugin.TryRemove(internalName, out _);
        this.capturedPatternsByPlugin.TryRemove(internalName, out _);
        this.skeletonFolder.ClearPlugin(internalName);
        this.pluginVersions.TryRemove(internalName, out _);
        this.seenUtf8ByPlugin.TryRemove(internalName, out _);
        this.untranslatedCountCache.TryRemove(internalName, out _);
        Interlocked.Increment(ref this.captureMutationVersion);
    }

    public void ClearAll()
    {
        this.capturedByPlugin.Clear();
        this.capturedPatternsByPlugin.Clear();
        this.skeletonFolder.ClearAll();
        this.pluginVersions.Clear();
        this.seenUtf8ByPlugin.Clear();
        this.untranslatedCountCache.Clear();
        Interlocked.Increment(ref this.captureMutationVersion);
    }

    public int GetNewUntranslatedCount(string internalName, TranslationRepository repository)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return 0;
        }

        var hasEntries = this.capturedByPlugin.TryGetValue(internalName, out var entries) && !entries.IsEmpty;
        var hasPatterns = this.capturedPatternsByPlugin.TryGetValue(internalName, out var patterns) && !patterns.IsEmpty;
        if (!hasEntries && !hasPatterns)
        {
            this.untranslatedCountCache.TryRemove(internalName, out _);
            return 0;
        }

        var snapshot = repository.GetSnapshot(internalName);
        var version = Volatile.Read(ref this.captureMutationVersion);
        if (this.untranslatedCountCache.TryGetValue(internalName, out var cached) &&
            cached.MutationVersion == version &&
            ReferenceEquals(cached.Snapshot, snapshot))
        {
            return cached.Count;
        }

        var count = 0;
        if (hasEntries && entries != null)
        {
            if (snapshot is null)
            {
                count += entries.Count;
            }
            else
            {
                foreach (var kv in entries)
                {
                    if (!snapshot.ContainsKey(kv.Key) && !snapshot.MatchesAnyPattern(kv.Key))
                    {
                        count++;
                    }
                }
            }
        }

        if (hasPatterns && patterns != null)
        {
            count += patterns.Count;
        }

        this.untranslatedCountCache[internalName] = new UntranslatedCountCacheEntry(version, snapshot, count);
        return count;
    }

    public void RemoveEntries(string internalName, IEnumerable<string> keys)
    {
        if (string.IsNullOrWhiteSpace(internalName) || keys is null)
        {
            return;
        }

        if (!this.capturedByPlugin.TryGetValue(internalName, out var entries))
        {
            return;
        }

        var removedAny = false;
        foreach (var key in keys)
        {
            if (!string.IsNullOrEmpty(key) && entries.TryRemove(key, out _))
            {
                removedAny = true;
            }
        }

        if (entries.IsEmpty)
        {
            this.capturedByPlugin.TryRemove(internalName, out _);
        }

        if (removedAny)
        {
            this.seenUtf8ByPlugin.TryRemove(internalName, out _);
            this.untranslatedCountCache.TryRemove(internalName, out _);
            Interlocked.Increment(ref this.captureMutationVersion);
        }
    }

    public string GetPluginVersion(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return string.Empty;
        }

        return this.pluginVersions.TryGetValue(internalName, out var ver) ? ver : string.Empty;
    }

    public string ExportPluginToUserOverride(string internalName, TranslationRepository repository)
    {
        var entries = this.GetCapturedEntries(internalName);
        var patterns = this.GetCapturedPatterns(internalName);
        var version = this.pluginVersions.TryGetValue(internalName, out var ver) ? ver : string.Empty;
        return repository.ExportIncrementalToUserOverride(internalName, version, entries, patterns);
    }

    public IReadOnlyCollection<string> GetObservedTexts(string internalName)
    {
        var result = this.activityTracker.GetObservedTexts(internalName);
        if (!string.IsNullOrWhiteSpace(internalName) &&
            this.capturedByPlugin.TryGetValue(internalName, out var captured))
        {
            foreach (var kv in captured)
            {
                result.Add(kv.Key);
            }
        }

        return result;
    }

    public IReadOnlyCollection<string> GetObservedPatternSamples(string internalName)
        => this.activityTracker.GetObservedPatternSamples(internalName);

    public IReadOnlyList<(string InternalName, string PluginVersion, IReadOnlyCollection<string> ObservedTexts, IReadOnlyCollection<string> PatternSamples)> GetAllObservedSnapshots()
    {
        var pluginNames = new HashSet<string>(this.activityTracker.GetTrackedPluginNames(), StringComparer.OrdinalIgnoreCase);
        var list = new List<(string, string, IReadOnlyCollection<string>, IReadOnlyCollection<string>)>(pluginNames.Count);
        foreach (var name in pluginNames)
        {
            var version = this.pluginVersions.TryGetValue(name, out var v) ? v : string.Empty;
            var texts = this.GetObservedTexts(name);
            var samples = this.GetObservedPatternSamples(name);
            if (texts.Count > 0 || samples.Count > 0)
            {
                list.Add((name, version, texts, samples));
            }
        }

        return list;
    }

    private void RecordVisibleText(
        string internalName,
        string pluginVersion,
        string visibleText,
        string kind,
        TranslationSnapshot? snapshot,
        bool allowComboColonSplit = true)
    {
        if (string.IsNullOrWhiteSpace(visibleText) || visibleText.Contains("##", StringComparison.Ordinal))
        {
            return;
        }

        var matchedWholePattern = false;
        if (snapshot != null)
        {
            if (snapshot.IsKnownTranslationValue(visibleText))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(pluginVersion))
            {
                this.pluginVersions[internalName] = pluginVersion;
            }

            matchedWholePattern = this.activityTracker.TrackObservedActiveText(internalName, visibleText, snapshot);
        }

        if (allowComboColonSplit &&
            this.TryRecordComboColonParts(internalName, pluginVersion, visibleText, kind, snapshot, matchedWholePattern))
        {
            return;
        }

        if (matchedWholePattern)
        {
            return;
        }

        if (TranslationTextPolicy.IsHighEntropyRepeatedIdList(visibleText))
        {
            return;
        }

        var literalPoolFilter = this.literalPoolFiltersByPlugin.TryGetValue(internalName, out var configuredPool)
            ? configuredPool
            : null;
        if (literalPoolFilter is not null && !literalPoolFilter.Contains(visibleText))
        {
            return;
        }

        var playerSnapshot = this.playerNameCache.Snapshot;
        var hasCjk = TranslationTextPolicy.ContainsCjk(visibleText);
        var hasPlayerName = PlayerNameCache.ContainsAny(visibleText, playerSnapshot);

        if (hasCjk || hasPlayerName)
        {
            if (TryAnonymizeToPattern(visibleText, playerSnapshot, out var pattern, out var isTemplate))
            {
                this.RecordCapturedPattern(internalName, pluginVersion, pattern, kind ?? string.Empty, isTemplate);
            }

            return;
        }

        if (!TranslationTextPolicy.IsValidEntryKey(visibleText, kind))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(pluginVersion))
        {
            this.pluginVersions[internalName] = pluginVersion;
        }

        var entries = this.capturedByPlugin.GetOrAdd(
            internalName,
            static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));

        if (entries.ContainsKey(visibleText))
        {
            return;
        }

        if (TextGeneralizer.TryGeneralizeTimestampText(visibleText, out var matchedTimestamp, out var timestampRuleKey, out var timestampIsTemplate))
        {
            this.RecordCapturedPattern(internalName, pluginVersion, timestampRuleKey, kind ?? string.Empty, timestampIsTemplate);
            return;
        }

        if (matchedTimestamp)
        {
            return;
        }

        if (TextGeneralizer.TryGeneralizeSemVerText(visibleText, out var matchedSemVer, out var semVerRuleKey, out var semVerIsTemplate))
        {
            this.RecordCapturedPattern(internalName, pluginVersion, semVerRuleKey, kind ?? string.Empty, semVerIsTemplate);
            return;
        }

        if (matchedSemVer)
        {
            return;
        }

        if (TextGeneralizer.TryGeneralizeRelativeTimeText(visibleText, out var matchedRelativeTime, out var relativeTimeRuleKey, out var relativeTimeIsTemplate))
        {
            this.RecordCapturedPattern(internalName, pluginVersion, relativeTimeRuleKey, kind ?? string.Empty, relativeTimeIsTemplate);
            return;
        }

        if (matchedRelativeTime)
        {
            return;
        }

        if (this.skeletonFolder.TryFold(
                internalName,
                visibleText,
                out var collapsedSamplesToRemove,
                out var upgradedRuleKey,
                out var upgradedIsTemplate))
        {
            var mutated = false;
            if (collapsedSamplesToRemove is not null)
            {
                for (var i = 0; i < collapsedSamplesToRemove.Count - 1; i++)
                {
                    if (entries.TryRemove(collapsedSamplesToRemove[i], out _))
                    {
                        mutated = true;
                    }
                }
            }

            if (!string.IsNullOrEmpty(upgradedRuleKey))
            {
                this.RecordCapturedPattern(internalName, pluginVersion, upgradedRuleKey, kind ?? string.Empty, upgradedIsTemplate);
            }
            else if (mutated)
            {
                Interlocked.Increment(ref this.captureMutationVersion);
            }

            return;
        }

        if (entries.TryAdd(visibleText, kind ?? string.Empty))
        {
            Interlocked.Increment(ref this.captureMutationVersion);
        }
    }

    private bool TryRecordComboColonParts(
        string internalName,
        string pluginVersion,
        string visibleText,
        string kind,
        TranslationSnapshot? snapshot,
        bool matchedWholePattern)
    {
        if (!string.Equals(kind, "ComboPreview", StringComparison.Ordinal) &&
            !string.Equals(kind, "Combo", StringComparison.Ordinal))
        {
            return false;
        }

        var colonIdx = visibleText.IndexOf(": ", StringComparison.Ordinal);
        if (colonIdx <= 0 || colonIdx + 2 >= visibleText.Length)
        {
            return false;
        }

        var prefix = visibleText[..colonIdx].Trim();
        var value = visibleText[(colonIdx + 2)..].Trim();
        if (prefix.Length == 0 || value.Length == 0)
        {
            return false;
        }

        var valueKnown = matchedWholePattern ||
                         (snapshot != null &&
                          (snapshot.ContainsKey(value) ||
                           snapshot.MatchesAnyPattern(value) ||
                           snapshot.IsKnownTranslationValue(value))) ||
                         (this.capturedByPlugin.TryGetValue(internalName, out var captured) &&
                          captured.ContainsKey(value));

        var prefixKnown = snapshot != null &&
                          (snapshot.ContainsKey(prefix) ||
                           snapshot.ContainsKey(prefix + ":") ||
                           snapshot.MatchesAnyPattern(prefix) ||
                           snapshot.IsKnownTranslationValue(prefix));

        if (valueKnown)
        {
            if (!prefixKnown)
            {
                this.RecordVisibleText(internalName, pluginVersion, prefix, "Combo", snapshot, allowComboColonSplit: false);
            }

            return true;
        }

        if (prefixKnown)
        {
            this.RecordVisibleText(internalName, pluginVersion, value, "Combo", snapshot, allowComboColonSplit: false);
            return true;
        }

        return false;
    }

    private void RecordCapturedPattern(
        string internalName,
        string pluginVersion,
        string patternKey,
        string kind,
        bool isTemplate)
    {
        if (!string.IsNullOrWhiteSpace(pluginVersion))
        {
            this.pluginVersions[internalName] = pluginVersion;
        }

        var patterns = this.capturedPatternsByPlugin.GetOrAdd(
            internalName,
            static _ => new ConcurrentDictionary<string, CapturedPatternRecord>(StringComparer.Ordinal));

        if (patterns.TryAdd(patternKey, new CapturedPatternRecord(kind, isTemplate)))
        {
            Interlocked.Increment(ref this.captureMutationVersion);
        }
    }

    private bool TryMarkUtf8Seen(string internalName, ReadOnlySpan<byte> visibleUtf8, TranslationSnapshot? snapshot)
    {
        var fp = ComputeUtf8Fingerprint(visibleUtf8);
        var namesVer = this.playerNameCache.Version;
        var state = this.seenUtf8ByPlugin.GetOrAdd(internalName, static _ => new PluginSeenUtf8State());

        lock (state.SyncRoot)
        {
            if (!ReferenceEquals(state.EpochSnapshot, snapshot) || state.EpochPlayerNamesVersion != namesVer)
            {
                state.Seen.Clear();
                state.EpochSnapshot = snapshot;
                state.EpochPlayerNamesVersion = namesVer;
            }

            if (state.Seen.Contains(fp))
            {
                return false;
            }

            if (state.Seen.Count >= MaxSeenUtf8PerPlugin)
            {
                state.Seen.Clear();
            }

            state.Seen.Add(fp);
            return true;
        }
    }

    private static Utf8Fingerprint ComputeUtf8Fingerprint(ReadOnlySpan<byte> utf8)
    {
        var h1 = FnvOffset1;
        var h2 = FnvOffset2;
        for (var i = 0; i < utf8.Length; i++)
        {
            var b = utf8[i];
            h1 ^= b;
            h1 *= FnvPrime1;
            h2 = ((h2 << 5) ^ (h2 >> 27) ^ b) * FnvPrime2;
        }

        return new Utf8Fingerprint(h1, h2, utf8.Length);
    }
}
