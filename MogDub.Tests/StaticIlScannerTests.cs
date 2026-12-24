using System;
using System.IO;
using System.Linq;
using MogDub.Core;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MogDub.Tests;

internal static class StaticIlScannerTests
{
    private static string BuildFixtureDll(Action<ModuleDefinition, TypeDefinition> buildTypes)
    {
        var dir = Path.Combine(Path.GetTempPath(), "MogDubIlTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var dllPath = Path.Combine(dir, "SampleFixturePlugin.dll");

        using var asm = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("SampleFixturePlugin", new Version(1, 0, 0, 0)),
            "SampleFixturePlugin",
            ModuleKind.Dll);

        var module = asm.MainModule;
        var rootType = new TypeDefinition(
            "SampleFixturePlugin",
            "SampleUi",
            TypeAttributes.Public | TypeAttributes.Class,
            module.TypeSystem.Object);
        module.Types.Add(rootType);

        buildTypes(module, rootType);
        asm.Write(dllPath);
        return dllPath;
    }

    private static MethodReference MakeExternalStaticMethod(
        ModuleDefinition module,
        string ns,
        string typeName,
        string methodName,
        TypeReference returnType,
        params TypeReference[] paramTypes)
    {
        var extType = new TypeReference(ns, typeName, module, module.TypeSystem.CoreLibrary);
        var method = new MethodReference(methodName, returnType, extType) { HasThis = false };
        for (var i = 0; i < paramTypes.Length; i++)
        {
            method.Parameters.Add(new ParameterDefinition(paramTypes[i]));
        }

        return method;
    }

