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

public sealed record StaticScanResult(
    bool Success,
    string Message,
    string? AssemblyPath,
    IReadOnlyDictionary<string, string> Entries,
    IReadOnlyList<PatternTranslationEntry> Patterns,
    int ScannedMethodCount,
    int ScannedAssemblyCount);

public static partial class StaticIlScanner
{
    private const int MaxStackDepth = 128;
    private const int MaxTemplateSlots = 6;

    private const string ImU8StringFullName = "Dalamud.Bindings.ImGui.ImU8String";

    private static readonly string[] IgnoredDependencyPrefixes =
    [
        "System",
        "Microsoft",
        "mscorlib",
        "netstandard",
        "Dalamud",
        "DalamudPackager",
        "Lumina",
        "ImGui",
        "Newtonsoft",
        "Serilog",
        "SharpDX",
        "Silk",
        "Mono",
        "FFXIVClientStructs",
        "InteropGenerator",
        "TerraFX",
        "Reloaded",
        "ECommons",
        "OtterGui",
        "PunishLib",
        "MemoryPack",
        "MessagePack",
        "JetBrains",
        "NVorbis",
        "BouncyCastle",
        "HtmlAgilityPack",
        "CsvHelper",
        "Humanizer",
        "Polly",
        "SQLite",
        "LiteDB",
        "YamlDotNet",
        "SkiaSharp",
        "NAudio",
        "Vortice",
        "StbiSharp",
        "BCnEncoder",
        "SixLabors",
        "Magick",
        "protobuf",
        "Google",
        "Grpc",
        "Castle",
        "Autofac",
        "NLog",
    ];

    private static readonly HashSet<string> NumericTypeFullNames = new(StringComparer.Ordinal)
    {
        "System.Byte",
        "System.SByte",
        "System.Int16",
        "System.UInt16",
        "System.Int32",
        "System.UInt32",
        "System.Int64",
        "System.UInt64",
        "System.Single",
        "System.Double",
        "System.Decimal",
        "System.IntPtr",
        "System.UIntPtr",
    };

