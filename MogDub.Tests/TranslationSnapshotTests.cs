using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.Tests;

internal static unsafe class TranslationSnapshotTests
{
    private static string ReadUtf8(byte* ptr, int len)
        => Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, len));

    [TestFact]
    public static void StaticExactAndIdSafeLookup_WorksAndPreservesImGuiId()
    {
        var entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
        {
            ["Settings"] = new() { Kind = "WindowTitle", Translation = "设置" },
            ["Enable"] = new() { Kind = "Checkbox", Translation = "启用" },
            ["Untranslated"] = new() { Kind = "Text", Translation = "" },
        };

        using var snapshot = new TranslationSnapshot("TestPlugin", TranslationSource.Bundled, entries);

        Assert.Equal(2, snapshot.EntryCount);
        Assert.True(snapshot.ContainsKey("Settings"));
        Assert.False(snapshot.ContainsKey("Untranslated"));

        Assert.True(snapshot.TryGetRawTranslation("Settings"u8, out var rawPtr, out var rawLen));
        Assert.Equal("设置", ReadUtf8(rawPtr, rawLen));

        Assert.True(snapshot.TryGetIdSafeTranslation("Settings"u8, out var idSafePtr, out var idSafeLen));
        Assert.Equal("设置###Settings", ReadUtf8(idSafePtr, idSafeLen));

        Assert.True(snapshot.TryGetIdSafeTranslation("Enable##row_42"u8, out var comboPtr, out var comboLen));
        Assert.Equal("启用##row_42", ReadUtf8(comboPtr, comboLen));

        Assert.False(snapshot.TryGetIdSafeTranslation("##HiddenOnly"u8, out _, out _));

        // Lazy IsKnownTranslationValue
        Assert.True(snapshot.IsKnownTranslationValue("设置"));
        Assert.True(snapshot.IsKnownTranslationValue("启用"));
        Assert.False(snapshot.IsKnownTranslationValue("Settings"));
    }

    [TestFact]
    public static void TemplateSlotSubTranslation_MultilineAndDelimitedFallback_Work()
    {
        var entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
        {
            ["Ready"] = new() { Kind = "Text", Translation = "就绪" },
            ["Paused"] = new() { Kind = "Text", Translation = "已暂停" },
            ["Click to toggle"] = new() { Kind = "Tooltip", Translation = "点击切换" },
        };

        var patterns = new List<PatternTranslationEntry>
        {
            new() { Kind = "Text", Template = "Status: {0}", Translation = "状态：{0}" },
            new() { Kind = "Text", Template = "Loaded {0:num} items", Translation = "已加载 {0} 项" },
            new() { Kind = "Text", Template = "Untranslated {0:num}", Translation = "" },
        };

        using var snapshot = new TranslationSnapshot("TestPlugin", TranslationSource.Merged, entries, patterns);

        Assert.Equal(2, snapshot.PatternCount);
        Assert.True(snapshot.MatchesTranslatedPattern("Loaded 42 items"));
        Assert.False(snapshot.MatchesTranslatedPattern("Untranslated 99"));
        // Lazy allValidPatternIndex covers untranslated patterns too
        Assert.True(snapshot.MatchesAnyPattern("Untranslated 99"));

        // Slot sub-translation
        Assert.True(snapshot.TryTranslatePlainText("Status: Ready", out var statusTrans));
        Assert.Equal("状态：就绪", statusTrans);

        // Numeric template
        Assert.True(snapshot.TryTranslatePlainText("Loaded 128 items", out var loadedTrans));
        Assert.Equal("已加载 128 项", loadedTrans);

        // Multiline fallback
        Assert.True(snapshot.TryTranslatePlainText("Status: Ready\nClick to toggle", out var multiTrans));
        Assert.Equal("状态：就绪\n点击切换", multiTrans);

        // Delimited inline list fallback
        Assert.True(snapshot.TryTranslatePlainText("Ready | Paused", out var delimTrans));
        Assert.Equal("就绪 | 已暂停", delimTrans);

        // Template slot containing delimited inline list
        Assert.True(snapshot.TryTranslatePlainText("Status: Ready | Paused", out var nestedDelimTrans));
        Assert.Equal("状态：就绪 | 已暂停", nestedDelimTrans);
    }

    [TestFact]
    public static void EightThousandEntriesAndComboOverflow_StayBoundedAndFreeDeferredPointers()
    {
        var entries = new Dictionary<string, TranslationEntry>(8000, StringComparer.Ordinal);
        for (var i = 0; i < 8000; i++)
        {
            entries[$"Action Entry Label {i}"] = new TranslationEntry
            {
                Kind = "Button",
                Translation = $"动作词条标签 {i}",
            };
        }

        var deferredFreed = new List<nint>();
        using (var snapshot = new TranslationSnapshot(
                   "BigPlugin",
                   TranslationSource.Bundled,
                   entries,
                   patterns: null,
                   enqueueDeferredFree: ptr => deferredFreed.Add(ptr)))
        {
            Assert.Equal(8000, snapshot.EntryCount);
            Assert.True(snapshot.TryTranslatePlainText("Action Entry Label 0", out var first));
            Assert.Equal("动作词条标签 0", first);
            Assert.True(snapshot.TryTranslatePlainText("Action Entry Label 7999", out var last));
            Assert.Equal("动作词条标签 7999", last);

            // Push 3,500 distinct dynamic ##id combos (> 2,048 static combo cap + 1,024 LRU cap)
            for (var i = 0; i < 3500; i++)
            {
                var utf8 = Encoding.UTF8.GetBytes($"Action Entry Label 0##dynamic_row_{i}");
                Assert.True(snapshot.TryGetIdSafeTranslation(utf8, out var ptr, out var len));
                Assert.Equal($"动作词条标签 0##dynamic_row_{i}", ReadUtf8(ptr, len));
            }

            // Overflow beyond lock-free combo table (2,048) + positive LRU (1,024) must trigger evictions
            Assert.True(deferredFreed.Count > 300, $"Expected > 300 deferred native frees, got {deferredFreed.Count}");
        }

        // Free deferred pointers cleanly after snapshot disposal
        for (var i = 0; i < deferredFreed.Count; i++)
        {
            Marshal.FreeHGlobal(deferredFreed[i]);
        }
    }

    [TestFact]
    public static void DisposedSnapshot_SafelyReturnsFalse()
    {
        var entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
        {
            ["Hello"] = new() { Kind = "Text", Translation = "你好" },
        };

        var snapshot = new TranslationSnapshot("TestPlugin", TranslationSource.Bundled, entries);
        snapshot.Dispose();
        snapshot.Dispose(); // idempotent

        Assert.False(snapshot.TryGetRawTranslation("Hello"u8, out _, out _));
        Assert.False(snapshot.TryGetIdSafeTranslation("Hello"u8, out _, out _));
        Assert.False(snapshot.ContainsKey("Hello"));
        Assert.False(snapshot.IsKnownTranslationValue("你好"));
    }

    [TestFact]
    public static void ColonCompositeFallback_TranslatesPartialAndFullComboPreviews()
    {
        var partialEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
        {
            ["Front Facing Target"] = new() { Kind = "Text", Translation = "面对目标" },
            ["Back Facing Target"] = new() { Kind = "Text", Translation = "背对目标" },
        };

        using (var partialSnapshot = new TranslationSnapshot("Plappy", TranslationSource.Bundled, partialEntries))
        {
            Assert.True(partialSnapshot.TryTranslatePlainText("Rotation Toggle: Front Facing Target", out var partialTrans));
            Assert.Equal("Rotation Toggle: 面对目标", partialTrans);

            Assert.False(partialSnapshot.TryTranslatePlainText("Unknown Group: Unknown Option", out _));
        }

        var fullEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
        {
            ["Rotation Toggle"] = new() { Kind = "Combo", Translation = "旋转切换" },
            ["Front Facing Target"] = new() { Kind = "Text", Translation = "面对目标" },
            ["Facing Mode:"] = new() { Kind = "Combo", Translation = "朝向模式：" },
        };

        var patterns = new List<PatternTranslationEntry>
        {
            new() { Kind = "Combo", Template = "{0}: Automatic", Translation = "{0}：自动" },
        };

        using var fullSnapshot = new TranslationSnapshot("Plappy", TranslationSource.Merged, fullEntries, patterns);

        Assert.True(fullSnapshot.TryTranslatePlainText("Rotation Toggle: Front Facing Target", out var fullTrans));
        Assert.Equal("旋转切换: 面对目标", fullTrans);

        Assert.True(fullSnapshot.TryTranslatePlainText("Facing Mode: Front Facing Target", out var colonIncludedTrans));
        Assert.Equal("朝向模式：面对目标", colonIncludedTrans);

        Assert.True(fullSnapshot.TryTranslatePlainText("Rotation Toggle: Automatic", out var patternSlotTrans));
        Assert.Equal("旋转切换：自动", patternSlotTrans);

        // Prose sentences with ": " must not be half-translated when only a short left word matches
        var proseEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal)
        {
            ["Click"] = new() { Kind = "Text", Translation = "点击" },
            ["Off"] = new() { Kind = "Text", Translation = "关闭" },
        };
        using var proseSnapshot = new TranslationSnapshot("ProsePlugin", TranslationSource.Bundled, proseEntries);
        Assert.False(proseSnapshot.TryTranslatePlainText("Click: one puff. Hold: for as long as you hold.", out _));
        Assert.False(proseSnapshot.TryTranslatePlainText("Off: it only bounces around on the floor when you throw it hard enough.", out _));
    }
}
