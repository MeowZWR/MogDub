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
    private static void PushArg(MethodDefinition method, int ilArgIndex, List<EvalValue> stack)
    {
        if (method.HasThis)
        {
            if (ilArgIndex == 0)
            {
                stack.Add(EvalValue.Unknown);
                return;
            }

            var paramIdx = ilArgIndex - 1;
            if (paramIdx >= 0 && paramIdx < method.Parameters.Count)
            {
                var pType = method.Parameters[paramIdx].ParameterType;
                stack.Add(new ArgRefValue(paramIdx, IsNumericType(pType), IsUiTextCollectionType(pType), isTupleCollection: IsValueTupleCollectionType(pType)));
                return;
            }
        }
        else if (ilArgIndex >= 0 && ilArgIndex < method.Parameters.Count)
        {
            var pType = method.Parameters[ilArgIndex].ParameterType;
            stack.Add(new ArgRefValue(ilArgIndex, IsNumericType(pType), IsUiTextCollectionType(pType), isTupleCollection: IsValueTupleCollectionType(pType)));
            return;
        }

        stack.Add(EvalValue.Unknown);
    }

    private static void PushLocal(
        int localIndex,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts,
        List<EvalValue> stack)
    {
        if (handlerParts.TryGetValue(localIndex, out var parts) && parts.Count > 0)
        {
            stack.Add(MaterializeTemplateParts(parts));
            return;
        }

        if (localIndex >= 0 && localIndex < locals.Length && locals[localIndex] is not null)
        {
            stack.Add(locals[localIndex]);
        }
        else
        {
            stack.Add(EvalValue.Unknown);
        }
    }

    private static void StoreLocal(
        int localIndex,
        EvalValue value,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        if (localIndex >= 0 && localIndex < locals.Length)
        {
            locals[localIndex] = value;
            if (value is HandlerValue hv)
            {
                handlerParts[localIndex] = hv.Parts;
            }
            else
            {
                handlerParts.Remove(localIndex);
            }
        }
    }

    private static void PushFieldValue(FieldReference? field, ScanContext context, List<EvalValue> stack, Mode mode)
    {
        if (field is not null &&
            field.Name.Equals("Empty", StringComparison.Ordinal) &&
            field.DeclaringType?.FullName.Equals("System.String", StringComparison.Ordinal) == true)
        {
            stack.Add(new ConstStringValue(string.Empty));
            return;
        }

        if (field is null)
        {
            stack.Add(EvalValue.Unknown);
            return;
        }

        if (mode == Mode.DiscoverWrappers)
        {
            if (IsUiTextType(field.FieldType))
            {
                stack.Add(new FieldRefValue(field.FullName, isStringCollection: false, isFuncReturningString: false));
                return;
            }

            if (IsUiTextCollectionType(field.FieldType))
            {
                stack.Add(new FieldRefValue(field.FullName, isStringCollection: true, isFuncReturningString: false));
                return;
            }

            if (IsFuncReturningUiText(field.FieldType))
            {
                stack.Add(new FieldRefValue(field.FullName, isStringCollection: false, isFuncReturningString: true));
                return;
            }

            if (IsValueTupleOrNullableValueTupleWithUiText(field.FieldType))
            {
                stack.Add(new FieldRefValue(field.FullName, isStringCollection: false, isFuncReturningString: false, isTupleField: true));
                return;
            }
        }

        if (context.StaticTupleArrayFieldNames.Contains(field.FullName))
        {
            stack.Add(new TupleArrayFieldRefValue(field.FullName));
            return;
        }

        if (context.StaticStringFields.TryGetValue(field.FullName, out var strVal))
        {
            stack.Add(new ConstStringValue(strVal));
            return;
        }

        if (context.StaticStringArrayFields.TryGetValue(field.FullName, out var arrItems))
        {
            var elems = new List<EvalValue>(arrItems.Count);
            for (var i = 0; i < arrItems.Count; i++)
            {
                elems.Add(new ConstStringValue(arrItems[i]));
            }

            stack.Add(new ArrayValue(elems, isStringArray: true));
            return;
        }

        stack.Add(IsNumericType(field.FieldType) ? EvalValue.NumericUnknown : EvalValue.Unknown);
    }

    private static void RecordFieldInitializer(FieldReference field, EvalValue val, ScanContext context)
    {
        if (val is ConstStringValue cs && !string.IsNullOrEmpty(cs.Value))
        {
            context.StaticStringFields[field.FullName] = cs.Value;
        }
        else if (val is ArrayValue arr && arr.Elements.Count > 0)
        {
            if (arr.IsStringArray)
            {
                var strings = new List<string>(arr.Elements.Count);
                for (var i = 0; i < arr.Elements.Count; i++)
                {
                    if (arr.Elements[i] is ConstStringValue elemStr && !string.IsNullOrEmpty(elemStr.Value))
                    {
                        strings.Add(elemStr.Value);
                    }
                }

                if (strings.Count > 0)
                {
                    context.StaticStringArrayFields[field.FullName] = strings;
                }
            }
            else if (HasAnyTupleElement(arr.Elements))
            {
                RecordTupleArrayFieldInitializer(field, arr, context);
            }
        }
    }

    private static void RecordTupleArrayFieldInitializer(FieldReference field, ArrayValue arr, ScanContext context)
        => RecordTupleArrayFieldInitializerCore(field.FullName, arr, context, depth: 0);

    private static void RecordTupleArrayFieldInitializerCore(string fieldFullName, ArrayValue arr, ScanContext context, int depth)
    {
        if (depth >= MaxEvalDepth)
        {
            return;
        }

        if (!context.StaticTupleArrayFieldNames.Contains(fieldFullName) &&
            context.StaticTupleArrayFieldNames.Count >= MaxTrackedFieldsPerScan)
        {
            return;
        }

        var recordedAny = false;
        for (var i = 0; i < arr.Elements.Count && i < MaxArrayElements; i++)
        {
            if (arr.Elements[i] is not TupleValue tv)
            {
                continue;
            }

            var itemLimit = Math.Min(tv.Items.Length, MaxTupleArity);
            for (var col = 0; col < itemLimit; col++)
            {
                var itemVal = tv.Items[col];
                if (itemVal is ArrayValue nestedArr &&
                    nestedArr.Elements.Count > 0 &&
                    HasAnyTupleElement(nestedArr.Elements))
                {
                    var nestedKey = $"{fieldFullName}#Item{col + 1}";
                    RecordTupleArrayFieldInitializerCore(nestedKey, nestedArr, context, depth + 1);
                    if (context.StaticTupleArrayFieldNames.Contains(nestedKey))
                    {
                        var nestedColKey = (fieldFullName, col);
                        if (!context.StaticTupleArrayColumns.TryGetValue(nestedColKey, out var nestedColList))
                        {
                            nestedColList = new List<EvalValue>();
                            context.StaticTupleArrayColumns[nestedColKey] = nestedColList;
                        }

                        if (AddTupleColumnValues(nestedColList, new TupleArrayFieldRefValue(nestedKey), depth: 0))
                        {
                            recordedAny = true;
                        }
                    }

                    continue;
                }

                if (!ContainsExtractableColumnValue(itemVal))
                {
                    continue;
                }

                var colKey = (fieldFullName, col);
                if (!context.StaticTupleArrayColumns.TryGetValue(colKey, out var colList))
                {
                    colList = new List<EvalValue>();
                    context.StaticTupleArrayColumns[colKey] = colList;
                }

                if (AddTupleColumnValues(colList, itemVal, depth: 0))
                {
                    recordedAny = true;
                }
            }
        }

        if (recordedAny)
        {
            context.StaticTupleArrayFieldNames.Add(fieldFullName);
        }
    }

    private static bool ContainsExtractableColumnValue(EvalValue val)
        => val is ConstStringValue { Value.Length: > 0 } or TemplateValue { Parts.Count: > 0 } or ChoiceValue { Branches.Count: > 0 };

    private static bool AddTupleColumnValues(List<EvalValue> colList, EvalValue val, int depth)
    {
        if (depth >= MaxEvalDepth || colList.Count >= MaxArrayElements)
        {
            return false;
        }

        switch (val)
        {
            case ConstStringValue cs:
                if (string.IsNullOrWhiteSpace(cs.Value) || ContainsEquivalentBranch(colList, cs))
                {
                    return false;
                }

                colList.Add(cs);
                return true;

            case TemplateValue tv:
                if (tv.Parts.Count == 0 || ContainsEquivalentBranch(colList, tv))
                {
                    return false;
                }

                colList.Add(tv);
                return true;

            case TupleArrayFieldRefValue tfr:
                if (ContainsEquivalentBranch(colList, tfr))
                {
                    return false;
                }

                colList.Add(tfr);
                return true;

            case ChoiceValue cv:
                var added = false;
                for (var i = 0; i < cv.Branches.Count && colList.Count < MaxArrayElements; i++)
                {
                    added |= AddTupleColumnValues(colList, cv.Branches[i], depth + 1);
                }
                return added;

            default:
                return false;
        }
    }

    private static bool TryResolveValueTupleFieldLoad(
        EvalValue instanceVal,
        FieldReference field,
        ScanContext context,
        out EvalValue resolvedValue,
        int depth = 0)
    {
        resolvedValue = EvalValue.Unknown;
        if (depth >= MaxEvalDepth || !TryParseValueTupleItemIndex(field, out var itemIndex))
        {
            return false;
        }

        if (instanceVal is TupleArgElemRefValue argElemRef)
        {
            resolvedValue = new ArgRefValue(
                argElemRef.ParamIndex,
                isNumeric: false,
                isFromStringCollection: false,
                caseTransform: StringCaseTransform.Original,
                tupleItemIndex: itemIndex);
            return true;
        }

        if (instanceVal is FieldRefValue { IsTupleField: true, TupleItemIndex: < 0 } tupleFieldRef)
        {
            resolvedValue = new FieldRefValue(
                tupleFieldRef.FieldFullName,
                isStringCollection: false,
                isFuncReturningString: false,
                tupleItemIndex: itemIndex);
            return true;
        }

        if (instanceVal is TupleMethodCallRefValue tmcr)
        {
            if (context.TupleMethodReturnSummaries.TryGetValue((tmcr.MethodKey, itemIndex), out var colVals) &&
                colVals.Count > 0)
            {
                resolvedValue = colVals.Count == 1 ? colVals[0] : new ChoiceValue(colVals);
            }
            else
            {
                resolvedValue = IsNumericType(field.FieldType) ? EvalValue.NumericUnknown : EvalValue.Unknown;
            }

            return true;
        }

        if (instanceVal is TupleArrayElemRefValue elemRef)
        {
            if (context.StaticTupleArrayColumns.TryGetValue((elemRef.FieldFullName, itemIndex), out var colVals) &&
                colVals.Count > 0)
            {
                resolvedValue = colVals.Count == 1 ? colVals[0] : new ChoiceValue(colVals);
            }
            else
            {
                resolvedValue = IsNumericType(field.FieldType) ? EvalValue.NumericUnknown : EvalValue.Unknown;
            }

            return true;
        }

        if (instanceVal is TupleValue tv)
        {
            resolvedValue = itemIndex < tv.Items.Length ? tv.Items[itemIndex] : EvalValue.Unknown;
            return true;
        }

        if (instanceVal is ArrayElemAddrValue elemAddr)
        {
            var colVals = new List<EvalValue>();
            for (var i = 0; i < elemAddr.Array.Elements.Count && i < MaxArrayElements; i++)
            {
                if (elemAddr.Array.Elements[i] is TupleValue elemTuple && itemIndex < elemTuple.Items.Length)
                {
                    AddTupleColumnValues(colVals, elemTuple.Items[itemIndex], depth: 0);
                }
            }

            resolvedValue = colVals.Count switch
            {
                0 => EvalValue.Unknown,
                1 => colVals[0],
                _ => new ChoiceValue(colVals),
            };
            return true;
        }

        if (instanceVal is ChoiceValue cv)
        {
            var collected = new List<EvalValue>();
            for (var i = 0; i < cv.Branches.Count && collected.Count < MaxArrayElements; i++)
            {
                if (TryResolveValueTupleFieldLoad(cv.Branches[i], field, context, out var subVal, depth + 1))
                {
                    AddTupleColumnValues(collected, subVal, depth: 0);
                }
            }

            if (collected.Count > 0)
            {
                resolvedValue = collected.Count == 1 ? collected[0] : new ChoiceValue(collected);
                return true;
            }
        }

        return false;
    }

    private static bool HasAnyTupleElement(List<EvalValue> elements)
    {
        for (var i = 0; i < elements.Count; i++)
        {
            if (elements[i] is TupleValue)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsValueTupleTypeName(string fullName)
        => fullName.StartsWith("System.ValueTuple`", StringComparison.Ordinal);

    private static bool IsValueTupleWithUiText(TypeReference? type)
    {
        if (type is null)
        {
            return false;
        }

        type = UnwrapTypeModifiers(type);
        if (type is GenericInstanceType git && IsValueTupleTypeName(git.ElementType.FullName))
        {
            for (var i = 0; i < git.GenericArguments.Count; i++)
            {
                if (IsUiTextType(git.GenericArguments[i]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsValueTupleOrNullableValueTupleWithUiText(TypeReference? type)
    {
        if (type is null)
        {
            return false;
        }

        type = UnwrapTypeModifiers(type);
        if (type is GenericInstanceType git &&
            git.GenericArguments.Count == 1 &&
            git.ElementType.FullName.Equals("System.Nullable`1", StringComparison.Ordinal))
        {
            return IsValueTupleWithUiText(git.GenericArguments[0]);
        }

        return IsValueTupleWithUiText(type);
    }

    private static bool IsValueTupleCollectionWithUiText(TypeReference? type)
    {
        if (type is null)
        {
            return false;
        }

        while (type is ByReferenceType or OptionalModifierType or RequiredModifierType)
        {
            type = ((TypeSpecification)type).ElementType;
        }

        if (type is ArrayType at)
        {
            return IsValueTupleWithUiText(at.ElementType);
        }

        if (type is GenericInstanceType git && git.GenericArguments.Count == 1)
        {
            var elemName = git.ElementType.FullName;
            if (elemName.Equals("System.ReadOnlySpan`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Span`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IReadOnlyList`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IList`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IReadOnlyCollection`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.ICollection`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IEnumerable`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.List`1", StringComparison.Ordinal))
            {
                return IsValueTupleWithUiText(git.GenericArguments[0]);
            }
        }

        return false;
    }

    private static bool IsInterpolatedHandlerMethodName(string methodName)
        => methodName.Equals(".ctor", StringComparison.Ordinal) ||
           methodName.Equals("AppendLiteral", StringComparison.Ordinal) ||
           methodName.Equals("AppendFormatted", StringComparison.Ordinal) ||
           methodName.Equals("ToString", StringComparison.Ordinal) ||
           methodName.Equals("ToStringAndClear", StringComparison.Ordinal);

    private static bool TryParseValueTupleItemIndex(FieldReference field, out int itemIndex)
    {
        itemIndex = -1;
        var declaring = field.DeclaringType;
        if (declaring is null || !IsValueTupleTypeName(declaring.FullName))
        {
            return false;
        }

        var name = field.Name;
        if (name.Length == 5 &&
            name.StartsWith("Item", StringComparison.Ordinal) &&
            name[4] is >= '1' and <= '7')
        {
            itemIndex = name[4] - '1';
            return true;
        }

        return false;
    }

    private static bool IsValueTupleCollectionType(TypeReference? type)
        => IsValueTupleCollectionTypeCore(type) || IsDictionaryValueTupleType(type);

    private static bool IsValueTupleCollectionTypeCore(TypeReference? type)
    {
        if (type is null)
        {
            return false;
        }

        while (type is ByReferenceType or OptionalModifierType or RequiredModifierType)
        {
            type = ((TypeSpecification)type).ElementType;
        }

        if (type is ArrayType at)
        {
            return IsValueTupleTypeName(at.ElementType.FullName);
        }

        if (type is GenericInstanceType git && git.GenericArguments.Count == 1)
        {
            var elemName = git.ElementType.FullName;
            if (elemName.Equals("System.ReadOnlySpan`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Span`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IReadOnlyList`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IList`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IReadOnlyCollection`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.ICollection`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IEnumerable`1", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.List`1", StringComparison.Ordinal))
            {
                return IsValueTupleTypeName(git.GenericArguments[0].FullName);
            }
        }

        return false;
    }

    private static bool IsDictionaryValueTupleType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is GenericInstanceType dictGit && dictGit.GenericArguments.Count == 2)
        {
            var elemName = dictGit.ElementType.FullName;
            if (elemName.Equals("System.Collections.Generic.Dictionary`2", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IDictionary`2", StringComparison.Ordinal) ||
                elemName.Equals("System.Collections.Generic.IReadOnlyDictionary`2", StringComparison.Ordinal))
            {
                return IsValueTupleTypeName(dictGit.GenericArguments[1].FullName);
            }
        }

        return false;
    }

    private static bool IsDictionaryTypeName(string declaringFullName)
        => declaringFullName.StartsWith("System.Collections.Generic.Dictionary`2<", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IDictionary`2<", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IReadOnlyDictionary`2<", StringComparison.Ordinal) ||
           declaringFullName.Equals("System.Collections.Generic.Dictionary`2", StringComparison.Ordinal) ||
           declaringFullName.Equals("System.Collections.Generic.IDictionary`2", StringComparison.Ordinal) ||
           declaringFullName.Equals("System.Collections.Generic.IReadOnlyDictionary`2", StringComparison.Ordinal);

    private static bool TryResolveDictionaryLookupValue(EvalValue resolvedThis, out EvalValue lookupValue)
    {
        if (resolvedThis is TupleArrayFieldRefValue tupleArrRef)
        {
            lookupValue = new TupleArrayElemRefValue(tupleArrRef.FieldFullName);
            return true;
        }

        if (resolvedThis is ArgRefValue { IsTupleCollection: true } tupleArgRef)
        {
            lookupValue = new TupleArgElemRefValue(tupleArgRef.ParamIndex);
            return true;
        }

        if (resolvedThis is ArgRefValue { IsFromStringCollection: true } or FieldRefValue { IsStringCollection: true } or PropGetterRefValue { IsStringCollection: true })
        {
            lookupValue = resolvedThis;
            return true;
        }

        if (resolvedThis is ArrayValue av && av.Elements.Count > 0)
        {
            if (HasAnyTupleElement(av.Elements))
            {
                lookupValue = new ArrayElemAddrValue(av);
                return true;
            }

            EvalValue merged = EvalValue.Unknown;
            for (var e = 0; e < av.Elements.Count && e < MaxChoiceBranches; e++)
            {
                merged = MergeBranchValues(merged, av.Elements[e]);
            }

            lookupValue = merged;
            return true;
        }

        lookupValue = EvalValue.Unknown;
        return false;
    }

    private static bool HasNonEmptyChoiceBranch(ChoiceValue cv, int depth = 0)
    {
        if (depth >= MaxEvalDepth)
        {
            return false;
        }

        for (var i = 0; i < cv.Branches.Count; i++)
        {
            switch (cv.Branches[i])
            {
                case TemplateValue { Parts.Count: > 0 }:
                    return true;
                case ConstStringValue cs when !string.IsNullOrWhiteSpace(cs.Value):
                    return true;
                case ChoiceValue nested when HasNonEmptyChoiceBranch(nested, depth + 1):
                    return true;
            }
        }

        return false;
    }
}