    [GeneratedRegex(@"^%[-+0-9.*# ]*[dfsuixXegGcsp%]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PrintfFormatOnlyRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_./\\:-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PathOrIdentifierLikeRegex();

    [GeneratedRegex(@"^([CFGNPRXcfgnprx]\d*|0+(?:\.0+)?|#+(?:,#+)*(?:\.[#0]+)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericFormatSpecRegex();

    private readonly record struct UiParamTarget(int ParamIndex, string Kind, bool IsStringArray = false, bool IsNullSeparatedItems = false);

    private readonly record struct TemplatePart(bool IsSlot, string Literal, bool IsNumeric);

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

    private sealed class ArgRefValue(int paramIndex, bool isNumeric) : EvalValue
    {
        public int ParamIndex { get; } = paramIndex;
        public bool IsNumeric { get; } = isNumeric;
    }

    private sealed class LocalAddrValue(int localIndex) : EvalValue
    {
        public int LocalIndex { get; } = localIndex;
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

    private sealed class ScanContext
    {
        public readonly Dictionary<string, string> StaticStringFields = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<string>> StaticStringArrayFields = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<UiParamTarget>> WrapperSinks = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Entries = new(StringComparer.Ordinal);
        public readonly Dictionary<string, PatternTranslationEntry> Patterns = new(StringComparer.Ordinal);
        public int ScannedMethodCount;
    }

    private sealed class NonLockingAssemblyResolver : IAssemblyResolver
    {
        private readonly string? searchDirectory;
        private readonly Dictionary<string, AssemblyDefinition> preloaded = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, AssemblyDefinition?> cache = new(StringComparer.OrdinalIgnoreCase);
        private bool disposed;

        public NonLockingAssemblyResolver(string? searchDirectory)
        {
            this.searchDirectory = searchDirectory;
        }

        public void RegisterPreloaded(AssemblyDefinition assembly)
        {
            var name = assembly.Name?.Name;
            if (!string.IsNullOrWhiteSpace(name))
            {
                this.preloaded[name] = assembly;
            }
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name)
            => this.Resolve(name, new ReaderParameters());

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            if (this.disposed || name is null || string.IsNullOrWhiteSpace(name.Name))
            {
                return null!;
            }

            var key = name.Name;
            if (this.preloaded.TryGetValue(key, out var preloadedAsm))
            {
                return preloadedAsm;
            }

            if (this.cache.TryGetValue(key, out var cached))
            {
                return cached!;
            }

            if (string.IsNullOrWhiteSpace(this.searchDirectory) || !Directory.Exists(this.searchDirectory))
            {
                this.cache[key] = null;
                return null!;
            }

            var candidatePath = Path.Combine(this.searchDirectory, key + ".dll");
            if (!File.Exists(candidatePath))
            {
                this.cache[key] = null;
                return null!;
            }

            try
            {
                var resolved = ReadAssemblyWithoutLock(candidatePath, this);
                this.cache[key] = resolved;
                return resolved;
            }
            catch
            {
                this.cache[key] = null;
                return null!;
            }
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
            foreach (var asm in this.cache.Values)
            {
                try
                {
                    asm?.Dispose();
                }
                catch
                {
                    // Ignore dispose errors
                }
            }

            this.cache.Clear();
            this.preloaded.Clear();
        }
    }

    public static StaticScanResult ScanPlugin(
        string internalName,
        string mainAssemblyPath,
        Action<string>? logWarning = null)
    {
        if (string.IsNullOrWhiteSpace(mainAssemblyPath) || !File.Exists(mainAssemblyPath))
        {
            return new StaticScanResult(
                false,
                $"静态扫描失败：未找到 {internalName} 的插件 DLL 文件。",
                mainAssemblyPath,
                new Dictionary<string, string>(StringComparer.Ordinal),
                Array.Empty<PatternTranslationEntry>(),
                0,
                0);
        }

        var mainDir = Path.GetDirectoryName(mainAssemblyPath);
        using var resolver = new NonLockingAssemblyResolver(mainDir);
        var loadedAssemblies = new List<AssemblyDefinition>();
        try
        {
            var mainAssembly = ReadAssemblyWithoutLock(mainAssemblyPath, resolver);
            resolver.RegisterPreloaded(mainAssembly);
            loadedAssemblies.Add(mainAssembly);

            // Optionally load sibling private sub-assemblies (excluding public/system/Dalamud deps)
            if (!string.IsNullOrWhiteSpace(mainDir) && Directory.Exists(mainDir))
            {
                var visitedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    Path.GetFullPath(mainAssemblyPath),
                };

                foreach (var reference in mainAssembly.MainModule.AssemblyReferences)
                {
                    var refName = reference.Name;
                    if (string.IsNullOrWhiteSpace(refName) || IsIgnoredDependency(refName))
                    {
                        continue;
                    }

                    var candidatePath = Path.Combine(mainDir, refName + ".dll");
                    if (!File.Exists(candidatePath))
                    {
                        continue;
                    }

                    var fullCandidate = Path.GetFullPath(candidatePath);
                    if (!visitedPaths.Add(fullCandidate))
                    {
                        continue;
                    }

                    try
                    {
                        var subAssembly = ReadAssemblyWithoutLock(fullCandidate, resolver);
                        resolver.RegisterPreloaded(subAssembly);
                        loadedAssemblies.Add(subAssembly);
                    }
                    catch (Exception ex)
                    {
                        logWarning?.Invoke($"[MogDub] 静态扫描跳过子程序集 {Path.GetFileName(fullCandidate)}：{ex.Message}");
                    }
                }
            }

            var context = new ScanContext();
            var allMethods = new List<MethodDefinition>();

            for (var i = 0; i < loadedAssemblies.Count; i++)
            {
                var asm = loadedAssemblies[i];
                try
                {
                    CollectTypesAndMethods(asm.MainModule.Types, allMethods, context);
                }
                catch (Exception ex)
                {
                    logWarning?.Invoke($"[MogDub] 静态扫描遍历程序集 {asm.Name.Name} 类型时出现异常：{ex.Message}");
                }
            }

            // Pre-pass: collect static string / string[] field initializers from .cctor / .ctor
            for (var i = 0; i < allMethods.Count; i++)
            {
                var m = allMethods[i];
                if (m.IsConstructor && m.HasBody)
                {
                    try
                    {
                        AnalyzeMethod(m, context, Mode.CollectFields);
                    }
                    catch
                    {
                        // Isolate malformed/obfuscated method IL
                    }
                }
            }

            // Pass 1a: discover Layer-1 UI wrapper methods
            for (var i = 0; i < allMethods.Count; i++)
            {
                var m = allMethods[i];
                if (m.HasBody && HasStringParameter(m))
                {
                    try
                    {
                        AnalyzeMethod(m, context, Mode.DiscoverWrappers);
                    }
                    catch
                    {
                        // Isolate malformed/obfuscated method IL
                    }
                }
            }

            // Pass 1b: discover Layer-2 UI wrapper methods
            if (context.WrapperSinks.Count > 0)
            {
                for (var i = 0; i < allMethods.Count; i++)
                {
                    var m = allMethods[i];
                    if (m.HasBody && HasStringParameter(m))
                    {
                        try
                        {
                            AnalyzeMethod(m, context, Mode.DiscoverWrappers);
                        }
                        catch
                        {
                            // Isolate malformed/obfuscated method IL
                        }
                    }
                }
            }

            // Pass 2: extract UI strings & templates from direct UI call sites + 1~2 layer wrapper call sites
            for (var i = 0; i < allMethods.Count; i++)
            {
                var m = allMethods[i];
                if (!m.HasBody)
                {
                    continue;
                }

                context.ScannedMethodCount++;
                try
                {
                    AnalyzeMethod(m, context, Mode.ExtractUiText);
                }
                catch
                {
                    // Gracefully skip obfuscated or invalid IL methods
                }
            }

            var sortedPatterns = context.Patterns.Values
                .OrderBy(static p => p.EffectiveKey, StringComparer.Ordinal)
                .ToList();

            var msg = $"静态扫描完成：发现 {context.Entries.Count} 条静态词条、{sortedPatterns.Count} 条动态模板";
            return new StaticScanResult(
                true,
                msg,
                mainAssemblyPath,
                context.Entries,
                sortedPatterns,
                context.ScannedMethodCount,
                loadedAssemblies.Count);
        }
        catch (BadImageFormatException ex)
        {
            logWarning?.Invoke($"[MogDub] 静态扫描 {internalName} 失败（非标准 .NET 程序集或已加壳）：{ex.Message}");
            return new StaticScanResult(
                false,
                $"静态扫描失败：{internalName} 的程序集格式无效或已混淆加壳。",
                mainAssemblyPath,
                new Dictionary<string, string>(StringComparer.Ordinal),
                Array.Empty<PatternTranslationEntry>(),
                0,
                0);
        }
        catch (Exception ex)
        {
            logWarning?.Invoke($"[MogDub] 静态扫描 {internalName} 异常：{ex.Message}");
            return new StaticScanResult(
                false,
                $"静态扫描失败：{ex.Message}",
                mainAssemblyPath,
                new Dictionary<string, string>(StringComparer.Ordinal),
                Array.Empty<PatternTranslationEntry>(),
                0,
                0);
        }
        finally
        {
            for (var i = 0; i < loadedAssemblies.Count; i++)
            {
                try
                {
                    loadedAssemblies[i].Dispose();
                }
                catch
                {
                    // Ignore dispose errors
                }
            }
        }
    }

    private static AssemblyDefinition ReadAssemblyWithoutLock(string dllPath, IAssemblyResolver resolver)
    {
        byte[] bytes;
        using (var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var length = fs.Length;
            if (length <= 0 || length > int.MaxValue)
            {
                throw new InvalidDataException($"程序集文件大小异常：{length} 字节。");
            }

            bytes = new byte[length];
            fs.ReadExactly(bytes);
        }

        var ms = new MemoryStream(bytes, writable: false);
        try
        {
            return AssemblyDefinition.ReadAssembly(ms, new ReaderParameters
            {
                ReadingMode = ReadingMode.Deferred,
                InMemory = true,
                AssemblyResolver = resolver,
                ReadSymbols = false,
            });
        }
        catch
        {
            ms.Dispose();
            throw;
        }
    }

    private static bool IsIgnoredDependency(string assemblyName)
    {
        for (var i = 0; i < IgnoredDependencyPrefixes.Length; i++)
        {
            var prefix = IgnoredDependencyPrefixes[i];
            if (assemblyName.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                assemblyName.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectTypesAndMethods(
        IEnumerable<TypeDefinition> types,
        List<MethodDefinition> methods,
        ScanContext context)
    {
        foreach (var type in types)
        {
            try
            {
                if (type.IsEnum)
                {
                    ExtractEnumDescriptions(type, context);
                }

                if (type.HasMethods)
                {
                    for (var i = 0; i < type.Methods.Count; i++)
                    {
                        methods.Add(type.Methods[i]);
                    }
                }

                if (type.HasNestedTypes)
                {
                    CollectTypesAndMethods(type.NestedTypes, methods, context);
                }
            }
            catch
            {
                // Isolate single unresolvable or malformed type without aborting assembly scan
            }
        }
    }

    private static void ExtractEnumDescriptions(TypeDefinition enumType, ScanContext context)
    {
        if (!enumType.HasFields)
        {
            return;
        }

        for (var i = 0; i < enumType.Fields.Count; i++)
        {
            var field = enumType.Fields[i];
            if (!field.IsStatic || !field.IsLiteral || !field.HasCustomAttributes)
            {
                continue;
            }

            for (var a = 0; a < field.CustomAttributes.Count; a++)
            {
                try
                {
                    var attr = field.CustomAttributes[a];
                    if (!string.Equals(attr.AttributeType.FullName, "System.ComponentModel.DescriptionAttribute", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (attr.HasConstructorArguments &&
                        attr.ConstructorArguments.Count > 0 &&
                        attr.ConstructorArguments[0].Value is string desc &&
                        !string.IsNullOrWhiteSpace(desc))
                    {
                        RecordStaticStringCandidate(desc, "Enum", context);
                    }
                }
                catch
                {
                    // Isolate custom attributes referencing external enums/assemblies that cannot be resolved
                }
            }
        }
    }

    private static bool HasStringParameter(MethodDefinition method)
    {
        if (!method.HasParameters)
        {
            return false;
        }

        for (var i = 0; i < method.Parameters.Count; i++)
        {
            if (IsUiTextType(method.Parameters[i].ParameterType))
            {
                return true;
            }
        }

        return false;
    }

    private enum Mode
    {
        CollectFields = 0,
        DiscoverWrappers = 1,
        ExtractUiText = 2,
    }

    private static void AnalyzeMethod(MethodDefinition method, ScanContext context, Mode mode)
    {
        var body = method.Body;
        if (body is null || body.Instructions.Count == 0)
        {
            return;
        }

        var instructions = body.Instructions;
        var stack = new List<EvalValue>(16);
        var locals = new EvalValue[Math.Max(body.Variables.Count, 1)];
        var handlerParts = new Dictionary<int, List<TemplatePart>>();
        var targetStacks = new Dictionary<Instruction, EvalValue[]>();
        var flowBroken = false;

        for (var i = 0; i < body.Variables.Count; i++)
        {
            locals[i] = IsNumericType(body.Variables[i].VariableType) ? EvalValue.NumericUnknown : EvalValue.Unknown;
        }

        for (var idx = 0; idx < instructions.Count; idx++)
        {
            var ins = instructions[idx];

            if (targetStacks.TryGetValue(ins, out var savedStack))
            {
                if (flowBroken)
                {
                    stack.Clear();
                    stack.AddRange(savedStack);
                    flowBroken = false;
                }
                else if (stack.Count == savedStack.Length && stack.Count > 0)
                {
                    // Merge branch top-of-stack values (e.g. ternary cond ? "A" : "B")
                    var topIdx = stack.Count - 1;
                    stack[topIdx] = MergeBranchValues(stack[topIdx], savedStack[topIdx]);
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
                    var isStrArr = elemType is not null && IsStringType(elemType);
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
                    var elemVal = Pop(stack);
                    Pop(stack); // index
                    var arrVal = Pop(stack);
                    if (arrVal is ArrayValue arr)
                    {
                        arr.Elements.Add(elemVal);
                    }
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
                    Pop(stack); // array
                    var isNum = code is Code.Ldelem_I1 or Code.Ldelem_I2 or Code.Ldelem_I4 or Code.Ldelem_I8
                        or Code.Ldelem_U1 or Code.Ldelem_U2 or Code.Ldelem_U4 or Code.Ldelem_R4 or Code.Ldelem_R8;
                    stack.Add(isNum ? EvalValue.NumericUnknown : EvalValue.Unknown);
                    break;
                }

                case Code.Ldlen:
                    Pop(stack);
                    stack.Add(EvalValue.NumericUnknown);
                    break;

                case Code.Ldfld:
                case Code.Ldflda:
                {
                    Pop(stack); // instance
                    var field = ins.Operand as FieldReference;
                    PushFieldValue(field, context, stack);
                    break;
                }

                case Code.Ldsfld:
                case Code.Ldsflda:
                {
                    var field = ins.Operand as FieldReference;
                    PushFieldValue(field, context, stack);
                    break;
                }

                case Code.Stfld:
                {
                    var val = Pop(stack);
                    Pop(stack); // instance
                    if (mode == Mode.CollectFields && ins.Operand is FieldReference field)
                    {
                        RecordFieldInitializer(field, val, context);
                    }
                    break;
                }

                case Code.Stsfld:
                {
                    var val = Pop(stack);
                    if (mode == Mode.CollectFields && ins.Operand is FieldReference field)
                    {
                        RecordFieldInitializer(field, val, context);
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
                        HandleCall(method, callee, code == Code.Newobj, stack, locals, handlerParts, context, mode);
                    }
                    break;
                }

                case Code.Br:
                case Code.Br_S:
                case Code.Leave:
                case Code.Leave_S:
                {
                    if (ins.Operand is Instruction target)
                    {
                        SaveBranchTargetStack(targetStacks, target, stack);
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
                    if (ins.Operand is Instruction target)
                    {
                        SaveBranchTargetStack(targetStacks, target, stack);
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
                    if (ins.Operand is Instruction target)
                    {
                        SaveBranchTargetStack(targetStacks, target, stack);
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
                            SaveBranchTargetStack(targetStacks, targets[t], stack);
                        }
                    }
                    break;
                }

                case Code.Ret:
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
    }

    private static void HandleCall(
        MethodDefinition currentMethod,
        MethodReference callee,
        bool isNewObj,
        List<EvalValue> stack,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts,
        ScanContext context,
        Mode mode)
    {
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
                stack.Add(args.Length >= 1 ? args[0] : EvalValue.Unknown);
                return;
            }

            if (methodName.Equals(".ctor", StringComparison.Ordinal) &&
                args.Length == 1 &&
                callee.Parameters.Count == 1 &&
                IsUiTextType(callee.Parameters[0].ParameterType))
            {
                if (isNewObj)
                {
                    stack.Add(args[0]);
                }
                else if (thisArg is LocalAddrValue la)
                {
                    handlerParts.Remove(la.LocalIndex);
                    if (la.LocalIndex >= 0 && la.LocalIndex < locals.Length)
                    {
                        locals[la.LocalIndex] = args[0];
                    }
                }
                return;
            }

            if (methodName.Equals("Dispose", StringComparison.Ordinal))
            {
                if (thisArg is LocalAddrValue la)
                {
                    handlerParts.Remove(la.LocalIndex);
                }
                return;
            }

            if (methodName.Equals(".ctor", StringComparison.Ordinal) ||
                methodName.Equals("AppendLiteral", StringComparison.Ordinal) ||
                methodName.Equals("AppendFormatted", StringComparison.Ordinal) ||
                methodName.Equals("ToString", StringComparison.Ordinal) ||
                methodName.Equals("ToStringAndClear", StringComparison.Ordinal))
            {
                HandleInterpolatedStringHandler(callee, isNewObj, thisArg, args, stack, locals, handlerParts);
                return;
            }
        }

        // 1b. DefaultInterpolatedStringHandler tracking
        if (declaringFullName.Equals("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", StringComparison.Ordinal))
        {
            HandleInterpolatedStringHandler(callee, isNewObj, thisArg, args, stack, locals, handlerParts);
            return;
        }

        // 2. string.Concat
        if (declaringFullName.Equals("System.String", StringComparison.Ordinal) &&
            methodName.Equals("Concat", StringComparison.Ordinal))
        {
            stack.Add(EvaluateStringConcat(args));
            return;
        }

        // 3. string.Format
        if (declaringFullName.Equals("System.String", StringComparison.Ordinal) &&
            methodName.Equals("Format", StringComparison.Ordinal))
        {
            stack.Add(EvaluateStringFormat(callee, args));
            return;
        }

        // 4. Numeric .ToString(...) preservation
        if (methodName.Equals("ToString", StringComparison.Ordinal))
        {
            if (IsNumericTypeName(declaringFullName) || IsNumericEvalValue(thisArg))
            {
                stack.Add(EvalValue.NumericUnknown);
                return;
            }
        }

        // 5. UI sink check (direct UI call or discovered 1~2 layer wrapper)
        if (mode is Mode.DiscoverWrappers or Mode.ExtractUiText)
        {
            var uiTargets = ResolveUiTargets(callee, isNewObj, context);
            if (uiTargets is { Count: > 0 })
            {
                if (mode == Mode.DiscoverWrappers)
                {
                    for (var t = 0; t < uiTargets.Count; t++)
                    {
                        var target = uiTargets[t];
                        if (target.IsStringArray || target.IsNullSeparatedItems)
                        {
                            continue;
                        }

                        if (target.ParamIndex >= 0 && target.ParamIndex < args.Length)
                        {
                            if (args[target.ParamIndex] is ArgRefValue argRef &&
                                argRef.ParamIndex >= 0 &&
                                argRef.ParamIndex < currentMethod.Parameters.Count &&
                                IsUiTextType(currentMethod.Parameters[argRef.ParamIndex].ParameterType))
                            {
                                RegisterWrapperSink(context, currentMethod.FullName, argRef.ParamIndex, target.Kind);
                            }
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
                            ExtractUiValue(argVal, target.Kind, context);
                        }
                    }
                }
            }
        }

        // Push return value onto stack
        if (isNewObj)
        {
            stack.Add(EvalValue.Unknown);
        }
        else if (callee.ReturnType is not null && !callee.ReturnType.FullName.Equals("System.Void", StringComparison.Ordinal))
        {
            stack.Add(IsNumericType(callee.ReturnType) ? EvalValue.NumericUnknown : EvalValue.Unknown);
        }
    }

    private static EvalValue ResolveArgValue(
        EvalValue value,
        EvalValue[] locals,
        Dictionary<int, List<TemplatePart>> handlerParts)
    {
        if (value is LocalAddrValue la)
        {
            if (handlerParts.TryGetValue(la.LocalIndex, out var parts) && parts.Count > 0)
            {
                return new TemplateValue(new List<TemplatePart>(parts));
            }

            if (la.LocalIndex >= 0 && la.LocalIndex < locals.Length && locals[la.LocalIndex] is not null)
            {
                return locals[la.LocalIndex];
            }
        }

        if (value is HandlerValue hv && hv.Parts.Count > 0)
        {
            return new TemplateValue(new List<TemplatePart>(hv.Parts));
        }

        return value;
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
            if (thisArg is LocalAddrValue localAddr && args.Length >= 1)
            {
                if (!handlerParts.TryGetValue(localAddr.LocalIndex, out var parts))
                {
                    parts = new List<TemplatePart>();
                    handlerParts[localAddr.LocalIndex] = parts;
                }

                if (args[0] is ConstStringValue cs)
                {
                    parts.Add(new TemplatePart(IsSlot: false, cs.Value, IsNumeric: false));
                }
                else
                {
                    parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: false));
                }
            }
            return;
        }

        if (name.Equals("AppendFormatted", StringComparison.Ordinal))
        {
            if (thisArg is LocalAddrValue localAddr && args.Length >= 1)
            {
                if (!handlerParts.TryGetValue(localAddr.LocalIndex, out var parts))
                {
                    parts = new List<TemplatePart>();
                    handlerParts[localAddr.LocalIndex] = parts;
                }

                var formattedVal = args[0];
                if (formattedVal is ConstStringValue constStr)
                {
                    parts.Add(new TemplatePart(IsSlot: false, constStr.Value, IsNumeric: false));
                    return;
                }

                if (formattedVal is TemplateValue nestedTemplate)
                {
                    parts.AddRange(nestedTemplate.Parts);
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

                if (!isNumeric)
                {
                    // Check if any trailing format string argument is a numeric format specifier
                    for (var p = 1; p < args.Length; p++)
                    {
                        if (args[p] is ConstStringValue fmtStr && IsNumericFormatSpecifier(fmtStr.Value))
                        {
                            isNumeric = true;
                            break;
                        }
                    }
                }

                parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: isNumeric));
            }
            return;
        }

        if (name.Equals("ToStringAndClear", StringComparison.Ordinal) ||
            name.Equals("ToString", StringComparison.Ordinal))
        {
            if (thisArg is LocalAddrValue localAddr &&
                handlerParts.TryGetValue(localAddr.LocalIndex, out var parts) &&
                parts.Count > 0)
            {
                stack.Add(new TemplateValue(new List<TemplatePart>(parts)));
                if (name.Equals("ToStringAndClear", StringComparison.Ordinal))
                {
                    handlerParts.Remove(localAddr.LocalIndex);
                }
                return;
            }

            stack.Add(EvalValue.Unknown);
        }
    }

    private static EvalValue EvaluateStringConcat(EvalValue[] args)
    {
        var items = new List<EvalValue>();
        if (args.Length == 1 && args[0] is ArrayValue arr)
        {
            items.AddRange(arr.Elements);
        }
        else
        {
            items.AddRange(args);
        }

        if (items.Count == 0)
        {
            return EvalValue.Unknown;
        }

        var parts = new List<TemplatePart>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item is ConstStringValue cs)
            {
                parts.Add(new TemplatePart(IsSlot: false, cs.Value, IsNumeric: false));
            }
            else if (item is TemplateValue tv)
            {
                parts.AddRange(tv.Parts);
            }
            else
            {
                parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: IsNumericEvalValue(item)));
            }
        }

        return new TemplateValue(parts);
    }

    private static EvalValue EvaluateStringFormat(MethodReference callee, EvalValue[] args)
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

        if (args[formatParamIdx] is not ConstStringValue formatConst)
        {
            return EvalValue.Unknown;
        }

        var formatArgs = new List<EvalValue>();
        var remainingCount = args.Length - (formatParamIdx + 1);
        if (remainingCount == 1 && args[formatParamIdx + 1] is ArrayValue arr)
        {
            formatArgs.AddRange(arr.Elements);
        }
        else
        {
            for (var i = formatParamIdx + 1; i < args.Length; i++)
            {
                formatArgs.Add(args[i]);
            }
        }

        var fmt = formatConst.Value;
        var parts = new List<TemplatePart>();
        var literalSb = new StringBuilder();
        var pos = 0;

        while (pos < fmt.Length)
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

                var isNumeric = !string.IsNullOrEmpty(formatSpec) && IsNumericFormatSpecifier(formatSpec);
                if (!isNumeric && int.TryParse(indexStr, out var argIdx) && argIdx >= 0 && argIdx < formatArgs.Count)
                {
                    isNumeric = IsNumericEvalValue(formatArgs[argIdx]);
                }

                parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: isNumeric));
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

        return parts.Count > 0 ? new TemplateValue(parts) : EvalValue.Unknown;
    }

    private static List<UiParamTarget>? ResolveUiTargets(
        MethodReference callee,
        bool isNewObj,
        ScanContext context)
    {
        // Check discovered custom wrapper sinks first
        if (context.WrapperSinks.TryGetValue(callee.FullName, out var wrapperTargets))
        {
            return wrapperTargets;
        }

        var declaringType = callee.DeclaringType;
        if (declaringType is null)
        {
            return null;
        }

        var typeFullName = declaringType.FullName;
        var typeName = declaringType.Name;
        var methodName = callee.Name;

        // 1. Dalamud.Interface.Windowing.Window constructor (base("Title") or newobj)
        if (methodName.Equals(".ctor", StringComparison.Ordinal) &&
            typeFullName.Equals("Dalamud.Interface.Windowing.Window", StringComparison.Ordinal))
        {
            var firstStr = FindStringParamIndex(callee, 0);
            if (firstStr >= 0)
            {
                return [new UiParamTarget(firstStr, "WindowTitle")];
            }

            return null;
        }

        if (isNewObj)
        {
            return null;
        }

        // 2. ImGuiComponents
        if (typeFullName.Equals("Dalamud.Interface.Components.ImGuiComponents", StringComparison.Ordinal) ||
            typeName.Equals("ImGuiComponents", StringComparison.Ordinal))
        {
            if (methodName.Equals("HelpMarker", StringComparison.Ordinal))
            {
                var p = FindStringParamIndex(callee, 0);
                return p >= 0 ? [new UiParamTarget(p, "Tooltip")] : null;
            }

            if (methodName.Equals("IconButtonWithText", StringComparison.Ordinal))
            {
                var p = FindStringParamIndex(callee, 0);
                return p >= 0 ? [new UiParamTarget(p, "Button")] : null;
            }

            return null;
        }

        // 3. ImRaii (Dalamud.Interface.Utility.Raii.ImRaii / OtterGui.Raii.ImRaii)
        if (typeName.Equals("ImRaii", StringComparison.Ordinal) ||
            typeFullName.EndsWith(".ImRaii", StringComparison.Ordinal))
        {
            return methodName switch
            {
                "Window" or "PopupModal" => SingleStringTarget(callee, "WindowTitle"),
                "TabItem" => SingleStringTarget(callee, "TabItem"),
                "TreeNode" => SingleStringTarget(callee, "CollapsingHeader"),
                "Menu" => SingleStringTarget(callee, "MenuItem"),
                "Combo" => FirstTwoStringTargets(callee, "Combo"),
                _ => null,
            };
        }

        // 4. ImDrawListPtr.AddText
        if (typeFullName.Equals("Dalamud.Bindings.ImGui.ImDrawListPtr", StringComparison.Ordinal) ||
            typeFullName.Equals("ImGuiNET.ImDrawListPtr", StringComparison.Ordinal) ||
            typeName.Equals("ImDrawListPtr", StringComparison.Ordinal))
        {
            if (methodName.Equals("AddText", StringComparison.Ordinal))
            {
                return SingleStringTarget(callee, "Text");
            }

            return null;
        }

        // 5. ECommons ImGuiEx helper library calls
        if (typeFullName.Equals("ECommons.ImGuiMethods.ImGuiEx", StringComparison.Ordinal) ||
            typeName.Equals("ImGuiEx", StringComparison.Ordinal))
        {
            return methodName switch
            {
                "Text" or "TextWrapped" or "TextCentered" or "TextV" or "TextCopy" or "TextUnderlined" => SingleStringTarget(callee, "Text"),
                "Tooltip" or "HelpMarker" => SingleStringTarget(callee, "Tooltip"),
                "CollapsingHeader" or "Header" => SingleStringTarget(callee, "CollapsingHeader"),
                "IconButtonWithText" => SingleStringTarget(callee, "Button"),
                "Checkbox" => SingleStringTarget(callee, "Checkbox"),
                "BeginCombo" => FirstTwoStringTargets(callee, "Combo"),
                _ => null,
            };
        }

        // 6. ImGui (Dalamud.Bindings.ImGui.ImGui / ImGuiNET.ImGui)
        if (typeFullName.Equals("Dalamud.Bindings.ImGui.ImGui", StringComparison.Ordinal) ||
            typeFullName.Equals("ImGuiNET.ImGui", StringComparison.Ordinal) ||
            (typeName.Equals("ImGui", StringComparison.Ordinal) && typeFullName.Contains("ImGui", StringComparison.Ordinal)))
        {
            switch (methodName)
            {
                case "Text":
                case "TextUnformatted":
                case "TextWrapped":
                case "TextColored":
                case "TextDisabled":
                case "BulletText":
                case "ProgressBar":
                case "TableSetupColumn":
                case "TableHeader":
                    return SingleStringTarget(callee, "Text");

                case "LabelText":
                case "InputTextWithHint":
                    return FirstTwoStringTargets(callee, "Text");

                case "Button":
                case "SmallButton":
                    return SingleStringTarget(callee, "Button");

                case "Checkbox":
                case "CheckboxFlags":
                    return SingleStringTarget(callee, "Checkbox");

                case "RadioButton":
                    return SingleStringTarget(callee, "RadioButton");

                case "CollapsingHeader":
                    return SingleStringTarget(callee, "CollapsingHeader");

                case "TreeNode":
                case "TreeNodeEx":
                {
                    var p0 = FindStringParamIndex(callee, 0);
                    if (p0 < 0)
                    {
                        return null;
                    }

                    // TreeNode(strId, fmt) uses the 2nd text param as visible text
                    var p1 = FindStringParamIndex(callee, p0 + 1);
                    return [new UiParamTarget(p1 >= 0 ? p1 : p0, "CollapsingHeader")];
                }

                case "Selectable":
                    return SingleStringTarget(callee, "Selectable");

                case "BeginTabItem":
                case "TabItemButton":
                    return SingleStringTarget(callee, "TabItem");

                case "BeginMenu":
                case "MenuItem":
                    return SingleStringTarget(callee, "MenuItem");

                case "SetTooltip":
                case "SetItemTooltip":
                    return SingleStringTarget(callee, "Tooltip");

                case "Begin":
                case "BeginPopupModal":
                    return SingleStringTarget(callee, "WindowTitle");

                case "BeginCombo":
                    return FirstTwoStringTargets(callee, "Combo");

                case "Combo":
                case "ListBox":
                {
                    var list = new List<UiParamTarget>();
                    var firstStr = FindStringParamIndex(callee, 0);
                    if (firstStr >= 0)
                    {
                        list.Add(new UiParamTarget(firstStr, "Combo"));
                    }

                    for (var i = 0; i < callee.Parameters.Count; i++)
                    {
                        var pType = callee.Parameters[i].ParameterType;
                        if (pType is ArrayType at && IsUiTextType(at.ElementType))
                        {
                            list.Add(new UiParamTarget(i, "Combo", IsStringArray: true));
                        }
                        else if (i > firstStr && IsUiTextType(pType))
                        {
                            list.Add(new UiParamTarget(i, "Combo", IsNullSeparatedItems: true));
                        }
                    }

                    return list.Count > 0 ? list : null;
                }

                case "InputText":
                case "InputTextMultiline":
                case "InputInt":
                case "InputFloat":
                case "InputFloat2":
                case "InputFloat3":
                case "InputFloat4":
                case "DragInt":
                case "DragFloat":
                case "DragFloat2":
                case "DragFloat3":
                case "DragFloat4":
                case "SliderInt":
                case "SliderFloat":
                case "SliderFloat2":
                case "SliderFloat3":
                case "SliderFloat4":
                case "SliderAngle":
                case "ColorEdit3":
                case "ColorEdit4":
                case "ColorPicker3":
                case "ColorPicker4":
                    return SingleStringTarget(callee, "Text");

                default:
                    return null;
            }
        }

        return null;
    }

    private static List<UiParamTarget>? SingleStringTarget(MethodReference callee, string kind)
    {
        var idx = FindStringParamIndex(callee, 0);
        return idx >= 0 ? [new UiParamTarget(idx, kind)] : null;
    }

    private static List<UiParamTarget>? FirstTwoStringTargets(MethodReference callee, string kind)
    {
        var list = new List<UiParamTarget>(2);
        var p0 = FindStringParamIndex(callee, 0);
        if (p0 >= 0)
        {
            list.Add(new UiParamTarget(p0, kind));
            var p1 = FindStringParamIndex(callee, p0 + 1);
            if (p1 >= 0)
            {
                list.Add(new UiParamTarget(p1, kind));
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static int FindStringParamIndex(MethodReference callee, int startIndex)
    {
        for (var i = startIndex; i < callee.Parameters.Count; i++)
        {
            if (IsUiTextType(callee.Parameters[i].ParameterType))
            {
                return i;
            }
        }

        return -1;
    }

    private static void RegisterWrapperSink(ScanContext context, string methodFullName, int paramIndex, string kind)
    {
        if (!context.WrapperSinks.TryGetValue(methodFullName, out var list))
        {
            list = new List<UiParamTarget>();
            context.WrapperSinks[methodFullName] = list;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].ParamIndex == paramIndex)
            {
                return;
            }
        }

        list.Add(new UiParamTarget(paramIndex, kind));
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
        for (var i = 1; i < truncated.Count; i++)
        {
            if (truncated[i].IsSlot && truncated[i - 1].IsSlot)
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
        if (string.IsNullOrWhiteSpace(templateText) || templateText.Contains("##", StringComparison.Ordinal))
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
    {
        if (!TextRecorder.IsValidEntryKey(visible, kind))
        {
            return false;
        }

        var trimmed = visible.Trim();
        if (PrintfFormatOnlyRegex().IsMatch(trimmed))
        {
            return false;
        }

        // Reject control chars other than \n, \r, \t
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))
            {
                return false;
            }
        }

        // Reject obvious file paths or namespace/code identifiers containing "::" or "\\"
        if (trimmed.Contains("::", StringComparison.Ordinal) ||
            trimmed.Contains("\\\\", StringComparison.Ordinal))
        {
            return false;
        }

        // Reject dot-separated code identifiers like "System.String" or "MyPlugin.Config.Enabled"
        if (!trimmed.Contains(' ', StringComparison.Ordinal) &&
            trimmed.Count(static c => c == '.') >= 2 &&
            PathOrIdentifierLikeRegex().IsMatch(trimmed))
        {
            return false;
        }

        return true;
    }

    private static bool IsValidTemplateStaticContent(string staticOnly)
    {
        if (string.IsNullOrWhiteSpace(staticOnly))
        {
            return false;
        }

        if (TextRecorder.ContainsCjk(staticOnly))
        {
            return false;
        }

        if (staticOnly.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
            staticOnly.Contains("https://", StringComparison.OrdinalIgnoreCase) ||
            staticOnly.Contains(":\\", StringComparison.Ordinal))
        {
            return false;
        }

        var asciiLetters = 0;
        for (var i = 0; i < staticOnly.Length; i++)
        {
            var ch = staticOnly[i];
            if (ch is >= '\uE000' and <= '\uF8FF')
            {
                return false;
            }

            if (char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))
            {
                return false;
            }

            if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                asciiLetters++;
            }
        }

        // Must have at least 3 ASCII letters outside placeholders
        return asciiLetters >= 3;
    }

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
                stack.Add(new ArgRefValue(paramIdx, IsNumericType(pType)));
                return;
            }
        }
        else if (ilArgIndex >= 0 && ilArgIndex < method.Parameters.Count)
        {
            var pType = method.Parameters[ilArgIndex].ParameterType;
            stack.Add(new ArgRefValue(ilArgIndex, IsNumericType(pType)));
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
            stack.Add(new TemplateValue(new List<TemplatePart>(parts)));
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

    private static void PushFieldValue(FieldReference? field, ScanContext context, List<EvalValue> stack)
    {
        if (field is null)
        {
            stack.Add(EvalValue.Unknown);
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
        else if (val is ArrayValue arr && arr.IsStringArray && arr.Elements.Count > 0)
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
    }

    private static void SaveBranchTargetStack(
        Dictionary<Instruction, EvalValue[]> targetStacks,
        Instruction target,
        List<EvalValue> stack)
    {
        if (!targetStacks.TryGetValue(target, out var existing))
        {
            targetStacks[target] = stack.ToArray();
        }
        else if (existing.Length == stack.Count && stack.Count > 0)
        {
            var topIdx = stack.Count - 1;
            existing[topIdx] = MergeBranchValues(existing[topIdx], stack[topIdx]);
        }
    }

    private static EvalValue MergeBranchValues(EvalValue a, EvalValue b)
    {
        if (ReferenceEquals(a, b))
        {
            return a;
        }

        if (!IsExtractableValue(a) && !IsExtractableValue(b))
        {
            return IsNumericEvalValue(a) && IsNumericEvalValue(b) ? EvalValue.NumericUnknown : EvalValue.Unknown;
        }

        var branches = new List<EvalValue>();
        AddBranch(branches, a);
        AddBranch(branches, b);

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

    private static void AddBranch(List<EvalValue> branches, EvalValue val)
    {
        if (branches.Count >= 8)
        {
            return;
        }

        if (val is ChoiceValue cv)
        {
            for (var i = 0; i < cv.Branches.Count && branches.Count < 8; i++)
            {
                AddBranch(branches, cv.Branches[i]);
            }
            return;
        }

        if (IsExtractableValue(val))
        {
            branches.Add(val);
        }
    }

    private static bool IsExtractableValue(EvalValue val)
        => val is ConstStringValue or TemplateValue or ChoiceValue or ArrayValue;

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

    private static bool IsStringType(TypeReference? type)
        => type is not null && type.FullName.Equals("System.String", StringComparison.Ordinal);

    private static bool IsUiTextType(TypeReference? type)
    {
        if (type is null)
        {
            return false;
        }

        while (type is ByReferenceType or OptionalModifierType or RequiredModifierType)
        {
            type = ((TypeSpecification)type).ElementType;
        }

        var fullName = type.FullName;
        return fullName.Equals("System.String", StringComparison.Ordinal) ||
               fullName.Equals(ImU8StringFullName, StringComparison.Ordinal);
    }

    private static bool IsNumericType(TypeReference? type)
    {
        if (type is null)
        {
            return false;
        }

        if (type is ByReferenceType byRef)
        {
            type = byRef.ElementType;
        }

        if (type is GenericInstanceType git &&
            git.ElementType.FullName.Equals("System.Nullable`1", StringComparison.Ordinal) &&
            git.GenericArguments.Count == 1)
        {
            type = git.GenericArguments[0];
        }

        return IsNumericTypeName(type.FullName);
    }

    private static bool IsNumericTypeName(string fullName)
        => NumericTypeFullNames.Contains(fullName);

    private static bool IsNumericEvalValue(EvalValue? val)
        => val switch
        {
            UnknownValue uv => uv.IsNumeric,
            ArgRefValue av => av.IsNumeric,
            _ => false,
        };

    private static bool IsNumericFormatSpecifier(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        return NumericFormatSpecRegex().IsMatch(format.Trim());
    }
}
