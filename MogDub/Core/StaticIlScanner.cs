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
    int ScannedAssemblyCount,
    IReadOnlySet<string>? LiteralPool = null);

public static partial class StaticIlScanner
{
    private const int MaxStackDepth = 128;
    private const int MaxTemplateSlots = 6;
    private const int MaxChoiceBranches = 24;
    private const int MaxMergedBranchChoices = 64;
    private const int MaxWrapperDiscoveryIterations = 8;
    private const int MaxStringPassThroughIterations = 4;
    private const int MaxParameterizedTemplateBranches = 8;
    private const int MaxParameterizedTemplateHelpers = 4096;
    private const int MaxTupleArity = 7;
    private const int MaxReturnSummaryValuesPerMethod = 64;
    private const int MaxReturnSummaryMethods = 8192;
    private const int MaxArrayElements = 64;
    private const int MaxTemplateParts = 32;
    private const int MaxTrackedFieldsPerScan = 8192;
    private const int MaxWrapperSinksPerMethod = 16;
    private const int MaxTrackedLocalsForBranchMerge = 128;
    private const int MaxBranchTargetsPerMethod = 1024;
    private const int MaxEvalDepth = 8;

    private const string ImU8StringFullName = "Dalamud.Bindings.ImGui.ImU8String";
    private const string SeStringFullName = "Dalamud.Game.Text.SeStringHandling.SeString";
    private const string ReadOnlySeStringFullName = "Lumina.Text.ReadOnly.ReadOnlySeString";
    private const string ReadOnlySeStringSpanFullName = "Lumina.Text.ReadOnly.ReadOnlySeStringSpan";
    private const string TextPayloadFullName = "Dalamud.Game.Text.SeStringHandling.Payloads.TextPayload";
    private const string PayloadFullName = "Dalamud.Game.Text.SeStringHandling.Payload";
    private const string DalamudSeStringBuilderFullName = "Dalamud.Game.Text.SeStringHandling.SeStringBuilder";
    private const string LuminaSeStringBuilderFullName = "Lumina.Text.SeStringBuilder";
    private const string LuminaSeStringInterpolatedStringHandlerFullName = "Lumina.Text.SeStringBuilder/SeStringInterpolatedStringHandler";
    private const string SeStringExtensionsFullName = "Dalamud.Utility.SeStringExtensions";
    private const string IDtrBarEntryFullName = "Dalamud.Game.Gui.Dtr.IDtrBarEntry";
    private const string DtrBarEntryFullName = "Dalamud.Game.Gui.Dtr.DtrBarEntry";
    private const string IDtrBarFullName = "Dalamud.Plugin.Services.IDtrBar";
    private const string DtrBarFullName = "Dalamud.Game.Gui.Dtr.DtrBar";
    private const string IMenuItemFullName = "Dalamud.Game.Gui.ContextMenu.IMenuItem";
    private const string MenuItemFullName = "Dalamud.Game.Gui.ContextMenu.MenuItem";
    private const string IMenuItemClickedArgsFullName = "Dalamud.Game.Gui.ContextMenu.IMenuItemClickedArgs";
    private const string MenuItemClickedArgsFullName = "Dalamud.Game.Gui.ContextMenu.MenuItemClickedArgs";

    private static readonly HashSet<string> StringTransformMethodNames = new(StringComparer.Ordinal)
    {
        "Trim",
        "TrimStart",
        "TrimEnd",
        "Substring",
        "Replace",
        "ToUpper",
        "ToLower",
        "ToUpperInvariant",
        "ToLowerInvariant",
        "PadLeft",
        "PadRight",
        "Normalize",
        "Remove",
        "Insert",
    };

    private static readonly HashSet<string> SafeLiteralPreservingStringTransforms = new(StringComparer.Ordinal)
    {
        "Trim",
        "TrimStart",
        "TrimEnd",
        "ToUpper",
        "ToLower",
        "ToUpperInvariant",
        "ToLowerInvariant",
        "Normalize",
    };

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

