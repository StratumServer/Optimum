#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #833: the runtime-patched official mods must reuse rotated block entity meshes instead of
/// cloning them on every tessellation, and render glowing items without per-frame array or vector
/// allocations. Runs the shipped path: the vanilla mods rewritten by ModPatcher. Needs the local vanilla
/// mods and runtime donors; skipped without them.
/// </summary>
public sealed class RotatedMeshAndGlowRuntimeDonorTests
{
    private static readonly (string Type, string Helper)[] RotatedMeshTessellators =
    [
        ("Vintagestory.GameContent.BlockEntityAnvil", "RotateY"),
        ("Vintagestory.GameContent.BlockEntityBucket", "RotateY"),
        ("Vintagestory.GameContent.BELantern", "RotateY"),
        ("Vintagestory.GameContent.BlockEntityGenericTypedContainer", "RotateY"),
        ("Vintagestory.GameContent.BlockEntityWateringCan", "RotateY"),
        ("Vintagestory.GameContent.BlockEntityQuern", "RotateYThenRaise"),
        ("Vintagestory.GameContent.BlockEntityPlantContainer", "WithoutWind"),
    ];

    private static readonly (string Mod, string Type, string Method, int? ParamCount)[] GlowRenderers =
    [
        ("vssurvivalmod", "Vintagestory.GameContent.AnvilPartRenderer", "OnRenderFrame", null),
        ("vssurvivalmod", "Vintagestory.GameContent.ForgeContentsRenderer", "OnRenderFrame", null),
        ("vssurvivalmod", "Vintagestory.GameContent.ToolMoldRenderer", "OnRenderFrame", null),
        ("vsessentials", "Vintagestory.GameContent.EntityShapeRenderer", "DrawItemModel", 4),
    ];

