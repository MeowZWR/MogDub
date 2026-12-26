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
    private static bool RegisterWrapperSink(
        ScanContext context,
        string methodFullName,
        int paramIndex,
        string kind,
        bool isStringArray = false,
        StringCaseTransform caseTransform = StringCaseTransform.Original,
        int tupleItemIndex = -1)
    {
        var normalizedCase = caseTransform == StringCaseTransform.None
            ? StringCaseTransform.Original
            : caseTransform;
        if (!context.WrapperSinks.TryGetValue(methodFullName, out var list))
        {
            list = new List<UiParamTarget>();
            context.WrapperSinks[methodFullName] = list;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].ParamIndex == paramIndex)
            {
                if (list[i].TupleItemIndex != tupleItemIndex)
                {
                    continue;
                }

                var existingCase = list[i].CaseTransform == StringCaseTransform.None
                    ? StringCaseTransform.Original
                    : list[i].CaseTransform;
                var mergedCase = existingCase | normalizedCase;
                var mergedIsArray = list[i].IsStringArray || isStringArray;
                if (mergedIsArray != list[i].IsStringArray || mergedCase != list[i].CaseTransform)
                {
                    list[i] = list[i] with { IsStringArray = mergedIsArray, CaseTransform = mergedCase };
                    return true;
                }

                return false;
            }
        }

        if (list.Count >= MaxWrapperSinksPerMethod)
        {
            return false;
        }

        list.Add(new UiParamTarget(paramIndex, kind, IsStringArray: isStringArray, CaseTransform: normalizedCase, TupleItemIndex: tupleItemIndex));
        return true;
    }

    private static bool RegisterWrapperDelegateSink(
        ScanContext context,
        string methodFullName,
        int paramIndex,
        string kind)
    {
        if (!context.WrapperDelegateSinks.TryGetValue(methodFullName, out var list))
        {
            list = new List<UiParamTarget>();
            context.WrapperDelegateSinks[methodFullName] = list;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].ParamIndex == paramIndex)
            {
                return false;
            }
        }

        if (list.Count >= MaxWrapperSinksPerMethod)
        {
            return false;
        }

        list.Add(new UiParamTarget(paramIndex, kind));
        return true;
    }

    private static bool RegisterUiModelFieldSink(
        ScanContext context,
        string fieldFullName,
        string kind,
        bool isStringCollection)
    {
        if (context.UiModelFieldSinks.TryGetValue(fieldFullName, out var existing))
        {
            if (isStringCollection && !existing.IsStringCollection)
            {
                context.UiModelFieldSinks[fieldFullName] = new UiFieldSink(existing.Kind, true);
                return true;
            }

            return false;
        }

        if (context.UiModelFieldSinks.Count >= MaxTrackedFieldsPerScan)
        {
            return false;
        }

        context.UiModelFieldSinks[fieldFullName] = new UiFieldSink(kind, isStringCollection);
        if (context.FieldToProperty.TryGetValue(fieldFullName, out var propKey) &&
            context.PropertySetters.TryGetValue(propKey, out var setterKey))
        {
            RegisterWrapperSink(context, setterKey, 0, kind, isStringCollection);
        }

        return true;
    }

    private static bool RegisterUiModelTupleFieldSink(
        ScanContext context,
        string fieldFullName,
        int itemIndex,
        string kind)
    {
        if (itemIndex < 0 || itemIndex >= MaxTupleArity)
        {
            return false;
        }

        var key = (fieldFullName, itemIndex);
        if (context.UiModelTupleFieldSinks.ContainsKey(key))
        {
            return false;
        }

        if (context.UiModelTupleFieldSinks.Count >= MaxTrackedFieldsPerScan)
        {
            return false;
        }

        context.UiModelTupleFieldSinks[key] = kind;
        context.UiModelTupleFieldSinkNames.Add(fieldFullName);
        return true;
    }

    private static bool RegisterUiModelPropSink(
        ScanContext context,
        string declaringTypeFullName,
        string propertyName,
        string kind,
        bool isStringCollection)
    {
        var changed = false;
        var propKey = (declaringTypeFullName, propertyName);
        if (context.PropertySetters.TryGetValue(propKey, out var setterKey))
        {
            changed |= RegisterWrapperSink(context, setterKey, 0, kind, isStringCollection);
        }

        if (context.PropertyBackingFields.TryGetValue(propKey, out var fieldFullName))
        {
            changed |= RegisterUiModelFieldSink(context, fieldFullName, kind, isStringCollection);
        }

        return changed;
    }

    private static bool RegisterUiDelegateFieldSink(ScanContext context, string fieldFullName, string kind)
    {
        if (context.UiDelegateFieldSinks.ContainsKey(fieldFullName))
        {
            return false;
        }

        if (context.UiDelegateFieldSinks.Count >= MaxTrackedFieldsPerScan)
        {
            return false;
        }

        context.UiDelegateFieldSinks[fieldFullName] = kind;
        if (context.FieldToProperty.TryGetValue(fieldFullName, out var propKey) &&
            context.PropertySetters.TryGetValue(propKey, out var setterKey))
        {
            RegisterWrapperDelegateSink(context, setterKey, 0, kind);
        }

        return true;
    }

    private static bool RegisterUiDelegatePropSink(
        ScanContext context,
        string declaringTypeFullName,
        string propertyName,
        string kind)
    {
        var changed = false;
        var propKey = (declaringTypeFullName, propertyName);
        if (context.PropertySetters.TryGetValue(propKey, out var setterKey))
        {
            changed |= RegisterWrapperDelegateSink(context, setterKey, 0, kind);
        }

        if (context.PropertyBackingFields.TryGetValue(propKey, out var fieldFullName))
        {
            changed |= RegisterUiDelegateFieldSink(context, fieldFullName, kind);
        }

        return changed;
    }

    private static bool RegisterUiDelegateTarget(ScanContext context, string targetMethodKey, string kind)
    {
        if (string.IsNullOrWhiteSpace(targetMethodKey) ||
            context.UiDelegateTargetMethods.ContainsKey(targetMethodKey) ||
            context.UiDelegateTargetMethods.Count >= MaxTrackedFieldsPerScan)
        {
            return false;
        }

        context.UiDelegateTargetMethods[targetMethodKey] = kind;
        return true;
    }

    private static bool PropagateUiSinkSources(
        MethodDefinition currentMethod,
        EvalValue value,
        string kind,
        bool targetIsStringArray,
        StringCaseTransform targetCaseTransform,
        int targetTupleItemIndex,
        ScanContext context,
        int depth = 0)
    {
        if (depth >= MaxEvalDepth)
        {
            return false;
        }

        var changed = false;
        switch (value)
        {
            case ArgRefValue argRef:
                if (argRef.ParamIndex >= 0 && argRef.ParamIndex < currentMethod.Parameters.Count)
                {
                    var pType = currentMethod.Parameters[argRef.ParamIndex].ParameterType;
                    var effectiveTupleItemIndex = argRef.TupleItemIndex >= 0
                        ? argRef.TupleItemIndex
                        : (argRef.IsTupleCollection ? targetTupleItemIndex : -1);
                    if (effectiveTupleItemIndex >= 0)
                    {
                        if (IsValueTupleCollectionType(pType))
                        {
                            changed |= RegisterWrapperSink(context, GetCanonicalMethodKey(currentMethod), argRef.ParamIndex, kind, isStringArray: false, CombineCaseTransform(argRef.CaseTransform, targetCaseTransform), tupleItemIndex: effectiveTupleItemIndex);
                        }
                    }
                    else if (argRef.IsFromStringCollection || targetIsStringArray)
                    {
                        if (IsUiTextCollectionType(pType))
                        {
                            changed |= RegisterWrapperSink(context, GetCanonicalMethodKey(currentMethod), argRef.ParamIndex, kind, isStringArray: true, CombineCaseTransform(argRef.CaseTransform, targetCaseTransform));
                        }
                    }
                    else if (IsUiTextType(pType))
                    {
                        changed |= RegisterWrapperSink(context, GetCanonicalMethodKey(currentMethod), argRef.ParamIndex, kind, isStringArray: false, CombineCaseTransform(argRef.CaseTransform, targetCaseTransform));
                    }
                }
                break;

            case TemplateValue tv:
                for (var i = 0; i < tv.Parts.Count; i++)
                {
                    var part = tv.Parts[i];
                    if (!part.IsSlot)
                    {
                        if (string.IsNullOrEmpty(part.Literal))
                        {
                            continue;
                        }

                        if (part.Literal.Contains("##", StringComparison.Ordinal))
                        {
                            break;
                        }

                        if (part.Literal[0] == '#')
                        {
                            var prevEndedWithHash = false;
                            for (var prevIdx = i - 1; prevIdx >= 0; prevIdx--)
                            {
                                var prevPart = tv.Parts[prevIdx];
                                if (prevPart.IsSlot)
                                {
                                    break;
                                }

                                if (string.IsNullOrEmpty(prevPart.Literal))
                                {
                                    continue;
                                }

                                prevEndedWithHash = prevPart.Literal[^1] == '#';
                                break;
                            }

                            if (prevEndedWithHash)
                            {
                                break;
                            }
                        }

                        continue;
                    }

                    if (part.ModelRef is not null)
                    {
                        changed |= PropagateUiSinkSources(currentMethod, part.ModelRef, kind, targetIsStringArray: false, CombineCaseTransform(part.CaseTransform, targetCaseTransform), targetTupleItemIndex: -1, context, depth + 1);
                    }

                    if (part.ArgParamIndex >= 0 && part.ArgParamIndex < currentMethod.Parameters.Count)
                    {
                        var pType = currentMethod.Parameters[part.ArgParamIndex].ParameterType;
                        if (part.TupleItemIndex >= 0)
                        {
                            if (IsValueTupleCollectionType(pType))
                            {
                                changed |= RegisterWrapperSink(context, GetCanonicalMethodKey(currentMethod), part.ArgParamIndex, kind, isStringArray: false, CombineCaseTransform(part.CaseTransform, targetCaseTransform), tupleItemIndex: part.TupleItemIndex);
                            }
                        }
                        else if (part.IsFromStringCollection)
                        {
                            if (IsUiTextCollectionType(pType))
                            {
                                changed |= RegisterWrapperSink(context, GetCanonicalMethodKey(currentMethod), part.ArgParamIndex, kind, isStringArray: true, CombineCaseTransform(part.CaseTransform, targetCaseTransform));
                            }
                        }
                        else if (IsUiTextType(pType))
                        {
                            changed |= RegisterWrapperSink(context, GetCanonicalMethodKey(currentMethod), part.ArgParamIndex, kind, isStringArray: false, CombineCaseTransform(part.CaseTransform, targetCaseTransform));
                        }
                    }
                }
                break;

            case FieldRefValue fr:
                if (fr.TupleItemIndex >= 0)
                {
                    changed |= RegisterUiModelTupleFieldSink(context, fr.FieldFullName, fr.TupleItemIndex, kind);
                }
                else if (!fr.IsFuncReturningString && !fr.IsTupleField)
                {
                    changed |= RegisterUiModelFieldSink(context, fr.FieldFullName, kind, fr.IsStringCollection || targetIsStringArray);
                }
                break;

            case PropGetterRefValue pr:
                if (!pr.IsFuncReturningString)
                {
                    changed |= RegisterUiModelPropSink(context, pr.DeclaringTypeFullName, pr.PropertyName, kind, pr.IsStringCollection || targetIsStringArray);
                }
                break;

            case DelegateInvokeRefValue dir:
                if (dir.FieldFullName is not null)
                {
                    changed |= RegisterUiDelegateFieldSink(context, dir.FieldFullName, kind);
                }
                else if (dir.DeclaringTypeFullName is not null && dir.PropertyName is not null)
                {
                    changed |= RegisterUiDelegatePropSink(context, dir.DeclaringTypeFullName, dir.PropertyName, kind);
                }
                else if (dir.ArgParamIndex >= 0 &&
                         dir.ArgParamIndex < currentMethod.Parameters.Count &&
                         IsFuncReturningUiText(currentMethod.Parameters[dir.ArgParamIndex].ParameterType))
                {
                    changed |= RegisterWrapperDelegateSink(context, GetCanonicalMethodKey(currentMethod), dir.ArgParamIndex, kind);
                }
                break;

            case DelegateTargetValue dtv:
                changed |= RegisterUiDelegateTarget(context, dtv.TargetMethodFullName, kind);
                break;

            case TupleValue tv:
                if (targetTupleItemIndex >= 0 && targetTupleItemIndex < tv.Items.Length)
                {
                    changed |= PropagateUiSinkSources(currentMethod, tv.Items[targetTupleItemIndex], kind, targetIsStringArray: false, targetCaseTransform, targetTupleItemIndex: -1, context, depth + 1);
                }
                break;

            case ArrayValue av:
                if (targetTupleItemIndex >= 0)
                {
                    for (var i = 0; i < av.Elements.Count && i < MaxArrayElements; i++)
                    {
                        if (av.Elements[i] is TupleValue elemTuple && targetTupleItemIndex < elemTuple.Items.Length)
                        {
                            changed |= PropagateUiSinkSources(currentMethod, elemTuple.Items[targetTupleItemIndex], kind, targetIsStringArray: false, targetCaseTransform, targetTupleItemIndex: -1, context, depth + 1);
                        }
                    }
                }
                else if (targetIsStringArray)
                {
                    for (var i = 0; i < av.Elements.Count && i < MaxArrayElements; i++)
                    {
                        changed |= PropagateUiSinkSources(currentMethod, av.Elements[i], kind, targetIsStringArray: false, targetCaseTransform, targetTupleItemIndex: -1, context, depth + 1);
                    }
                }
                break;

            case ChoiceValue cv:
                for (var i = 0; i < cv.Branches.Count && i < MaxChoiceBranches; i++)
                {
                    changed |= PropagateUiSinkSources(currentMethod, cv.Branches[i], kind, targetIsStringArray, targetCaseTransform, targetTupleItemIndex, context, depth + 1);
                }
                break;
        }

        return changed;
    }

    private static bool PropagateDelegateSinkSources(
        MethodDefinition currentMethod,
        EvalValue value,
        string kind,
        ScanContext context,
        int depth = 0)
    {
        if (depth >= MaxEvalDepth)
        {
            return false;
        }

        var changed = false;
        switch (value)
        {
            case DelegateTargetValue dtv:
                changed |= RegisterUiDelegateTarget(context, dtv.TargetMethodFullName, kind);
                break;

            case ArgRefValue argRef:
                if (argRef.ParamIndex >= 0 &&
                    argRef.ParamIndex < currentMethod.Parameters.Count &&
                    IsFuncReturningUiText(currentMethod.Parameters[argRef.ParamIndex].ParameterType))
                {
                    changed |= RegisterWrapperDelegateSink(context, GetCanonicalMethodKey(currentMethod), argRef.ParamIndex, kind);
                }
                break;

            case FieldRefValue fr when fr.IsFuncReturningString:
                changed |= RegisterUiDelegateFieldSink(context, fr.FieldFullName, kind);
                break;

            case PropGetterRefValue pr when pr.IsFuncReturningString:
                changed |= RegisterUiDelegatePropSink(context, pr.DeclaringTypeFullName, pr.PropertyName, kind);
                break;

            case ChoiceValue cv:
                for (var i = 0; i < cv.Branches.Count && i < MaxChoiceBranches; i++)
                {
                    changed |= PropagateDelegateSinkSources(currentMethod, cv.Branches[i], kind, context, depth + 1);
                }
                break;
        }

        return changed;
    }

    private static void RecordDelegateTargetsFromValue(EvalValue value, string kind, ScanContext context, int depth = 0)
    {
        if (depth >= MaxEvalDepth)
        {
            return;
        }

        if (value is DelegateTargetValue dtv)
        {
            RegisterUiDelegateTarget(context, dtv.TargetMethodFullName, kind);
        }
        else if (value is ChoiceValue cv)
        {
            for (var i = 0; i < cv.Branches.Count && i < MaxChoiceBranches; i++)
            {
                RecordDelegateTargetsFromValue(cv.Branches[i], kind, context, depth + 1);
            }
        }
    }

    private static bool HandleFieldWriteDiscovery(
        MethodDefinition currentMethod,
        FieldReference field,
        EvalValue val,
        ScanContext context)
    {
        var changed = false;
        if (context.UiModelFieldSinks.TryGetValue(field.FullName, out var fieldSink))
        {
            changed |= PropagateUiSinkSources(currentMethod, val, fieldSink.Kind, fieldSink.IsStringCollection, StringCaseTransform.Original, -1, context);
        }

        if (context.UiModelTupleFieldSinkNames.Contains(field.FullName))
        {
            for (var col = 0; col < MaxTupleArity; col++)
            {
                if (context.UiModelTupleFieldSinks.TryGetValue((field.FullName, col), out var colKind))
                {
                    changed |= PropagateUiSinkSources(currentMethod, val, colKind, targetIsStringArray: false, StringCaseTransform.Original, targetTupleItemIndex: col, context);
                }
            }
        }

        if (context.UiDelegateFieldSinks.TryGetValue(field.FullName, out var delegateKind))
        {
            changed |= PropagateDelegateSinkSources(currentMethod, val, delegateKind, context);
        }

        return changed;
    }

    private static void HandleFieldWriteExtraction(FieldReference field, EvalValue val, ScanContext context)
    {
        if (context.UiModelFieldSinks.TryGetValue(field.FullName, out var fieldSink))
        {
            if (fieldSink.IsStringCollection)
            {
                ExtractStringArrayValue(val, fieldSink.Kind, context);
            }
            else
            {
                ExtractUiValue(val, fieldSink.Kind, context);
            }
        }

        if (context.UiModelTupleFieldSinkNames.Contains(field.FullName))
        {
            for (var col = 0; col < MaxTupleArity; col++)
            {
                if (context.UiModelTupleFieldSinks.TryGetValue((field.FullName, col), out var colKind))
                {
                    ExtractTupleColumnValue(val, col, colKind, StringCaseTransform.Original, context);
                }
            }
        }

        if (context.UiDelegateFieldSinks.TryGetValue(field.FullName, out var delegateKind))
        {
            RecordDelegateTargetsFromValue(val, delegateKind, context);
        }
    }
}
