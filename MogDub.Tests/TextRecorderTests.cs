using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.Tests;

internal static class TextRecorderTests
{
    [TestFact]
    public static void RecordUtf8_DeduplicatesAndStripsImGuiIdAndSkipsNoise()
    {
        var recorder = new TextRecorder();
        var entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
        {
            ["Existing Key"] = new() { Kind = "Button", Translation = "已有词条" },
        };

        using var snapshot = new TranslationSnapshot("DemoPlugin", TranslationSource.Bundled, entries);

        recorder.RecordUtf8("DemoPlugin", "1.0.0", "Open Settings##btn_1"u8, "Button", stripImGuiId: true, snapshot);
        recorder.RecordUtf8("DemoPlugin", "1.0.0", "Open Settings##btn_1"u8, "Button", stripImGuiId: true, snapshot);
        recorder.RecordUtf8("DemoPlugin", "1.0.0", "##OnlyId"u8, "Button", stripImGuiId: true, snapshot);
        recorder.RecordUtf8("DemoPlugin", "1.0.0", "12:34:56"u8, "Text", stripImGuiId: false, snapshot);
        recorder.RecordUtf8("DemoPlugin", "1.0.0", Encoding.UTF8.GetBytes("已有词条"), "Button", stripImGuiId: false, snapshot);

        var captured = recorder.GetCapturedEntries("DemoPlugin");
        Assert.Equal(1, captured.Count);
        Assert.True(captured.ContainsKey("Open Settings"));
    }

    [TestFact]
    public static void ImmediateGeneralization_HandlesTimestampSemVerAndRelativeTime()
    {
        var recorder = new TextRecorder();

        recorder.RecordPlainText("DemoPlugin", "Copy version 1.2.345", "Button");
        recorder.RecordPlainText("DemoPlugin", "Updated 5 minutes ago", "Text");
        recorder.RecordPlainText("DemoPlugin", "Last synced at 2026-12-24 14:30:00", "Text");

        var capturedEntries = recorder.GetCapturedEntries("DemoPlugin");
        var capturedPatterns = recorder.GetCapturedPatterns("DemoPlugin");

        Assert.Equal(0, capturedEntries.Count);
        Assert.Equal(3, capturedPatterns.Count);
    }

    [TestFact]
    public static void DynamicNumericSkeleton_CollapsesAfterThreeDistinctSamples()
    {
        var recorder = new TextRecorder();

        recorder.RecordPlainText("DemoPlugin", "Remaining items: 10", "Text");
        recorder.RecordPlainText("DemoPlugin", "Remaining items: 20", "Text");
        Assert.Equal(2, recorder.GetCapturedEntries("DemoPlugin").Count);
        Assert.Equal(0, recorder.GetCapturedPatterns("DemoPlugin").Count);

        recorder.RecordPlainText("DemoPlugin", "Remaining items: 30", "Text");
        Assert.Equal(0, recorder.GetCapturedEntries("DemoPlugin").Count);
        var patterns = recorder.GetCapturedPatterns("DemoPlugin");
        Assert.Equal(1, patterns.Count);
        Assert.True(patterns[0].IsTemplate);
        Assert.Equal("Remaining items: {0:num}", patterns[0].Template);
    }

    [TestFact]
    public static void GetNewUntranslatedCount_UpdatesAcrossCapturesAndSnapshotReloads()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "MogDubTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            using var repo = new TranslationRepository(tempDir);
            var recorder = new TextRecorder();

            recorder.RecordPlainText("DemoPlugin", "Alpha Option", "Checkbox");
            recorder.RecordPlainText("DemoPlugin", "Beta Option", "Checkbox");
            Assert.Equal(2, recorder.GetNewUntranslatedCount("DemoPlugin", repo));

            // Add third entry -> cache invalidates automatically
            recorder.RecordPlainText("DemoPlugin", "Gamma Option", "Checkbox");
            Assert.Equal(3, recorder.GetNewUntranslatedCount("DemoPlugin", repo));

