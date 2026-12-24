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
