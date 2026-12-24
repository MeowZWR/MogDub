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
    private static bool AnalyzeMethod(MethodDefinition method, ScanContext context, Mode mode)
    {
        var body = method.Body;
        if (body is null || body.Instructions.Count == 0)
        {
            return false;
        }

        var changed = false;
        var instructions = body.Instructions;
        var stack = new List<EvalValue>(16);
        var locals = new EvalValue[Math.Max(body.Variables.Count, 1)];
        var handlerParts = new Dictionary<int, List<TemplatePart>>();
        Dictionary<string, SeStringBuilderValue>? fieldBuilders = null;
        var targetStates = new Dictionary<Instruction, BranchState>();
        var methodReturns = mode == Mode.DiscoverStringPassThrough ? new List<EvalValue>() : null;
        var flowBroken = false;

        for (var i = 0; i < body.Variables.Count; i++)
        {
            locals[i] = IsNumericType(body.Variables[i].VariableType) ? EvalValue.NumericUnknown : EvalValue.Unknown;
        }

        for (var idx = 0; idx < instructions.Count; idx++)
        {
            var ins = instructions[idx];

            if (targetStates.TryGetValue(ins, out var savedState))
            {
                if (flowBroken)
                {
                    stack.Clear();
                    for (var s = 0; s < savedState.Stack.Length; s++)
                    {
                        stack.Add(CloneForBranchState(savedState.Stack[s]));
                    }
                    RestoreLocals(locals, savedState.Locals, handlerParts);
                    flowBroken = false;
                }
                else
                {
                    if (stack.Count == savedState.Stack.Length && stack.Count > 0)
                    {
                        for (var s = 0; s < stack.Count; s++)
                        {
                            stack[s] = MergeBranchValues(stack[s], savedState.Stack[s]);
                        }
                    }

                    MergeLocalsInPlace(locals, savedState.Locals, handlerParts);
                }
            }
            else if (flowBroken)
            {
                stack.Clear();
                flowBroken = false;
            }

            if (stack.Count > MaxStackDepth)
            {
                stack.RemoveRange(0, stack.Count - MaxStackDepth);
            }

            var op = ins.OpCode;
            var code = op.Code;

            switch (code)
            {
                case Code.Nop:
                case Code.Break:
                case Code.Readonly:
                case Code.Volatile:
                case Code.Tail:
                case Code.Constrained:
                    break;

                case Code.Ldstr:
                    stack.Add(new ConstStringValue(ins.Operand as string ?? string.Empty));
                    break;

                case Code.Ldnull:
                    stack.Add(EvalValue.Unknown);
                    break;

                case Code.Ldc_I4_M1:
                case Code.Ldc_I4_0:
                case Code.Ldc_I4_1:
                case Code.Ldc_I4_2:
                case Code.Ldc_I4_3:
                case Code.Ldc_I4_4:
                case Code.Ldc_I4_5:
                case Code.Ldc_I4_6:
                case Code.Ldc_I4_7:
                case Code.Ldc_I4_8:
                case Code.Ldc_I4_S:
                case Code.Ldc_I4:
                case Code.Ldc_I8:
                case Code.Ldc_R4:
                case Code.Ldc_R8:
                    stack.Add(EvalValue.NumericUnknown);
                    break;

                case Code.Ldarg_0:
                    PushArg(method, 0, stack);
                    break;
                case Code.Ldarg_1:
                    PushArg(method, 1, stack);
                    break;
                case Code.Ldarg_2:
                    PushArg(method, 2, stack);
                    break;
                case Code.Ldarg_3:
                    PushArg(method, 3, stack);
                    break;
                case Code.Ldarg_S:
                case Code.Ldarg:
                    if (ins.Operand is ParameterDefinition pDef)
                    {
                        var argIdx = method.HasThis ? pDef.Index + 1 : pDef.Index;
                        PushArg(method, argIdx, stack);
                    }
                    else
                    {
                        stack.Add(EvalValue.Unknown);
                    }
                    break;

                case Code.Ldarga:
                case Code.Ldarga_S:
                    if (ins.Operand is ParameterDefinition paDef)
                    {
                        var argIdx = method.HasThis ? paDef.Index + 1 : paDef.Index;
                        PushArg(method, argIdx, stack);
                    }
                    else
                    {
                        stack.Add(EvalValue.Unknown);
                    }
                    break;

                case Code.Ldloc_0:
                    PushLocal(0, locals, handlerParts, stack);
                    break;
                case Code.Ldloc_1:
                    PushLocal(1, locals, handlerParts, stack);
                    break;
                case Code.Ldloc_2:
                    PushLocal(2, locals, handlerParts, stack);
                    break;
                case Code.Ldloc_3:
                    PushLocal(3, locals, handlerParts, stack);
                    break;
                case Code.Ldloc_S:
                case Code.Ldloc:
                    if (ins.Operand is VariableDefinition vLoad)
                    {
                        PushLocal(vLoad.Index, locals, handlerParts, stack);
                    }
                    else
                    {
                        stack.Add(EvalValue.Unknown);
                    }
                    break;

                case Code.Ldloca:
                case Code.Ldloca_S:
                    if (ins.Operand is VariableDefinition vAddr)
                    {
                        stack.Add(new LocalAddrValue(vAddr.Index));
                    }
                    else
                    {
                        stack.Add(EvalValue.Unknown);
                    }
                    break;

                case Code.Stloc_0:
                    StoreLocal(0, Pop(stack), locals, handlerParts);
                    break;
                case Code.Stloc_1:
                    StoreLocal(1, Pop(stack), locals, handlerParts);
                    break;
                case Code.Stloc_2:
                    StoreLocal(2, Pop(stack), locals, handlerParts);
                    break;
                case Code.Stloc_3:
                    StoreLocal(3, Pop(stack), locals, handlerParts);
                    break;
                case Code.Stloc_S:
                case Code.Stloc:
                    if (ins.Operand is VariableDefinition vStore)
                    {
                        StoreLocal(vStore.Index, Pop(stack), locals, handlerParts);
                    }
                    else
                    {
                        Pop(stack);
                    }
                    break;

                case Code.Dup:
                    if (stack.Count > 0)
                    {
                        stack.Add(stack[^1]);
                    }
                    else
                    {
                        stack.Add(EvalValue.Unknown);
                    }
                    break;

                case Code.Pop:
                    Pop(stack);
                    break;

                case Code.Newarr:
                {
                    Pop(stack); // length
                    var elemType = ins.Operand as TypeReference;
                    var isStrArr = elemType is not null && IsUiTextType(elemType);
                    stack.Add(new ArrayValue(new List<EvalValue>(), isStrArr));
                    break;
                }

                case Code.Stelem_Ref:
                case Code.Stelem_Any:
                case Code.Stelem_I:
                case Code.Stelem_I1:
                case Code.Stelem_I2:
                case Code.Stelem_I4:
                case Code.Stelem_I8:
                case Code.Stelem_R4:
                case Code.Stelem_R8:
                {
                    var elemVal = ResolveArgValue(Pop(stack), locals, handlerParts);
                    Pop(stack); // index
                    var arrVal = Pop(stack);
                    if (arrVal is ArrayValue arr && arr.Elements.Count < MaxArrayElements)
                    {
                        arr.Elements.Add(elemVal);
                    }
                    break;
                }

                case Code.Stind_Ref:
                case Code.Stind_I:
                case Code.Stobj:
                {
                    var elemVal = ResolveArgValue(Pop(stack), locals, handlerParts);
                    var addr = Pop(stack);
                    if (addr is ArrayElemAddrValue elemAddr)
                    {
                        if (elemAddr.Array.Elements.Count < MaxArrayElements)
                        {
                            elemAddr.Array.Elements.Add(elemVal);
                        }
                    }
                    else if (addr is InlineArrayElemRefValue inlineRef &&
                        inlineRef.LocalIndex >= 0 &&
                        inlineRef.LocalIndex < locals.Length)
                    {
                        if (locals[inlineRef.LocalIndex] is not ArrayValue inlineArr)
                        {
                            inlineArr = new ArrayValue(new List<EvalValue>(), isStringArray: elemVal is not TupleValue);
                            locals[inlineRef.LocalIndex] = inlineArr;
                        }

                        if (inlineArr.Elements.Count < MaxArrayElements)
                        {
                            inlineArr.Elements.Add(elemVal);
                        }
                    }
                    else if (addr is LocalAddrValue la && la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
                    {
                        locals[la.LocalIndex] = elemVal;
                    }
                    break;
                }

                case Code.Ldind_Ref:
                case Code.Ldobj:
                {
                    var addr = Pop(stack);
                    stack.Add(ResolveArgValue(addr, locals, handlerParts));
                    break;
                }

                case Code.Ldelem_Ref:
                case Code.Ldelem_Any:
                case Code.Ldelem_I:
                case Code.Ldelem_I1:
                case Code.Ldelem_I2:
                case Code.Ldelem_I4:
                case Code.Ldelem_I8:
                case Code.Ldelem_U1:
                case Code.Ldelem_U2:
                case Code.Ldelem_U4:
                case Code.Ldelem_R4:
                case Code.Ldelem_R8:
                case Code.Ldelema:
                {
                    Pop(stack); // index
                    var arrVal = ResolveArgValue(Pop(stack), locals, handlerParts);
                    if (code is Code.Ldelem_Ref or Code.Ldelem_Any or Code.Ldelema)
                    {
                        if (arrVal is TupleArrayFieldRefValue tupleArrRef)
                        {
                            stack.Add(new TupleArrayElemRefValue(tupleArrRef.FieldFullName));
                            break;
                        }

                        if (arrVal is ArgRefValue tupleArgRef && tupleArgRef.IsTupleCollection)
                        {
                            stack.Add(new TupleArgElemRefValue(tupleArgRef.ParamIndex));
                            break;
                        }

                        if (arrVal is ArgRefValue argRef && argRef.IsFromStringCollection)
                        {
                            stack.Add(argRef);
                            break;
                        }

                        if (arrVal is FieldRefValue fieldRef && fieldRef.IsStringCollection)
                        {
                            stack.Add(fieldRef);
                            break;
                        }

                        if (arrVal is PropGetterRefValue propRef && propRef.IsStringCollection)
                        {
                            stack.Add(propRef);
                            break;
                        }

                        if (arrVal is ArrayValue av)
                        {
                            if (code == Code.Ldelema && !(av.IsStringArray && av.Elements.Count > 0))
                            {
                                stack.Add(new ArrayElemAddrValue(av));
                                break;
                            }

                            if (av.Elements.Count > 0)
                            {
                                if (HasAnyTupleElement(av.Elements))
                                {
                                    stack.Add(new ArrayElemAddrValue(av));
                                    break;
                                }

                                EvalValue merged = EvalValue.Unknown;
                                for (var e = 0; e < av.Elements.Count && e < MaxChoiceBranches; e++)
                                {
                                    merged = MergeBranchValues(merged, av.Elements[e]);
                                }

                                stack.Add(merged);
                                break;
                            }
                        }
                    }

                    var isNum = code is Code.Ldelem_I1 or Code.Ldelem_I2 or Code.Ldelem_I4 or Code.Ldelem_I8
                        or Code.Ldelem_U1 or Code.Ldelem_U2 or Code.Ldelem_U4 or Code.Ldelem_R4 or Code.Ldelem_R8;
                    stack.Add(isNum ? EvalValue.NumericUnknown : EvalValue.Unknown);
                    break;
                }

                case Code.Ldftn:
                {
                    if (ins.Operand is MethodReference targetMethod)
                    {
                        stack.Add(new DelegateTargetValue(GetCanonicalMethodKey(targetMethod)));
                    }
                    else
                    {
                        stack.Add(EvalValue.Unknown);
                    }
                    break;
                }

                case Code.Ldvirtftn:
                {
                    Pop(stack); // instance
                    if (ins.Operand is MethodReference targetMethod)
                    {
                        stack.Add(new DelegateTargetValue(GetCanonicalMethodKey(targetMethod)));
                    }
                    else
                    {
                        stack.Add(EvalValue.Unknown);
                    }
                    break;
                }

                case Code.Ldlen:
                    Pop(stack);
                    stack.Add(EvalValue.NumericUnknown);
                    break;

                case Code.Ldfld:
                case Code.Ldflda:
                {
                    var instanceVal = ResolveArgValue(Pop(stack), locals, handlerParts);
                    var field = ins.Operand as FieldReference;
                    if (field is not null && TryResolveValueTupleFieldLoad(instanceVal, field, context, out var tupleFieldVal))
                    {
                        stack.Add(tupleFieldVal);
                        break;
                    }

                    if (field is not null && IsSeStringBuilderType(field.FieldType))
                    {
                        stack.Add(GetOrCreateFieldBuilder(field.FullName, ref fieldBuilders));
                        break;
                    }

                    PushFieldValue(field, context, stack, mode);
                    break;
                }

                case Code.Ldsfld:
                case Code.Ldsflda:
                {
                    var field = ins.Operand as FieldReference;
                    if (field is not null && IsSeStringBuilderType(field.FieldType))
                    {
                        stack.Add(GetOrCreateFieldBuilder(field.FullName, ref fieldBuilders));
                        break;
                    }

                    PushFieldValue(field, context, stack, mode);
                    break;
                }

                case Code.Stfld:
                {
                    var val = ResolveArgValue(Pop(stack), locals, handlerParts);
                    Pop(stack); // instance
                    if (ins.Operand is FieldReference field)
                    {
                        if (mode == Mode.CollectFields)
                        {
                            RecordFieldInitializer(field, val, context);
                        }
                        else if (mode == Mode.DiscoverWrappers)
                        {
                            changed |= HandleFieldWriteDiscovery(method, field, val, context);
                        }
                        else if (mode == Mode.ExtractUiText)
                        {
                            HandleFieldWriteExtraction(field, val, context);
                        }
                    }
                    break;
                }

                case Code.Stsfld:
                {
                    var val = ResolveArgValue(Pop(stack), locals, handlerParts);
                    if (ins.Operand is FieldReference field)
                    {
                        if (mode == Mode.CollectFields)
                        {
                            RecordFieldInitializer(field, val, context);
                        }
                        else if (mode == Mode.DiscoverWrappers)
                        {
                            changed |= HandleFieldWriteDiscovery(method, field, val, context);
                        }
                        else if (mode == Mode.ExtractUiText)
                        {
                            HandleFieldWriteExtraction(field, val, context);
                        }
                    }
                    break;
                }

                case Code.Box:
                {
                    var val = Pop(stack);
                    var boxType = ins.Operand as TypeReference;
                    if (boxType is not null && IsNumericType(boxType))
                    {
                        stack.Add(EvalValue.NumericUnknown);
                    }
                    else
                    {
                        stack.Add(val);
                    }
                    break;
                }

                case Code.Unbox:
                case Code.Unbox_Any:
                case Code.Castclass:
                case Code.Isinst:
                {
                    var val = Pop(stack);
                    var targetType = ins.Operand as TypeReference;
                    if (targetType is not null && IsNumericType(targetType))
                    {
                        stack.Add(EvalValue.NumericUnknown);
                    }
                    else
                    {
                        stack.Add(val);
                    }
                    break;
                }

                case Code.Initobj:
                {
                    var addr = Pop(stack);
                    if (addr is LocalAddrValue la)
                    {
                        handlerParts.Remove(la.LocalIndex);
                        if (la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
                        {
                            locals[la.LocalIndex] = EvalValue.Unknown;
                        }
                    }
                    break;
                }

                case Code.Call:
                case Code.Callvirt:
                case Code.Newobj:
                {
                    if (ins.Operand is MethodReference callee)
                    {
                        changed |= HandleCall(method, callee, code == Code.Newobj, stack, locals, handlerParts, context, mode);
                    }
                    break;
                }

                case Code.Br:
                case Code.Br_S:
                case Code.Leave:
                case Code.Leave_S:
                {
                    if (ins.Operand is Instruction target && target.Offset > ins.Offset)
                    {
                        SaveBranchTargetState(targetStates, target, stack, locals);
                    }

                    flowBroken = true;
                    break;
                }

                case Code.Brtrue:
                case Code.Brtrue_S:
                case Code.Brfalse:
                case Code.Brfalse_S:
                {
                    Pop(stack);
                    if (ins.Operand is Instruction target && target.Offset > ins.Offset)
                    {
                        SaveBranchTargetState(targetStates, target, stack, locals);
                    }
                    break;
                }

                case Code.Beq:
                case Code.Beq_S:
                case Code.Bne_Un:
                case Code.Bne_Un_S:
                case Code.Bge:
                case Code.Bge_S:
                case Code.Bge_Un:
                case Code.Bge_Un_S:
                case Code.Bgt:
                case Code.Bgt_S:
                case Code.Bgt_Un:
                case Code.Bgt_Un_S:
                case Code.Ble:
                case Code.Ble_S:
                case Code.Ble_Un:
                case Code.Ble_Un_S:
                case Code.Blt:
                case Code.Blt_S:
                case Code.Blt_Un:
                case Code.Blt_Un_S:
                {
                    Pop(stack);
                    Pop(stack);
                    if (ins.Operand is Instruction target && target.Offset > ins.Offset)
                    {
                        SaveBranchTargetState(targetStates, target, stack, locals);
                    }
                    break;
                }

                case Code.Switch:
                {
                    Pop(stack);
                    if (ins.Operand is Instruction[] targets)
                    {
                        for (var t = 0; t < targets.Length; t++)
                        {
                            if (targets[t].Offset > ins.Offset)
                            {
                                SaveBranchTargetState(targetStates, targets[t], stack, locals);
                            }
                        }
                    }
                    break;
                }

                case Code.Ret:
                {
                    if (stack.Count > 0)
                    {
                        var retVal = ResolveArgValue(stack[^1], locals, handlerParts);
                        if (mode == Mode.DiscoverStringPassThrough)
                        {
                            if (methodReturns is not null && methodReturns.Count < MaxChoiceBranches)
                            {
                                methodReturns.Add(retVal);
                            }
                        }
                        else if (mode == Mode.CollectReturnSummaries)
                        {
                            changed |= RecordReturnSummary(method, retVal, context);
                        }
                    }

                    stack.Clear();
                    flowBroken = true;
                    break;
                }

                case Code.Throw:
                case Code.Rethrow:
                case Code.Endfinally:
                case Code.Endfilter:
                    stack.Clear();
                    flowBroken = true;
                    break;

                default:
                    ApplyGenericStackEffect(op, stack);
                    break;
            }
        }

        if (mode == Mode.DiscoverStringPassThrough && methodReturns is { Count: > 0 })
        {
            changed |= FinalizeStringHelperDiscovery(method, methodReturns, context);
        }

        return changed;
    }
}
