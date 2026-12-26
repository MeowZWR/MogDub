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
    private static bool FinalizeStringHelperDiscovery(
        MethodDefinition method,
        List<EvalValue> methodReturns,
        ScanContext context)
    {
        var flattened = new List<EvalValue>();
        for (var i = 0; i < methodReturns.Count; i++)
        {
            AddBranch(flattened, methodReturns[i], depth: 0);
        }

        if (flattened.Count == 0)
        {
            return false;
        }

        var pureArgIndices = new List<int>(2);
        var templateHelperBranches = new List<EvalValue>(MaxParameterizedTemplateBranches);
        var hasNonEllipsisParamTemplate = false;
        var hasAnyParamTemplate = false;

        // First pass: identify direct pure string argument pass-through returns
        for (var i = 0; i < flattened.Count; i++)
        {
            var branch = flattened[i];
            if (branch is ArgRefValue ar && IsStringParamIndex(method, ar.ParamIndex) && !ar.IsFromStringCollection && ar.TupleItemIndex < 0 && !ar.IsTupleCollection)
            {
                if (!pureArgIndices.Contains(ar.ParamIndex) && pureArgIndices.Count < MaxWrapperSinksPerMethod)
                {
                    pureArgIndices.Add(ar.ParamIndex);
                }
            }
            else if (branch is TemplateValue tv && IsPureSingleStringArgTemplate(method, tv, out var pureIdx))
            {
                if (!pureArgIndices.Contains(pureIdx) && pureArgIndices.Count < MaxWrapperSinksPerMethod)
                {
                    pureArgIndices.Add(pureIdx);
                }
            }
        }

        // Second pass: classify parameterized templates (distinguishing ellipsis-only truncation like Fit(s, w))
        for (var i = 0; i < flattened.Count; i++)
        {
            var branch = flattened[i];
            if (branch is TemplateValue tv && TemplateHasStringArgRef(method, tv))
            {
                if (IsPureSingleStringArgTemplate(method, tv, out _))
                {
                    continue;
                }

                hasAnyParamTemplate = true;
                if (IsEllipsisOnlyArgTemplate(method, tv, out var ellipsisArgIdx) && pureArgIndices.Contains(ellipsisArgIdx))
                {
                    continue;
                }

                hasNonEllipsisParamTemplate = true;
            }
        }

        var key = GetCanonicalMethodKey(method);

        // Case 1: Parameterized template helper (wraps string parameter with extra literals or extra slots)
        if (hasNonEllipsisParamTemplate || (hasAnyParamTemplate && pureArgIndices.Count == 0))
        {
            for (var i = 0; i < flattened.Count && templateHelperBranches.Count < MaxParameterizedTemplateBranches; i++)
            {
                var branch = flattened[i];
                switch (branch)
                {
                    case TemplateValue tv:
                        if (IsEllipsisOnlyArgTemplate(method, tv, out var eIdx) && pureArgIndices.Contains(eIdx))
                        {
                            continue;
                        }

                        if (!ContainsEquivalentBranch(templateHelperBranches, tv))
                        {
                            templateHelperBranches.Add(tv);
                        }
                        break;

                    case ArgRefValue ar when !ar.IsFromStringCollection && ar.TupleItemIndex < 0 && !ar.IsTupleCollection && IsStringParamIndex(method, ar.ParamIndex):
                        if (!ContainsEquivalentBranch(templateHelperBranches, ar))
                        {
                            templateHelperBranches.Add(ar);
                        }
                        break;

                    case ConstStringValue cs when cs.Value.Length == 0 || !string.IsNullOrWhiteSpace(cs.Value):
                        if (!ContainsEquivalentBranch(templateHelperBranches, cs))
                        {
                            templateHelperBranches.Add(cs);
                        }
                        break;
                }
            }

            if (templateHelperBranches.Count == 0)
            {
                return false;
            }

            context.StringPassThroughParams.Remove(key);
            if (!context.ParameterizedTemplateHelpers.TryGetValue(key, out var existingTemplates))
            {
                if (context.ParameterizedTemplateHelpers.Count >= MaxParameterizedTemplateHelpers)
                {
                    return false;
                }

                context.ParameterizedTemplateHelpers[key] = templateHelperBranches;
                return true;
            }

            var addedTemplate = false;
            for (var i = 0; i < templateHelperBranches.Count && existingTemplates.Count < MaxParameterizedTemplateBranches; i++)
            {
                if (!ContainsEquivalentBranch(existingTemplates, templateHelperBranches[i]))
                {
                    existingTemplates.Add(templateHelperBranches[i]);
                    addedTemplate = true;
                }
            }

            return addedTemplate;
        }

        // Case 2: Pure string pass-through / transform helper (no extra non-empty literal or extra slot)
        if (pureArgIndices.Count == 0)
        {
            return false;
        }

        if (context.ParameterizedTemplateHelpers.ContainsKey(key))
        {
            return false;
        }

        if (!context.StringPassThroughParams.TryGetValue(key, out var existing))
        {
            context.StringPassThroughParams[key] = pureArgIndices;
            return true;
        }

        var added = false;
        for (var i = 0; i < pureArgIndices.Count; i++)
        {
            if (!existing.Contains(pureArgIndices[i]) && existing.Count < MaxWrapperSinksPerMethod)
            {
                existing.Add(pureArgIndices[i]);
                added = true;
            }
        }

        return added;
    }

    private static bool IsStringParamIndex(MethodDefinition method, int paramIndex)
        => paramIndex >= 0 &&
           paramIndex < method.Parameters.Count &&
           IsUiTextType(method.Parameters[paramIndex].ParameterType);

    private static bool TemplateHasStringArgRef(MethodDefinition method, TemplateValue tv)
    {
        for (var i = 0; i < tv.Parts.Count; i++)
        {
            var p = tv.Parts[i];
            if (p.IsSlot && !p.IsFromStringCollection && IsStringParamIndex(method, p.ArgParamIndex))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPureSingleStringArgTemplate(MethodDefinition method, TemplateValue tv, out int paramIndex)
    {
        paramIndex = -1;
        var slotCount = 0;
        for (var i = 0; i < tv.Parts.Count; i++)
        {
            var p = tv.Parts[i];
            if (p.IsSlot)
            {
                slotCount++;
                if (slotCount > 1 || p.IsFromStringCollection || !IsStringParamIndex(method, p.ArgParamIndex))
                {
                    return false;
                }

                paramIndex = p.ArgParamIndex;
            }
            else if (!string.IsNullOrEmpty(p.Literal))
            {
                return false;
            }
        }

        return slotCount == 1 && paramIndex >= 0;
    }

    private static bool IsEllipsisOnlyArgTemplate(MethodDefinition method, TemplateValue tv, out int paramIndex)
    {
        paramIndex = -1;
        var slotCount = 0;
        var hasEllipsis = false;
        for (var i = 0; i < tv.Parts.Count; i++)
        {
            var p = tv.Parts[i];
            if (p.IsSlot)
            {
                slotCount++;
                if (slotCount > 1 || p.IsFromStringCollection || !IsStringParamIndex(method, p.ArgParamIndex))
                {
                    return false;
                }

                paramIndex = p.ArgParamIndex;
            }
            else
            {
                var trimmed = p.Literal.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (trimmed.Equals("...", StringComparison.Ordinal) || trimmed.Equals("…", StringComparison.Ordinal))
                {
                    hasEllipsis = true;
                }
                else
                {
                    return false;
                }
            }
        }

        return slotCount == 1 && paramIndex >= 0 && hasEllipsis;
    }

    private static bool ContainsEquivalentBranch(List<EvalValue> list, EvalValue candidate)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (AreEquivalentBranchValues(list[i], candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool RecordReturnSummary(MethodDefinition method, EvalValue retVal, ScanContext context)
    {
        var key = GetCanonicalMethodKey(method);
        if (IsValueTupleWithUiText(method.ReturnType) || IsValueTupleCollectionWithUiText(method.ReturnType))
        {
            return RecordTupleReturnSummary(key, retVal, context, depth: 0);
        }

        if (!IsExhaustiveReturnSummaryValue(retVal, depth: 0) &&
            context.NonExhaustiveReturnSummaryMethods.Count < MaxReturnSummaryMethods)
        {
            context.NonExhaustiveReturnSummaryMethods.Add(key);
        }

        if (!context.MethodReturnSummaries.TryGetValue(key, out var list))
        {
            if (context.MethodReturnSummaries.Count >= MaxReturnSummaryMethods)
            {
                return false;
            }

            list = new List<EvalValue>();
            var addedNew = AddReturnSummaryValues(list, retVal, depth: 0);
            if (list.Count > 0)
            {
                context.MethodReturnSummaries[key] = list;
                return addedNew;
            }

            return false;
        }

        return AddReturnSummaryValues(list, retVal, depth: 0);
    }

    private static bool RecordTupleReturnSummary(string methodKey, EvalValue retVal, ScanContext context, int depth)
    {
        if (depth >= MaxEvalDepth)
        {
            return false;
        }

        if (retVal is ChoiceValue cv)
        {
            var changed = false;
            for (var i = 0; i < cv.Branches.Count; i++)
            {
                changed |= RecordTupleReturnSummary(methodKey, cv.Branches[i], context, depth + 1);
            }

            return changed;
        }

        if (retVal is ArrayValue av)
        {
            var changed = false;
            for (var i = 0; i < av.Elements.Count && i < MaxArrayElements; i++)
            {
                changed |= RecordTupleReturnSummary(methodKey, av.Elements[i], context, depth + 1);
            }

            return changed;
        }

        if (retVal is not TupleValue tv)
        {
            return false;
        }

        if (!context.TupleReturnSummaryMethodKeys.Contains(methodKey) &&
            context.TupleReturnSummaryMethodKeys.Count >= MaxReturnSummaryMethods)
        {
            return false;
        }

        var recordedAny = false;
        var itemLimit = Math.Min(tv.Items.Length, MaxTupleArity);
        for (var col = 0; col < itemLimit; col++)
        {
            var colVal = tv.Items[col];
            var colKey = (methodKey, col);
            if (!context.TupleMethodReturnSummaries.TryGetValue(colKey, out var colList))
            {
                colList = new List<EvalValue>();
                if (AddReturnSummaryValues(colList, colVal, depth: 0))
                {
                    context.TupleMethodReturnSummaries[colKey] = colList;
                    recordedAny = true;
                }
            }
            else if (AddReturnSummaryValues(colList, colVal, depth: 0))
            {
                recordedAny = true;
            }
        }

        if (recordedAny)
        {
            context.TupleReturnSummaryMethodKeys.Add(methodKey);
        }

        return recordedAny;
    }

    private static bool AddReturnSummaryValues(List<EvalValue> list, EvalValue val, int depth, bool allowEmpty = false)
    {
        if (depth >= MaxEvalDepth || list.Count >= MaxReturnSummaryValuesPerMethod)
        {
            return false;
        }

        switch (val)
        {
            case ConstStringValue cs:
                if (string.IsNullOrWhiteSpace(cs.Value) && !(cs.Value.Length == 0 && (allowEmpty || list.Count > 0)))
                {
                    return false;
                }

                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i] is ConstStringValue existing && string.Equals(existing.Value, cs.Value, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                list.Add(cs);
                return true;

            case TemplateValue tv:
                if (tv.Parts.Count == 0)
                {
                    return false;
                }

                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i] is TemplateValue existingTv && AreEquivalentTemplates(existingTv, tv))
                    {
                        return false;
                    }
                }

                list.Add(tv);
                return true;

            case ChoiceValue cv:
                var changed = false;
                for (var i = 0; i < cv.Branches.Count && list.Count < MaxReturnSummaryValuesPerMethod; i++)
                {
                    changed |= AddReturnSummaryValues(list, cv.Branches[i], depth + 1, allowEmpty || list.Count > 0 || HasNonEmptyChoiceBranch(cv));
                }
                return changed;

            default:
                return false;
        }
    }

    private static bool IsExhaustiveReturnSummaryValue(EvalValue val, int depth)
    {
        if (depth >= MaxEvalDepth)
        {
            return false;
        }

        switch (val)
        {
            case ConstStringValue:
            case TemplateValue:
                return true;

            case ChoiceValue cv:
                if (cv.Branches.Count == 0)
                {
                    return false;
                }

                for (var i = 0; i < cv.Branches.Count; i++)
                {
                    if (!IsExhaustiveReturnSummaryValue(cv.Branches[i], depth + 1))
                    {
                        return false;
                    }
                }

                return true;

            default:
                return false;
        }
    }

    private static EvalValue BuildReturnSummaryEvalValue(string methodKey, List<EvalValue> summaryValues, ScanContext context)
    {
        if (context.NonExhaustiveReturnSummaryMethods.Contains(methodKey))
        {
            var withUnknown = new List<EvalValue>(summaryValues.Count + 1);
            withUnknown.AddRange(summaryValues);
            withUnknown.Add(EvalValue.Unknown);
            return new ChoiceValue(withUnknown);
        }

        return summaryValues.Count == 1 ? summaryValues[0] : new ChoiceValue(summaryValues);
    }

    private static bool AreEquivalentTemplates(TemplateValue a, TemplateValue b)
        => AreEquivalentTemplatePartLists(a.Parts, b.Parts);
}
