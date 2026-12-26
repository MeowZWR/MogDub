using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.Tests;

internal static class TranslationRepositoryTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "MogDubRepoTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteTranslationJson(string path, TranslationFile file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    [TestFact]
    public static void ReloadAll_MergesBundledAndUserOverrideRespectingPriorityModes()
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = new Configuration();
            using var repo = new TranslationRepository(tempDir, config);

            WriteTranslationJson(
                Path.Combine(repo.OfficialDirectory, "SamplePlugin.json"),
                new TranslationFile
                {
                    InternalName = "SamplePlugin",
                    PluginVersion = "1.0.0",
                    Entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
                    {
                        ["Save"] = new() { Kind = "Button", Translation = "保存(官方)" },
                        ["Cancel"] = new() { Kind = "Button", Translation = "取消" },
                    },
                });

            WriteTranslationJson(
                Path.Combine(repo.UserOverrideDirectory, "SamplePlugin.json"),
                new TranslationFile
                {
                    InternalName = "SamplePlugin",
                    PluginVersion = "1.1.0",
                    Entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
                    {
                        ["Save"] = new() { Kind = "Button", Translation = "保存(本地)" },
                        ["Extra"] = new() { Kind = "Button", Translation = "额外" },
                    },
                });

            repo.SyncActivePlugins(["SamplePlugin"]);
            repo.ReloadAll();

            var infos = repo.GetAllPluginInfos();
            Assert.Equal(1, infos.Count);
            Assert.Equal(3, infos[0].TranslatedEntries);

            var snap = repo.GetSnapshot("SamplePlugin");
            Assert.NotNull(snap);
            Assert.True(snap!.TryTranslatePlainText("Save", out var bundledFirstSave));
            Assert.Equal("保存(官方)", bundledFirstSave);
            Assert.True(snap.TryTranslatePlainText("Extra", out var extraTrans));
            Assert.Equal("额外", extraTrans);

            // Switch to LocalFirst
            config.SetPriorityMode("SamplePlugin", TranslationPriorityMode.LocalFirst);
            repo.ReloadPlugin("SamplePlugin");
            snap = repo.GetSnapshot("SamplePlugin");
            Assert.NotNull(snap);
            Assert.True(snap!.TryTranslatePlainText("Save", out var localFirstSave));
            Assert.Equal("保存(本地)", localFirstSave);

            // Resident metrics reflect active snapshot
            var metrics = repo.GetResidentMetrics();
            Assert.Equal(1, metrics.ActiveSnapshotCount);
            Assert.Equal(3, metrics.ResidentEntryCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestFact]
    public static void ExportForRelease_And_CleanInvalidEntries_FilterNoiseAndRedundantKeys()
    {
        var tempDir = CreateTempDir();
        try
        {
            using var repo = new TranslationRepository(tempDir);
            WriteTranslationJson(
                Path.Combine(repo.UserOverrideDirectory, "SamplePlugin.json"),
                new TranslationFile
                {
                    InternalName = "SamplePlugin",
                    PluginVersion = "2.0.0",
                    Entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
                    {
                        ["Valid Label"] = new() { Kind = "Text", Translation = "有效标签" },
                        ["Untranslated Key"] = new() { Kind = "Text", Translation = "" },
                        ["12:34:56"] = new() { Kind = "Text", Translation = "" },
                        ["Count: 15"] = new() { Kind = "Text", Translation = "数量：15" },
                    },
                    Patterns =
                    [
                        new PatternTranslationEntry
                        {
                            Kind = "Text",
                            Template = "Count: {0:num}",
                            Translation = "数量：{0}",
                        },
                    ],
                });

            repo.ReloadAll();

            var release = repo.ExportForRelease("SamplePlugin", "2.0.0");
            Assert.True(release.Success, release.Message);
            Assert.NotNull(release.OutputPath);
            Assert.True(File.Exists(release.OutputPath!));
            Assert.Equal(2, release.ExportedCount); // Valid Label + pattern
            Assert.Equal(1, release.FilteredRedundantByPatternCount);
            Assert.Equal(1, release.FilteredInvalidCount);
            Assert.Equal(1, release.FilteredUntranslatedCount);

            var clean = repo.CleanInvalidEntries("SamplePlugin");
            Assert.True(clean.Success, clean.Message);
            Assert.True(clean.RemovedCount >= 2);
            Assert.Equal(1, clean.RemovedRedundantByPatternCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestFact]
    public static void CleanInvalidEntries_PreservesUncoveredSentencesAndCleansInvalidTemplates_AndMergeUpgradesPrintfKind()
    {
        var tempDir = CreateTempDir();
        try
        {
            using var repo = new TranslationRepository(tempDir);
            WriteTranslationJson(
                Path.Combine(repo.UserOverrideDirectory, "EntwineLike.json"),
                new TranslationFile
                {
                    InternalName = "EntwineLike",
                    PluginVersion = "1.0.0",
                    Entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
                    {
                        ["Entwine is off. Switch it on first."] = new() { Kind = "Text", Translation = "" },
                        ["Not for their body."] = new() { Kind = "Text", Translation = "" },
                        ["Count: 12"] = new() { Kind = "Text", Translation = "" },
                        ["On your screen: ."] = new() { Kind = "Text", Translation = "" },
                        [" and "] = new() { Kind = "Text", Translation = "" },
                        ["Within %.0f m"] = new() { Kind = "Text", Translation = "" },
                    },
                    Patterns =
                    [
                        new PatternTranslationEntry
                        {
                            Kind = "Text",
                            Template = "Entwine {0}",
                            Translation = "缠绕 {0}",
                        },
                        new PatternTranslationEntry
                        {
                            Kind = "Text",
                            Template = "Not {0}",
                            Translation = "",
                        },
                        new PatternTranslationEntry
                        {
                            Kind = "Text",
                            Template = "Count: {0:num}",
                            Translation = "数量：{0}",
                        },
                        new PatternTranslationEntry
                        {
                            Kind = "Text",
                            Template = "Game file: chara/human/c{0:num}/animation/a0001/bt_common/#{1:num}.pap",
                            Translation = "",
                        },
                        new PatternTranslationEntry
                        {
                            Kind = "Text",
                            Template = "{0}%.0f / min",
                            Translation = "",
                        },
                        new PatternTranslationEntry
                        {
                            Kind = "Text",
                            Template = "Hand on {0}'s {1}\n\nNot there now: .",
                            Translation = "",
                        },
                    ],
                });

            repo.ReloadAll();

            // Merge should upgrade existing "Text" printf entry kind to "PrintfFormat"
            var merge = repo.MergeStaticScanToUserOverride(
                "EntwineLike",
                "1.1.0",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Within %.0f m"] = "PrintfFormat" },
                Array.Empty<PatternTranslationEntry>());
            Assert.True(merge.Success, merge.Message);

            var clean = repo.CleanInvalidEntries("EntwineLike");
            Assert.True(clean.Success, clean.Message);

            var userPath = repo.GetUserOverrideFilePath("EntwineLike");
            Assert.NotNull(userPath);
            Assert.True(TranslationRepository.TryValidateTranslationFile(userPath!, "EntwineLike", out var parsed, out _));

            // Legitimate untranslated sentences matched only by loose {0} patterns must be preserved
            Assert.True(parsed!.Entries.ContainsKey("Entwine is off. Switch it on first."));
            Assert.True(parsed.Entries.ContainsKey("Not for their body."));
            Assert.True(parsed.Entries.TryGetValue("Within %.0f m", out var printfEntry));
            Assert.Equal("PrintfFormat", printfEntry!.Kind);

            // Truly covered numeric entry, empty-slot artifact, and whitespace fragment must be removed
            Assert.False(parsed.Entries.ContainsKey("Count: 12"));
            Assert.False(parsed.Entries.ContainsKey("On your screen: ."));
            Assert.False(parsed.Entries.ContainsKey(" and "));

            // Invalid untranslated templates must be removed
            Assert.NotNull(parsed.Patterns);
            Assert.False(parsed.Patterns!.Exists(static p => p.Template == "{0}%.0f / min"));
            Assert.False(parsed.Patterns.Exists(static p => p.Template != null && p.Template.Contains(".pap", StringComparison.Ordinal)));
            Assert.False(parsed.Patterns.Exists(static p => p.Template != null && p.Template.Contains(": .", StringComparison.Ordinal)));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestFact]
    public static void StaleAuditPrune_And_StaticScanAutoRevival_RoundTrip()
    {
        var tempDir = CreateTempDir();
        try
        {
            using var repo = new TranslationRepository(tempDir);
            WriteTranslationJson(
                Path.Combine(repo.UserOverrideDirectory, "SamplePlugin.json"),
                new TranslationFile
                {
                    InternalName = "SamplePlugin",
                    PluginVersion = "1.0.0",
                    Entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
                    {
                        ["Active Label"] = new() { Kind = "Text", Translation = "活跃标签" },
                        ["Removed Old Label"] = new() { Kind = "Text", Translation = "已移除旧标签" },
                    },
                });

            repo.ReloadAll();

            var scanResult = new StaticScanResult(
                Success: true,
                Message: "ok",
                AssemblyPath: null,
                Entries: new Dictionary<string, string>(StringComparer.Ordinal) { ["Active Label"] = "Text" },
                Patterns: Array.Empty<PatternTranslationEntry>(),
                ScannedMethodCount: 1,
                ScannedAssemblyCount: 1,
                LiteralPool: new HashSet<string>(StringComparer.Ordinal) { "Active Label" });

            var report = repo.AuditStaleEntries("SamplePlugin", "2.0.0", scanResult, null, null, null);
            Assert.True(report.Success, report.Message);
            Assert.Equal(1, report.StaleUserEntryKeys.Count);
            Assert.True(report.StaleUserEntryKeys.Contains("Removed Old Label"));

            var prune = repo.ApplyStalePrune(report, pruneUserOverride: true, pruneOfficial: false, includePatterns: true);
            Assert.True(prune.Success, prune.Message);
            Assert.Equal(1, prune.RemovedUserEntriesCount);
            Assert.Equal(1, prune.ArchivedEntriesCount);

            // Re-introduce the removed label in a later static scan -> translation must auto-revive from _archive
            var revivedScan = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Active Label"] = "Text",
                ["Removed Old Label"] = "Text",
            };
            var merge = repo.MergeStaticScanToUserOverride("SamplePlugin", "2.1.0", revivedScan, Array.Empty<PatternTranslationEntry>());
            Assert.True(merge.Success, merge.Message);
            Assert.Contains("已从历史归档自动恢复 1 条译文", merge.Message);

            var userPath = repo.GetUserOverrideFilePath("SamplePlugin");
            Assert.NotNull(userPath);
            Assert.True(TranslationRepository.TryValidateTranslationFile(userPath!, "SamplePlugin", out var parsed, out _));
            Assert.Equal("已移除旧标签", parsed!.Entries["Removed Old Label"].Translation);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestFact]
    public static void PinnedEntriesAndPatterns_SurviveStaleAuditAndReleaseExport()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "MogDubRepoTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            using var repo = new TranslationRepository(tempDir);
            WriteTranslationJson(
                Path.Combine(repo.UserOverrideDirectory, "Plappy.json"),
                new TranslationFile
                {
                    InternalName = "Plappy",
                    PluginVersion = "1.0.1.0",
                    Entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
                    {
                        ["Active Label"] = new() { Kind = "Text", Translation = "活跃标签" },
                        ["Big spoon"] = new() { Kind = "Text", Translation = "外侧环抱", Pinned = true },
                        ["Unpinned Stale Label"] = new() { Kind = "Text", Translation = "未锁定过期词条" },
                    },
                    Patterns =
                    [
                        new PatternTranslationEntry
                        {
                            Kind = "Text",
                            Template = "Custom Role: {0}",
                            Translation = "自定义角色：{0}",
                            Pinned = true,
                        },
                        new PatternTranslationEntry
                        {
                            Kind = "Text",
                            Template = "Old Unmatched Pattern: {0}",
                            Translation = "旧未命中模板：{0}",
                        },
                    ],
                });

            repo.ReloadAll();

            var scanResult = new StaticScanResult(
                Success: true,
                Message: "ok",
                AssemblyPath: null,
                Entries: new Dictionary<string, string>(StringComparer.Ordinal) { ["Active Label"] = "Text" },
                Patterns: Array.Empty<PatternTranslationEntry>(),
                ScannedMethodCount: 1,
                ScannedAssemblyCount: 1,
                LiteralPool: new HashSet<string>(StringComparer.Ordinal) { "Active Label" });

            var report = repo.AuditStaleEntries("Plappy", "1.0.2.0", scanResult, null, null, null);
            Assert.True(report.Success, report.Message);
            Assert.Equal(2, report.KeptByPinnedCount);
            Assert.False(report.StaleUserEntryKeys.Contains("Big spoon"), "Pinned entry must not be marked stale");
            Assert.True(report.StaleUserEntryKeys.Contains("Unpinned Stale Label"), "Unpinned stale entry should be marked stale");
            Assert.False(report.StaleUserPatternKeys.Contains("Custom Role: {0}"), "Pinned pattern must not be marked stale");
            Assert.True(report.StaleUserPatternKeys.Contains("Old Unmatched Pattern: {0}"), "Unpinned stale pattern should be marked stale");

            var release = repo.ExportForRelease("Plappy", "1.0.2.0", includeUntranslated: false);
            Assert.True(release.Success, release.Message);
            Assert.NotNull(release.OutputPath);
            Assert.True(TranslationRepository.TryValidateTranslationFile(release.OutputPath!, "Plappy", out var releasedFile, out _));
            Assert.True(releasedFile!.Entries["Big spoon"].Pinned, "Release export must preserve Pinned=true on entries");
            Assert.False(releasedFile.Entries["Active Label"].Pinned, "Unpinned entry should remain Pinned=false");
            Assert.True(releasedFile.Patterns!.Single(p => p.Template == "Custom Role: {0}").Pinned, "Release export must preserve Pinned=true on patterns");

            // Ensure default Pinned=false is omitted from serialized JSON
            var rawJson = File.ReadAllText(release.OutputPath!);
            Assert.Contains("\"pinned\": true", rawJson);
            Assert.False(rawJson.Contains("\"pinned\": false", StringComparison.Ordinal), "Default pinned=false should be omitted from JSON");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
