using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace MogDub.Core;

internal sealed class ObservedActivityTracker
{
    private const int MaxObservedTextsPerPlugin = 16384;
    private const int MaxObservedPatternSamplesPerPlugin = 4096;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> observedTextsByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> observedPatternSamplesByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    public bool TrackObservedActiveText(
        string internalName,
        string visibleText,
        TranslationSnapshot snapshot)
    {
        var matchedWholePattern = this.TrackObservedCandidate(internalName, visibleText, snapshot);

        if (visibleText.IndexOf('\n') >= 0)
        {
            var lines = visibleText.Split('\n');
            var limit = Math.Min(lines.Length, 64);
            for (var i = 0; i < limit; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (!string.IsNullOrWhiteSpace(line))
                {
                    this.TrackObservedCandidate(internalName, line, snapshot);
                }
            }
        }

        return matchedWholePattern;
    }

    public HashSet<string> GetObservedTexts(string internalName)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return result;
        }

        if (this.observedTextsByPlugin.TryGetValue(internalName, out var observed))
        {
            foreach (var kv in observed)
            {
                result.Add(kv.Key);
            }
        }

        return result;
    }

    public IReadOnlyCollection<string> GetObservedPatternSamples(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) ||
            !this.observedPatternSamplesByPlugin.TryGetValue(internalName, out var samples))
        {
            return Array.Empty<string>();
        }

        var list = new List<string>(samples.Count);
        foreach (var kv in samples)
        {
            list.Add(kv.Key);
        }

        return list;
    }

    public IEnumerable<string> GetTrackedPluginNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in this.observedTextsByPlugin)
        {
            names.Add(kv.Key);
        }

        foreach (var kv in this.observedPatternSamplesByPlugin)
        {
            names.Add(kv.Key);
        }

        return names;
    }

    private bool TrackObservedCandidate(string internalName, string candidate, TranslationSnapshot snapshot)
    {
        if (snapshot.ContainsKey(candidate))
        {
            AddObservedItem(this.observedTextsByPlugin, internalName, candidate, MaxObservedTextsPerPlugin);
        }

        if (snapshot.MatchesAnyPattern(candidate))
        {
            AddObservedItem(this.observedPatternSamplesByPlugin, internalName, candidate, MaxObservedPatternSamplesPerPlugin);
            return true;
        }

        return false;
    }

    private static void AddObservedItem(
        ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> map,
        string internalName,
        string item,
        int maxCount)
    {
        var set = map.GetOrAdd(
            internalName,
            static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        if (set.Count < maxCount)
        {
            set.TryAdd(item, 0);
        }
    }
}
