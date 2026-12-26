using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MogDub.Models;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MogDub.Core;

public static partial class StaticIlScanner
{
    private static void ExtractUiTargetWithCase(EvalValue argVal, UiParamTarget target, ScanContext context)
    {
        var caseTransform = target.CaseTransform;
        if (caseTransform == StringCaseTransform.None || (caseTransform & StringCaseTransform.Original) != 0)
        {
            ExtractUiTargetValue(argVal, target, context);
        }

        if ((caseTransform & StringCaseTransform.Upper) != 0)
        {
            ExtractUiTargetValue(ApplyCaseTransform(argVal, StringCaseTransform.Upper), target, context, StringCaseTransform.Upper);
        }

        if ((caseTransform & StringCaseTransform.Lower) != 0)
        {
            ExtractUiTargetValue(ApplyCaseTransform(argVal, StringCaseTransform.Lower), target, context, StringCaseTransform.Lower);
        }
    }

    private static void ExtractUiTargetValue(EvalValue argVal, UiParamTarget target, ScanContext context, StringCaseTransform activeCase = StringCaseTransform.Original)
    {
        if (target.IsStringArray)
        {
            ExtractStringArrayValue(argVal, target.Kind, context);
        }
        else if (target.IsNullSeparatedItems)
        {
            ExtractNullSeparatedItems(argVal, target.Kind, context);
        }
        else
        {
            if (target.TupleItemIndex >= 0)
            {
                ExtractTupleColumnValue(argVal, target.TupleItemIndex, target.Kind, activeCase, context);
            }
            else
            {
                ExtractUiValue(argVal, target.Kind, context);
            }
        }
    }

    private static void ExtractTupleColumnValue(
        EvalValue value,
        int tupleItemIndex,
        string kind,
        StringCaseTransform activeCase,
        ScanContext context,
        int depth = 0)
    {
        if (depth >= MaxEvalDepth || tupleItemIndex < 0)
        {
            return;
        }

        switch (value)
        {
            case ArrayValue arr:
                for (var i = 0; i < arr.Elements.Count; i++)
                {
                    if (arr.Elements[i] is TupleValue tv && tupleItemIndex < tv.Items.Length)
                    {
                        ExtractUiValue(tv.Items[tupleItemIndex], kind, context);
                    }
                }
                break;

            case TupleArrayFieldRefValue tupleField:
                if (context.StaticTupleArrayColumns.TryGetValue((tupleField.FieldFullName, tupleItemIndex), out var colVals))
                {
                    for (var i = 0; i < colVals.Count; i++)
                    {
                        var colVal = activeCase is StringCaseTransform.Upper or StringCaseTransform.Lower
                            ? ApplyCaseTransform(colVals[i], activeCase)
                            : colVals[i];
                        ExtractUiValue(colVal, kind, context);
                    }
                }
                break;

            case ChoiceValue choice:
                for (var i = 0; i < choice.Branches.Count; i++)
                {
                    ExtractTupleColumnValue(choice.Branches[i], tupleItemIndex, kind, activeCase, context, depth + 1);
                }
                break;
        }
    }

    private static void ExtractUiValue(EvalValue value, string kind, ScanContext context)
    {
        switch (value)
        {
            case ConstStringValue cs:
                RecordStaticStringCandidate(cs.Value, kind, context);
                break;

            case TemplateValue tv:
                RecordTemplateCandidate(tv.Parts, kind, context);
                break;

            case ChoiceValue choice:
                for (var i = 0; i < choice.Branches.Count; i++)
                {
                    ExtractUiValue(choice.Branches[i], kind, context);
                }
                break;
        }
    }

    private static void ExtractStringArrayValue(EvalValue value, string kind, ScanContext context)
    {
        if (value is ArrayValue arr)
        {
            for (var i = 0; i < arr.Elements.Count; i++)
            {
                ExtractUiValue(arr.Elements[i], kind, context);
            }
        }
        else if (value is ChoiceValue choice)
        {
            for (var i = 0; i < choice.Branches.Count; i++)
            {
                ExtractStringArrayValue(choice.Branches[i], kind, context);
            }
        }
    }

