using System;
using System.Collections.Generic;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.Tests;

internal static class PolicyAndPatternEngineTests
{
    [TestFact]
    public static void TranslationTextPolicy_EnforcesUnifiedKeyAndTemplateGuardrails()
    {
        Assert.True(TranslationTextPolicy.IsValidEntryKey("Enable Auto Sync"));
        Assert.False(TranslationTextPolicy.IsValidEntryKey("已经汉化"));
        Assert.False(TranslationTextPolicy.IsValidEntryKey("Label##id"));
        Assert.False(TranslationTextPolicy.IsValidEntryKey("Icon \uE03C Label"));
        Assert.False(TranslationTextPolicy.IsValidEntryKey("IDs: A1B2C3, D4E5F6, 987654"));

        Assert.False(TranslationTextPolicy.IsValidStaticScanEntryKey("chara/human/c0101/animation/a0001/bt_common/emote/test.pap"));
        Assert.False(TranslationTextPolicy.IsValidStaticScanEntryKey("System.Collections.Generic.List"));
        Assert.False(TranslationTextPolicy.IsValidStaticScanEntryKey("%0.2f"));
        Assert.True(TranslationTextPolicy.IsValidStaticScanEntryKey("On/Off"));

        // Template static content rejects literal braces, CJK, URLs, and <3 ASCII letters
        Assert.True(TranslationTextPolicy.IsValidTemplateStaticContent("Loaded items: "));
        Assert.False(TranslationTextPolicy.IsValidTemplateStaticContent("Bad {literal} text"));
        Assert.False(TranslationTextPolicy.IsValidTemplateStaticContent("中文静态"));
        Assert.False(TranslationTextPolicy.IsValidTemplateStaticContent("ab"));
        Assert.False(TranslationTextPolicy.IsValidTemplateStaticContent("https://example.com/"));
    }

    [TestFact]
    public static void PatternRuleEngine_IndexedRedundancyAndAuditPrefilter_WorkCorrectly()
    {
        var patterns = new List<PatternTranslationEntry>
        {
            new() { Kind = "Text", Template = "Loaded {0:num} entries", Translation = "已加载 {0} 条词条" },
            new() { Kind = "Text", Template = "Target: {0}", Translation = "目标：{0}" },
        };

        var translatedIndex = PatternRuleEngine.CompileMaintenanceIndex(patterns, translatedOnly: true);
        Assert.Equal(2, translatedIndex.Count);

        Assert.True(translatedIndex.IsRedundant("Loaded 50 entries", ""));
        Assert.True(translatedIndex.IsRedundant("Loaded 50 entries", "已加载 50 条词条"));
        Assert.False(translatedIndex.IsRedundant("Loaded 50 entries", "特殊定制译文"));

        var coverageIndex = PatternRuleEngine.CompileStaticCoverageIndex(patterns);
        var translatedKeys = new HashSet<string>(StringComparer.Ordinal) { "Boss" };
        Assert.True(coverageIndex.IsCoveredByStaticCoverage("Loaded 12 entries", translatedKeys));
        Assert.True(coverageIndex.IsCoveredByStaticCoverage("Target: Boss", translatedKeys));
        Assert.False(coverageIndex.IsCoveredByStaticCoverage("Target: UntranslatedName", translatedKeys));

        // Sample matching with prefilter
        var samples = new List<string> { "Irrelevant", "Loaded 999 entries" };
        Assert.True(PatternRuleEngine.PatternMatchesAnySample(patterns[0], samples));
        Assert.False(PatternRuleEngine.PatternMatchesAnySample(patterns[1], samples));
    }

    [TestFact]
    public static void PrintfFormatPolicyAndCompatibilityGuard_WorkCorrectly()
    {
        // Pure printf formats are rejected for both recording and static scan
        Assert.False(TranslationTextPolicy.IsValidEntryKey("%.3f"));
        Assert.False(TranslationTextPolicy.IsValidEntryKey("%.0f%%"));
        Assert.False(TranslationTextPolicy.IsValidEntryKey("%d / %d"));
        Assert.False(TranslationTextPolicy.IsValidStaticScanEntryKey("%.1f°"));

        // Formats with English text are accepted
        Assert.True(TranslationTextPolicy.IsValidEntryKey("Turn %.1f"));
        Assert.True(TranslationTextPolicy.IsValidEntryKey("Ahead %.3f s"));
        Assert.True(TranslationTextPolicy.IsValidStaticScanEntryKey("Turn %.1f"));
        Assert.True(TranslationTextPolicy.IsValidStaticScanEntryKey("Ahead %.3f s"));

        // Printf specifier compatibility guard
        Assert.True(ImGuiHookManager.ArePrintfSpecifiersCompatible("Turn %.1f"u8, "转向 %.1f"u8));
        Assert.True(ImGuiHookManager.ArePrintfSpecifiersCompatible("Ahead %.3f s"u8, "提前 %.3f 秒"u8));
        Assert.True(ImGuiHookManager.ArePrintfSpecifiersCompatible("Opacity %.0f%%"u8, "不透明度 %.0f%%"u8));
        Assert.False(ImGuiHookManager.ArePrintfSpecifiersCompatible("Turn %.1f"u8, "转向 %s"u8));
        Assert.False(ImGuiHookManager.ArePrintfSpecifiersCompatible("Turn %.1f"u8, "转向 %.1f %.1f"u8));
        Assert.False(ImGuiHookManager.ArePrintfSpecifiersCompatible("Turn %.1f"u8, "转向"u8));
    }
}
