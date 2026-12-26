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

    [TestFact]
    public static void ScanPlugin_PropagatesWrapperSinkThroughStringSplit()
    {
        var dllPath = BuildFixtureDll((module, rootType) =>
        {
            var strType = module.TypeSystem.String;
            var intType = module.TypeSystem.Int32;
            var voidType = module.TypeSystem.Void;
            var strArrType = new ArrayType(strType);

            var imGuiText = MakeExternalStaticMethod(module, "Dalamud.Bindings.ImGui", "ImGui", "Text", voidType, strType);
            var strSplit = new MethodReference("Split", strArrType, strType) { HasThis = true };
            strSplit.Parameters.Add(new ParameterDefinition(strType));
            strSplit.Parameters.Add(new ParameterDefinition(intType));

            // Wrapper: void DrawEntry(string label) => ImGui.Text(label.Split("##", 0)[0]);
            var entry = new MethodDefinition("DrawEntry", MethodAttributes.Public | MethodAttributes.Static, voidType);
            entry.Parameters.Add(new ParameterDefinition("label", ParameterAttributes.None, strType));
            var eIl = entry.Body.GetILProcessor();
            eIl.Append(eIl.Create(OpCodes.Ldarg_0));
            eIl.Append(eIl.Create(OpCodes.Ldstr, "##"));
            eIl.Append(eIl.Create(OpCodes.Ldc_I4_0));
            eIl.Append(eIl.Create(OpCodes.Callvirt, strSplit));
            eIl.Append(eIl.Create(OpCodes.Ldc_I4_0));
            eIl.Append(eIl.Create(OpCodes.Ldelem_Ref));
            eIl.Append(eIl.Create(OpCodes.Call, imGuiText));
            eIl.Append(eIl.Create(OpCodes.Ret));
            rootType.Methods.Add(entry);

            var draw = new MethodDefinition("DrawSidebar", MethodAttributes.Public | MethodAttributes.Static, voidType);
            var il = draw.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldstr, "Partner animations"));
            il.Append(il.Create(OpCodes.Call, entry));
            il.Append(il.Create(OpCodes.Ldstr, "Favorites##fav_id"));
            il.Append(il.Create(OpCodes.Call, entry));
            il.Append(il.Create(OpCodes.Ret));
            rootType.Methods.Add(draw);
        });

        try
        {
            var result = StaticIlScanner.ScanPlugin("SampleFixturePlugin", dllPath);
            Assert.True(result.Success, result.Message);
            Assert.True(result.Entries.ContainsKey("Partner animations"), "Missing 'Partner animations' through string.Split wrapper");
            Assert.True(result.Entries.ContainsKey("Favorites"), "Missing 'Favorites' through string.Split wrapper");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dllPath)!, recursive: true);
        }
    }

    [TestFact]
    public static void ScanPlugin_PreservesInterpolatedHandlerPartsAcrossTernaryBranch()
    {
        var dllPath = BuildFixtureDll((module, rootType) =>
        {
            var strType = module.TypeSystem.String;
            var intType = module.TypeSystem.Int32;
            var boolType = module.TypeSystem.Boolean;
            var voidType = module.TypeSystem.Void;

            var imU8StringType = new TypeReference("Dalamud.Bindings.ImGui", "ImU8String", module, module.TypeSystem.CoreLibrary)
            {
                IsValueType = true,
            };
            var imU8Ctor = new MethodReference(".ctor", voidType, imU8StringType) { HasThis = true };
            imU8Ctor.Parameters.Add(new ParameterDefinition(intType));
            imU8Ctor.Parameters.Add(new ParameterDefinition(intType));

            var appendLiteral = new MethodReference("AppendLiteral", voidType, imU8StringType) { HasThis = true };
            appendLiteral.Parameters.Add(new ParameterDefinition(strType));

            var appendFormattedDef = new MethodReference("AppendFormatted", voidType, imU8StringType) { HasThis = true };
            var gp = new GenericParameter(appendFormattedDef);
            appendFormattedDef.GenericParameters.Add(gp);
            appendFormattedDef.Parameters.Add(new ParameterDefinition(gp));
            var appendFormattedStr = new GenericInstanceMethod(appendFormattedDef);
            appendFormattedStr.GenericArguments.Add(strType);

            var strEmptyField = new FieldReference("Empty", strType, strType);
            var imGuiTextWrapped = MakeExternalStaticMethod(module, "Dalamud.Bindings.ImGui", "ImGui", "TextWrapped", voidType, imU8StringType);

            // void DrawDps(string giver, string receiver, bool guessed)
            // {
            //     ImGui.TextWrapped($"DPS: {giver} gives, {receiver} receives{(guessed ? ", automatic" : string.Empty)}");
            // }
            var draw = new MethodDefinition("DrawDps", MethodAttributes.Public | MethodAttributes.Static, voidType);
            draw.Parameters.Add(new ParameterDefinition("giver", ParameterAttributes.None, strType));
            draw.Parameters.Add(new ParameterDefinition("receiver", ParameterAttributes.None, strType));
            draw.Parameters.Add(new ParameterDefinition("guessed", ParameterAttributes.None, boolType));
            var handlerLocal = new VariableDefinition(imU8StringType);
            draw.Body.Variables.Add(handlerLocal);

            var il = draw.Body.GetILProcessor();
            var labelTrue = il.Create(OpCodes.Ldstr, ", automatic");
            var labelJoin = il.Create(OpCodes.Call, appendFormattedStr);

            il.Append(il.Create(OpCodes.Ldc_I4, 25));
            il.Append(il.Create(OpCodes.Ldc_I4_3));
            il.Append(il.Create(OpCodes.Newobj, imU8Ctor));
            il.Append(il.Create(OpCodes.Stloc_0));

            il.Append(il.Create(OpCodes.Ldloca_S, handlerLocal));
            il.Append(il.Create(OpCodes.Ldstr, "DPS: "));
            il.Append(il.Create(OpCodes.Call, appendLiteral));

            il.Append(il.Create(OpCodes.Ldloca_S, handlerLocal));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Call, appendFormattedStr));

            il.Append(il.Create(OpCodes.Ldloca_S, handlerLocal));
            il.Append(il.Create(OpCodes.Ldstr, " gives, "));
            il.Append(il.Create(OpCodes.Call, appendLiteral));

            il.Append(il.Create(OpCodes.Ldloca_S, handlerLocal));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Call, appendFormattedStr));

            il.Append(il.Create(OpCodes.Ldloca_S, handlerLocal));
            il.Append(il.Create(OpCodes.Ldstr, " receives"));
            il.Append(il.Create(OpCodes.Call, appendLiteral));

            // Ternary inside interpolated handler: guessed ? ", automatic" : string.Empty
            il.Append(il.Create(OpCodes.Ldloca_S, handlerLocal));
            il.Append(il.Create(OpCodes.Ldarg_2));
            il.Append(il.Create(OpCodes.Brtrue_S, labelTrue));
            il.Append(il.Create(OpCodes.Ldsfld, strEmptyField));
            il.Append(il.Create(OpCodes.Br_S, labelJoin));
            il.Append(labelTrue);
            il.Append(labelJoin);

            il.Append(il.Create(OpCodes.Ldloc_0));
            il.Append(il.Create(OpCodes.Call, imGuiTextWrapped));
            il.Append(il.Create(OpCodes.Ret));
            rootType.Methods.Add(draw);
        });

        try
        {
            var result = StaticIlScanner.ScanPlugin("SampleFixturePlugin", dllPath);
            Assert.True(result.Success, result.Message);
            Assert.True(
                result.Patterns.Any(p => p.IsTemplate && p.Template == "DPS: {0} gives, {1} receives, automatic"),
                "Missing interpolated template 'DPS: {0} gives, {1} receives, automatic'");
            Assert.True(
                result.Patterns.Any(p => p.IsTemplate && p.Template == "DPS: {0} gives, {1} receives"),
                "Missing interpolated template 'DPS: {0} gives, {1} receives'");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dllPath)!, recursive: true);
        }
    }

    [TestFact]
    public static void ScanPlugin_NonExhaustiveReturnSummaryKeepsGeneralTemplateSlot()
    {
        var dllPath = BuildFixtureDll((module, rootType) =>
        {
            var strType = module.TypeSystem.String;
            var intType = module.TypeSystem.Int32;
            var voidType = module.TypeSystem.Void;
            var objType = module.TypeSystem.Object;

            var imGuiText = MakeExternalStaticMethod(module, "Dalamud.Bindings.ImGui", "ImGui", "Text", voidType, strType);
            var strFormat1 = MakeExternalStaticMethod(module, "System", "String", "Format", strType, strType, objType);
            var strFormat2 = MakeExternalStaticMethod(module, "System", "String", "Format", strType, strType, objType, objType);
            var objToString = new MethodReference("ToString", strType, objType) { HasThis = true };

            // string RoleName(object role, int index)
            // {
            //     if (role == null) return string.Format("Role {0}", index);
            //     return role.ToString(); // dynamic / unknown return branch
            // }
            var roleName = new MethodDefinition("RoleName", MethodAttributes.Public | MethodAttributes.Static, strType);
            roleName.Parameters.Add(new ParameterDefinition("role", ParameterAttributes.None, objType));
            roleName.Parameters.Add(new ParameterDefinition("index", ParameterAttributes.None, intType));
            var rIl = roleName.Body.GetILProcessor();
            var labelDynamic = rIl.Create(OpCodes.Ldarg_0);
            rIl.Append(rIl.Create(OpCodes.Ldarg_0));
            rIl.Append(rIl.Create(OpCodes.Brtrue_S, labelDynamic));
            rIl.Append(rIl.Create(OpCodes.Ldstr, "Role {0}"));
            rIl.Append(rIl.Create(OpCodes.Ldarg_1));
            rIl.Append(rIl.Create(OpCodes.Box, intType));
            rIl.Append(rIl.Create(OpCodes.Call, strFormat1));
            rIl.Append(rIl.Create(OpCodes.Ret));
            rIl.Append(labelDynamic);
            rIl.Append(rIl.Create(OpCodes.Callvirt, objToString));
            rIl.Append(rIl.Create(OpCodes.Ret));
            rootType.Methods.Add(roleName);

            var draw = new MethodDefinition("Draw", MethodAttributes.Public | MethodAttributes.Static, voidType);
            draw.Parameters.Add(new ParameterDefinition("role", ParameterAttributes.None, objType));
            draw.Parameters.Add(new ParameterDefinition("index", ParameterAttributes.None, intType));
            var il = draw.Body.GetILProcessor();

            // Direct sink: ImGui.Text(RoleName(role, index)) -> still extracts "Role {0:num}"
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Call, roleName));
            il.Append(il.Create(OpCodes.Call, imGuiText));

            // Composite template: ImGui.Text(string.Format("DPS: {0} gives, {1} receives", RoleName(role, 0), RoleName(role, 1)))
            il.Append(il.Create(OpCodes.Ldstr, "DPS: {0} gives, {1} receives"));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Call, roleName));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldc_I4_1));
            il.Append(il.Create(OpCodes.Call, roleName));
            il.Append(il.Create(OpCodes.Call, strFormat2));
            il.Append(il.Create(OpCodes.Call, imGuiText));

            il.Append(il.Create(OpCodes.Ret));
            rootType.Methods.Add(draw);
        });

        try
        {
            var result = StaticIlScanner.ScanPlugin("SampleFixturePlugin", dllPath);
            Assert.True(result.Success, result.Message);
            Assert.True(
                result.Patterns.Any(p => p.IsTemplate && p.Template == "Role {0:num}"),
                "Direct UI sink should still extract 'Role {0:num}' from non-exhaustive return summary");
            Assert.True(
                result.Patterns.Any(p => p.IsTemplate && p.Template == "DPS: {0} gives, {1} receives"),
                "Composite template should keep general slots '{0}'/'{1}' when helper has a dynamic return branch");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dllPath)!, recursive: true);
        }
    }

    [TestFact]
    public static void CollectPluginLiteralPool_ExtractsStringLiteralsAndVisibleIdVariants()
    {
        var dllPath = BuildFixtureDll((module, rootType) =>
        {
            var strType = module.TypeSystem.String;
            var voidType = module.TypeSystem.Void;

            var helper = new MethodDefinition("Helper", MethodAttributes.Public | MethodAttributes.Static, voidType);
            var il = helper.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldstr, "Giver"));
            il.Append(il.Create(OpCodes.Pop));
            il.Append(il.Create(OpCodes.Ldstr, "Receiver##role_id"));
            il.Append(il.Create(OpCodes.Pop));
            il.Append(il.Create(OpCodes.Ret));
            rootType.Methods.Add(helper);
        });

        try
        {
            var pool = StaticIlScanner.CollectPluginLiteralPool("SampleFixturePlugin", dllPath);
            Assert.NotNull(pool);
            Assert.True(pool!.Contains("Giver"), "Literal pool should contain 'Giver'");
            Assert.True(pool.Contains("Receiver"), "Literal pool should contain stripped visible variant 'Receiver'");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dllPath)!, recursive: true);
        }
    }

    [TestFact]
    public static void ScanPlugin_ExtractsSliderAndDragFormatStringsWhileSkippingPureFormats()
    {
        var dllPath = BuildFixtureDll((module, rootType) =>
        {
            var strType = module.TypeSystem.String;
            var floatType = module.TypeSystem.Single;
            var floatByRef = new ByReferenceType(floatType);
            var boolType = module.TypeSystem.Boolean;
            var voidType = module.TypeSystem.Void;

            var imGuiDragFloat = MakeExternalStaticMethod(
                module,
                "Dalamud.Bindings.ImGui",
                "ImGui",
                "DragFloat",
                boolType,
                strType,
                floatByRef,
                floatType,
                floatType,
                floatType,
                strType);

            var imGuiSliderFloat = MakeExternalStaticMethod(
                module,
                "Dalamud.Bindings.ImGui",
                "ImGui",
                "SliderFloat",
                boolType,
                strType,
                floatByRef,
                floatType,
                floatType,
                strType);

            var draw = new MethodDefinition("DrawSliders", MethodAttributes.Public | MethodAttributes.Static, voidType);
            var valLocal = new VariableDefinition(floatType);
            draw.Body.Variables.Add(valLocal);
            var il = draw.Body.GetILProcessor();

            // ImGui.DragFloat("##turn", ref val, 1f, -180f, 180f, "Turn %.1f")
            il.Append(il.Create(OpCodes.Ldstr, "##turn"));
            il.Append(il.Create(OpCodes.Ldloca_S, valLocal));
            il.Append(il.Create(OpCodes.Ldc_R4, 1f));
            il.Append(il.Create(OpCodes.Ldc_R4, -180f));
            il.Append(il.Create(OpCodes.Ldc_R4, 180f));
            il.Append(il.Create(OpCodes.Ldstr, "Turn %.1f"));
            il.Append(il.Create(OpCodes.Call, imGuiDragFloat));
            il.Append(il.Create(OpCodes.Pop));

            // ImGui.DragFloat("##lead", ref val, 0.01f, 0f, 10f, "Ahead %.3f s")
            il.Append(il.Create(OpCodes.Ldstr, "##lead"));
            il.Append(il.Create(OpCodes.Ldloca_S, valLocal));
            il.Append(il.Create(OpCodes.Ldc_R4, 0.01f));
            il.Append(il.Create(OpCodes.Ldc_R4, 0f));
            il.Append(il.Create(OpCodes.Ldc_R4, 10f));
            il.Append(il.Create(OpCodes.Ldstr, "Ahead %.3f s"));
            il.Append(il.Create(OpCodes.Call, imGuiDragFloat));
            il.Append(il.Create(OpCodes.Pop));

            // ImGui.SliderFloat("Scale", ref val, 0f, 1f, "%.3f")
            il.Append(il.Create(OpCodes.Ldstr, "Scale"));
            il.Append(il.Create(OpCodes.Ldloca_S, valLocal));
            il.Append(il.Create(OpCodes.Ldc_R4, 0f));
            il.Append(il.Create(OpCodes.Ldc_R4, 1f));
            il.Append(il.Create(OpCodes.Ldstr, "%.3f"));
            il.Append(il.Create(OpCodes.Call, imGuiSliderFloat));
            il.Append(il.Create(OpCodes.Pop));

            // ImGui.SliderFloat("Distance", ref val, 0f, 10f, "%.1f m")
            il.Append(il.Create(OpCodes.Ldstr, "Distance"));
            il.Append(il.Create(OpCodes.Ldloca_S, valLocal));
            il.Append(il.Create(OpCodes.Ldc_R4, 0f));
            il.Append(il.Create(OpCodes.Ldc_R4, 10f));
            il.Append(il.Create(OpCodes.Ldstr, "%.1f m"));
            il.Append(il.Create(OpCodes.Call, imGuiSliderFloat));
            il.Append(il.Create(OpCodes.Pop));

            il.Append(il.Create(OpCodes.Ret));
            rootType.Methods.Add(draw);
        });

        try
        {
            var result = StaticIlScanner.ScanPlugin("SampleFixturePlugin", dllPath);
            Assert.True(result.Success, result.Message);
            Assert.True(result.Entries.TryGetValue("Turn %.1f", out var turnKind), "Missing DragFloat format 'Turn %.1f'");
            Assert.Equal("PrintfFormat", turnKind);
            Assert.True(result.Entries.TryGetValue("Ahead %.3f s", out var aheadKind), "Missing DragFloat format 'Ahead %.3f s'");
            Assert.Equal("PrintfFormat", aheadKind);
            Assert.True(result.Entries.TryGetValue("Scale", out var scaleKind), "Missing SliderFloat label 'Scale'");
            Assert.Equal("Text", scaleKind);
            Assert.False(result.Entries.ContainsKey("%.3f"), "Pure printf format '%.3f' must be filtered out");
            Assert.False(result.Entries.ContainsKey("%.1f m"), "Pure unit printf format '%.1f m' must be filtered out");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dllPath)!, recursive: true);
        }
    }

    [TestFact]
    public static void ScanPlugin_TracksNullableTupleFieldAndTupleListReturnSummary()
    {
        var dllPath = BuildFixtureDll((module, rootType) =>
        {
            var strType = module.TypeSystem.String;
            var intType = module.TypeSystem.Int32;
            var boolType = module.TypeSystem.Boolean;
            var voidType = module.TypeSystem.Void;

            var imGuiText = MakeExternalStaticMethod(module, "Dalamud.Bindings.ImGui", "ImGui", "Text", voidType, strType);
            var imGuiButton = MakeExternalStaticMethod(module, "Dalamud.Bindings.ImGui", "ImGui", "Button", boolType, strType);
            var strConcat2 = MakeExternalStaticMethod(module, "System", "String", "Concat", strType, strType, strType);

            var tupleDef = new TypeReference("System", "ValueTuple`2", module, module.TypeSystem.CoreLibrary) { IsValueType = true };
            var tupleStrInt = new GenericInstanceType(tupleDef);
            tupleStrInt.GenericArguments.Add(strType);
            tupleStrInt.GenericArguments.Add(intType);

            var tupleCtor = new MethodReference(".ctor", voidType, tupleStrInt) { HasThis = true };
            tupleCtor.Parameters.Add(new ParameterDefinition(strType));
            tupleCtor.Parameters.Add(new ParameterDefinition(intType));
            var tupleItem1 = new FieldReference("Item1", strType, tupleStrInt);

            var nullableDef = new TypeReference("System", "Nullable`1", module, module.TypeSystem.CoreLibrary) { IsValueType = true };
            var nullableTuple = new GenericInstanceType(nullableDef);
            nullableTuple.GenericArguments.Add(tupleStrInt);

            var nullableCtor = new MethodReference(".ctor", voidType, nullableTuple) { HasThis = true };
            nullableCtor.Parameters.Add(new ParameterDefinition(tupleStrInt));
            var nullableGetValOrDefault = new MethodReference("GetValueOrDefault", tupleStrInt, nullableTuple) { HasThis = true };

            var listDef = new TypeReference("System.Collections.Generic", "List`1", module, module.TypeSystem.CoreLibrary);
            var listTuple = new GenericInstanceType(listDef);
            listTuple.GenericArguments.Add(tupleStrInt);

            var listCtor = new MethodReference(".ctor", voidType, listTuple) { HasThis = true };
            var listAdd = new MethodReference("Add", voidType, listTuple) { HasThis = true };
            listAdd.Parameters.Add(new ParameterDefinition(tupleStrInt));
            var listGetItem = new MethodReference("get_Item", tupleStrInt, listTuple) { HasThis = true };
            listGetItem.Parameters.Add(new ParameterDefinition(intType));

            var tipField = new FieldDefinition("bubbleTip", FieldAttributes.Private, nullableTuple);
            rootType.Fields.Add(tipField);

            // private void SetTip(string text) { this.bubbleTip = new (string, int)?((text, 1)); }
            var setTip = new MethodDefinition("SetTip", MethodAttributes.Private, voidType);
            setTip.Parameters.Add(new ParameterDefinition("text", ParameterAttributes.None, strType));
            var stIl = setTip.Body.GetILProcessor();
            stIl.Append(stIl.Create(OpCodes.Ldarg_0));
            stIl.Append(stIl.Create(OpCodes.Ldarg_1));
            stIl.Append(stIl.Create(OpCodes.Ldc_I4_1));
            stIl.Append(stIl.Create(OpCodes.Newobj, tupleCtor));
            stIl.Append(stIl.Create(OpCodes.Newobj, nullableCtor));
            stIl.Append(stIl.Create(OpCodes.Stfld, tipField));
            stIl.Append(stIl.Create(OpCodes.Ret));
            rootType.Methods.Add(setTip);

            // private List<(string, int)> BuildActions(string playerName)
            var buildActions = new MethodDefinition("BuildActions", MethodAttributes.Private, listTuple);
            buildActions.Parameters.Add(new ParameterDefinition("playerName", ParameterAttributes.None, strType));
            var listLocal = new VariableDefinition(listTuple);
            buildActions.Body.Variables.Add(listLocal);
            var baIl = buildActions.Body.GetILProcessor();
            baIl.Append(baIl.Create(OpCodes.Newobj, listCtor));
            baIl.Append(baIl.Create(OpCodes.Stloc, listLocal));
            baIl.Append(baIl.Create(OpCodes.Ldloc, listLocal));
            baIl.Append(baIl.Create(OpCodes.Ldstr, "Pour for "));
            baIl.Append(baIl.Create(OpCodes.Ldarg_1));
            baIl.Append(baIl.Create(OpCodes.Call, strConcat2));
            baIl.Append(baIl.Create(OpCodes.Ldc_I4_1));
            baIl.Append(baIl.Create(OpCodes.Newobj, tupleCtor));
            baIl.Append(baIl.Create(OpCodes.Callvirt, listAdd));
            baIl.Append(baIl.Create(OpCodes.Ldloc, listLocal));
            baIl.Append(baIl.Create(OpCodes.Ret));
            rootType.Methods.Add(buildActions);

            // public void Draw(string playerName)
            var draw = new MethodDefinition("Draw", MethodAttributes.Public, voidType);
            draw.Parameters.Add(new ParameterDefinition("playerName", ParameterAttributes.None, strType));
            var tipLocal = new VariableDefinition(nullableTuple);
            var tupLocal = new VariableDefinition(tupleStrInt);
            draw.Body.Variables.Add(tipLocal);
            draw.Body.Variables.Add(tupLocal);
            var dIl = draw.Body.GetILProcessor();

            // SetTip("Give to " + playerName)
            dIl.Append(dIl.Create(OpCodes.Ldarg_0));
            dIl.Append(dIl.Create(OpCodes.Ldstr, "Give to "));
            dIl.Append(dIl.Create(OpCodes.Ldarg_1));
            dIl.Append(dIl.Create(OpCodes.Call, strConcat2));
            dIl.Append(dIl.Create(OpCodes.Call, setTip));

            // ImGui.Text(this.bubbleTip.GetValueOrDefault().Item1)
            dIl.Append(dIl.Create(OpCodes.Ldarg_0));
            dIl.Append(dIl.Create(OpCodes.Ldfld, tipField));
            dIl.Append(dIl.Create(OpCodes.Stloc, tipLocal));
            dIl.Append(dIl.Create(OpCodes.Ldloca, tipLocal));
            dIl.Append(dIl.Create(OpCodes.Call, nullableGetValOrDefault));
            dIl.Append(dIl.Create(OpCodes.Ldfld, tupleItem1));
            dIl.Append(dIl.Create(OpCodes.Call, imGuiText));

            // ImGui.Button(BuildActions(playerName)[0].Item1)
            dIl.Append(dIl.Create(OpCodes.Ldarg_0));
            dIl.Append(dIl.Create(OpCodes.Ldarg_1));
            dIl.Append(dIl.Create(OpCodes.Call, buildActions));
            dIl.Append(dIl.Create(OpCodes.Ldc_I4_0));
            dIl.Append(dIl.Create(OpCodes.Callvirt, listGetItem));
            dIl.Append(dIl.Create(OpCodes.Stloc, tupLocal));
            dIl.Append(dIl.Create(OpCodes.Ldloca, tupLocal));
            dIl.Append(dIl.Create(OpCodes.Ldfld, tupleItem1));
            dIl.Append(dIl.Create(OpCodes.Call, imGuiButton));
            dIl.Append(dIl.Create(OpCodes.Pop));
            dIl.Append(dIl.Create(OpCodes.Ret));
            rootType.Methods.Add(draw);
        });

        try
        {
            var result = StaticIlScanner.ScanPlugin("SampleFixturePlugin", dllPath);
            Assert.True(result.Success, result.Message);
            Assert.True(
                result.Patterns.Any(p => string.Equals(p.Template, "Give to {0}", StringComparison.Ordinal)),
                "Expected nullable tuple field wrapper to emit pattern 'Give to {0}'");
            Assert.True(
                result.Patterns.Any(p => string.Equals(p.Template, "Pour for {0}", StringComparison.Ordinal)),
                "Expected tuple list return summary to emit pattern 'Pour for {0}'");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dllPath)!, recursive: true);
        }
    }
}