    private static void ExtractNullSeparatedItems(EvalValue value, string kind, ScanContext context)
    {
        if (value is ConstStringValue cs && !string.IsNullOrEmpty(cs.Value))
        {
            var items = cs.Value.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < items.Length; i++)
            {
                RecordStaticStringCandidate(items[i], kind, context);
            }
        }
    }

    private static void RecordStaticStringCandidate(string rawText, string kind, ScanContext context)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return;
        }

        if (!ImGuiIdHelper.SplitVisibleAndId(rawText, out var visible, out _))
        {
            return;
        }

        if (!IsValidStaticEntryKey(visible, kind))
        {
            return;
        }

        if (!context.Entries.TryGetValue(visible, out var existingKind) || string.IsNullOrWhiteSpace(existingKind))
        {
            context.Entries[visible] = kind;
        }
    }

    private static void RecordTemplateCandidate(List<TemplatePart> rawParts, string kind, ScanContext context)
    {
        if (rawParts.Count == 0)
        {
            return;
        }

        // 1. Merge adjacent literals
        var merged = new List<TemplatePart>(rawParts.Count);
        for (var i = 0; i < rawParts.Count; i++)
        {
            var part = rawParts[i];
            if (!part.IsSlot)
            {
                if (string.IsNullOrEmpty(part.Literal))
                {
                    continue;
                }

                if (merged.Count > 0 && !merged[^1].IsSlot)
                {
                    merged[^1] = new TemplatePart(IsSlot: false, merged[^1].Literal + part.Literal, IsNumeric: false);
                }
                else
                {
                    merged.Add(part);
                }
            }
            else
            {
                merged.Add(part);
            }
        }

        if (merged.Count == 0)
        {
            return;
        }

        // 2. Handle ImGui ## / ### truncation
        var truncated = new List<TemplatePart>(merged.Count);
        for (var i = 0; i < merged.Count; i++)
        {
            var part = merged[i];
            if (!part.IsSlot)
            {
                var hashIdx = part.Literal.IndexOf("##", StringComparison.Ordinal);
                if (hashIdx >= 0)
                {
                    if (hashIdx == 0 && i == 0)
                    {
                        // Starts with ## -> no visible text -> discard
                        return;
                    }

                    if (hashIdx > 0)
                    {
                        truncated.Add(new TemplatePart(IsSlot: false, part.Literal[..hashIdx], IsNumeric: false));
                    }

                    // Drop everything from ## onwards
                    break;
                }
            }

            truncated.Add(part);
        }

        if (truncated.Count == 0)
        {
            return;
        }

        // 3. Check if any slot remains; if not, auto-downgrade to static entry
        var slotCount = 0;
        for (var i = 0; i < truncated.Count; i++)
        {
            if (truncated[i].IsSlot)
            {
                slotCount++;
            }
        }

        if (slotCount == 0)
        {
            var staticSb = new StringBuilder();
            for (var i = 0; i < truncated.Count; i++)
            {
                staticSb.Append(truncated[i].Literal);
            }

            RecordStaticStringCandidate(staticSb.ToString(), kind, context);
            return;
        }

        // 4. Noise & over-generalization guards for template patterns
        if (slotCount > MaxTemplateSlots)
        {
            return;
        }

        // Reject directly adjacent slots with no literal separator (e.g. "{0}{1}")
        // or a slot glued directly before a printf specifier (e.g. "{0}%.0f / min")
        for (var i = 0; i < truncated.Count; i++)
        {
            if (i > 0 && truncated[i].IsSlot && truncated[i - 1].IsSlot)
            {
                return;
            }

            if (truncated[i].IsSlot &&
                !truncated[i].IsNumeric &&
                i + 1 < truncated.Count &&
                !truncated[i + 1].IsSlot &&
                TranslationTextPolicy.StartsWithPrintfSpecifier(truncated[i + 1].Literal))
            {
                return;
            }
        }

        var staticOnlySb = new StringBuilder();
        for (var i = 0; i < truncated.Count; i++)
        {
            if (!truncated[i].IsSlot)
            {
                staticOnlySb.Append(truncated[i].Literal);
            }
        }

        var staticOnly = staticOnlySb.ToString();
        if (!IsValidTemplateStaticContent(staticOnly))
        {
            return;
        }

        // 5. Renumber placeholders starting from 0
        var templateSb = new StringBuilder();
        var nextSlotIdx = 0;
        for (var i = 0; i < truncated.Count; i++)
        {
            var part = truncated[i];
            if (part.IsSlot)
            {
                templateSb.Append('{');
                templateSb.Append(nextSlotIdx);
                if (part.IsNumeric)
                {
                    templateSb.Append(":num");
                }

                templateSb.Append('}');
                nextSlotIdx++;
            }
            else
            {
                templateSb.Append(part.Literal);
            }
        }

        var templateText = templateSb.ToString();
        if (string.IsNullOrWhiteSpace(templateText) ||
            templateText.Contains("##", StringComparison.Ordinal) ||
            TranslationTextPolicy.IsSlashAssetPathOrInternalKey(templateText) ||
            TranslationTextPolicy.HasUnmatchedClosingParen(templateText) ||
            TranslationTextPolicy.HasEmptySlotArtifact(templateText) ||
            !PatternRuleEngine.TryCompileTemplate(templateText, string.Empty, out _, out _, out _))
        {
            return;
        }

        if (!context.Patterns.TryGetValue(templateText, out var existing) || string.IsNullOrWhiteSpace(existing.Kind))
        {
            context.Patterns[templateText] = new PatternTranslationEntry
            {
                Kind = kind,
                Template = templateText,
                Translation = string.Empty,
            };
        }
    }

    private static bool IsValidStaticEntryKey(string visible, string kind)
        => TranslationTextPolicy.IsValidStaticScanEntryKey(visible, kind);

    private static bool IsValidTemplateStaticContent(string staticOnly)
        => TranslationTextPolicy.IsValidTemplateStaticContent(staticOnly, rejectBraces: true);
}