    [Theory]
    [InlineData("Vintagestory.GameContent.BlockEntityAnvil")]
    [InlineData("Vintagestory.GameContent.BlockEntityBucket")]
    public void AssembledRuntimeDonor_RotatedMesh_IsReusedUntilTheAngleOrSourceChanges(string typeName)
    {
        WithPatchedMod("vssurvivalmod", (asm, _) =>
        {
            Type type = asm.GetType(typeName, throwOnError: true)!;
            object be = Activator.CreateInstance(type)!;
            FieldInfo currentMesh = type.GetField("currentMesh", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo meshAngle = type.GetField("MeshAngle", BindingFlags.Instance | BindingFlags.Public)!;
            MethodInfo onTesselation = type.GetMethod("OnTesselation", [typeof(ITerrainMeshPool), typeof(ITesselatorAPI)])!;
            MethodInfo onTransformed = type.GetMethod("OnTransformed")!;

            var added = new List<MeshData>();
            ITerrainMeshPool mesher = HighImpactBugFixRegressionTests.StubProxy<ITerrainMeshPool>.Create((method, args) =>
            {
                if (method.Name == "AddMeshData")
                {
                    added.Add((MeshData)args[0]!);
                }
                return null!;
            });
            MeshData Tessellate()
            {
                onTesselation.Invoke(be, [mesher, null]);
                return added[^1];
            }

            MeshData source = CreateMesh();
            currentMesh.SetValue(be, source);
            meshAngle.SetValue(be, GameMath.PIHALF);

            MeshData first = Tessellate();
            Assert.NotSame(source, first);
            AssertSameGeometry(source.Clone().Rotate(0f, GameMath.PIHALF, 0f), first);
            Assert.Same(first, Tessellate());

            meshAngle.SetValue(be, GameMath.PI);
            MeshData turned = Tessellate();
            Assert.NotSame(first, turned);
            AssertSameGeometry(source.Clone().Rotate(0f, GameMath.PI, 0f), turned);

            var tree = new TreeAttribute();
            tree.SetFloat("meshAngle", GameMath.PI);
            onTransformed.Invoke(be, [null, tree, 90, null, null, null]);
            MeshData transformed = Tessellate();
            Assert.NotSame(turned, transformed);
            AssertSameGeometry(source.Clone().Rotate(0f, (float)meshAngle.GetValue(be)!, 0f), transformed);

            MeshData regenerated = CreateMesh(offset: 0.25f);
            currentMesh.SetValue(be, regenerated);
            MeshData swapped = Tessellate();
            Assert.NotSame(transformed, swapped);
            AssertSameGeometry(regenerated.Clone().Rotate(0f, (float)meshAngle.GetValue(be)!, 0f), swapped);

            meshAngle.SetValue(be, 0f);
            Assert.Same(regenerated, Tessellate());
        });
    }

    // VS 1.23 upstreamed BlockEntitySignPost rotated mesh caching.

    [Fact]
    public void ShippedTessellators_RotateThroughTheCacheInsteadOfCloning()
    {
        WithPatchedMod("vssurvivalmod", (_, path) =>
        {
            using AssemblyDefinition module = AssemblyDefinition.ReadAssembly(path);
            foreach ((string typeName, string helper) in RotatedMeshTessellators)
            {
                MethodDefinition method = FindMethod(module, typeName, "OnTesselation");
                Assert.Contains(Calls(method), call => call == "OptimumRotatedMesh::" + helper);
                Assert.DoesNotContain(Calls(method), call => call == "MeshData::Clone");
            }

            // Unloading the block drops the shared rotated meshes with its base meshes.
            MethodDefinition unload = FindMethod(module, "Vintagestory.GameContent.BlockShapeFromAttributes", "OnUnloaded");
            Assert.Contains(unload.Body.Instructions, i =>
                i.OpCode == OpCodes.Stfld && ((FieldReference)i.Operand).Name == "optimumRotatedMeshes");
        });
    }

    [Fact]
    public void ShippedGlowRenderers_AllocateNoColorArraysOrVectors()
    {
        foreach (string mod in GlowRenderers.Select(r => r.Mod).Distinct())
        {
            WithPatchedMod(mod, (asm, path) =>
            {
                using AssemblyDefinition module = AssemblyDefinition.ReadAssembly(path);
                foreach ((string _, string typeName, string methodName, int? paramCount) in GlowRenderers.Where(r => r.Mod == mod))
                {
                    MethodDefinition method = FindMethod(module, typeName, methodName, paramCount);
                    string[] calls = Calls(method).ToArray();
                    Assert.DoesNotContain("ColorUtil::GetIncandescenceColorAsColor4f", calls);
                    Assert.Contains("OptimumApiBridge::GetIncandescenceColorFloats", calls);
                    if (mod == "vssurvivalmod")
                    {
                        // The entity renderers still build particle-position vectors, unrelated to glow.
                        Assert.DoesNotContain(method.Body.Instructions, i =>
                            i.OpCode == OpCodes.Newobj && ((MethodReference)i.Operand).DeclaringType.Name == "Vec4f");
                    }
                    Assert.DoesNotContain(method.Body.Instructions, i =>
                        i.OpCode == OpCodes.Call && i.Operand is MethodReference m
                        && m.DeclaringType.Name == "ColorUtil" && m.Name == "ToRGBAVec4f" && m.Parameters.Count == 1);
                }
                // IngotMoldRenderer uses VS 1.23's zero-alloc ref Vec4f glow overload and OptimumApiBridge.ToRGBAFloats.
                if (mod == "vssurvivalmod")
                {
                    MethodDefinition ingotMethod = FindMethod(module, "Vintagestory.GameContent.IngotMoldRenderer", "OnRenderFrame");
                    Assert.DoesNotContain(ingotMethod.Body.Instructions, i =>
                        i.OpCode == OpCodes.Call && i.Operand is MethodReference m
                        && m.DeclaringType.Name == "ColorUtil"
                        && ((m.Name == "GetIncandescenceColorAsColor4f" && m.Parameters.Count == 1)
                            || (m.Name == "ToRGBAVec4f" && m.Parameters.Count == 1)));
                    Assert.Contains("OptimumApiBridge::ToRGBAFloats", Calls(ingotMethod));
                }
            });
        }
    }

    // VS 1.23 upstreamed AnvilPartRenderer, ForgeContentsRenderer, IngotMoldRenderer,
    // CrucibleInFirepitRenderer, and ClothSystem to IBlockAccessor.GetLightRGBs(..., ref Vec4f).
    private static readonly (string Mod, string Type, string Method)[] LightFillRenderers =
    [
        ("vssurvivalmod", "Vintagestory.GameContent.ToolMoldRenderer", "OnRenderFrame"),
        ("vssurvivalmod", "Vintagestory.GameContent.FruitpressContentsRenderer", "OnRenderFrame"),
        ("vsessentials", "Vintagestory.GameContent.ModSystemRenderFallingBlocksFast", "OnRenderFrame"),
    ];

    [Fact]
    public void ShippedLightFillRenderers_ReadLightThroughTheBridgeOnly()
    {
        int checkedMethods = 0;
        foreach (string mod in LightFillRenderers.Select(r => r.Mod).Distinct())
        {
            WithPatchedMod(mod, (_, path) =>
            {
                using AssemblyDefinition module = AssemblyDefinition.ReadAssembly(path);
                foreach ((string _, string typeName, string methodName) in LightFillRenderers.Where(r => r.Mod == mod))
                {
                    MethodDefinition method = FindMethod(module, typeName, methodName);
                    string[] calls = Calls(method).ToArray();
                    Assert.Contains("OptimumApiBridge::GetLightRGBs", calls);
                    Assert.DoesNotContain("IBlockAccessor::GetLightRGBs", calls);
                    Assert.Contains(method.Body.Instructions, i =>
                        i.OpCode == OpCodes.Ldflda && ((FieldReference)i.Operand).Name == "optimumLightRgbs");
                    checkedMethods++;
                }
            });
        }

        Assert.True(checkedMethods is 0 or 3, $"checked {checkedMethods} of 3 renderer methods");
    }

    [Fact]
    public void ShippedClothUpdateMesh_AllocatesNoScaleArrayLightOrPosition()
    {
        WithPatchedMod("vsessentials", (_, path) =>
        {
            using AssemblyDefinition module = AssemblyDefinition.ReadAssembly(path);
            MethodDefinition method = FindMethod(module, "Vintagestory.GameContent.ClothSystem", "UpdateMesh");
            // Only lazy `field ??= new ...` creations remain: each allocation must be stored into an Optimum field.
            Instruction[] allocations = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Newarr
                || (i.OpCode == OpCodes.Newobj && ((MethodReference)i.Operand).DeclaringType.Name is "Vec4f" or "BlockPos")).ToArray();
            Assert.InRange(allocations.Length, 1, 2);
            foreach (Instruction allocation in allocations)
            {
                Instruction? store = allocation.Next;
                for (int step = 0; step < 3 && store != null && store.OpCode != OpCodes.Stfld; step++) store = store.Next;
                Assert.NotNull(store);
                Assert.StartsWith("optimum", ((FieldReference)store!.Operand).Name);
            }
            Assert.DoesNotContain("Vec3d::get_AsBlockPos", Calls(method));
        });
    }