            // Remove one entry -> cache invalidates automatically
            recorder.RemoveEntries("DemoPlugin", ["Beta Option"]);
            Assert.Equal(2, recorder.GetNewUntranslatedCount("DemoPlugin", repo));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestFact]
    public static void LiteralPoolFilter_AllowsBuiltInLiteralsAndBlocksExternalData()
    {
        var recorder = new TextRecorder();
        var pool = new HashSet<string>(StringComparer.Ordinal) { "Giver", "Receiver" };

        recorder.SetLiteralPoolFilter("Plappy", pool);
        Assert.True(recorder.HasLiteralPoolFilter("Plappy"));

        // Built-in literals pass through; external mod names and author lines are blocked
        recorder.RecordUtf8("Plappy", "1.0.1.0", Encoding.UTF8.GetBytes("Giver"), "Text", stripImGuiId: false);
        recorder.RecordUtf8("Plappy", "1.0.1.0", Encoding.UTF8.GetBytes("Receiver"), "Text", stripImGuiId: false);
        recorder.RecordUtf8("Plappy", "1.0.1.0", Encoding.UTF8.GetBytes("[IVCS] External Mod Name"), "Text", stripImGuiId: false);
        recorder.RecordUtf8("Plappy", "1.0.1.0", Encoding.UTF8.GetBytes("by SomeAuthor"), "Text", stripImGuiId: false);

        var filtered = recorder.GetCapturedEntries("Plappy");
        Assert.Equal(2, filtered.Count);
        Assert.True(filtered.ContainsKey("Giver"));
        Assert.True(filtered.ContainsKey("Receiver"));
        Assert.False(filtered.ContainsKey("[IVCS] External Mod Name"));
        Assert.False(filtered.ContainsKey("by SomeAuthor"));

        // Clearing filter switches back to full capture and resets seen-UTF8 dedup so previously blocked text can be captured
        recorder.SetLiteralPoolFilter("Plappy", null);
        Assert.False(recorder.HasLiteralPoolFilter("Plappy"));
        recorder.RecordUtf8("Plappy", "1.0.1.0", Encoding.UTF8.GetBytes("[IVCS] External Mod Name"), "Text", stripImGuiId: false);
        Assert.True(recorder.GetCapturedEntries("Plappy").ContainsKey("[IVCS] External Mod Name"));
    }

    [TestFact]
    public static void ComboPreviewColonComposite_CapturesUntranslatedPrefixSeparately()
    {
        var recorder = new TextRecorder();
        var entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
        {
            ["Front Facing Target"] = new() { Kind = "Text", Translation = "面对目标" },
        };
        var patterns = new List<PatternTranslationEntry>
        {
            new() { Kind = "Combo", Template = "{0}: Automatic", Translation = "{0}：自动" },
        };

        using var snapshot = new TranslationSnapshot("Plappy", TranslationSource.Bundled, entries, patterns);

        // Right-hand value is already in snapshot -> splits and records untranslated prefix only
        recorder.RecordUtf8("Plappy", "1.0.1.0", "Rotation Toggle: Front Facing Target"u8, "ComboPreview", stripImGuiId: false, snapshot);
        // Whole string matches "{0}: Automatic" pattern -> still records untranslated prefix
        recorder.RecordUtf8("Plappy", "1.0.1.0", "Pose Variant: Automatic"u8, "ComboPreview", stripImGuiId: false, snapshot);

        var captured = recorder.GetCapturedEntries("Plappy");
        Assert.True(captured.ContainsKey("Rotation Toggle"), "Should capture 'Rotation Toggle' from ComboPreview");
        Assert.True(captured.ContainsKey("Pose Variant"), "Should capture 'Pose Variant' from pattern-matched ComboPreview");
        Assert.False(captured.ContainsKey("Rotation Toggle: Front Facing Target"), "Should not record redundant full composite");
    }
}
