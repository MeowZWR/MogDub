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
    [Flags]
    private enum StringCaseTransform
    {
        None = 0,
        Original = 1,
        Upper = 2,
        Lower = 4,
    }

    private readonly record struct UiParamTarget(
        int ParamIndex,
        string Kind,
        bool IsStringArray = false,
        bool IsNullSeparatedItems = false,
        StringCaseTransform CaseTransform = StringCaseTransform.Original,
        int TupleItemIndex = -1);

    private readonly record struct UiFieldSink(string Kind, bool IsStringCollection);

    private readonly record struct TemplatePart(
        bool IsSlot,
        string Literal,
        bool IsNumeric,
        int ArgParamIndex = -1,
        bool IsFromStringCollection = false,
        List<EvalValue>? ChoiceBranches = null,
        StringCaseTransform CaseTransform = StringCaseTransform.Original,
        int TupleItemIndex = -1,
        EvalValue? ModelRef = null);

    private abstract class EvalValue
    {
        public static readonly EvalValue Unknown = new UnknownValue(isNumeric: false);
        public static readonly EvalValue NumericUnknown = new UnknownValue(isNumeric: true);
    }

    private sealed class UnknownValue(bool isNumeric) : EvalValue
    {
        public bool IsNumeric { get; } = isNumeric;
    }

    private sealed class ConstStringValue(string value) : EvalValue
    {
        public string Value { get; } = value;
    }

    private sealed class ArgRefValue(
        int paramIndex,
        bool isNumeric,
        bool isFromStringCollection = false,
        StringCaseTransform caseTransform = StringCaseTransform.Original,
        int tupleItemIndex = -1,
        bool isTupleCollection = false) : EvalValue
    {
        public int ParamIndex { get; } = paramIndex;
        public bool IsNumeric { get; } = isNumeric;
        public bool IsFromStringCollection { get; } = isFromStringCollection;
        public StringCaseTransform CaseTransform { get; } = caseTransform;
        public int TupleItemIndex { get; } = tupleItemIndex;
        public bool IsTupleCollection { get; } = isTupleCollection;
    }

    private sealed class TupleArgElemRefValue(int paramIndex) : EvalValue
    {
        public int ParamIndex { get; } = paramIndex;
    }

    private sealed class LocalAddrValue(int localIndex) : EvalValue
    {
        public int LocalIndex { get; } = localIndex;
    }

    private sealed class InlineArrayElemRefValue(int localIndex) : EvalValue
    {
        public int LocalIndex { get; } = localIndex;
    }

    private sealed class TupleValue(EvalValue[] items) : EvalValue
    {
        public EvalValue[] Items { get; } = items;
    }

    private sealed class ArrayElemAddrValue(ArrayValue array) : EvalValue
    {
        public ArrayValue Array { get; } = array;
    }

    private sealed class TupleArrayFieldRefValue(string fieldFullName) : EvalValue
    {
        public string FieldFullName { get; } = fieldFullName;
    }

    private sealed class TupleArrayElemRefValue(string fieldFullName) : EvalValue
    {
        public string FieldFullName { get; } = fieldFullName;
    }

    private sealed class TupleMethodCallRefValue(string methodKey) : EvalValue
    {
        public string MethodKey { get; } = methodKey;
    }

    private sealed class FieldRefValue(
        string fieldFullName,
        bool isStringCollection,
        bool isFuncReturningString,
        bool isTupleField = false,
        int tupleItemIndex = -1) : EvalValue
    {
        public string FieldFullName { get; } = fieldFullName;
        public bool IsStringCollection { get; } = isStringCollection;
        public bool IsFuncReturningString { get; } = isFuncReturningString;
        public bool IsTupleField { get; } = isTupleField;
        public int TupleItemIndex { get; } = tupleItemIndex;
    }

    private sealed class PropGetterRefValue(string declaringTypeFullName, string propertyName, bool isStringCollection, bool isFuncReturningString) : EvalValue
    {
        public string DeclaringTypeFullName { get; } = declaringTypeFullName;
        public string PropertyName { get; } = propertyName;
        public bool IsStringCollection { get; } = isStringCollection;
        public bool IsFuncReturningString { get; } = isFuncReturningString;
    }

    private sealed class DelegateTargetValue(string targetMethodFullName) : EvalValue
    {
        public string TargetMethodFullName { get; } = targetMethodFullName;
    }

    private sealed class DelegateInvokeRefValue(string? fieldFullName, string? declaringTypeFullName, string? propertyName, int argParamIndex = -1) : EvalValue
    {
        public string? FieldFullName { get; } = fieldFullName;
        public string? DeclaringTypeFullName { get; } = declaringTypeFullName;
        public string? PropertyName { get; } = propertyName;
        public int ArgParamIndex { get; } = argParamIndex;
    }

    private sealed class TemplateValue(List<TemplatePart> parts) : EvalValue
    {
        public List<TemplatePart> Parts { get; } = parts;
    }

    private sealed class ArrayValue(List<EvalValue> elements, bool isStringArray) : EvalValue
    {
        public List<EvalValue> Elements { get; } = elements;
        public bool IsStringArray { get; } = isStringArray;
    }

    private sealed class ChoiceValue(List<EvalValue> branches) : EvalValue
    {
        public List<EvalValue> Branches { get; } = branches;
    }

    private sealed class HandlerValue(List<TemplatePart> parts) : EvalValue
    {
        public List<TemplatePart> Parts { get; } = parts;
    }

    private sealed class SeStringBuilderValue(List<TemplatePart> parts) : EvalValue
    {
        public List<TemplatePart> Parts { get; } = parts;
    }

    private sealed class BranchState(EvalValue[] stack, EvalValue[] locals)
    {
        public EvalValue[] Stack { get; } = stack;
        public EvalValue[] Locals { get; } = locals;
    }

    private sealed class ScanContext
    {
        public readonly Dictionary<string, string> StaticStringFields = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<string>> StaticStringArrayFields = new(StringComparer.Ordinal);
        public readonly Dictionary<(string FieldFullName, int ItemIndex), List<EvalValue>> StaticTupleArrayColumns = new();
        public readonly HashSet<string> StaticTupleArrayFieldNames = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<int>> StringPassThroughParams = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<EvalValue>> ParameterizedTemplateHelpers = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<EvalValue>> MethodReturnSummaries = new(StringComparer.Ordinal);
        public readonly HashSet<string> NonExhaustiveReturnSummaryMethods = new(StringComparer.Ordinal);
        public readonly Dictionary<(string MethodKey, int ItemIndex), List<EvalValue>> TupleMethodReturnSummaries = new();
        public readonly HashSet<string> TupleReturnSummaryMethodKeys = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<UiParamTarget>> WrapperSinks = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<UiParamTarget>> WrapperDelegateSinks = new(StringComparer.Ordinal);
        public readonly Dictionary<(string TypeFullName, string PropName), string> PropertySetters = new();
        public readonly Dictionary<(string TypeFullName, string PropName), string> PropertyBackingFields = new();
        public readonly Dictionary<string, (string TypeFullName, string PropName)> FieldToProperty = new(StringComparer.Ordinal);
        public readonly Dictionary<string, UiFieldSink> UiModelFieldSinks = new(StringComparer.Ordinal);
        public readonly Dictionary<(string FieldFullName, int ItemIndex), string> UiModelTupleFieldSinks = new();
        public readonly HashSet<string> UiModelTupleFieldSinkNames = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> UiDelegateFieldSinks = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> UiDelegateTargetMethods = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Entries = new(StringComparer.Ordinal);
        public readonly Dictionary<string, PatternTranslationEntry> Patterns = new(StringComparer.Ordinal);
        public int ScannedMethodCount;
        public int SkippedMethodCount;
    }


    private enum Mode
    {
        CollectFields = 0,
        DiscoverStringPassThrough = 1,
        CollectReturnSummaries = 2,
        DiscoverWrappers = 3,
        ExtractUiText = 4,
    }


    private static string GetCanonicalMethodKey(MethodReference method)
    {
        var genericArity = method is GenericInstanceMethod gim
            ? gim.GenericArguments.Count
            : method.GenericParameters.Count;
        var def = method is GenericInstanceMethod gimRef ? gimRef.ElementMethod : method;
        var declaringType = def.DeclaringType;
        var hasGenericContext = genericArity > 0 ||
            declaringType is GenericInstanceType ||
            (declaringType is not null && declaringType.HasGenericParameters);
        if (!hasGenericContext)
        {
            return def.FullName;
        }

        var sb = new StringBuilder(128);
        sb.Append(FormatCanonicalTypeName(def.ReturnType));
        sb.Append(' ');
        if (declaringType is GenericInstanceType declGit)
        {
            sb.Append(declGit.ElementType.FullName);
        }
        else if (declaringType is not null)
        {
            sb.Append(declaringType.FullName);
        }

        sb.Append("::");
        sb.Append(def.Name);
        if (genericArity > 0)
        {
            sb.Append('`');
            sb.Append(genericArity);
        }

        sb.Append('(');
        for (var i = 0; i < def.Parameters.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(FormatCanonicalTypeName(def.Parameters[i].ParameterType));
        }

        sb.Append(')');
        return sb.ToString();
    }

    private static string FormatCanonicalTypeName(TypeReference? type, int depth = 0)
    {
        if (type is null)
        {
            return string.Empty;
        }

        if (depth >= MaxEvalDepth)
        {
            return type.FullName;
        }

        return type switch
        {
            GenericParameter gp => gp.Type == GenericParameterType.Method
                ? $"!!{gp.Position}"
                : $"!{gp.Position}",
            ArrayType at => at.Rank == 1
                ? $"{FormatCanonicalTypeName(at.ElementType, depth + 1)}[]"
                : $"{FormatCanonicalTypeName(at.ElementType, depth + 1)}[{new string(',', at.Rank - 1)}]",
            ByReferenceType br => $"{FormatCanonicalTypeName(br.ElementType, depth + 1)}&",
            PointerType pt => $"{FormatCanonicalTypeName(pt.ElementType, depth + 1)}*",
            PinnedType pin => FormatCanonicalTypeName(pin.ElementType, depth + 1),
            OptionalModifierType opt => FormatCanonicalTypeName(opt.ElementType, depth + 1),
            RequiredModifierType req => FormatCanonicalTypeName(req.ElementType, depth + 1),
            GenericInstanceType git => FormatCanonicalGenericInstanceType(git, depth + 1),
            _ => type.FullName,
        };
    }

    private static string FormatCanonicalGenericInstanceType(GenericInstanceType git, int depth)
    {
        var sb = new StringBuilder(git.ElementType.FullName);
        sb.Append('<');
        for (var i = 0; i < git.GenericArguments.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(FormatCanonicalTypeName(git.GenericArguments[i], depth));
        }

        sb.Append('>');
        return sb.ToString();
    }


    private static void SaveBranchTargetState(
        Dictionary<Instruction, BranchState> targetStates,
        Instruction target,
        List<EvalValue> stack,
        EvalValue[] locals)
    {
        var trackedLocalsLen = Math.Min(locals.Length, MaxTrackedLocalsForBranchMerge);
        if (!targetStates.TryGetValue(target, out var existing))
        {
            if (targetStates.Count >= MaxBranchTargetsPerMethod)
            {
                return;
            }

            var stackCopy = new EvalValue[stack.Count];
            for (var s = 0; s < stack.Count; s++)
            {
                stackCopy[s] = CloneForBranchState(stack[s]);
            }

            var localsCopy = new EvalValue[trackedLocalsLen];
            for (var i = 0; i < trackedLocalsLen; i++)
            {
                localsCopy[i] = CloneForBranchState(locals[i]);
            }

            targetStates[target] = new BranchState(stackCopy, localsCopy);
        }
        else
        {
            if (existing.Stack.Length == stack.Count && stack.Count > 0)
            {
                for (var s = 0; s < stack.Count; s++)
                {
                    existing.Stack[s] = CloneForBranchState(MergeBranchValues(existing.Stack[s], stack[s]));
                }
            }

            var mergeLen = Math.Min(existing.Locals.Length, trackedLocalsLen);
            for (var i = 0; i < mergeLen; i++)
            {
                existing.Locals[i] = CloneForBranchState(MergeBranchValues(existing.Locals[i], locals[i]));
            }
        }
    }

    private static void RestoreLocals(
        EvalValue[] locals,
        EvalValue[] savedLocals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        handlerParts.Clear();
        var copyLen = Math.Min(locals.Length, savedLocals.Length);
        for (var i = 0; i < copyLen; i++)
        {
            var restored = CloneForBranchState(savedLocals[i]);
            locals[i] = restored;
            if (restored is HandlerValue hv)
            {
                handlerParts[i] = hv.Parts;
            }
        }
    }

    private static void MergeLocalsInPlace(
        EvalValue[] locals,
        EvalValue[] savedLocals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        var mergeLen = Math.Min(locals.Length, savedLocals.Length);
        for (var i = 0; i < mergeLen; i++)
        {
            var merged = MergeBranchValues(locals[i], savedLocals[i]);
            locals[i] = merged;
            if (merged is HandlerValue hv)
            {
                handlerParts[i] = hv.Parts;
            }
            else
            {
                handlerParts.Remove(i);
            }
        }
    }

    private static EvalValue CloneForBranchState(EvalValue value)
        => value switch
        {
            SeStringBuilderValue sbv => new SeStringBuilderValue(new List<TemplatePart>(sbv.Parts)),
            HandlerValue hv => new HandlerValue(new List<TemplatePart>(hv.Parts)),
            ArrayValue av => new ArrayValue(new List<EvalValue>(av.Elements), av.IsStringArray),
            _ => value,
        };

    private static EvalValue MergeHandlers(HandlerValue a, HandlerValue b)
    {
        if (AreEquivalentTemplatePartLists(a.Parts, b.Parts))
        {
            return new HandlerValue(new List<TemplatePart>(a.Parts));
        }

        var valA = a.Parts.Count == 0 ? new ConstStringValue(string.Empty) : MaterializeTemplateParts(a.Parts);
        var valB = b.Parts.Count == 0 ? new ConstStringValue(string.Empty) : MaterializeTemplateParts(b.Parts);

        var choices = new List<EvalValue>();
        if (CollectExpandableChoicesCore(valA, choices, depth: 0) &&
            CollectExpandableChoicesCore(valB, choices, depth: 0) &&
            choices.Count > 0 &&
            choices.Count <= MaxChoiceBranches)
        {
            if (choices.Count == 1)
            {
                var singleParts = new List<TemplatePart>();
                AppendSingleExpandableValue(singleParts, choices[0]);
                return new HandlerValue(singleParts);
            }

            return new HandlerValue([new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false, ChoiceBranches: choices)]);
        }

        if (a.Parts.Count == 0 && b.Parts.Count > 0)
        {
            return new HandlerValue(new List<TemplatePart>(b.Parts));
        }

        return new HandlerValue(new List<TemplatePart>(a.Parts));
    }

    private static EvalValue MergeSeStringBuilders(SeStringBuilderValue a, SeStringBuilderValue b)
    {
        if (AreEquivalentTemplatePartLists(a.Parts, b.Parts))
        {
            return new SeStringBuilderValue(new List<TemplatePart>(a.Parts));
        }

        var valA = a.Parts.Count == 0 ? new ConstStringValue(string.Empty) : MaterializeTemplateParts(a.Parts);
        var valB = b.Parts.Count == 0 ? new ConstStringValue(string.Empty) : MaterializeTemplateParts(b.Parts);

        var choices = new List<EvalValue>();
        if (CollectExpandableChoicesCore(valA, choices, depth: 0) &&
            CollectExpandableChoicesCore(valB, choices, depth: 0) &&
            choices.Count > 0 &&
            choices.Count <= MaxChoiceBranches)
        {
            if (choices.Count == 1)
            {
                var singleParts = new List<TemplatePart>();
                AppendSingleExpandableValue(singleParts, choices[0]);
                return new SeStringBuilderValue(singleParts);
            }

            return new SeStringBuilderValue([new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false, ChoiceBranches: choices)]);
        }

        if (a.Parts.Count == 0 && b.Parts.Count > 0)
        {
            return new SeStringBuilderValue(new List<TemplatePart>(b.Parts));
        }

        return new SeStringBuilderValue(new List<TemplatePart>(a.Parts));
    }

    private static bool AreEquivalentTemplatePartLists(List<TemplatePart> a, List<TemplatePart> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            var pa = a[i];
            var pb = b[i];
            if (pa.IsSlot != pb.IsSlot ||
                pa.IsNumeric != pb.IsNumeric ||
                pa.ArgParamIndex != pb.ArgParamIndex ||
                pa.CaseTransform != pb.CaseTransform ||
                pa.TupleItemIndex != pb.TupleItemIndex ||
                pa.IsFromStringCollection != pb.IsFromStringCollection ||
                !string.Equals(pa.Literal, pb.Literal, StringComparison.Ordinal))
            {
                return false;
            }

            if (!ReferenceEquals(pa.ModelRef, pb.ModelRef))
            {
                if (pa.ModelRef is null || pb.ModelRef is null || !AreEquivalentBranchValues(pa.ModelRef, pb.ModelRef))
                {
                    return false;
                }
            }

            var ca = pa.ChoiceBranches;
            var cb = pb.ChoiceBranches;
            if (!ReferenceEquals(ca, cb))
            {
                if (ca is null || cb is null || ca.Count != cb.Count)
                {
                    return false;
                }

                for (var c = 0; c < ca.Count; c++)
                {
                    if (!AreEquivalentBranchValues(ca[c], cb[c]))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static EvalValue MergeBranchValues(EvalValue a, EvalValue b)
    {
        if (ReferenceEquals(a, b))
        {
            return a;
        }

        if (a is HandlerValue hvA)
        {
            if (b is HandlerValue hvB)
            {
                return MergeHandlers(hvA, hvB);
            }

            if (!IsMergeableBranchValue(b))
            {
                return CloneForBranchState(hvA);
            }

            a = hvA.Parts.Count > 0 ? MaterializeTemplateParts(hvA.Parts) : EvalValue.Unknown;
        }
        else if (b is HandlerValue hvB)
        {
            if (!IsMergeableBranchValue(a))
            {
                return CloneForBranchState(hvB);
            }

            b = hvB.Parts.Count > 0 ? MaterializeTemplateParts(hvB.Parts) : EvalValue.Unknown;
        }

        if (a is SeStringBuilderValue sbA)
        {
            if (b is SeStringBuilderValue sbB)
            {
                return MergeSeStringBuilders(sbA, sbB);
            }

            if (!IsMergeableBranchValue(b))
            {
                return CloneForBranchState(sbA);
            }

            a = sbA.Parts.Count > 0 ? MaterializeTemplateParts(sbA.Parts) : EvalValue.Unknown;
        }
        else if (b is SeStringBuilderValue sbB)
        {
            if (!IsMergeableBranchValue(a))
            {
                return CloneForBranchState(sbB);
            }

            b = sbB.Parts.Count > 0 ? MaterializeTemplateParts(sbB.Parts) : EvalValue.Unknown;
        }

        if (!IsMergeableBranchValue(a) && !IsMergeableBranchValue(b))
        {
            return IsNumericEvalValue(a) && IsNumericEvalValue(b) ? EvalValue.NumericUnknown : EvalValue.Unknown;
        }

        var branches = new List<EvalValue>();
        AddBranch(branches, a, depth: 0);
        AddBranch(branches, b, depth: 0);

        if (branches.Count == 0)
        {
            return EvalValue.Unknown;
        }

        if (branches.Count == 1)
        {
            return branches[0];
        }

        return new ChoiceValue(branches);
    }

    private static void AddBranch(List<EvalValue> branches, EvalValue val, int depth)
    {
        if (branches.Count >= MaxMergedBranchChoices || depth >= MaxEvalDepth)
        {
            return;
        }

        if (val is ChoiceValue cv)
        {
            for (var i = 0; i < cv.Branches.Count && branches.Count < MaxMergedBranchChoices; i++)
            {
                AddBranch(branches, cv.Branches[i], depth + 1);
            }
            return;
        }

        if (!IsMergeableBranchValue(val))
        {
            return;
        }

        for (var i = 0; i < branches.Count; i++)
        {
            if (AreEquivalentBranchValues(branches[i], val))
            {
                return;
            }
        }

        branches.Add(val);
    }

    private static bool AreEquivalentBranchValues(EvalValue a, EvalValue b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        return (a, b) switch
        {
            (ConstStringValue ca, ConstStringValue cb) => string.Equals(ca.Value, cb.Value, StringComparison.Ordinal),
            (ArgRefValue aa, ArgRefValue ab) => aa.ParamIndex == ab.ParamIndex && aa.IsFromStringCollection == ab.IsFromStringCollection && aa.CaseTransform == ab.CaseTransform && aa.TupleItemIndex == ab.TupleItemIndex && aa.IsTupleCollection == ab.IsTupleCollection,
            (FieldRefValue fa, FieldRefValue fb) => string.Equals(fa.FieldFullName, fb.FieldFullName, StringComparison.Ordinal) &&
                                                    fa.IsStringCollection == fb.IsStringCollection &&
                                                    fa.IsFuncReturningString == fb.IsFuncReturningString &&
                                                    fa.IsTupleField == fb.IsTupleField &&
                                                    fa.TupleItemIndex == fb.TupleItemIndex,
            (PropGetterRefValue pa, PropGetterRefValue pb) => string.Equals(pa.DeclaringTypeFullName, pb.DeclaringTypeFullName, StringComparison.Ordinal) &&
                                                              string.Equals(pa.PropertyName, pb.PropertyName, StringComparison.Ordinal) &&
                                                              pa.IsStringCollection == pb.IsStringCollection &&
                                                              pa.IsFuncReturningString == pb.IsFuncReturningString,
            (DelegateTargetValue da, DelegateTargetValue db) => string.Equals(da.TargetMethodFullName, db.TargetMethodFullName, StringComparison.Ordinal),
            (DelegateInvokeRefValue ia, DelegateInvokeRefValue ib) => string.Equals(ia.FieldFullName, ib.FieldFullName, StringComparison.Ordinal) &&
                                                                      string.Equals(ia.DeclaringTypeFullName, ib.DeclaringTypeFullName, StringComparison.Ordinal) &&
                                                                      string.Equals(ia.PropertyName, ib.PropertyName, StringComparison.Ordinal) &&
                                                                      ia.ArgParamIndex == ib.ArgParamIndex,
            (TupleArrayFieldRefValue ta, TupleArrayFieldRefValue tb) => string.Equals(ta.FieldFullName, tb.FieldFullName, StringComparison.Ordinal),
            (TupleArrayElemRefValue ea, TupleArrayElemRefValue eb) => string.Equals(ea.FieldFullName, eb.FieldFullName, StringComparison.Ordinal),
            (TupleArgElemRefValue ea, TupleArgElemRefValue eb) => ea.ParamIndex == eb.ParamIndex,
            (TupleMethodCallRefValue ma, TupleMethodCallRefValue mb) => string.Equals(ma.MethodKey, mb.MethodKey, StringComparison.Ordinal),
            (TemplateValue ta, TemplateValue tb) => AreEquivalentTemplates(ta, tb),
            _ => false,
        };
    }

    private static bool IsExtractableValue(EvalValue val)
        => val is ConstStringValue or TemplateValue or ChoiceValue or ArrayValue;

    private static bool IsMergeableBranchValue(EvalValue val)
        => val is ConstStringValue or TemplateValue or ChoiceValue or ArrayValue
            or ArgRefValue or FieldRefValue or PropGetterRefValue or DelegateTargetValue or DelegateInvokeRefValue
            or TupleValue or TupleArrayFieldRefValue or TupleArrayElemRefValue or TupleArgElemRefValue or TupleMethodCallRefValue;

    private static bool ContainsArgOrModelRef(EvalValue val, int depth = 0)
    {
        if (depth >= MaxEvalDepth)
        {
            return false;
        }

        switch (val)
        {
            case ArgRefValue:
            case FieldRefValue:
            case PropGetterRefValue:
            case TupleArgElemRefValue:
            case DelegateInvokeRefValue:
                return true;

            case TemplateValue tv:
                for (var i = 0; i < tv.Parts.Count; i++)
                {
                    if (tv.Parts[i].IsSlot && (tv.Parts[i].ArgParamIndex >= 0 || tv.Parts[i].ModelRef is not null))
                    {
                        return true;
                    }
                }
                return false;

            case ChoiceValue cv:
                for (var i = 0; i < cv.Branches.Count; i++)
                {
                    if (ContainsArgOrModelRef(cv.Branches[i], depth + 1))
                    {
                        return true;
                    }
                }
                return false;

            default:
                return false;
        }
    }

    private static bool TryExtractSingleArgRef(EvalValue val, out ArgRefValue argRef, int depth = 0)
    {
        argRef = null!;
        if (depth >= MaxEvalDepth)
        {
            return false;
        }

        if (val is ArgRefValue ar)
        {
            argRef = ar;
            return true;
        }

        if (val is ChoiceValue cv)
        {
            for (var i = 0; i < cv.Branches.Count; i++)
            {
                if (TryExtractSingleArgRef(cv.Branches[i], out argRef, depth + 1))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static EvalValue Pop(List<EvalValue> stack)
    {
        if (stack.Count == 0)
        {
            return EvalValue.Unknown;
        }

        var val = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return val;
    }

    private static void ApplyGenericStackEffect(OpCode op, List<EvalValue> stack)
    {
        var popCount = op.StackBehaviourPop switch
        {
            StackBehaviour.Pop0 => 0,
            StackBehaviour.Pop1 => 1,
            StackBehaviour.Popi => 1,
            StackBehaviour.Popref => 1,
            StackBehaviour.Pop1_pop1 => 2,
            StackBehaviour.Popi_pop1 => 2,
            StackBehaviour.Popi_popi => 2,
            StackBehaviour.Popi_popi8 => 2,
            StackBehaviour.Popi_popr4 => 2,
            StackBehaviour.Popi_popr8 => 2,
            StackBehaviour.Popref_pop1 => 2,
            StackBehaviour.Popref_popi => 2,
            StackBehaviour.Popi_popi_popi => 3,
            StackBehaviour.Popref_popi_popi => 3,
            StackBehaviour.Popref_popi_popi8 => 3,
            StackBehaviour.Popref_popi_popr4 => 3,
            StackBehaviour.Popref_popi_popr8 => 3,
            StackBehaviour.Popref_popi_popref => 3,
            StackBehaviour.PopAll => stack.Count,
            _ => 0,
        };

        for (var i = 0; i < popCount && stack.Count > 0; i++)
        {
            stack.RemoveAt(stack.Count - 1);
        }

        switch (op.StackBehaviourPush)
        {
            case StackBehaviour.Push1:
            case StackBehaviour.Pushref:
                stack.Add(EvalValue.Unknown);
                break;
            case StackBehaviour.Pushi:
            case StackBehaviour.Pushi8:
            case StackBehaviour.Pushr4:
            case StackBehaviour.Pushr8:
                stack.Add(EvalValue.NumericUnknown);
                break;
            case StackBehaviour.Push1_push1:
                stack.Add(EvalValue.Unknown);
                stack.Add(EvalValue.Unknown);
                break;
        }
    }
}