    [TestFact]
    public static void ScanPlugin_ExtractsDirectCallsWrappersTemplatesAndLiteralPool()
    {
        var dllPath = BuildFixtureDll((module, rootType) =>
        {
            var strType = module.TypeSystem.String;
            var intType = module.TypeSystem.Int32;
            var boolType = module.TypeSystem.Boolean;
            var voidType = module.TypeSystem.Void;
            var objType = module.TypeSystem.Object;

            var imGuiText = MakeExternalStaticMethod(module, "Dalamud.Bindings.ImGui", "ImGui", "Text", voidType, strType);
            var imGuiButton = MakeExternalStaticMethod(module, "Dalamud.Bindings.ImGui", "ImGui", "Button", boolType, strType);
            var strFormat = MakeExternalStaticMethod(module, "System", "String", "Format", strType, strType, objType);
            var strConcat2 = MakeExternalStaticMethod(module, "System", "String", "Concat", strType, strType, strType);
            var strToUpper = new MethodReference("ToUpper", strType, strType) { HasThis = true };

            // Wrapper method: void DrawUpperButton(string label) => ImGui.Button(label.ToUpper());
            var wrapper = new MethodDefinition("DrawUpperButton", MethodAttributes.Public | MethodAttributes.Static, voidType);
            wrapper.Parameters.Add(new ParameterDefinition("label", ParameterAttributes.None, strType));
            var wIl = wrapper.Body.GetILProcessor();
            wIl.Append(wIl.Create(OpCodes.Ldarg_0));
            wIl.Append(wIl.Create(OpCodes.Callvirt, strToUpper));
            wIl.Append(wIl.Create(OpCodes.Call, imGuiButton));
            wIl.Append(wIl.Create(OpCodes.Pop));
            wIl.Append(wIl.Create(OpCodes.Ret));
            rootType.Methods.Add(wrapper);

            // Draw method: calls ImGui.Text, ImGui.Button with ##id, wrapper, string.Format template, string.Concat template
            var draw = new MethodDefinition("Draw", MethodAttributes.Public | MethodAttributes.Static, voidType);
            draw.Parameters.Add(new ParameterDefinition("count", ParameterAttributes.None, intType));
            draw.Parameters.Add(new ParameterDefinition("targetName", ParameterAttributes.None, strType));
            var il = draw.Body.GetILProcessor();

            // ImGui.Text("General Settings")
            il.Append(il.Create(OpCodes.Ldstr, "General Settings"));
            il.Append(il.Create(OpCodes.Call, imGuiText));

            // ImGui.Button("Reset Defaults##reset_btn")
            il.Append(il.Create(OpCodes.Ldstr, "Reset Defaults##reset_btn"));
            il.Append(il.Create(OpCodes.Call, imGuiButton));
            il.Append(il.Create(OpCodes.Pop));

            // DrawUpperButton("Confirm Action") -> transformed to "CONFIRM ACTION"
            il.Append(il.Create(OpCodes.Ldstr, "Confirm Action"));
            il.Append(il.Create(OpCodes.Call, wrapper));

            // ImGui.Text(string.Format("Active entries: {0}", (object)count))
            il.Append(il.Create(OpCodes.Ldstr, "Active entries: {0}"));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Box, intType));
            il.Append(il.Create(OpCodes.Call, strFormat));
            il.Append(il.Create(OpCodes.Call, imGuiText));

            // ImGui.Text("Selected target: " + targetName)
            il.Append(il.Create(OpCodes.Ldstr, "Selected target: "));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Call, strConcat2));
            il.Append(il.Create(OpCodes.Call, imGuiText));

            // Literal braces in template literal must be rejected by unified TranslationTextPolicy
            il.Append(il.Create(OpCodes.Ldstr, "Literal {brace} prefix: "));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Call, strConcat2));
            il.Append(il.Create(OpCodes.Call, imGuiText));

            il.Append(il.Create(OpCodes.Ret));
            rootType.Methods.Add(draw);
        });

        try
        {
            var result = StaticIlScanner.ScanPlugin("SampleFixturePlugin", dllPath, collectLiteralPool: true);
            Assert.True(result.Success, result.Message);
            Assert.True(result.Entries.ContainsKey("General Settings"), "Missing 'General Settings'");
            Assert.True(result.Entries.ContainsKey("Reset Defaults"), "Missing 'Reset Defaults'");
            Assert.True(result.Entries.ContainsKey("CONFIRM ACTION"), "Missing uppercased wrapper string 'CONFIRM ACTION'");

            Assert.True(
                result.Patterns.Any(p => p.IsTemplate && p.Template == "Active entries: {0:num}"),
                "Missing numeric format template 'Active entries: {0:num}'");
            Assert.True(
                result.Patterns.Any(p => p.IsTemplate && p.Template == "Selected target: {0}"),
                "Missing concat template 'Selected target: {0}'");
            Assert.False(
                result.Patterns.Any(p => (p.Template ?? string.Empty).Contains("{brace}", StringComparison.Ordinal)),
                "Corrupted template with literal '{brace}' should be rejected");

            Assert.NotNull(result.LiteralPool);
            Assert.True(result.LiteralPool!.Contains("Reset Defaults"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dllPath)!, recursive: true);
        }
    }

    [TestFact]
    public static void ScanPlugin_MergesMultiArgBranchStacksAndFormatModelRefs()
    {
        var dllPath = BuildFixtureDll((module, rootType) =>
        {
            var strType = module.TypeSystem.String;
            var boolType = module.TypeSystem.Boolean;
            var voidType = module.TypeSystem.Void;
            var objType = module.TypeSystem.Object;

            var imGuiText = MakeExternalStaticMethod(module, "Dalamud.Bindings.ImGui", "ImGui", "Text", voidType, strType);
            var imGuiBeginCombo = MakeExternalStaticMethod(module, "Dalamud.Bindings.ImGui", "ImGui", "BeginCombo", boolType, strType, strType);
            var strFormat = MakeExternalStaticMethod(module, "System", "String", "Format", strType, strType, objType);

            // Model field written by initializer and read inside string.Format("Mode: {0}", this.Label)
            var labelField = new FieldDefinition("Label", FieldAttributes.Public, strType);
            rootType.Fields.Add(labelField);

            var writer = new MethodDefinition("WriteField", MethodAttributes.Public, voidType);
            var wIl = writer.Body.GetILProcessor();
            wIl.Append(wIl.Create(OpCodes.Ldarg_0));
            wIl.Append(wIl.Create(OpCodes.Ldstr, "Combat Mode"));
            wIl.Append(wIl.Create(OpCodes.Stfld, labelField));
            wIl.Append(wIl.Create(OpCodes.Ret));
            rootType.Methods.Add(writer);

            // Multi-arg branch merge:
            //   ImGui.BeginCombo(condA ? "Primary Combo" : "Secondary Combo", condB ? "Preview One" : "Preview Two")
            // Plus string.Format("Active Mode: {0}", this.Label)
            var draw = new MethodDefinition("DrawBranches", MethodAttributes.Public, voidType);
            draw.Parameters.Add(new ParameterDefinition("condA", ParameterAttributes.None, boolType));
            draw.Parameters.Add(new ParameterDefinition("condB", ParameterAttributes.None, boolType));
            var il = draw.Body.GetILProcessor();

            var labelFalseA = il.Create(OpCodes.Ldstr, "Secondary Combo");
            var labelJoinA = il.Create(OpCodes.Ldarg_2);
            var labelFalseB = il.Create(OpCodes.Ldstr, "Preview Two");
            var labelJoinB = il.Create(OpCodes.Call, imGuiBeginCombo);

            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Brfalse, labelFalseA));
            il.Append(il.Create(OpCodes.Ldstr, "Primary Combo"));
            il.Append(il.Create(OpCodes.Br, labelJoinA));
            il.Append(labelFalseA);
            il.Append(labelJoinA);
            il.Append(il.Create(OpCodes.Brfalse, labelFalseB));
            il.Append(il.Create(OpCodes.Ldstr, "Preview One"));
            il.Append(il.Create(OpCodes.Br, labelJoinB));
            il.Append(labelFalseB);
            il.Append(labelJoinB);
            il.Append(il.Create(OpCodes.Pop));

            // ImGui.Text(string.Format("Active Mode: {0}", this.Label))
            il.Append(il.Create(OpCodes.Ldstr, "Active Mode: {0}"));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, labelField));
            il.Append(il.Create(OpCodes.Call, strFormat));
            il.Append(il.Create(OpCodes.Call, imGuiText));

            il.Append(il.Create(OpCodes.Ret));
            rootType.Methods.Add(draw);
        });

        try
        {
            var result = StaticIlScanner.ScanPlugin("SampleFixturePlugin", dllPath);
            Assert.True(result.Success, result.Message);
            Assert.True(result.Entries.ContainsKey("Primary Combo"), "Missing 'Primary Combo'");
            Assert.True(result.Entries.ContainsKey("Secondary Combo"), "Missing 'Secondary Combo'");
            Assert.True(result.Entries.ContainsKey("Preview One"), "Missing 'Preview One'");
            Assert.True(result.Entries.ContainsKey("Preview Two"), "Missing 'Preview Two'");
            Assert.True(result.Entries.ContainsKey("Combat Mode"), "ModelRef through string.Format should discover field sink 'Combat Mode'");
            Assert.True(
                result.Patterns.Any(p => p.IsTemplate && p.Template == "Active Mode: {0}"),
                "Missing format template 'Active Mode: {0}'");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dllPath)!, recursive: true);
        }
    }
}