    [GeneratedRegex(@"^([DFGNRdfgnr]\d*|0+(?:\.0+)?|#+(?:,#+)*(?:\.[#0]+)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericFormatSpecRegex();

    [GeneratedRegex(@"^[XxCcPp]\d*$", RegexOptions.CultureInvariant)]
    private static partial Regex NonDecimalNumericFormatSpecRegex();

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

    private sealed class FieldRefValue(string fieldFullName, bool isStringCollection, bool isFuncReturningString) : EvalValue
    {
        public string FieldFullName { get; } = fieldFullName;
        public bool IsStringCollection { get; } = isStringCollection;
        public bool IsFuncReturningString { get; } = isFuncReturningString;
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
        public readonly Dictionary<(string MethodKey, int ItemIndex), List<EvalValue>> TupleMethodReturnSummaries = new();
        public readonly HashSet<string> TupleReturnSummaryMethodKeys = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<UiParamTarget>> WrapperSinks = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<UiParamTarget>> WrapperDelegateSinks = new(StringComparer.Ordinal);
        public readonly Dictionary<(string TypeFullName, string PropName), string> PropertySetters = new();
        public readonly Dictionary<(string TypeFullName, string PropName), string> PropertyBackingFields = new();
        public readonly Dictionary<string, (string TypeFullName, string PropName)> FieldToProperty = new(StringComparer.Ordinal);
        public readonly Dictionary<string, UiFieldSink> UiModelFieldSinks = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> UiDelegateFieldSinks = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> UiDelegateTargetMethods = new(StringComparer.Ordinal);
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
        Action<string>? logWarning = null,
        bool collectLiteralPool = false)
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

            // Pre-pass 0: collect static string / string[] field initializers from .cctor / .ctor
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

            // Pre-pass 1: discover string pass-through / transform helper methods (bounded fixed-point)
            for (var iter = 0; iter < MaxStringPassThroughIterations; iter++)
            {
                var changed = false;
                for (var i = 0; i < allMethods.Count; i++)
                {
                    var m = allMethods[i];
                    if (!m.HasBody || m.IsConstructor || !IsUiTextType(m.ReturnType) || !HasStringParameter(m))
                    {
                        continue;
                    }

                    try
                    {
                        if (AnalyzeMethod(m, context, Mode.DiscoverStringPassThrough))
                        {
                            changed = true;
                        }
                    }
                    catch
                    {
                        // Isolate malformed/obfuscated method IL
                    }
                }

                if (!changed)
                {
                    break;
                }
            }

            // Pre-pass 2: collect cross-method string return value summaries (2-round bounded pass)
            for (var round = 0; round < 2; round++)
            {
                var changed = false;
                for (var i = 0; i < allMethods.Count; i++)
                {
                    var m = allMethods[i];
                    if (!m.HasBody || m.IsConstructor || (!IsUiTextType(m.ReturnType) && !IsValueTupleWithUiText(m.ReturnType)))
                    {
                        continue;
                    }

                    var methodKey = GetCanonicalMethodKey(m);
                    if (context.StringPassThroughParams.ContainsKey(methodKey) ||
                        context.ParameterizedTemplateHelpers.ContainsKey(methodKey))
                    {
                        continue;
                    }

                    try
                    {
                        if (AnalyzeMethod(m, context, Mode.CollectReturnSummaries))
                        {
                            changed = true;
                        }
                    }
                    catch
                    {
                        // Isolate malformed/obfuscated method IL
                    }
                }

                if (!changed)
                {
                    break;
                }
            }

            // Pass 1: discover multi-layer UI wrappers + UI data model fields/properties/ctors/delegates (fixed-point)
            for (var iter = 0; iter < MaxWrapperDiscoveryIterations; iter++)
            {
                var changed = false;
                for (var i = 0; i < allMethods.Count; i++)
                {
                    var m = allMethods[i];
                    if (!m.HasBody)
                    {
                        continue;
                    }

                    try
                    {
                        if (AnalyzeMethod(m, context, Mode.DiscoverWrappers))
                        {
                            changed = true;
                        }
                    }
                    catch
                    {
                        // Isolate malformed/obfuscated method IL
                    }
                }

                if (!changed)
                {
                    break;
                }
            }

            // Pass 2: extract UI strings & templates from direct UI call sites, multi-layer wrappers & UI models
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

            // Post-pass: extract return summaries for Func<..., string> delegate target methods flowing to UI sinks
            foreach (var (targetMethodKey, kind) in context.UiDelegateTargetMethods)
            {
                if (context.MethodReturnSummaries.TryGetValue(targetMethodKey, out var summaryValues))
                {
                    for (var i = 0; i < summaryValues.Count; i++)
                    {
                        ExtractUiValue(summaryValues[i], kind, context);
                    }
                }
            }

            HashSet<string>? literalPool = null;
            if (collectLiteralPool)
            {
                literalPool = CollectAssemblyLiteralPool(loadedAssemblies, allMethods);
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
                loadedAssemblies.Count,
                literalPool);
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

                if (type.HasProperties)
                {
                    IndexTypeProperties(type, context);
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

    private static void IndexTypeProperties(TypeDefinition type, ScanContext context)
    {
        if (context.PropertySetters.Count >= MaxTrackedFieldsPerScan &&
            context.PropertyBackingFields.Count >= MaxTrackedFieldsPerScan)
        {
            return;
        }

        var typeFullName = type.FullName;
        for (var i = 0; i < type.Properties.Count; i++)
        {
            var prop = type.Properties[i];
            var propType = prop.PropertyType;
            if (!IsUiTextType(propType) &&
                !IsUiTextCollectionType(propType) &&
                !IsFuncReturningUiText(propType) &&
                !IsValueTupleCollectionType(propType))
            {
                continue;
            }

            var propKey = (typeFullName, prop.Name);
            if (prop.SetMethod is not null && context.PropertySetters.Count < MaxTrackedFieldsPerScan)
            {
                context.PropertySetters[propKey] = GetCanonicalMethodKey(prop.SetMethod);
            }

            if (prop.GetMethod is not null &&
                prop.GetMethod.HasBody &&
                context.PropertyBackingFields.Count < MaxTrackedFieldsPerScan)
            {
                var getterIns = prop.GetMethod.Body.Instructions;
                if (getterIns.Count <= 16)
                {
                    FieldReference? backingField = null;
                    for (var k = 0; k < getterIns.Count; k++)
                    {
                        var opCode = getterIns[k].OpCode.Code;
                        if (opCode is Code.Ldfld or Code.Ldsfld && getterIns[k].Operand is FieldReference fr)
                        {
                            if (IsUiTextType(fr.FieldType) ||
                                IsUiTextCollectionType(fr.FieldType) ||
                                IsFuncReturningUiText(fr.FieldType) ||
                                IsValueTupleCollectionType(fr.FieldType))
                            {
                                backingField = fr;
                                break;
                            }
                        }
                    }

                    if (backingField is not null)
                    {
                        context.PropertyBackingFields[propKey] = backingField.FullName;
                        if (context.FieldToProperty.Count < MaxTrackedFieldsPerScan)
                        {
                            context.FieldToProperty[backingField.FullName] = propKey;
                        }
                    }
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
            var pType = method.Parameters[i].ParameterType;
            if (IsUiTextType(pType) || IsUiTextCollectionType(pType))
            {
                return true;
            }
        }

        return false;
    }

    private enum Mode
    {
        CollectFields = 0,
        DiscoverStringPassThrough = 1,
        CollectReturnSummaries = 2,
        DiscoverWrappers = 3,
        ExtractUiText = 4,
    }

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
                        var topIdx = stack.Count - 1;
                        stack[topIdx] = MergeBranchValues(stack[topIdx], savedState.Stack[topIdx]);
                    }

                    MergeLocalsInPlace(locals, savedState.Locals);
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
                        stack.Add(summary.Count == 1 ? summary[0] : new ChoiceValue(summary));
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
                    stack.Add(summaryValues.Count == 1 ? summaryValues[0] : new ChoiceValue(summaryValues));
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
                    }
                }

                if (!handledInline)
                {
                    parts.Add(new TemplatePart(IsSlot: true, string.Empty, IsNumeric: isNumeric, ArgParamIndex: argParamIdx, IsFromStringCollection: isFromColl, CaseTransform: argCase, TupleItemIndex: tupleItemIdx));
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

    private static List<UiParamTarget>? ResolveUiTargets(
        MethodReference callee,
        string calleeKey,
        bool isNewObj,
        ScanContext context)
    {
        // Check discovered custom wrapper sinks first (works for both methods and constructors/records)
        if (context.WrapperSinks.TryGetValue(calleeKey, out var wrapperTargets))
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

        // 1b. Dalamud native DTR Bar (IDtrBarEntry / DtrBarEntry / IDtrBar)
        if (typeFullName.Equals(IDtrBarEntryFullName, StringComparison.Ordinal) ||
            typeFullName.Equals(DtrBarEntryFullName, StringComparison.Ordinal) ||
            typeName.Equals("IDtrBarEntry", StringComparison.Ordinal) ||
            typeName.Equals("DtrBarEntry", StringComparison.Ordinal))
        {
            if (methodName.Equals("set_Tooltip", StringComparison.Ordinal))
            {
                return SingleStringTarget(callee, "DtrTooltip");
            }

            if (methodName.Equals("set_Text", StringComparison.Ordinal))
            {
                return SingleStringTarget(callee, "DtrText");
            }

            return null;
        }

        if (typeFullName.Equals(IDtrBarFullName, StringComparison.Ordinal) ||
            typeFullName.Equals(DtrBarFullName, StringComparison.Ordinal) ||
            typeName.Equals("IDtrBar", StringComparison.Ordinal))
        {
            // Only scan the 2nd parameter (SeString? text, index 1); NEVER scan index 0 (string title key)
            if (methodName.Equals("Get", StringComparison.Ordinal) &&
                callee.Parameters.Count >= 2 &&
                IsSeStringType(callee.Parameters[1].ParameterType))
            {
                return [new UiParamTarget(1, "DtrText")];
            }

            return null;
        }

        // 1c. Dalamud native ContextMenu (IMenuItem / MenuItem / IMenuItemClickedArgs)
        if (typeFullName.Equals(IMenuItemFullName, StringComparison.Ordinal) ||
            typeFullName.Equals(MenuItemFullName, StringComparison.Ordinal) ||
            typeName.Equals("IMenuItem", StringComparison.Ordinal) ||
            typeName.Equals("MenuItem", StringComparison.Ordinal))
        {
            if (methodName.Equals("set_Name", StringComparison.Ordinal))
            {
                return SingleStringTarget(callee, "ContextMenu");
            }

            return null;
        }

        if (typeFullName.Equals(IMenuItemClickedArgsFullName, StringComparison.Ordinal) ||
            typeFullName.Equals(MenuItemClickedArgsFullName, StringComparison.Ordinal) ||
            typeName.Equals("IMenuItemClickedArgs", StringComparison.Ordinal) ||
            typeName.Equals("MenuItemClickedArgs", StringComparison.Ordinal))
        {
            if (methodName.Equals("OpenSubmenu", StringComparison.Ordinal) &&
                callee.Parameters.Count >= 1 &&
                IsSeStringType(callee.Parameters[0].ParameterType))
            {
                return [new UiParamTarget(0, "ContextMenu")];
            }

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
                if (!fr.IsFuncReturningString)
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

        if (context.UiDelegateFieldSinks.TryGetValue(field.FullName, out var delegateKind))
        {
            RecordDelegateTargetsFromValue(val, delegateKind, context);
        }
    }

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
        if (IsValueTupleWithUiText(method.ReturnType))
        {
            return RecordTupleReturnSummary(key, retVal, context, depth: 0);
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

    private static bool AreEquivalentTemplates(TemplateValue a, TemplateValue b)
    {
        if (a.Parts.Count != b.Parts.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Parts.Count; i++)
        {
            var pa = a.Parts[i];
            var pb = b.Parts[i];
            if (pa.IsSlot != pb.IsSlot ||
                pa.IsNumeric != pb.IsNumeric ||
                pa.ArgParamIndex != pb.ArgParamIndex ||
                pa.CaseTransform != pb.CaseTransform ||
                pa.TupleItemIndex != pb.TupleItemIndex ||
                !string.Equals(pa.Literal, pb.Literal, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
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
        if (string.IsNullOrWhiteSpace(templateText) ||
            templateText.Contains("##", StringComparison.Ordinal) ||
            IsSlashAssetPathOrInternalKey(templateText) ||
            HasUnmatchedClosingParen(templateText))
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

        if (IsSlashAssetPathOrInternalKey(trimmed) || HasUnmatchedClosingParen(trimmed))
        {
            return false;
        }

        return true;
    }

    private static bool IsSlashAssetPathOrInternalKey(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Contains(' ', StringComparison.Ordinal) || !text.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        // Game asset paths (e.g. chara/human/c{0:num}/animation/...pap)
        if (text.StartsWith("chara/", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("vfx/", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Whitespace-free all-lowercase slash-separated internal keys (e.g. "classic/black", "retract/{0}/classic")
        // Preserve mixed/uppercase UI labels like "On/Off", "SFW/NSFW", "L/R"
        var hasLower = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is >= 'A' and <= 'Z')
            {
                return false;
            }

            if (ch is >= 'a' and <= 'z')
            {
                hasLower = true;
            }
            else if (ch is not ('/' or '_' or '-' or '.' or '{' or '}' or ':' or '#' or (>= '0' and <= '9')))
            {
                return false;
            }
        }

        return hasLower;
    }

    private static bool HasUnmatchedClosingParen(string text)
    {
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }
                else
                {
                    // Allow numbered/lettered list markers at start like "1) Foo" or "a) Bar"
                    if (i is 1 or 2 &&
                        text[..i].All(static c => char.IsAsciiLetterOrDigit(c)))
                    {
                        continue;
                    }

                    return true;
                }
            }
        }

        return false;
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
                var topIdx = stack.Count - 1;
                existing.Stack[topIdx] = CloneForBranchState(MergeBranchValues(existing.Stack[topIdx], stack[topIdx]));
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
            locals[i] = CloneForBranchState(savedLocals[i]);
        }
    }

    private static void MergeLocalsInPlace(EvalValue[] locals, EvalValue[] savedLocals)
    {
        var mergeLen = Math.Min(locals.Length, savedLocals.Length);
        for (var i = 0; i < mergeLen; i++)
        {
            locals[i] = MergeBranchValues(locals[i], savedLocals[i]);
        }
    }

    private static EvalValue CloneForBranchState(EvalValue value)
        => value is SeStringBuilderValue sbv
            ? new SeStringBuilderValue(new List<TemplatePart>(sbv.Parts))
            : value;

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
            (FieldRefValue fa, FieldRefValue fb) => string.Equals(fa.FieldFullName, fb.FieldFullName, StringComparison.Ordinal),
            (PropGetterRefValue pa, PropGetterRefValue pb) => string.Equals(pa.DeclaringTypeFullName, pb.DeclaringTypeFullName, StringComparison.Ordinal) &&
                                                              string.Equals(pa.PropertyName, pb.PropertyName, StringComparison.Ordinal),
            (DelegateTargetValue da, DelegateTargetValue db) => string.Equals(da.TargetMethodFullName, db.TargetMethodFullName, StringComparison.Ordinal),
            (TupleArrayFieldRefValue ta, TupleArrayFieldRefValue tb) => string.Equals(ta.FieldFullName, tb.FieldFullName, StringComparison.Ordinal),
            (TupleArrayElemRefValue ea, TupleArrayElemRefValue eb) => string.Equals(ea.FieldFullName, eb.FieldFullName, StringComparison.Ordinal),
            (TupleArgElemRefValue ea, TupleArgElemRefValue eb) => ea.ParamIndex == eb.ParamIndex,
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
               fullName.Equals(ImU8StringFullName, StringComparison.Ordinal) ||
               fullName.Equals(SeStringFullName, StringComparison.Ordinal) ||
               fullName.Equals(ReadOnlySeStringFullName, StringComparison.Ordinal);
    }

    private static TypeReference? UnwrapTypeModifiers(TypeReference? type)
    {
        while (type is ByReferenceType or OptionalModifierType or RequiredModifierType)
        {
            type = ((TypeSpecification)type).ElementType;
        }

        return type;
    }

    private static bool IsSeStringType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is null)
        {
            return false;
        }

        var fullName = type.FullName;
        return fullName.Equals(SeStringFullName, StringComparison.Ordinal) ||
               fullName.Equals(ReadOnlySeStringFullName, StringComparison.Ordinal);
    }

    private static bool IsReadOnlySeStringSpanType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        return type is not null && type.FullName.Equals(ReadOnlySeStringSpanFullName, StringComparison.Ordinal);
    }

    private static bool IsSeStringBuilderTypeName(string fullName)
        => fullName.Equals(DalamudSeStringBuilderFullName, StringComparison.Ordinal) ||
           fullName.Equals(LuminaSeStringBuilderFullName, StringComparison.Ordinal);

    private static bool IsSeStringBuilderType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        return type is not null && IsSeStringBuilderTypeName(type.FullName);
    }

