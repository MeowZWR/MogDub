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
    private static EvalValue ResolveArgValue(
        EvalValue value,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        if (value is LocalAddrValue la)
        {
            if (handlerParts.TryGetValue(la.LocalIndex, out var parts) && parts.Count > 0)
            {
                return MaterializeTemplateParts(parts);
            }

            if (la.LocalIndex >= 0 && la.LocalIndex < locals.Length && locals[la.LocalIndex] is not null)
            {
                var localVal = locals[la.LocalIndex];
                if (localVal is HandlerValue localHv && localHv.Parts.Count > 0)
                {
                    return MaterializeTemplateParts(localHv.Parts);
                }

                if (localVal is SeStringBuilderValue localSb)
                {
                    return localSb.Parts.Count > 0 ? MaterializeTemplateParts(localSb.Parts) : EvalValue.Unknown;
                }

                return localVal;
            }
        }

        if (value is HandlerValue hv && hv.Parts.Count > 0)
        {
            return MaterializeTemplateParts(hv.Parts);
        }

        if (value is SeStringBuilderValue sbv)
        {
            return sbv.Parts.Count > 0 ? MaterializeTemplateParts(sbv.Parts) : EvalValue.Unknown;
        }

        return value;
    }

    private static bool TryGetHandlerParts(
        EvalValue? thisArg,
        Dictionary<int, List<TemplatePart>> handlerParts,
        bool createIfMissing,
        out List<TemplatePart> parts)
    {
        if (thisArg is LocalAddrValue localAddr)
        {
            if (handlerParts.TryGetValue(localAddr.LocalIndex, out parts!))
            {
                return true;
            }

            if (createIfMissing)
            {
                parts = new List<TemplatePart>();
                handlerParts[localAddr.LocalIndex] = parts;
                return true;
            }
        }
        else if (thisArg is HandlerValue hv)
        {
            parts = hv.Parts;
            return true;
        }

        parts = null!;
        return false;
    }

    private static void HandleInterpolatedStringHandler(
        MethodReference callee,
        bool isNewObj,
        EvalValue? thisArg,
        EvalValue[] args,
        List<EvalValue> stack,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        var name = callee.Name;

        if (name.Equals(".ctor", StringComparison.Ordinal))
        {
            var parts = new List<TemplatePart>();
            if (isNewObj)
            {
                stack.Add(new HandlerValue(parts));
            }
            else if (thisArg is LocalAddrValue localAddr)
            {
                handlerParts[localAddr.LocalIndex] = parts;
                if (localAddr.LocalIndex >= 0 && localAddr.LocalIndex < locals.Length)
                {
                    locals[localAddr.LocalIndex] = new HandlerValue(parts);
                }
            }
            return;
        }

        if (name.Equals("AppendLiteral", StringComparison.Ordinal))
        {
            if (TryGetHandlerParts(thisArg, handlerParts, createIfMissing: true, out var parts) && args.Length >= 1 && parts.Count < MaxTemplateParts)
            {
                var litVal = ResolveArgValue(args[0], locals, handlerParts);
                if (litVal is ConstStringValue cs)
                {
                    parts.Add(new TemplatePart(IsSlot: false, cs.Value, IsNumeric: false));
                }
                else
                {
                    parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false));
                }
            }

            if (callee.ReturnType is not null && !callee.ReturnType.FullName.Equals("System.Void", StringComparison.Ordinal))
            {
                stack.Add(IsNumericType(callee.ReturnType) ? EvalValue.NumericUnknown : EvalValue.Unknown);
            }
            return;
        }

        if (name.Equals("AppendFormatted", StringComparison.Ordinal))
        {
            HandleInterpolatedAppendFormatted(callee, thisArg, args, locals, handlerParts);
            if (callee.ReturnType is not null && !callee.ReturnType.FullName.Equals("System.Void", StringComparison.Ordinal))
            {
                stack.Add(IsNumericType(callee.ReturnType) ? EvalValue.NumericUnknown : EvalValue.Unknown);
            }
            return;
        }

        if (name.Equals("ToStringAndClear", StringComparison.Ordinal) ||
            name.Equals("ToString", StringComparison.Ordinal))
        {
            if (TryGetHandlerParts(thisArg, handlerParts, createIfMissing: false, out var parts) &&
                parts.Count > 0)
            {
                stack.Add(MaterializeTemplateParts(parts));
                if (name.Equals("ToStringAndClear", StringComparison.Ordinal) && thisArg is LocalAddrValue localAddr)
                {
                    handlerParts.Remove(localAddr.LocalIndex);
                }
                return;
            }

            stack.Add(EvalValue.Unknown);
        }
    }

    private static void HandleInterpolatedAppendFormatted(
        MethodReference callee,
        EvalValue? thisArg,
        EvalValue[] args,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        if (TryGetHandlerParts(thisArg, handlerParts, createIfMissing: true, out var parts) && args.Length >= 1)
        {
            if (parts.Count >= MaxTemplateParts)
            {
                return;
            }

                var formattedVal = ResolveArgValue(args[0], locals, handlerParts);
                if (formattedVal is ConstStringValue constStr)
                {
                    parts.Add(new TemplatePart(IsSlot: false, constStr.Value, IsNumeric: false));
                    return;
                }

                if (formattedVal is TemplateValue nestedTemplate)
                {
                    for (var np = 0; np < nestedTemplate.Parts.Count && parts.Count < MaxTemplateParts; np++)
                    {
                        parts.Add(nestedTemplate.Parts[np]);
                    }
                    return;
                }

                var isNumeric = IsNumericEvalValue(formattedVal);
                if (!isNumeric && callee is GenericInstanceMethod gim && gim.GenericArguments.Count > 0)
                {
                    isNumeric = IsNumericType(gim.GenericArguments[0]);
                }

                if (!isNumeric && callee.Parameters.Count > 0)
                {
                    isNumeric = IsNumericType(callee.Parameters[0].ParameterType);
                }

                var hasNonDecimalFormat = false;
                for (var p = 1; p < args.Length; p++)
                {
                    if (args[p] is ConstStringValue fmtStr)
                    {
                        if (IsNonDecimalNumericFormatSpecifier(fmtStr.Value))
                        {
                            hasNonDecimalFormat = true;
                            isNumeric = false;
                            break;
                        }

                        if (!isNumeric && IsNumericFormatSpecifier(fmtStr.Value))
                        {
                            isNumeric = true;
                        }
                    }
                }

                if (hasNonDecimalFormat)
                {
                    isNumeric = false;
                }

                if (formattedVal is ChoiceValue cv &&
                    TryCollectExpandableChoices(cv, out var expandableBranches))
                {
                    if (expandableBranches.Count == 1)
                    {
                        AppendSingleExpandableValue(parts, expandableBranches[0]);
                        return;
                    }

                    if (expandableBranches.Count <= MaxChoiceBranches)
                    {
                        parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: isNumeric, ChoiceBranches: expandableBranches));
                        return;
                    }
                }

                var argParamIdx = -1;
                var isFromColl = false;
                var argCase = StringCaseTransform.Original;
                if (formattedVal is ArgRefValue ar)
                {
                    argParamIdx = ar.ParamIndex;
                    argCase = ar.CaseTransform;
                    isFromColl = ar.IsFromStringCollection;
                }
                else if (TryExtractSingleArgRef(formattedVal, out var nestedAr))
                {
                    argParamIdx = nestedAr.ParamIndex;
                    argCase = nestedAr.CaseTransform;
                    isFromColl = nestedAr.IsFromStringCollection;
                }

            var tupleItemIdx = formattedVal is ArgRefValue arTuple
                ? arTuple.TupleItemIndex
                : (TryExtractSingleArgRef(formattedVal, out var nestedArTuple) ? nestedArTuple.TupleItemIndex : -1);
            var modelRef = formattedVal is FieldRefValue or PropGetterRefValue ? formattedVal : null;
            parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: isNumeric, ArgParamIndex: argParamIdx, IsFromStringCollection: isFromColl, CaseTransform: argCase, TupleItemIndex: tupleItemIdx, ModelRef: modelRef));
        }
    }

    private static EvalValue GetOrCreateFieldBuilder(string fieldFullName, ref Dictionary<string, SeStringBuilderValue>? fieldBuilders)
    {
        fieldBuilders ??= new Dictionary<string, SeStringBuilderValue>(StringComparer.Ordinal);
        if (!fieldBuilders.TryGetValue(fieldFullName, out var sb))
        {
            if (fieldBuilders.Count >= 32)
            {
                return new SeStringBuilderValue(new List<TemplatePart>());
            }

            sb = new SeStringBuilderValue(new List<TemplatePart>());
            fieldBuilders[fieldFullName] = sb;
        }

        return sb;
    }

    private static SeStringBuilderValue GetOrCreateSeStringBuilder(EvalValue? thisArg, EvalValue[] locals)
    {
        if (thisArg is SeStringBuilderValue sbv)
        {
            return sbv;
        }

        if (thisArg is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
        {
            if (locals[la.LocalIndex] is SeStringBuilderValue localSb)
            {
                return localSb;
            }

            var created = new SeStringBuilderValue(new List<TemplatePart>());
            locals[la.LocalIndex] = created;
            return created;
        }

        return new SeStringBuilderValue(new List<TemplatePart>());
    }

    private static bool HandleSeStringBuilderCall(
        MethodReference callee,
        bool isNewObj,
        EvalValue? thisArg,
        EvalValue[] args,
        List<EvalValue> stack,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        var methodName = callee.Name;

        if (methodName.Equals(".ctor", StringComparison.Ordinal))
        {
            var sb = new SeStringBuilderValue(new List<TemplatePart>());
            if (args.Length >= 1 &&
                callee.Parameters.Count >= 1 &&
                (IsUiTextType(callee.Parameters[0].ParameterType) ||
                 IsReadOnlySeStringSpanType(callee.Parameters[0].ParameterType) ||
                 IsSeStringBuilderType(callee.Parameters[0].ParameterType)))
            {
                AppendEvalValueToBuilder(sb, ResolveArgValue(args[0], locals, handlerParts), treatUnknownAsSlot: true);
            }

            if (isNewObj)
            {
                stack.Add(sb);
            }
            else if (thisArg is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
            {
                handlerParts.Remove(la.LocalIndex);
                locals[la.LocalIndex] = sb;
            }
            return true;
        }

        if (isNewObj)
        {
            return false;
        }

        var builder = GetOrCreateSeStringBuilder(thisArg, locals);

        if (methodName.Equals("Clear", StringComparison.Ordinal) ||
            methodName.Equals("Reset", StringComparison.Ordinal))
        {
            builder.Parts.Clear();
            PushSeStringBuilderReturnValue(callee, builder, stack);
            return true;
        }

        if (methodName.Equals("get_BuiltString", StringComparison.Ordinal) ||
            methodName.Equals("Build", StringComparison.Ordinal) ||
            methodName.Equals("ToReadOnlySeString", StringComparison.Ordinal) ||
            methodName.Equals("GetViewAsSpan", StringComparison.Ordinal) ||
            methodName.Equals("ToString", StringComparison.Ordinal) ||
            methodName.Equals("ToDalamudString", StringComparison.Ordinal))
        {
            stack.Add(builder.Parts.Count > 0 ? MaterializeTemplateParts(builder.Parts) : EvalValue.Unknown);
            return true;
        }

        if (methodName.Equals("AddNewLine", StringComparison.Ordinal) ||
            methodName.Equals("AppendNewLine", StringComparison.Ordinal))
        {
            if (builder.Parts.Count < MaxTemplateParts)
            {
                builder.Parts.Add(new TemplatePart(IsSlot: false, "\n", IsNumeric: false));
            }

            PushSeStringBuilderReturnValue(callee, builder, stack);
            return true;
        }

        if (methodName.Equals("AddText", StringComparison.Ordinal) ||
            methodName.Equals("Append", StringComparison.Ordinal) ||
            methodName.Equals("Add", StringComparison.Ordinal) ||
            methodName.Equals("AddUiForeground", StringComparison.Ordinal) ||
            methodName.Equals("AddUiGlow", StringComparison.Ordinal) ||
            methodName.Equals("AddItalics", StringComparison.Ordinal))
        {
            var paramCount = Math.Min(args.Length, callee.Parameters.Count);
            for (var p = 0; p < paramCount; p++)
            {
                var pType = callee.Parameters[p].ParameterType;
                if (IsSeStringInterpolatedStringHandlerType(pType))
                {
                    var resolved = ResolveArgValue(args[p], locals, handlerParts);
                    AppendEvalValueToBuilder(builder, resolved, treatUnknownAsSlot: true);
                    if (args[p] is LocalAddrValue handlerLa)
                    {
                        handlerParts.Remove(handlerLa.LocalIndex);
                    }
                    break;
                }

                if (IsUiTextType(pType) ||
                    IsReadOnlySeStringSpanType(pType) ||
                    IsCharSpanType(pType) ||
                    IsSeStringBuilderType(pType))
                {
                    var resolved = ResolveArgValue(args[p], locals, handlerParts);
                    AppendEvalValueToBuilder(builder, resolved, treatUnknownAsSlot: true);
                    break;
                }

                if (IsPayloadType(pType) || IsPayloadCollectionType(pType))
                {
                    var resolved = ResolveArgValue(args[p], locals, handlerParts);
                    AppendEvalValueToBuilder(builder, resolved, treatUnknownAsSlot: false);
                    break;
                }
            }

            PushSeStringBuilderReturnValue(callee, builder, stack);
            return true;
        }

        // Chainable non-text builder methods (e.g. PushColorRgba, PopColor, AddUiForegroundOff, AddIcon)
        if (IsSeStringBuilderType(callee.ReturnType))
        {
            stack.Add(builder);
            return true;
        }

        if (IsSeStringType(callee.ReturnType) || IsReadOnlySeStringSpanType(callee.ReturnType))
        {
            stack.Add(builder.Parts.Count > 0 ? MaterializeTemplateParts(builder.Parts) : EvalValue.Unknown);
            return true;
        }

        return false;
    }

    private static void PushSeStringBuilderReturnValue(MethodReference callee, SeStringBuilderValue builder, List<EvalValue> stack)
    {
        if (callee.ReturnType is null || callee.ReturnType.FullName.Equals("System.Void", StringComparison.Ordinal))
        {
            return;
        }

        if (IsSeStringBuilderType(callee.ReturnType))
        {
            stack.Add(builder);
        }
        else if (IsSeStringType(callee.ReturnType) || IsReadOnlySeStringSpanType(callee.ReturnType))
        {
            stack.Add(builder.Parts.Count > 0 ? MaterializeTemplateParts(builder.Parts) : EvalValue.Unknown);
        }
        else
        {
            stack.Add(IsNumericType(callee.ReturnType) ? EvalValue.NumericUnknown : EvalValue.Unknown);
        }
    }

    private static void AppendEvalValueToBuilder(SeStringBuilderValue builder, EvalValue value, bool treatUnknownAsSlot, int depth = 0)
    {
        if (depth >= MaxEvalDepth || builder.Parts.Count >= MaxTemplateParts)
        {
            return;
        }

        switch (value)
        {
            case ConstStringValue cs:
                if (!string.IsNullOrEmpty(cs.Value))
                {
                    builder.Parts.Add(new TemplatePart(IsSlot: false, cs.Value, IsNumeric: false));
                }
                break;

            case TemplateValue tv:
                for (var i = 0; i < tv.Parts.Count && builder.Parts.Count < MaxTemplateParts; i++)
                {
                    builder.Parts.Add(tv.Parts[i]);
                }
                break;

            case SeStringBuilderValue otherSb:
                for (var i = 0; i < otherSb.Parts.Count && builder.Parts.Count < MaxTemplateParts; i++)
                {
                    builder.Parts.Add(otherSb.Parts[i]);
                }
                break;

            case ChoiceValue cv:
                if (TryCollectExpandableChoices(cv, out var expandableBranches))
                {
                    if (expandableBranches.Count == 1)
                    {
                        AppendSingleExpandableValue(builder.Parts, expandableBranches[0]);
                    }
                    else if (expandableBranches.Count <= MaxChoiceBranches)
                    {
                        builder.Parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false, ChoiceBranches: expandableBranches));
                    }
                    else if (treatUnknownAsSlot)
                    {
                        builder.Parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false));
                    }
                }
                else if (TryExtractSingleArgRef(cv, out var nestedAr))
                {
                    builder.Parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: nestedAr.IsNumeric, ArgParamIndex: nestedAr.ParamIndex, IsFromStringCollection: nestedAr.IsFromStringCollection, CaseTransform: nestedAr.CaseTransform, TupleItemIndex: nestedAr.TupleItemIndex));
                }
                else if (treatUnknownAsSlot)
                {
                    builder.Parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false));
                }
                break;

            case ArgRefValue ar:
                builder.Parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: ar.IsNumeric, ArgParamIndex: ar.ParamIndex, IsFromStringCollection: ar.IsFromStringCollection, CaseTransform: ar.CaseTransform, TupleItemIndex: ar.TupleItemIndex));
                break;

            case FieldRefValue or PropGetterRefValue:
                builder.Parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false, ModelRef: value));
                break;

            case ArrayValue av:
                for (var i = 0; i < av.Elements.Count && builder.Parts.Count < MaxTemplateParts; i++)
                {
                    AppendEvalValueToBuilder(builder, av.Elements[i], treatUnknownAsSlot: false, depth + 1);
                }
                break;

            case UnknownValue uv:
                if (treatUnknownAsSlot)
                {
                    builder.Parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: uv.IsNumeric));
                }
                break;

            default:
                if (treatUnknownAsSlot)
                {
                    builder.Parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: IsNumericEvalValue(value)));
                }
                break;
        }
    }

    private static EvalValue EvaluateSeStringCtor(
        MethodReference callee,
        EvalValue[] args,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        if (args.Length == 0)
        {
            return new SeStringBuilderValue(new List<TemplatePart>());
        }

        if (args.Length == 1)
        {
            var resolved = ResolveArgValue(args[0], locals, handlerParts);
            if (resolved is ArrayValue av)
            {
                return CombineSeStringValues(av.Elements, treatUnknownAsSlot: false);
            }

            if (callee.Parameters.Count == 1 &&
                (IsUiTextType(callee.Parameters[0].ParameterType) ||
                 IsReadOnlySeStringSpanType(callee.Parameters[0].ParameterType) ||
                 IsPayloadType(callee.Parameters[0].ParameterType) ||
                 IsPayloadCollectionType(callee.Parameters[0].ParameterType)))
            {
                return resolved;
            }

            return IsMergeableBranchValue(resolved) ? resolved : EvalValue.Unknown;
        }

        var items = new List<EvalValue>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            items.Add(ResolveArgValue(args[i], locals, handlerParts));
        }

        return CombineSeStringValues(items, treatUnknownAsSlot: false);
    }

    private static EvalValue HandleSeStringAppend(
        MethodReference callee,
        EvalValue? thisArg,
        EvalValue[] args,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        SeStringBuilderValue? mutableBuilder = null;
        if (thisArg is SeStringBuilderValue sbv)
        {
            mutableBuilder = sbv;
        }
        else if (thisArg is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length && locals[la.LocalIndex] is SeStringBuilderValue localSb)
        {
            mutableBuilder = localSb;
        }

        var treatUnknownAsSlot = callee.Parameters.Count >= 1 &&
                                 (IsUiTextType(callee.Parameters[0].ParameterType) ||
                                  IsReadOnlySeStringSpanType(callee.Parameters[0].ParameterType) ||
                                  IsCharSpanType(callee.Parameters[0].ParameterType));

        var argVal = args.Length >= 1 ? ResolveArgValue(args[0], locals, handlerParts) : EvalValue.Unknown;
        if (mutableBuilder is not null)
        {
            AppendEvalValueToBuilder(mutableBuilder, argVal, treatUnknownAsSlot);
            return mutableBuilder;
        }

        var resolvedThis = thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown;
        if (resolvedThis is UnknownValue)
        {
            return argVal is UnknownValue && !treatUnknownAsSlot ? EvalValue.Unknown : argVal;
        }

        if (argVal is UnknownValue && !treatUnknownAsSlot)
        {
            return resolvedThis;
        }

        return CombineSeStringValues([resolvedThis, argVal], treatUnknownAsSlot);
    }

    private static EvalValue CombineSeStringValues(IReadOnlyList<EvalValue> items, bool treatUnknownAsSlot)
    {
        var nonUnknown = new List<EvalValue>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item is UnknownValue && !treatUnknownAsSlot)
            {
                continue;
            }

            nonUnknown.Add(item);
        }

        if (nonUnknown.Count == 0)
        {
            return EvalValue.Unknown;
        }

        if (nonUnknown.Count == 1)
        {
            return nonUnknown[0];
        }

        var builder = new SeStringBuilderValue(new List<TemplatePart>());
        for (var i = 0; i < nonUnknown.Count; i++)
        {
            AppendEvalValueToBuilder(builder, nonUnknown[i], treatUnknownAsSlot);
        }

        return builder.Parts.Count > 0 ? MaterializeTemplateParts(builder.Parts) : EvalValue.Unknown;
    }
}
