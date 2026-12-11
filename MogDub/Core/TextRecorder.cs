using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using MogDub.Models;

namespace MogDub.Core;

public sealed class TextRecorder
{
    private const long PlayerNameScanIntervalTicks = TimeSpan.TicksPerMillisecond * 1500;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> capturedByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> capturedPatternsByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, string> pluginVersions =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IObjectTable? objectTable;
    private string[] cachedPlayerNames = Array.Empty<string>();
    private long lastPlayerScanUtcTicks;

    public TextRecorder(IObjectTable? objectTable = null)
    {
        this.objectTable = objectTable;
    }

    public static bool ContainsCjk(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (IsCjkChar(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCjkChar(char ch)
        => ch is (>= '\u4E00' and <= '\u9FFF') or
                 (>= '\u3400' and <= '\u4DBF') or
                 (>= '\uF900' and <= '\uFAFF');

    public static bool IsValidEntryKey(string key, string kind)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (key.Contains("##", StringComparison.Ordinal))
        {
            return false;
        }

        if (ContainsCjk(key))
        {
            return false;
        }

        return !ImGuiIdHelper.IsNoiseForRecording(key);
    }

    public void UpdatePlayerNameCache(bool isRecordingActive)
    {
        if (!isRecordingActive || this.objectTable is null)
        {
            if (this.cachedPlayerNames.Length != 0)
            {
                this.cachedPlayerNames = Array.Empty<string>();
            }

            this.lastPlayerScanUtcTicks = 0;
            return;
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        if (this.lastPlayerScanUtcTicks != 0 && nowTicks - this.lastPlayerScanUtcTicks < PlayerNameScanIntervalTicks)
        {
            return;
        }

        this.lastPlayerScanUtcTicks = nowTicks;

        try
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var localPlayer = this.objectTable.LocalPlayer;
            if (localPlayer != null)
            {
                var localName = localPlayer.Name.TextValue;
                if (!string.IsNullOrWhiteSpace(localName))
                {
                    names.Add(localName);
                }
            }

            var count = this.objectTable.Length;
            for (var i = 0; i < count; i++)
            {
                var obj = this.objectTable[i];
                if (obj is IPlayerCharacter player)
                {
                    var name = player.Name.TextValue;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        names.Add(name);
                    }
                }
            }

            if (names.Count == 0)
            {
                this.cachedPlayerNames = Array.Empty<string>();
                return;
            }

            // Sort longer names first so full names replace before partial substrings
            var snapshot = names
                .OrderByDescending(static n => n.Length)
                .ThenBy(static n => n, StringComparer.Ordinal)
                .ToArray();
            this.cachedPlayerNames = snapshot;
        }
        catch
        {
            // Keep existing snapshot on transient object table access failure
        }
    }

    public static bool TryAnonymizeToPattern(
        string visibleText,
        IReadOnlyList<string>? cachedPlayerNames,
        out string pattern)
    {
        pattern = string.Empty;
        if (string.IsNullOrWhiteSpace(visibleText))
        {
            return false;
        }

        var len = visibleText.Length;
        var mask = new bool[len];
        var hasDynamicSegment = false;

        // 1. Mark cached player names
        if (cachedPlayerNames != null)
        {
            for (var n = 0; n < cachedPlayerNames.Count; n++)
            {
                var playerName = cachedPlayerNames[n];
                if (string.IsNullOrWhiteSpace(playerName) || playerName.Length < 2)
                {
                    continue;
                }

                var searchStart = 0;
                while (searchStart <= len - playerName.Length)
                {
                    var found = visibleText.IndexOf(playerName, searchStart, StringComparison.Ordinal);
                    if (found < 0)
                    {
                        break;
                    }

                    for (var k = found; k < found + playerName.Length; k++)
                    {
                        mask[k] = true;
                    }

                    hasDynamicSegment = true;
                    searchStart = found + playerName.Length;
                }
            }
        }

        // 2. Mark CJK ideograph runs (and bridge adjacent CJK runs separated only by CJK middle dot / space)
        var i = 0;
        while (i < len)
        {
            if (!IsCjkChar(visibleText[i]))
            {
                i++;
                continue;
            }

            var runStart = i;
            var runEnd = i + 1;
            while (runEnd < len)
            {
                if (IsCjkChar(visibleText[runEnd]))
                {
                    runEnd++;
                    continue;
                }

                // Bridge single separator like '·' or '-' or ' ' if immediately followed by another CJK ideograph
                if ((visibleText[runEnd] is '·' or '•' or '・' or '-') &&
                    runEnd + 1 < len &&
                    IsCjkChar(visibleText[runEnd + 1]))
                {
                    runEnd += 2;
                    continue;
                }

                break;
            }

            for (var k = runStart; k < runEnd; k++)
            {
                mask[k] = true;
            }

            hasDynamicSegment = true;
            i = runEnd;
        }

        if (!hasDynamicSegment)
        {
            return false;
        }

        // Verify remaining static context has at least 3 ASCII letters ([A-Za-z])
        var staticAsciiLetters = 0;
        for (var k = 0; k < len; k++)
        {
            if (!mask[k] && visibleText[k] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                staticAsciiLetters++;
            }
        }

        if (staticAsciiLetters < 3)
        {
            return false;
        }

        // Build ^...$ pattern with (.+) for masked segments and Regex.Escape for static parts
        var sb = new StringBuilder(len + 16);
        sb.Append('^');

        var pos = 0;
        var captureCount = 0;
        while (pos < len)
        {
            if (mask[pos])
            {
                while (pos < len && mask[pos])
                {
                    pos++;
                }

                sb.Append("(.+)");
                captureCount++;
            }
            else
            {
                var staticStart = pos;
                while (pos < len && !mask[pos])
                {
                    pos++;
                }

                var staticSlice = visibleText[staticStart..pos];
                sb.Append(Regex.Escape(staticSlice));
            }
        }

        sb.Append('$');

        if (captureCount == 0)
        {
            return false;
        }

        var candidate = sb.ToString();
        if (string.Equals(candidate, "^(.+)$", StringComparison.Ordinal))
        {
            return false;
        }

        pattern = candidate;
        return true;
    }

    private static bool ContainsAnyCachedPlayerName(string text, string[] playerNames)
    {
        if (playerNames.Length == 0 || string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < playerNames.Length; i++)
        {
            var name = playerNames[i];
            if (!string.IsNullOrEmpty(name) && text.Contains(name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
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

        var visibleText = Encoding.UTF8.GetString(visibleUtf8);
        if (string.IsNullOrWhiteSpace(visibleText) || visibleText.Contains("##", StringComparison.Ordinal))
        {
            return;
        }

        if (snapshot != null &&
            (snapshot.MatchesAnyPattern(visibleText) || snapshot.IsKnownTranslationValue(visibleText)))
        {
            return;
        }

        var playerSnapshot = this.cachedPlayerNames;
        var hasCjk = ContainsCjk(visibleText);
        var hasPlayerName = ContainsAnyCachedPlayerName(visibleText, playerSnapshot);

        if (hasCjk || hasPlayerName)
        {
            if (TryAnonymizeToPattern(visibleText, playerSnapshot, out var pattern))
            {
                if (!string.IsNullOrWhiteSpace(pluginVersion))
                {
                    this.pluginVersions[internalName] = pluginVersion;
                }

                var patterns = this.capturedPatternsByPlugin.GetOrAdd(
                    internalName,
                    static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));

                patterns.TryAdd(pattern, kind ?? string.Empty);
            }

            return;
        }

        if (!IsValidEntryKey(visibleText, kind))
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

        entries.TryAdd(visibleText, kind ?? string.Empty);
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
        foreach (var entries in this.capturedByPlugin.Values)
        {
            total += entries.Count;
        }

        foreach (var patterns in this.capturedPatternsByPlugin.Values)
        {
            total += patterns.Count;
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
            .Select(static kv => new PatternTranslationEntry
            {
                Kind = kv.Value,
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
        this.pluginVersions.TryRemove(internalName, out _);
    }

    public void ClearAll()
    {
        this.capturedByPlugin.Clear();
        this.capturedPatternsByPlugin.Clear();
        this.pluginVersions.Clear();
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
            return 0;
        }

        var snapshot = repository.GetSnapshot(internalName);
        var count = 0;

        if (hasEntries && entries != null)
        {
            if (snapshot is null)
            {
                count += entries.Count;
            }
            else
            {
                foreach (var key in entries.Keys)
                {
                    if (!snapshot.ContainsKey(key) && !snapshot.MatchesAnyPattern(key))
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

        foreach (var key in keys)
        {
            if (!string.IsNullOrEmpty(key))
            {
                entries.TryRemove(key, out _);
            }
        }

        if (entries.IsEmpty)
        {
            this.capturedByPlugin.TryRemove(internalName, out _);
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
}
