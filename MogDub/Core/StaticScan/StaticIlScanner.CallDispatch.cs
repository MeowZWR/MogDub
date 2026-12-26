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
    private static bool HandleCall(
        MethodDefinition currentMethod,
        MethodReference callee,
        bool isNewObj,
        List<EvalValue> stack,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts,
        ScanContext context,
        Mode mode)
    {
        var changed = false;
        var paramCount = callee.Parameters.Count;
        var args = new EvalValue[paramCount];
        for (var p = paramCount - 1; p >= 0; p--)
        {
            args[p] = Pop(stack);
        }

        EvalValue? thisArg = null;
        if (!isNewObj && callee.HasThis)
        {
            thisArg = Pop(stack);
        }

        var declaringFullName = callee.DeclaringType?.FullName ?? string.Empty;
        var methodName = callee.Name;

        // 1a. Dalamud.Bindings.ImGui.ImU8String implicit conversions, constructors & [InterpolatedStringHandler] methods
        if (declaringFullName.Equals(ImU8StringFullName, StringComparison.Ordinal))
        {
            if (methodName.Equals("op_Implicit", StringComparison.Ordinal))
            {
                stack.Add(args.Length >= 1 ? ResolveArgValue(args[0], locals, handlerParts) : EvalValue.Unknown);
                return false;
            }

            if (methodName.Equals(".ctor", StringComparison.Ordinal) &&
                args.Length == 1 &&
                callee.Parameters.Count == 1 &&
                IsUiTextType(callee.Parameters[0].ParameterType))
            {
                var resolved = ResolveArgValue(args[0], locals, handlerParts);
                if (isNewObj)
                {
                    stack.Add(resolved);
                }
                else if (thisArg is LocalAddrValue la)
                {
                    handlerParts.Remove(la.LocalIndex);
                    if (la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
                    {
                        locals[la.LocalIndex] = resolved;
                    }
                }
                return false;
            }

            if (methodName.Equals("Dispose", StringComparison.Ordinal))
            {
                if (thisArg is LocalAddrValue la)
                {
                    handlerParts.Remove(la.LocalIndex);
                }
                return false;
            }

            if (IsInterpolatedHandlerMethodName(methodName))
            {
                HandleInterpolatedStringHandler(callee, isNewObj, thisArg, args, stack, locals, handlerParts);
                return false;
            }
        }

        // 1b. DefaultInterpolatedStringHandler tracking
        if (declaringFullName.Equals("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", StringComparison.Ordinal))
        {
            HandleInterpolatedStringHandler(callee, isNewObj, thisArg, args, stack, locals, handlerParts);
            return false;
        }

        // 1b1. Lumina/Dalamud SeStringInterpolatedStringHandler tracking
        if (IsSeStringInterpolatedStringHandlerTypeName(declaringFullName))
        {
            if (methodName.Equals("Dispose", StringComparison.Ordinal))
            {
                if (thisArg is LocalAddrValue la)
                {
                    handlerParts.Remove(la.LocalIndex);
                }
                return false;
            }

            if (IsInterpolatedHandlerMethodName(methodName))
            {
                HandleInterpolatedStringHandler(callee, isNewObj, thisArg, args, stack, locals, handlerParts);
                return false;
            }
        }

        // 1b2. Dalamud.Game.Text.SeStringHandling.Payloads.TextPayload construction & text access
        if (declaringFullName.Equals(TextPayloadFullName, StringComparison.Ordinal))
        {
            if (methodName.Equals(".ctor", StringComparison.Ordinal))
            {
                EvalValue payloadVal = EvalValue.Unknown;
                if (args.Length >= 1 &&
                    callee.Parameters.Count >= 1 &&
                    (IsUiTextType(callee.Parameters[0].ParameterType) || IsCharSpanType(callee.Parameters[0].ParameterType)))
                {
                    var resolved = ResolveArgValue(args[0], locals, handlerParts);
                    payloadVal = resolved is UnknownValue uv
                        ? new TemplateValue([new TemplatePart(IsSlot: true, string.Empty, IsNumeric: uv.IsNumeric)])
                        : resolved;
                }

                if (isNewObj)
                {
                    stack.Add(payloadVal);
                }
                else if (thisArg is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
                {
                    handlerParts.Remove(la.LocalIndex);
                    locals[la.LocalIndex] = payloadVal;
                }
                return false;
            }

            if (!isNewObj &&
                (methodName.Equals("get_Text", StringComparison.Ordinal) ||
                 methodName.Equals("ToString", StringComparison.Ordinal)))
            {
                stack.Add(thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown);
                return false;
            }
        }

        // 1b3. Dalamud.Game.Text.SeStringHandling.SeString conversions, constructors & mutations
        if (declaringFullName.Equals(SeStringFullName, StringComparison.Ordinal))
        {
            if (methodName.Equals("op_Implicit", StringComparison.Ordinal) ||
                methodName.Equals("op_Explicit", StringComparison.Ordinal))
            {
                if (args.Length >= 1 &&
                    callee.Parameters.Count >= 1 &&
                    (IsUiTextType(callee.Parameters[0].ParameterType) ||
                     IsReadOnlySeStringSpanType(callee.Parameters[0].ParameterType) ||
                     IsPayloadType(callee.Parameters[0].ParameterType) ||
                     IsSeStringBuilderType(callee.Parameters[0].ParameterType)))
                {
                    stack.Add(ResolveArgValue(args[0], locals, handlerParts));
                }
                else
                {
                    stack.Add(EvalValue.Unknown);
                }
                return false;
            }

            if (methodName.Equals(".ctor", StringComparison.Ordinal))
            {
                var ctorVal = EvaluateSeStringCtor(callee, args, locals, handlerParts);
                if (isNewObj)
                {
                    stack.Add(ctorVal);
                }
                else if (thisArg is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
                {
                    handlerParts.Remove(la.LocalIndex);
                    locals[la.LocalIndex] = ctorVal;
                }
                return false;
            }

            if (!isNewObj && methodName.Equals("Append", StringComparison.Ordinal))
            {
                var updated = HandleSeStringAppend(callee, thisArg, args, locals, handlerParts);
                if (callee.ReturnType is not null && !callee.ReturnType.FullName.Equals("System.Void", StringComparison.Ordinal))
                {
                    stack.Add(updated);
                }
                return false;
            }

            if (!isNewObj && methodName.Equals("op_Addition", StringComparison.Ordinal) && args.Length >= 2)
            {
                stack.Add(CombineSeStringValues([ResolveArgValue(args[0], locals, handlerParts), ResolveArgValue(args[1], locals, handlerParts)], treatUnknownAsSlot: false));
                return false;
            }

            if (!isNewObj &&
                (methodName.Equals("get_TextValue", StringComparison.Ordinal) ||
                 methodName.Equals("ToString", StringComparison.Ordinal)))
            {
                stack.Add(thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown);
                return false;
            }
        }

        // 1b4. Lumina.Text.ReadOnly.ReadOnlySeString / ReadOnlySeStringSpan conversions & text extraction
        if (declaringFullName.Equals(ReadOnlySeStringFullName, StringComparison.Ordinal) ||
            declaringFullName.Equals(ReadOnlySeStringSpanFullName, StringComparison.Ordinal))
        {
            if (methodName.Equals("op_Implicit", StringComparison.Ordinal) ||
                methodName.Equals("op_Explicit", StringComparison.Ordinal))
            {
                if (args.Length >= 1 &&
                    callee.Parameters.Count >= 1 &&
                    (IsUiTextType(callee.Parameters[0].ParameterType) ||
                     IsReadOnlySeStringSpanType(callee.Parameters[0].ParameterType) ||
                     IsCharSpanType(callee.Parameters[0].ParameterType)))
                {
                    stack.Add(ResolveArgValue(args[0], locals, handlerParts));
                }
                else
                {
                    stack.Add(EvalValue.Unknown);
                }
                return false;
            }

            if (methodName.Equals(".ctor", StringComparison.Ordinal))
            {
                var resolved = args.Length >= 1 &&
                               callee.Parameters.Count >= 1 &&
                               (IsUiTextType(callee.Parameters[0].ParameterType) ||
                                IsReadOnlySeStringSpanType(callee.Parameters[0].ParameterType) ||
                                IsCharSpanType(callee.Parameters[0].ParameterType))
                    ? ResolveArgValue(args[0], locals, handlerParts)
                    : EvalValue.Unknown;
                if (isNewObj)
                {
                    stack.Add(resolved);
                }
                else if (thisArg is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
                {
                    handlerParts.Remove(la.LocalIndex);
                    locals[la.LocalIndex] = resolved;
                }
                return false;
            }

            if (!isNewObj &&
                (methodName.Equals("ExtractText", StringComparison.Ordinal) ||
                 methodName.Equals("ToString", StringComparison.Ordinal) ||
                 methodName.Equals("ToMacroString", StringComparison.Ordinal) ||
                 methodName.Equals("AsSpan", StringComparison.Ordinal)))
            {
                stack.Add(thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown);
                return false;
            }
        }

        // 1b5. Dalamud.Utility.SeStringExtensions (ToDalamudString / ToReadOnlySeString / ExtractText)
        if (!isNewObj &&
            args.Length >= 1 &&
            (declaringFullName.Equals(SeStringExtensionsFullName, StringComparison.Ordinal) ||
             (declaringFullName.StartsWith("Dalamud.", StringComparison.Ordinal) && methodName.Equals("ToDalamudString", StringComparison.Ordinal))) &&
            (methodName.Equals("ToDalamudString", StringComparison.Ordinal) ||
             methodName.Equals("ToReadOnlySeString", StringComparison.Ordinal) ||
             methodName.Equals("ToLuminaString", StringComparison.Ordinal) ||
             methodName.Equals("ExtractText", StringComparison.Ordinal) ||
             methodName.Equals("ToText", StringComparison.Ordinal)))
        {
            stack.Add(ResolveArgValue(args[0], locals, handlerParts));
            return false;
        }

        // 1b6. Dalamud & Lumina SeStringBuilder chained/mutable builder tracking
        if (IsSeStringBuilderTypeName(declaringFullName))
        {
            if (HandleSeStringBuilderCall(callee, isNewObj, thisArg, args, stack, locals, handlerParts))
            {
                return false;
            }
        }

        // 1c. C# 12 inline array helpers (<PrivateImplementationDetails>.InlineArray* / MemoryMarshal.CreateReadOnlySpan)
        if (methodName.Equals("InlineArrayElementRef", StringComparison.Ordinal) &&
            args.Length >= 1 &&
            args[0] is LocalAddrValue inlineElemLa)
        {
            stack.Add(new InlineArrayElemRefValue(inlineElemLa.LocalIndex));
            return false;
        }

        if ((methodName.Equals("InlineArrayAsReadOnlySpan", StringComparison.Ordinal) ||
             methodName.Equals("InlineArrayAsSpan", StringComparison.Ordinal) ||
             methodName.Equals("InlineArrayFirstElementRef", StringComparison.Ordinal)) &&
            args.Length >= 1)
        {
            stack.Add(ResolveArgValue(args[0], locals, handlerParts));
            return false;
        }

        if ((declaringFullName.Equals("System.Runtime.InteropServices.MemoryMarshal", StringComparison.Ordinal) &&
             (methodName.Equals("CreateReadOnlySpan", StringComparison.Ordinal) || methodName.Equals("CreateSpan", StringComparison.Ordinal))) &&
            args.Length >= 1)
        {
            stack.Add(ResolveArgValue(args[0], locals, handlerParts));
            return false;
        }

        // 1d. ReadOnlySpan<T> / Span<T> / IReadOnlyList<T> / List<T> conversions, indexing & slicing
        if (IsSpanOrListTypeName(declaringFullName))
        {
            if (methodName.Equals("op_Implicit", StringComparison.Ordinal) && args.Length >= 1)
            {
                stack.Add(ResolveArgValue(args[0], locals, handlerParts));
                return false;
            }

            if (isNewObj &&
                methodName.Equals(".ctor", StringComparison.Ordinal) &&
                callee.DeclaringType is GenericInstanceType listGit &&
                listGit.GenericArguments.Count == 1 &&
                listGit.ElementType.FullName.Equals("System.Collections.Generic.List`1", StringComparison.Ordinal) &&
                (args.Length == 0 || (args.Length == 1 && IsNumericType(callee.Parameters[0].ParameterType))) &&
                IsValueTupleWithUiText(listGit.GenericArguments[0]))
            {
                stack.Add(new ArrayValue(new List<EvalValue>(), isStringArray: false));
                return false;
            }

            if (!isNewObj &&
                args.Length == 1 &&
                methodName.Equals("Add", StringComparison.Ordinal))
            {
                var resolvedThis = thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown;
                if (resolvedThis is ArrayValue arr && !arr.IsStringArray)
                {
                    if (arr.Elements.Count < MaxArrayElements)
                    {
                        arr.Elements.Add(ResolveArgValue(args[0], locals, handlerParts));
                    }

                    return false;
                }
            }

            if (methodName.Equals(".ctor", StringComparison.Ordinal) && args.Length >= 1)
            {
                var resolved = ResolveArgValue(args[0], locals, handlerParts);
                if (isNewObj)
                {
                    stack.Add(resolved);
                }
                else if (thisArg is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
                {
                    locals[la.LocalIndex] = resolved;
                }
                return false;
            }

            if (methodName.Equals("Slice", StringComparison.Ordinal) ||
                methodName.Equals("GetEnumerator", StringComparison.Ordinal) ||
                methodName.Equals("ToString", StringComparison.Ordinal) ||
                methodName.Equals("Trim", StringComparison.Ordinal) ||
                methodName.Equals("TrimStart", StringComparison.Ordinal) ||
                methodName.Equals("TrimEnd", StringComparison.Ordinal))
            {
                var resolvedThis = thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown;
                stack.Add(resolvedThis);
                return false;
            }

            if (methodName.Equals("get_Item", StringComparison.Ordinal) ||
                methodName.Equals("get_Current", StringComparison.Ordinal))
            {
                var resolvedThis = thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown;
                if (resolvedThis is TupleArrayFieldRefValue tupleArrRef)
                {
                    stack.Add(new TupleArrayElemRefValue(tupleArrRef.FieldFullName));
                    return false;
                }

                if (resolvedThis is TupleMethodCallRefValue tupleMethodRef)
                {
                    stack.Add(tupleMethodRef);
                    return false;
                }

                if (resolvedThis is ArgRefValue { IsTupleCollection: true } tupleArgRef)
                {
                    stack.Add(new TupleArgElemRefValue(tupleArgRef.ParamIndex));
                    return false;
                }

                if (resolvedThis is ArgRefValue { IsFromStringCollection: true } or FieldRefValue { IsStringCollection: true } or PropGetterRefValue { IsStringCollection: true })
                {
                    stack.Add(resolvedThis);
                    return false;
                }

                if (resolvedThis is ArrayValue av && av.Elements.Count > 0)
                {
                    if (HasAnyTupleElement(av.Elements))
                    {
                        stack.Add(new ArrayElemAddrValue(av));
                        return false;
                    }

                    EvalValue merged = EvalValue.Unknown;
                    for (var e = 0; e < av.Elements.Count && e < MaxChoiceBranches; e++)
                    {
                        merged = MergeBranchValues(merged, av.Elements[e]);
                    }

                    stack.Add(merged);
                    return false;
                }
            }
        }

        // 1d2. Dictionary<TKey, string> / Dictionary<TKey, ValueTuple<...>> construction, population & lookup
        if (IsDictionaryTypeName(declaringFullName))
        {
            if (isNewObj &&
                methodName.Equals(".ctor", StringComparison.Ordinal) &&
                callee.DeclaringType is GenericInstanceType dictGit &&
                dictGit.GenericArguments.Count == 2 &&
                dictGit.ElementType.FullName.Equals("System.Collections.Generic.Dictionary`2", StringComparison.Ordinal))
            {
                var valTypeFullName = dictGit.GenericArguments[1].FullName;
                var isStringVal = valTypeFullName.Equals("System.String", StringComparison.Ordinal);
                if (isStringVal || IsValueTupleTypeName(valTypeFullName))
                {
                    stack.Add(new ArrayValue(new List<EvalValue>(), isStringArray: isStringVal));
                    return false;
                }
            }

            if (!isNewObj &&
                args.Length == 2 &&
                (methodName.Equals("Add", StringComparison.Ordinal) || methodName.Equals("set_Item", StringComparison.Ordinal)))
            {
                var resolvedThis = thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown;
                if (resolvedThis is ArrayValue arr)
                {
                    if (arr.Elements.Count < MaxArrayElements)
                    {
                        arr.Elements.Add(ResolveArgValue(args[1], locals, handlerParts));
                    }

                    return false;
                }
            }

            if (!isNewObj && methodName.Equals("get_Item", StringComparison.Ordinal))
            {
                var resolvedThis = thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown;
                if (TryResolveDictionaryLookupValue(resolvedThis, out var lookupVal))
                {
                    stack.Add(lookupVal);
                    return false;
                }
            }

            if (!isNewObj && methodName.Equals("TryGetValue", StringComparison.Ordinal) && args.Length == 2)
            {
                var resolvedThis = thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown;
                if (TryResolveDictionaryLookupValue(resolvedThis, out var lookupVal))
                {
                    if (args[1] is LocalAddrValue la)
                    {
                        StoreLocal(la.LocalIndex, lookupVal, locals, handlerParts);
                    }

                    stack.Add(EvalValue.NumericUnknown);
                    return false;
                }
            }
        }

        // 1e. MemoryExtensions.AsSpan / Trim (static span helpers on string)
        if (declaringFullName.Equals("System.MemoryExtensions", StringComparison.Ordinal) &&
            args.Length >= 1 &&
            (methodName.Equals("AsSpan", StringComparison.Ordinal) ||
             methodName.Equals("Trim", StringComparison.Ordinal) ||
             methodName.Equals("TrimStart", StringComparison.Ordinal) ||
             methodName.Equals("TrimEnd", StringComparison.Ordinal)))
        {
            stack.Add(ResolveArgValue(args[0], locals, handlerParts));
            return false;
        }

        // 1f. Func<..., string> construction and Invoke()
        if (IsFuncReturningUiText(callee.DeclaringType))
        {
            if (isNewObj && methodName.Equals(".ctor", StringComparison.Ordinal) && args.Length >= 2)
            {
                var resolvedTarget = ResolveArgValue(args[1], locals, handlerParts);
                stack.Add(resolvedTarget is DelegateTargetValue ? resolvedTarget : EvalValue.Unknown);
                return false;
            }

            if (!isNewObj && methodName.Equals("Invoke", StringComparison.Ordinal))
            {
                var resolvedThis = thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown;
                if (resolvedThis is FieldRefValue fr)
                {
                    stack.Add(new DelegateInvokeRefValue(fr.FieldFullName, null, null));
                    return false;
                }

                if (resolvedThis is PropGetterRefValue pr)
                {
                    stack.Add(new DelegateInvokeRefValue(null, pr.DeclaringTypeFullName, pr.PropertyName));
                    return false;
                }

                if (resolvedThis is ArgRefValue ar)
                {
                    stack.Add(new DelegateInvokeRefValue(null, null, null, ar.ParamIndex));
                    return false;
                }

                if (resolvedThis is DelegateTargetValue dtv)
                {
                    if (context.MethodReturnSummaries.TryGetValue(dtv.TargetMethodFullName, out var summary) && summary.Count > 0)
                    {
                        stack.Add(BuildReturnSummaryEvalValue(dtv.TargetMethodFullName, summary, context));
                    }
                    else
                    {
                        stack.Add(dtv);
                    }
                    return false;
                }
            }
        }

        // 1g. System.ValueTuple`N construction and ValueTuple.Create
        if (methodName.Equals(".ctor", StringComparison.Ordinal) && IsValueTupleTypeName(declaringFullName))
        {
            var tupleItems = new EvalValue[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                tupleItems[i] = ResolveArgValue(args[i], locals, handlerParts);
            }

            var tupleVal = new TupleValue(tupleItems);
            if (isNewObj)
            {
                stack.Add(tupleVal);
            }
            else if (thisArg is ArrayElemAddrValue elemAddr)
            {
                if (elemAddr.Array.Elements.Count < MaxArrayElements)
                {
                    elemAddr.Array.Elements.Add(tupleVal);
                }
            }
            else if (thisArg is InlineArrayElemRefValue inlineRef &&
                     inlineRef.LocalIndex >= 0 &&
                     inlineRef.LocalIndex < locals.Length)
            {
                if (locals[inlineRef.LocalIndex] is not ArrayValue inlineArr)
                {
                    inlineArr = new ArrayValue(new List<EvalValue>(), isStringArray: false);
                    locals[inlineRef.LocalIndex] = inlineArr;
                }

                if (inlineArr.Elements.Count < MaxArrayElements)
                {
                    inlineArr.Elements.Add(tupleVal);
                }
            }
            else if (thisArg is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
            {
                locals[la.LocalIndex] = tupleVal;
            }

            return false;
        }

        if (!isNewObj &&
            declaringFullName.Equals("System.ValueTuple", StringComparison.Ordinal) &&
            methodName.Equals("Create", StringComparison.Ordinal) &&
            args.Length > 0)
        {
            var tupleItems = new EvalValue[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                tupleItems[i] = ResolveArgValue(args[i], locals, handlerParts);
            }

            stack.Add(new TupleValue(tupleItems));
            return false;
        }

        // 1g2. System.Nullable<ValueTuple<...>> construction & unwrapping
        if (declaringFullName.StartsWith("System.Nullable`1<System.ValueTuple`", StringComparison.Ordinal))
        {
            if (methodName.Equals(".ctor", StringComparison.Ordinal) && args.Length == 1)
            {
                var innerVal = ResolveArgValue(args[0], locals, handlerParts);
                if (isNewObj)
                {
                    stack.Add(innerVal);
                }
                else if (thisArg is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
                {
                    locals[la.LocalIndex] = innerVal;
                }

                return false;
            }

            if (!isNewObj &&
                (methodName.Equals("GetValueOrDefault", StringComparison.Ordinal) ||
                 methodName.Equals("get_Value", StringComparison.Ordinal)))
            {
                var resolvedThis = thisArg is not null ? ResolveArgValue(thisArg, locals, handlerParts) : EvalValue.Unknown;
                stack.Add(resolvedThis);
                return false;
            }
        }

        // 2a. FormattableStringFactory.Create & FormattableString.Invariant / CurrentCulture
        if (!isNewObj &&
            declaringFullName.Equals("System.Runtime.CompilerServices.FormattableStringFactory", StringComparison.Ordinal) &&
            methodName.Equals("Create", StringComparison.Ordinal))
        {
            stack.Add(EvaluateStringFormat(callee, args, locals, handlerParts));
            return false;
        }

        if (!isNewObj &&
            declaringFullName.Equals("System.FormattableString", StringComparison.Ordinal) &&
            (methodName.Equals("Invariant", StringComparison.Ordinal) || methodName.Equals("CurrentCulture", StringComparison.Ordinal)) &&
            args.Length >= 1)
        {
            stack.Add(ResolveArgValue(args[0], locals, handlerParts));
            return false;
        }

        // 2. System.String pure transform methods, Concat, Format, AsSpan, new string(ReadOnlySpan<char>)
        if (declaringFullName.Equals("System.String", StringComparison.Ordinal))
        {
            if (methodName.Equals("Concat", StringComparison.Ordinal))
            {
                stack.Add(EvaluateStringConcat(args, locals, handlerParts));
                return false;
            }

            if (methodName.Equals("Format", StringComparison.Ordinal))
            {
                stack.Add(EvaluateStringFormat(callee, args, locals, handlerParts));
                return false;
            }

            if (isNewObj && methodName.Equals(".ctor", StringComparison.Ordinal) && args.Length == 1)
            {
                var resolved = ResolveArgValue(args[0], locals, handlerParts);
                if (ContainsArgOrModelRef(resolved))
                {
                    stack.Add(resolved);
                    return false;
                }
            }

            if (methodName.Equals("AsSpan", StringComparison.Ordinal) && thisArg is not null)
            {
                stack.Add(ResolveArgValue(thisArg, locals, handlerParts));
                return false;
            }

            if (!isNewObj && thisArg is not null && methodName.Equals("Split", StringComparison.Ordinal))
            {
                var resolvedThis = ResolveArgValue(thisArg, locals, handlerParts);
                if (ContainsArgOrModelRef(resolvedThis))
                {
                    stack.Add(new ArrayValue([resolvedThis], isStringArray: true));
                    return false;
                }
            }

            if (!isNewObj && thisArg is not null && StringTransformMethodNames.Contains(methodName))
            {
                var resolvedThis = ResolveArgValue(thisArg, locals, handlerParts);
                if (methodName is "ToUpper" or "ToUpperInvariant")
                {
                    resolvedThis = ApplyCaseTransform(resolvedThis, StringCaseTransform.Upper);
                }
                else if (methodName is "ToLower" or "ToLowerInvariant")
                {
                    resolvedThis = ApplyCaseTransform(resolvedThis, StringCaseTransform.Lower);
                }
                if (ContainsArgOrModelRef(resolvedThis) ||
                    (SafeLiteralPreservingStringTransforms.Contains(methodName) && IsExtractableValue(resolvedThis)))
                {
                    stack.Add(resolvedThis);
                    return false;
                }
            }
        }

        // 3. Numeric .ToString(...) preservation
        if (methodName.Equals("ToString", StringComparison.Ordinal))
        {
            if (IsNumericTypeName(declaringFullName) || IsNumericEvalValue(thisArg))
            {
                stack.Add(EvalValue.NumericUnknown);
                return false;
            }
        }

        // 4. Discovered string pass-through & parameterized template helper propagation
        var calleeKey = GetCanonicalMethodKey(callee);
        if (!isNewObj &&
            context.StringPassThroughParams.TryGetValue(calleeKey, out var passThroughParamIndices) &&
            passThroughParamIndices.Count > 0)
        {
            EvalValue propagated = EvalValue.Unknown;
            for (var i = 0; i < passThroughParamIndices.Count; i++)
            {
                var pIdx = passThroughParamIndices[i];
                if (pIdx >= 0 && pIdx < args.Length)
                {
                    var argVal = ResolveArgValue(args[pIdx], locals, handlerParts);
                    propagated = i == 0 ? argVal : MergeBranchValues(propagated, argVal);
                }
            }

            stack.Add(propagated);
            return false;
        }

        if (!isNewObj &&
            context.ParameterizedTemplateHelpers.TryGetValue(calleeKey, out var paramTemplateBranches) &&
            paramTemplateBranches.Count > 0)
        {
            stack.Add(EvaluateParameterizedTemplateCall(paramTemplateBranches, args, locals, handlerParts));
            return false;
        }

        // 5. UI sink check (direct UI call or discovered multi-layer wrapper)
        if (mode is Mode.DiscoverWrappers or Mode.ExtractUiText)
        {
            var uiTargets = ResolveUiTargets(callee, calleeKey, isNewObj, context);
            if (uiTargets is { Count: > 0 })
            {
                if (mode == Mode.DiscoverWrappers)
                {
                    for (var t = 0; t < uiTargets.Count; t++)
                    {
                        var target = uiTargets[t];
                        if (target.IsNullSeparatedItems)
                        {
                            continue;
                        }

                        if (target.ParamIndex >= 0 && target.ParamIndex < args.Length)
                        {
                            var argVal = ResolveArgValue(args[target.ParamIndex], locals, handlerParts);
                            changed |= PropagateUiSinkSources(currentMethod, argVal, target.Kind, target.IsStringArray, target.CaseTransform, target.TupleItemIndex, context);
                        }
                    }
                }
                else if (mode == Mode.ExtractUiText)
                {
                    for (var t = 0; t < uiTargets.Count; t++)
                    {
                        var target = uiTargets[t];
                        if (target.ParamIndex < 0 || target.ParamIndex >= args.Length)
                        {
                            continue;
                        }

                        var argVal = ResolveArgValue(args[target.ParamIndex], locals, handlerParts);
                        ExtractUiTargetWithCase(argVal, target, context);
                    }
                }
            }

            // 5b. UI delegate sink check (e.g. setter / ctor / wrapper taking Func<string>)
            if (context.WrapperDelegateSinks.TryGetValue(calleeKey, out var delegateTargets) && delegateTargets.Count > 0)
            {
                for (var t = 0; t < delegateTargets.Count; t++)
                {
                    var target = delegateTargets[t];
                    if (target.ParamIndex < 0 || target.ParamIndex >= args.Length)
                    {
                        continue;
                    }

                    var argVal = ResolveArgValue(args[target.ParamIndex], locals, handlerParts);
                    if (mode == Mode.DiscoverWrappers)
                    {
                        changed |= PropagateDelegateSinkSources(currentMethod, argVal, target.Kind, context);
                    }
                    else if (mode == Mode.ExtractUiText)
                    {
                        RecordDelegateTargetsFromValue(argVal, target.Kind, context);
                    }
                }
            }
        }

        // 6. Push return value onto stack
        if (isNewObj)
        {
            stack.Add(EvalValue.Unknown);
        }
        else if (callee.ReturnType is not null && !callee.ReturnType.FullName.Equals("System.Void", StringComparison.Ordinal))
        {
            // Property getter backed by a static/instance ValueTuple array field
            if (paramCount == 0 &&
                methodName.StartsWith("get_", StringComparison.Ordinal) &&
                methodName.Length > 4 &&
                context.PropertyBackingFields.TryGetValue((declaringFullName, methodName[4..]), out var tupleBackingField) &&
                context.StaticTupleArrayFieldNames.Contains(tupleBackingField))
            {
                stack.Add(new TupleArrayFieldRefValue(tupleBackingField));
                return changed;
            }

            // Property getter tracking during DiscoverWrappers
            if (mode == Mode.DiscoverWrappers &&
                paramCount == 0 &&
                methodName.StartsWith("get_", StringComparison.Ordinal) &&
                methodName.Length > 4)
            {
                var propName = methodName[4..];
                if (IsUiTextType(callee.ReturnType))
                {
                    stack.Add(new PropGetterRefValue(declaringFullName, propName, isStringCollection: false, isFuncReturningString: false));
                    return changed;
                }

                if (IsUiTextCollectionType(callee.ReturnType))
                {
                    stack.Add(new PropGetterRefValue(declaringFullName, propName, isStringCollection: true, isFuncReturningString: false));
                    return changed;
                }

                if (IsFuncReturningUiText(callee.ReturnType))
                {
                    stack.Add(new PropGetterRefValue(declaringFullName, propName, isStringCollection: false, isFuncReturningString: true));
                    return changed;
                }
            }

            // Cross-method string / ValueTuple return summary (for non-pass-through methods)
            if (mode is Mode.CollectReturnSummaries or Mode.ExtractUiText)
            {
                if (context.MethodReturnSummaries.TryGetValue(calleeKey, out var summaryValues) &&
                    summaryValues.Count > 0)
                {
                    stack.Add(BuildReturnSummaryEvalValue(calleeKey, summaryValues, context));
                    return changed;
                }

                if (context.TupleReturnSummaryMethodKeys.Contains(calleeKey))
                {
                    stack.Add(new TupleMethodCallRefValue(calleeKey));
                    return changed;
                }
            }

            stack.Add(IsNumericType(callee.ReturnType) ? EvalValue.NumericUnknown : EvalValue.Unknown);
        }

        return changed;
    }
}