    private static bool IsSeStringInterpolatedStringHandlerTypeName(string fullName)
        => fullName.Equals(LuminaSeStringInterpolatedStringHandlerFullName, StringComparison.Ordinal) ||
           fullName.EndsWith("/SeStringInterpolatedStringHandler", StringComparison.Ordinal) ||
           fullName.EndsWith("+SeStringInterpolatedStringHandler", StringComparison.Ordinal);

    private static bool IsSeStringInterpolatedStringHandlerType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        return type is not null && IsSeStringInterpolatedStringHandlerTypeName(type.FullName);
    }

    private static bool IsPayloadType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is null)
        {
            return false;
        }

        var fullName = type.FullName;
        return fullName.Equals(PayloadFullName, StringComparison.Ordinal) ||
               fullName.Equals(TextPayloadFullName, StringComparison.Ordinal) ||
               fullName.StartsWith("Dalamud.Game.Text.SeStringHandling.Payloads.", StringComparison.Ordinal);
    }

    private static bool IsPayloadCollectionType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is null)
        {
            return false;
        }

        if (type is ArrayType at)
        {
            return IsPayloadType(at.ElementType);
        }

        if (type is GenericInstanceType git && git.GenericArguments.Count == 1)
        {
            return IsPayloadType(git.GenericArguments[0]);
        }

        return false;
    }

    private static bool IsCharSpanType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is GenericInstanceType git &&
            git.GenericArguments.Count == 1 &&
            git.GenericArguments[0].FullName.Equals("System.Char", StringComparison.Ordinal))
        {
            var elemName = git.ElementType.FullName;
            return elemName.Equals("System.ReadOnlySpan`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Span`1", StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsUiTextCollectionType(TypeReference? type)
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
            return IsUiTextType(at.ElementType);
        }

        if (type is GenericInstanceType git && git.GenericArguments.Count == 1 && IsUiTextType(git.GenericArguments[0]))
        {
            var elemName = git.ElementType.FullName;
            return elemName.Equals("System.ReadOnlySpan`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Span`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Collections.Generic.IReadOnlyList`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Collections.Generic.IList`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Collections.Generic.List`1", StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsSpanOrListTypeName(string declaringFullName)
        => declaringFullName.StartsWith("System.ReadOnlySpan`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Span`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IReadOnlyList`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IList`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.List`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IEnumerable`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IEnumerator`1", StringComparison.Ordinal);

    private static bool IsFuncReturningUiText(TypeReference? type)
    {
        if (type is null)
        {
            return false;
        }

        while (type is ByReferenceType or OptionalModifierType or RequiredModifierType)
        {
            type = ((TypeSpecification)type).ElementType;
        }

        if (type is not GenericInstanceType git || git.GenericArguments.Count == 0)
        {
            return false;
        }

        return git.ElementType.FullName.StartsWith("System.Func`", StringComparison.Ordinal) &&
               IsUiTextType(git.GenericArguments[^1]);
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

    private static bool IsNonDecimalNumericFormatSpecifier(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        return NonDecimalNumericFormatSpecRegex().IsMatch(format.Trim());
    }

    private static HashSet<string> CollectAssemblyLiteralPool(
        List<AssemblyDefinition> assemblies,
        List<MethodDefinition> allMethods)
    {
        var pool = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < assemblies.Count; i++)
        {
            try
            {
                CollectTypeConstants(assemblies[i].MainModule.Types, pool);
            }
            catch
            {
                // Ignore malformed types
            }
        }

        for (var i = 0; i < allMethods.Count; i++)
        {
            var m = allMethods[i];
            if (!m.HasBody)
            {
                continue;
            }

            try
            {
                var instructions = m.Body.Instructions;
                for (var j = 0; j < instructions.Count; j++)
                {
                    if (instructions[j].OpCode == OpCodes.Ldstr &&
                        instructions[j].Operand is string str &&
                        !string.IsNullOrWhiteSpace(str))
                    {
                        AddLiteralVariantsToPool(pool, str);
                    }
                }
            }
            catch
            {
                // Ignore malformed method bodies
            }
        }

        return pool;
    }

    private static void CollectTypeConstants(Mono.Collections.Generic.Collection<TypeDefinition> types, HashSet<string> pool)
    {
        for (var i = 0; i < types.Count; i++)
        {
            var type = types[i];
            if (type.HasFields)
            {
                for (var f = 0; f < type.Fields.Count; f++)
                {
                    var field = type.Fields[f];
                    if (field.HasConstant && field.Constant is string str && !string.IsNullOrWhiteSpace(str))
                    {
                        AddLiteralVariantsToPool(pool, str);
                    }
                }
            }

            if (type.HasNestedTypes)
            {
                CollectTypeConstants(type.NestedTypes, pool);
            }
        }
    }

    private static void AddLiteralVariantsToPool(HashSet<string> pool, string raw)
    {
        pool.Add(raw);

        if (ImGuiIdHelper.SplitVisibleAndId(raw, out var visible, out _) &&
            !string.Equals(visible, raw, StringComparison.Ordinal))
        {
            pool.Add(visible);
        }

        var source = !string.IsNullOrEmpty(visible) ? visible : raw;
        if (source.IndexOf('\n') >= 0)
        {
            var lines = source.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (!string.IsNullOrWhiteSpace(line))
                {
                    pool.Add(line);
                }
            }
        }
    }
}
