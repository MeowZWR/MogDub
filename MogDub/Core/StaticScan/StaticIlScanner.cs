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
    private const int MaxTemplateSlots = TranslationTextPolicy.MaxTemplateSlots;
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
                    if (!m.HasBody || m.IsConstructor || (!IsUiTextType(m.ReturnType) && !IsValueTupleWithUiText(m.ReturnType) && !IsValueTupleCollectionWithUiText(m.ReturnType)))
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
                    context.SkippedMethodCount++;
                }
            }

            if (context.SkippedMethodCount > 0)
            {
                logWarning?.Invoke($"[MogDub] 静态扫描 {internalName} 时跳过了 {context.SkippedMethodCount} 个无法解析或已混淆的方法。");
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

    public static IReadOnlySet<string>? CollectPluginLiteralPool(
        string internalName,
        string mainAssemblyPath,
        Action<string>? logWarning = null)
    {
        if (string.IsNullOrWhiteSpace(mainAssemblyPath) || !File.Exists(mainAssemblyPath))
        {
            return null;
        }

        var mainDir = Path.GetDirectoryName(mainAssemblyPath);
        using var resolver = new NonLockingAssemblyResolver(mainDir);
        var loadedAssemblies = new List<AssemblyDefinition>();
        try
        {
            var mainAssembly = ReadAssemblyWithoutLock(mainAssemblyPath, resolver);
            resolver.RegisterPreloaded(mainAssembly);
            loadedAssemblies.Add(mainAssembly);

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
                        logWarning?.Invoke($"[MogDub] 字面量池扫描跳过子程序集 {Path.GetFileName(fullCandidate)}：{ex.Message}");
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
                    logWarning?.Invoke($"[MogDub] 字面量池扫描遍历程序集 {asm.Name.Name} 类型时出现异常：{ex.Message}");
                }
            }

            return CollectAssemblyLiteralPool(loadedAssemblies, allMethods);
        }
        catch (Exception ex)
        {
            logWarning?.Invoke($"[MogDub] 字面量池扫描 {internalName} 失败：{ex.Message}");
            return null;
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
}
