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
    private static EvalValue EvaluateStringConcat(
        EvalValue[] args,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        var items = new List<EvalValue>();
        if (args.Length == 1 && ResolveArgValue(args[0], locals, handlerParts) is ArrayValue arr)
        {
            items.AddRange(arr.Elements);
        }
        else
        {
            for (var i = 0; i < args.Length; i++)
            {
                items.Add(ResolveArgValue(args[i], locals, handlerParts));
            }
        }

        if (items.Count == 0)
        {
            return EvalValue.Unknown;
        }

        var parts = new List<TemplatePart>();
        for (var i = 0; i < items.Count && parts.Count < MaxTemplateParts; i++)
        {
            var item = items[i];
            if (item is ConstStringValue cs)
            {
                parts.Add(new TemplatePart(IsSlot: false, cs.Value, IsNumeric: false));
            }
            else if (item is TemplateValue tv)
            {
                for (var p = 0; p < tv.Parts.Count && parts.Count < MaxTemplateParts; p++)
                {
                    parts.Add(tv.Parts[p]);
                }
            }
            else if (item is ChoiceValue cv && TryCollectExpandableChoices(cv, out var expandableBranches))
            {
                if (expandableBranches.Count == 1)
                {
                    AppendSingleExpandableValue(parts, expandableBranches[0]);
                }
                else if (expandableBranches.Count <= MaxChoiceBranches)
                {
                    parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false, ChoiceBranches: expandableBranches));
                }
                else
                {
                    parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false));
                }
            }
            else if (item is ArgRefValue ar)
            {
                parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: ar.IsNumeric, ArgParamIndex: ar.ParamIndex, IsFromStringCollection: ar.IsFromStringCollection, CaseTransform: ar.CaseTransform, TupleItemIndex: ar.TupleItemIndex));
            }
            else if (TryExtractSingleArgRef(item, out var nestedAr))
            {
                parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: nestedAr.IsNumeric, ArgParamIndex: nestedAr.ParamIndex, IsFromStringCollection: nestedAr.IsFromStringCollection, CaseTransform: nestedAr.CaseTransform, TupleItemIndex: nestedAr.TupleItemIndex));
            }
            else if (item is FieldRefValue or PropGetterRefValue)
            {
                parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false, ModelRef: item));
            }
            else
            {
                parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: IsNumericEvalValue(item)));
            }
        }

        return MaterializeTemplateParts(parts);
    }

    private static EvalValue EvaluateStringFormat(
        MethodReference callee,
        EvalValue[] args,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        var formatParamIdx = -1;
        for (var i = 0; i < callee.Parameters.Count; i++)
        {
            if (IsStringType(callee.Parameters[i].ParameterType))
            {
                formatParamIdx = i;
                break;
            }
        }

        if (formatParamIdx < 0 || formatParamIdx >= args.Length)
        {
            return EvalValue.Unknown;
        }

        if (ResolveArgValue(args[formatParamIdx], locals, handlerParts) is not ConstStringValue formatConst)
        {
            return EvalValue.Unknown;
        }

        var formatArgs = new List<EvalValue>();
        var remainingCount = args.Length - (formatParamIdx + 1);
        if (remainingCount == 1 && ResolveArgValue(args[formatParamIdx + 1], locals, handlerParts) is ArrayValue arr)
        {
            formatArgs.AddRange(arr.Elements);
        }
        else
        {
            for (var i = formatParamIdx + 1; i < args.Length; i++)
            {
                formatArgs.Add(ResolveArgValue(args[i], locals, handlerParts));
            }
        }

        var fmt = formatConst.Value;
        var parts = new List<TemplatePart>();
        var literalSb = new StringBuilder();
        var pos = 0;

        while (pos < fmt.Length && parts.Count < MaxTemplateParts)
        {
            var ch = fmt[pos];
            if (ch == '{')
            {
                if (pos + 1 < fmt.Length && fmt[pos + 1] == '{')
                {
                    literalSb.Append('{');
                    pos += 2;
                    continue;
                }

                var closeIdx = fmt.IndexOf('}', pos + 1);
                if (closeIdx < 0)
                {
                    return EvalValue.Unknown;
                }

                if (literalSb.Length > 0)
                {
                    parts.Add(new TemplatePart(IsSlot: false, literalSb.ToString(), IsNumeric: false));
                    literalSb.Clear();
                }

                var inside = fmt[(pos + 1)..closeIdx];
                var colonIdx = inside.IndexOf(':');
                var commaIdx = inside.IndexOf(',');
                var indexEnd = inside.Length;
                if (commaIdx >= 0 && commaIdx < indexEnd)
                {
                    indexEnd = commaIdx;
                }

                if (colonIdx >= 0 && colonIdx < indexEnd)
                {
                    indexEnd = colonIdx;
                }

                var indexStr = inside[..indexEnd].Trim();
                var formatSpec = colonIdx >= 0 ? inside[(colonIdx + 1)..].Trim() : string.Empty;

                var isNonDecimalFormat = !string.IsNullOrEmpty(formatSpec) && IsNonDecimalNumericFormatSpecifier(formatSpec);
                var isNumeric = !isNonDecimalFormat && !string.IsNullOrEmpty(formatSpec) && IsNumericFormatSpecifier(formatSpec);
                var argParamIdx = -1;
                var isFromColl = false;
                var argCase = StringCaseTransform.Original;
                var tupleItemIdx = -1;
                var handledInline = false;
                if (int.TryParse(indexStr, out var argIdx) && argIdx >= 0 && argIdx < formatArgs.Count)
                {
                    var fmtArg = formatArgs[argIdx];
                    if (string.IsNullOrEmpty(formatSpec))
                    {
                        if (fmtArg is ConstStringValue constFmtArg)
                        {
                            parts.Add(new TemplatePart(IsSlot: false, constFmtArg.Value, IsNumeric: false));
                            handledInline = true;
                        }
                        else if (fmtArg is TemplateValue tvFmtArg)
                        {
                            for (var p = 0; p < tvFmtArg.Parts.Count && parts.Count < MaxTemplateParts; p++)
                            {
                                parts.Add(tvFmtArg.Parts[p]);
                            }
                            handledInline = true;
                        }
                        else if (fmtArg is ChoiceValue cvFmtArg && TryCollectExpandableChoices(cvFmtArg, out var fmtChoices))
                        {
                            if (fmtChoices.Count == 1)
                            {
                                AppendSingleExpandableValue(parts, fmtChoices[0]);
                                handledInline = true;
                            }
                            else if (fmtChoices.Count <= MaxChoiceBranches)
                            {
                                parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false, ChoiceBranches: fmtChoices));
                                handledInline = true;
                            }
                        }
                    }

                    EvalValue? modelRef = null;
                    if (!handledInline)
                    {
                        if (!isNumeric && !isNonDecimalFormat)
                        {
                            isNumeric = IsNumericEvalValue(fmtArg);
                        }

                        if (fmtArg is ArgRefValue ar)
                        {
                            argParamIdx = ar.ParamIndex;
                            tupleItemIdx = ar.TupleItemIndex;
                            argCase = ar.CaseTransform;
                            isFromColl = ar.IsFromStringCollection;
                        }
                        else if (TryExtractSingleArgRef(fmtArg, out var nestedAr))
                        {
                            argParamIdx = nestedAr.ParamIndex;
                            tupleItemIdx = nestedAr.TupleItemIndex;
                            argCase = nestedAr.CaseTransform;
                            isFromColl = nestedAr.IsFromStringCollection;
                        }
                        else if (fmtArg is FieldRefValue or PropGetterRefValue)
                        {
                            modelRef = fmtArg;
                        }
                    }

                    if (!handledInline)
                    {
                        parts.Add(new TemplatePart(
                            IsSlot: true,
                            string.Empty,
                            IsNumeric: isNumeric,
                            ArgParamIndex: argParamIdx,
                            IsFromStringCollection: isFromColl,
                            CaseTransform: argCase,
                            TupleItemIndex: tupleItemIdx,
                            ModelRef: modelRef));
                    }
                }
                else
                {
                    parts.Add(new TemplatePart(
                        IsSlot: true,
                        string.Empty,
                        IsNumeric: isNumeric,
                        ArgParamIndex: argParamIdx,
                        IsFromStringCollection: isFromColl,
                        CaseTransform: argCase,
                        TupleItemIndex: tupleItemIdx));
                }
                pos = closeIdx + 1;
            }
            else if (ch == '}')
            {
                if (pos + 1 < fmt.Length && fmt[pos + 1] == '}')
                {
                    literalSb.Append('}');
                    pos += 2;
                    continue;
                }

                return EvalValue.Unknown;
            }
            else
            {
                literalSb.Append(ch);
                pos++;
            }
        }

        if (literalSb.Length > 0)
        {
            parts.Add(new TemplatePart(IsSlot: false, literalSb.ToString(), IsNumeric: false));
        }

        return parts.Count > 0 ? MaterializeTemplateParts(parts) : EvalValue.Unknown;
    }

    private static bool TryCollectExpandableChoices(ChoiceValue choice, out List<EvalValue> branches)
    {
        branches = new List<EvalValue>();
        if (!CollectExpandableChoicesCore(choice, branches, depth: 0))
        {
            branches.Clear();
            return false;
        }

        return branches.Count > 0;
    }

    private static bool CollectExpandableChoicesCore(EvalValue value, List<EvalValue> output, int depth)
    {
        if (depth >= MaxEvalDepth)
        {
            return false;
        }

        switch (value)
        {
            case ConstStringValue cs:
                if (output.Count <= MaxChoiceBranches)
                {
                    for (var i = 0; i < output.Count; i++)
                    {
                        if (output[i] is ConstStringValue existing && string.Equals(existing.Value, cs.Value, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    output.Add(cs);
                }
                return output.Count <= MaxChoiceBranches;

            case TemplateValue tv:
                if (output.Count <= MaxChoiceBranches)
                {
                    for (var i = 0; i < output.Count; i++)
                    {
                        if (output[i] is TemplateValue existing && AreEquivalentTemplates(existing, tv))
                        {
                            return true;
                        }
                    }

                    output.Add(tv);
                }
                return output.Count <= MaxChoiceBranches;

            case ChoiceValue cv:
                if (cv.Branches.Count == 0)
                {
                    return false;
                }

                for (var i = 0; i < cv.Branches.Count; i++)
                {
                    if (!CollectExpandableChoicesCore(cv.Branches[i], output, depth + 1))
                    {
                        return false;
                    }
                }

                return true;

            default:
                return false;
        }
    }

    private static void AppendSingleExpandableValue(List<TemplatePart> parts, EvalValue value)
    {
        if (parts.Count >= MaxTemplateParts)
        {
            return;
        }

        if (value is ConstStringValue cs)
        {
            parts.Add(new TemplatePart(IsSlot: false, cs.Value, IsNumeric: false));
        }
        else if (value is TemplateValue tv)
        {
            for (var i = 0; i < tv.Parts.Count && parts.Count < MaxTemplateParts; i++)
            {
                parts.Add(tv.Parts[i]);
            }
        }
    }

    private static EvalValue MaterializeTemplateParts(List<TemplatePart> parts)
    {
        if (parts.Count == 0)
        {
            return EvalValue.Unknown;
        }

        var choicePartIndices = new List<int>();
        long totalCombinations = 1;
        var exceedsBudget = false;

        for (var i = 0; i < parts.Count; i++)
        {
            var cb = parts[i].ChoiceBranches;
            if (cb is { Count: > 0 })
            {
                choicePartIndices.Add(i);
                if (!exceedsBudget)
                {
                    totalCombinations *= cb.Count;
                    if (totalCombinations > MaxChoiceBranches)
                    {
                        exceedsBudget = true;
                    }
                }
            }
        }

        if (choicePartIndices.Count == 0)
        {
            return CollapseNormalizedParts(parts);
        }

        // Select which choice parts fit within MaxChoiceBranches; degrade excess choice parts to plain slots
        var expandMask = new bool[parts.Count];
        if (!exceedsBudget)
        {
            for (var i = 0; i < choicePartIndices.Count; i++)
            {
                expandMask[choicePartIndices[i]] = true;
            }
        }
        else
        {
            choicePartIndices.Sort((a, b) =>
            {
                var scoreA = ScoreChoiceBranchesForExpansion(parts[a].ChoiceBranches!);
                var scoreB = ScoreChoiceBranchesForExpansion(parts[b].ChoiceBranches!);
                var cmp = scoreB.CompareTo(scoreA);
                return cmp != 0 ? cmp : parts[a].ChoiceBranches!.Count.CompareTo(parts[b].ChoiceBranches!.Count);
            });

            long running = 1;
            for (var i = 0; i < choicePartIndices.Count; i++)
            {
                var idx = choicePartIndices[i];
                var count = parts[idx].ChoiceBranches!.Count;
                if (count > 0 && running * count <= MaxChoiceBranches)
                {
                    expandMask[idx] = true;
                    running *= count;
                }
            }
        }

        var expanded = new List<List<TemplatePart>>(1) { new List<TemplatePart>(parts.Count) };
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (expandMask[i] && part.ChoiceBranches is { Count: > 0 } branches)
            {
                var nextExpanded = new List<List<TemplatePart>>(Math.Min(MaxChoiceBranches, expanded.Count * branches.Count));
                for (var e = 0; e < expanded.Count; e++)
                {
                    var prefix = expanded[e];
                    for (var b = 0; b < branches.Count; b++)
                    {
                        if (nextExpanded.Count >= MaxChoiceBranches)
                        {
                            break;
                        }

                        var copy = new List<TemplatePart>(prefix.Count + 4);
                        copy.AddRange(prefix);
                        AppendSingleExpandableValue(copy, branches[b]);
                        nextExpanded.Add(copy);
                    }

                    if (nextExpanded.Count >= MaxChoiceBranches)
                    {
                        break;
                    }
                }

                expanded = nextExpanded;
            }
            else
            {
                var plainPart = part.ChoiceBranches is not null
                    ? new TemplatePart(IsSlot: true, string.Empty, IsNumeric: part.IsNumeric)
                    : part;

                for (var e = 0; e < expanded.Count; e++)
                {
                    if (expanded[e].Count < MaxTemplateParts)
                    {
                        expanded[e].Add(plainPart);
                    }
                }
            }
        }

        var materialized = new List<EvalValue>(expanded.Count);
        for (var i = 0; i < expanded.Count; i++)
        {
            var item = CollapseNormalizedParts(expanded[i]);
            if (item is UnknownValue)
            {
                continue;
            }

            var duplicate = false;
            for (var k = 0; k < materialized.Count; k++)
            {
                if (AreEquivalentBranchValues(materialized[k], item))
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
            {
                materialized.Add(item);
            }
        }

        if (materialized.Count == 0)
        {
            return EvalValue.Unknown;
        }

        return materialized.Count == 1 ? materialized[0] : new ChoiceValue(materialized);
    }

    private static int ScoreChoiceBranchesForExpansion(List<EvalValue> branches)
    {
        var totalLetters = 0;
        for (var i = 0; i < branches.Count; i++)
        {
            switch (branches[i])
            {
                case ConstStringValue cs:
                    totalLetters += CountAsciiLetters(cs.Value);
                    break;

                case TemplateValue tv:
                    for (var p = 0; p < tv.Parts.Count; p++)
                    {
                        if (!tv.Parts[p].IsSlot)
                        {
                            totalLetters += CountAsciiLetters(tv.Parts[p].Literal);
                        }
                    }
                    break;
            }
        }

        return branches.Count > 0 ? totalLetters / branches.Count : 0;
    }

    private static int CountAsciiLetters(string s)
    {
        var count = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                count++;
            }
        }

        return count;
    }

    private static EvalValue CollapseNormalizedParts(List<TemplatePart> rawParts)
    {
        if (rawParts.Count == 0)
        {
            return EvalValue.Unknown;
        }

        var normalized = new List<TemplatePart>(rawParts.Count);
        var hasSlot = false;
        for (var i = 0; i < rawParts.Count && normalized.Count < MaxTemplateParts; i++)
        {
            var part = rawParts[i];
            if (!part.IsSlot)
            {
                if (string.IsNullOrEmpty(part.Literal))
                {
                    continue;
                }

                if (normalized.Count > 0 && !normalized[^1].IsSlot)
                {
                    normalized[^1] = new TemplatePart(IsSlot: false, normalized[^1].Literal + part.Literal, IsNumeric: false);
                }
                else
                {
                    normalized.Add(new TemplatePart(IsSlot: false, part.Literal, IsNumeric: false));
                }
            }
            else
            {
                hasSlot = true;
                normalized.Add(new TemplatePart(
                    IsSlot: true,
                    string.Empty,
                    IsNumeric: part.IsNumeric,
                    ArgParamIndex: part.ArgParamIndex,
                    IsFromStringCollection: part.IsFromStringCollection,
                    CaseTransform: part.CaseTransform,
                    TupleItemIndex: part.TupleItemIndex,
                    ModelRef: part.ModelRef));
            }
        }

        if (normalized.Count == 0)
        {
            return new ConstStringValue(string.Empty);
        }

        if (!hasSlot)
        {
            return new ConstStringValue(normalized[0].Literal);
        }

        return new TemplateValue(normalized);
    }

    private static EvalValue EvaluateParameterizedTemplateCall(
        List<EvalValue> templateBranches,
        EvalValue[] args,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        var results = new List<EvalValue>(templateBranches.Count);
        for (var b = 0; b < templateBranches.Count && results.Count < MaxChoiceBranches; b++)
        {
            var branch = templateBranches[b];
            EvalValue evaluated;
            switch (branch)
            {
                case ConstStringValue cs:
                    evaluated = cs;
                    break;

                case ArgRefValue ar:
                    evaluated = ar.ParamIndex >= 0 && ar.ParamIndex < args.Length
                        ? ApplyCaseTransform(ResolveArgValue(args[ar.ParamIndex], locals, handlerParts), ar.CaseTransform)
                        : EvalValue.Unknown;
                    break;

                case TemplateValue tv:
                {
                    var substitutedParts = new List<TemplatePart>(tv.Parts.Count);
                    for (var i = 0; i < tv.Parts.Count && substitutedParts.Count < MaxTemplateParts; i++)
                    {
                        var part = tv.Parts[i];
                        if (!part.IsSlot || part.ArgParamIndex < 0 || part.ArgParamIndex >= args.Length)
                        {
                            substitutedParts.Add(part);
                            continue;
                        }

                        var actualArg = ResolveArgValue(args[part.ArgParamIndex], locals, handlerParts);
                        if (part.CaseTransform is StringCaseTransform.Upper or StringCaseTransform.Lower)
                        {
                            actualArg = ApplyCaseTransform(actualArg, part.CaseTransform);
                        }
                        if (actualArg is ConstStringValue csArg)
                        {
                            substitutedParts.Add(new TemplatePart(IsSlot: false, csArg.Value, IsNumeric: false));
                        }
                        else if (actualArg is TemplateValue tvArg)
                        {
                            for (var p = 0; p < tvArg.Parts.Count && substitutedParts.Count < MaxTemplateParts; p++)
                            {
                                substitutedParts.Add(tvArg.Parts[p]);
                            }
                        }
                        else if (actualArg is ChoiceValue cvArg && TryCollectExpandableChoices(cvArg, out var choices))
                        {
                            if (choices.Count == 1)
                            {
                                AppendSingleExpandableValue(substitutedParts, choices[0]);
                            }
                            else if (choices.Count <= MaxChoiceBranches)
                            {
                                substitutedParts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: part.IsNumeric, ChoiceBranches: choices));
                            }
                            else
                            {
                                substitutedParts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: part.IsNumeric));
                            }
                        }
                        else if (actualArg is ArgRefValue outerArg)
                        {
                            substitutedParts.Add(new TemplatePart(
                                IsSlot: true,
                                string.Empty,
                                IsNumeric: part.IsNumeric || outerArg.IsNumeric,
                                ArgParamIndex: outerArg.ParamIndex,
                                IsFromStringCollection: outerArg.IsFromStringCollection,
                                CaseTransform: outerArg.CaseTransform,
                                TupleItemIndex: outerArg.TupleItemIndex));
                        }
                        else if (TryExtractSingleArgRef(actualArg, out var nestedAr))
                        {
                            substitutedParts.Add(new TemplatePart(
                                IsSlot: true,
                                string.Empty,
                                IsNumeric: part.IsNumeric || nestedAr.IsNumeric,
                                ArgParamIndex: nestedAr.ParamIndex,
                                IsFromStringCollection: nestedAr.IsFromStringCollection,
                                CaseTransform: nestedAr.CaseTransform,
                                TupleItemIndex: nestedAr.TupleItemIndex));
                        }
                        else
                        {
                            substitutedParts.Add(new TemplatePart(
                                IsSlot: true,
                                string.Empty,
                                IsNumeric: part.IsNumeric || IsNumericEvalValue(actualArg)));
                        }
                    }

                    evaluated = MaterializeTemplateParts(substitutedParts);
                    break;
                }

                default:
                    evaluated = EvalValue.Unknown;
                    break;
            }

            AddBranch(results, evaluated, depth: 0);
        }

        if (results.Count == 0)
        {
            return EvalValue.Unknown;
        }

        return results.Count == 1 ? results[0] : new ChoiceValue(results);
    }


    private static StringCaseTransform CombineCaseTransform(StringCaseTransform inner, StringCaseTransform outer)
    {
        var normInner = inner == StringCaseTransform.None ? StringCaseTransform.Original : inner;
        var normOuter = outer == StringCaseTransform.None ? StringCaseTransform.Original : outer;
        var result = StringCaseTransform.None;

        if ((normOuter & StringCaseTransform.Original) != 0)
        {
            result |= normInner;
        }

        if ((normOuter & StringCaseTransform.Upper) != 0)
        {
            result |= StringCaseTransform.Upper;
        }

        if ((normOuter & StringCaseTransform.Lower) != 0)
        {
            result |= StringCaseTransform.Lower;
        }

        return result == StringCaseTransform.None ? StringCaseTransform.Original : result;
    }

    private static string ApplyCaseToLiteralSegment(string text, StringCaseTransform transform)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return transform switch
        {
            StringCaseTransform.Upper => text.ToUpperInvariant(),
            StringCaseTransform.Lower => text.ToLowerInvariant(),
            _ => text,
        };
    }

    private static string ApplyCaseToStringWithId(string value, StringCaseTransform transform)
    {
        if (string.IsNullOrEmpty(value) || transform is not (StringCaseTransform.Upper or StringCaseTransform.Lower))
        {
            return value;
        }

        var hashIdx = value.IndexOf("##", StringComparison.Ordinal);
        if (hashIdx < 0)
        {
            return ApplyCaseToLiteralSegment(value, transform);
        }

        if (hashIdx == 0)
        {
            return value;
        }

        return string.Concat(ApplyCaseToLiteralSegment(value[..hashIdx], transform), value.AsSpan(hashIdx));
    }

    private static EvalValue ApplyCaseTransform(EvalValue val, StringCaseTransform transform, int depth = 0)
    {
        if (depth >= MaxEvalDepth || transform is not (StringCaseTransform.Upper or StringCaseTransform.Lower))
        {
            return val;
        }

        switch (val)
        {
            case ConstStringValue cs:
            {
                var transformed = ApplyCaseToStringWithId(cs.Value, transform);
                return string.Equals(transformed, cs.Value, StringComparison.Ordinal)
                    ? cs
                    : new ConstStringValue(transformed);
            }

            case ChoiceValue cv:
            {
                var branches = new List<EvalValue>(cv.Branches.Count);
                for (var i = 0; i < cv.Branches.Count; i++)
                {
                    branches.Add(ApplyCaseTransform(cv.Branches[i], transform, depth + 1));
                }

                return new ChoiceValue(branches);
            }

            case TemplateValue tv:
            {
                var parts = new List<TemplatePart>(tv.Parts.Count);
                var hitIdSeparator = false;
                var prevEndedWithHash = false;
                for (var i = 0; i < tv.Parts.Count; i++)
                {
                    var part = tv.Parts[i];
                    if (hitIdSeparator)
                    {
                        parts.Add(part);
                        continue;
                    }

                    if (!part.IsSlot)
                    {
                        if (string.IsNullOrEmpty(part.Literal))
                        {
                            parts.Add(part);
                            continue;
                        }

                        if (prevEndedWithHash && part.Literal[0] == '#')
                        {
                            hitIdSeparator = true;
                            parts.Add(part);
                            continue;
                        }

                        var hashIdx = part.Literal.IndexOf("##", StringComparison.Ordinal);
                        if (hashIdx >= 0)
                        {
                            hitIdSeparator = true;
                            var newLiteral = hashIdx == 0
                                ? part.Literal
                                : string.Concat(ApplyCaseToLiteralSegment(part.Literal[..hashIdx], transform), part.Literal.AsSpan(hashIdx));
                            parts.Add(part with { Literal = newLiteral });
                            continue;
                        }

                        prevEndedWithHash = part.Literal[^1] == '#';
                        parts.Add(part with { Literal = ApplyCaseToLiteralSegment(part.Literal, transform) });
                    }
                    else
                    {
                        prevEndedWithHash = false;
                        List<EvalValue>? newBranches = null;
                        if (part.ChoiceBranches is { Count: > 0 })
                        {
                            newBranches = new List<EvalValue>(part.ChoiceBranches.Count);
                            for (var b = 0; b < part.ChoiceBranches.Count; b++)
                            {
                                newBranches.Add(ApplyCaseTransform(part.ChoiceBranches[b], transform, depth + 1));
                            }
                        }

                        var newCase = part.ArgParamIndex >= 0
                            ? CombineCaseTransform(part.CaseTransform, transform)
                            : part.CaseTransform;
                        parts.Add(part with
                        {
                            ChoiceBranches = newBranches ?? part.ChoiceBranches,
                            CaseTransform = newCase,
                        });
                    }
                }

                return new TemplateValue(parts);
            }

            case ArgRefValue ar:
                return new ArgRefValue(
                    ar.ParamIndex,
                    ar.IsNumeric,
                    ar.IsFromStringCollection,
                    CombineCaseTransform(ar.CaseTransform, transform),
                    ar.TupleItemIndex,
                    ar.IsTupleCollection);

            case TupleValue tv:
            {
                var items = new EvalValue[tv.Items.Length];
                for (var i = 0; i < tv.Items.Length; i++)
                {
                    items[i] = ApplyCaseTransform(tv.Items[i], transform, depth + 1);
                }

                return new TupleValue(items);
            }

            case ArrayValue arr:
            {
                var elements = new List<EvalValue>(arr.Elements.Count);
                for (var i = 0; i < arr.Elements.Count; i++)
                {
                    elements.Add(ApplyCaseTransform(arr.Elements[i], transform, depth + 1));
                }

                return new ArrayValue(elements, arr.IsStringArray);
            }

            default:
                return val;
        }
    }
}