    // VS 1.23 upstreamed GroundStorageRenderer layout offset caching and EntityItemRenderer culling.

    private static MethodDefinition FindMethod(AssemblyDefinition module, string typeName, string methodName, int? paramCount = null)
    {
        TypeDefinition type = module.MainModule.GetType(typeName) ?? throw new InvalidOperationException(typeName);
        return Assert.Single(type.Methods, m => m.Name == methodName && m.HasBody && (!paramCount.HasValue || m.Parameters.Count == paramCount.Value));
    }

    private static IEnumerable<string> Calls(MethodDefinition method) =>
        method.Body.Instructions
            .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).DeclaringType.Name + "::" + ((MethodReference)i.Operand).Name);

    private static void WithPatchedMod(string mod, Action<Assembly, string> test)
    {
        string project = mod == "vsessentials" ? "VSEssentials" : "VSSurvivalMod";
        string root = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VintageStory.slnx"))!;
        string vanillaPath = Path.Combine(root, $".vanilla/win-x64/runtime-donors/Mods/{project}.dll");
        string compiledPath = Path.Combine(root, $".build/runtime-donors/{project}/bin/Release/net10.0/{project}.dll");
        if (!File.Exists(vanillaPath) || !File.Exists(compiledPath))
        {
            return;
        }

        string output = Path.Combine(Path.GetTempPath(), $"optimum_833_{project}_{Guid.NewGuid():N}.dll");
        PatchedModLoadContext? alc = null;
        try
        {
            Assert.True(Optimum.Patcher.ModPatcher.Patch(mod, vanillaPath, compiledPath, output));
            alc = new PatchedModLoadContext(project, output);
            test(alc.LoadFromAssemblyPath(output), output);
        }
        finally
        {
            alc?.Unload();
            try { File.Delete(output); File.Delete(Path.ChangeExtension(output, ".pdb")); } catch (IOException) { }
        }
    }

    private static MeshData CreateMesh(float offset = 0f)
    {
        var mesh = new MeshData(4, 6, withNormals: false, withUv: true, withRgba: true, withFlags: true);
        mesh.AddVertexWithFlags(0.1f + offset, 0f, 0.2f, 0f, 0f, -1, 0);
        mesh.AddVertexWithFlags(0.9f, 0f, 0.2f + offset, 1f, 0f, -1, 0);
        mesh.AddVertexWithFlags(0.9f, 0.75f, 0.8f, 1f, 1f, -1, 0);
        mesh.AddVertexWithFlags(0.1f, 0.75f, 0.8f, 0f, 1f, -1, 0);
        foreach (int index in new[] { 0, 1, 2, 0, 2, 3 })
        {
            mesh.AddIndex(index);
        }
        return mesh;
    }

    private static void AssertSameGeometry(MeshData expected, MeshData actual)
    {
        Assert.Equal(expected.VerticesCount, actual.VerticesCount);
        Assert.Equal(expected.xyz.Take(expected.VerticesCount * 3), actual.xyz.Take(actual.VerticesCount * 3));
        Assert.Equal(expected.Flags.Take(expected.VerticesCount), actual.Flags.Take(actual.VerticesCount));
    }

    private sealed class PatchedModLoadContext : AssemblyLoadContext
    {
        private readonly string assemblyName;
        private readonly string patchedPath;

        public PatchedModLoadContext(string assemblyName, string patchedPath) : base(isCollectible: true)
        {
            this.assemblyName = assemblyName;
            this.patchedPath = patchedPath;
        }

        protected override Assembly? Load(AssemblyName name)
        {
            return string.Equals(name.Name, assemblyName, StringComparison.OrdinalIgnoreCase)
                ? LoadFromAssemblyPath(patchedPath)
                : null;
        }
    }
}
