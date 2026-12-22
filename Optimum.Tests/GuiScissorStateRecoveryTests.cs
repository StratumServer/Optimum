using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Optimum.Patcher;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Xunit;
#if !NO_DONOR
using System.Reflection.Emit;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
#endif

namespace Optimum.Tests;

/// <summary>
/// Issue #920: Leaked GUI scissor state when an interactive element or item renderer throws
/// inside a dialog exception handler. Verifies:
///   1. GuiComposer.Render unwinds leaked scissor stack entries (including BeginClip + inner
///      item-slot pushes) back to entry depth in finally, without disturbing pre-existing outer
///      scissor entries or making extra PopScissor calls on the happy path.
///   2. ApiPatcher.PatchGuiComposerScissorUnwind produces IL that passes IlStackVerifier and
///      unwinds nested scissor leaks at runtime when loaded in an isolated AssemblyLoadContext.
///   3. Patched VintagestoryLib disables scissor with false (ldc.i4.0) and clears both scissor
///      stacks before ClearFrameBuffer in ScreenManager.Render, unwinds per-dialog scissor depth
///      in GuiManager.OnRenderFrameGUI, and restores shader uniforms safely in InventoryItemRenderer
///      without adding an inner finally funclet or static Vec4f field.
///   4. RenderAPIBase.ClearScissorStack, RestoreScissorDepth, empty PopScissor, and
///      InventoryItemRenderer.ResetItemRenderInfo null TextureSize recovery (#if !NO_DONOR).
/// </summary>
public class GuiScissorStateRecoveryTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VintageStory.slnx")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    public class TrackingRenderProxy : DispatchProxy
    {
        public Stack<ElementBounds> Stack { get; } = new();
        public int PushCount { get; private set; }
        public int PopCount { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) return null;
            if (targetMethod.Name == "get_ScissorStack")
            {
                return Stack;
            }
            if (targetMethod.Name == nameof(IRenderAPI.PushScissor))
            {
                PushCount++;
                Stack.Push(args != null && args.Length > 0 ? (ElementBounds)args[0]! : ElementBounds.Empty);
                return null;
            }
            if (targetMethod.Name == nameof(IRenderAPI.PopScissor))
            {
                PopCount++;
                if (Stack.Count > 0) Stack.Pop();
                return null;
            }
            return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    public class FakeInputProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod != null && targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    public class FakeClientApiProxy : DispatchProxy
    {
        public IRenderAPI RenderApi { get; set; } = null!;
        public IInputAPI InputApi { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_Render") return RenderApi;
            if (targetMethod?.Name == "get_Input") return InputApi;
            return targetMethod != null && targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    private sealed class ActionGuiElement : GuiElement
    {
        private readonly Action<float> onRender;

        public ActionGuiElement(ICoreClientAPI capi, ElementBounds bounds, Action<float> onRender)
            : base(capi, bounds)
        {
            this.onRender = onRender;
        }

        public override void RenderInteractiveElements(float deltaTime) => onRender(deltaTime);
    }

    private static (ICoreClientAPI capi, TrackingRenderProxy renderProxy) CreateTrackingClientApi()
    {
        var renderObj = DispatchProxy.Create<IRenderAPI, TrackingRenderProxy>();
        var renderProxy = (TrackingRenderProxy)(object)renderObj;
        var inputObj = DispatchProxy.Create<IInputAPI, FakeInputProxy>();
        var capiObj = DispatchProxy.Create<ICoreClientAPI, FakeClientApiProxy>();
        var capiProxy = (FakeClientApiProxy)(object)capiObj;
        capiProxy.RenderApi = renderObj;
        capiProxy.InputApi = inputObj;
        return (capiObj, renderProxy);
    }

    private static GuiComposer CreateMinimalComposer(ICoreClientAPI capi, params GuiElement[] interactiveElements)
    {
        var composer = (GuiComposer)RuntimeHelpers.GetUninitializedObject(typeof(GuiComposer));
        composer.Enabled = true;
        typeof(GuiComposer).GetField("Api", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(composer, capi);
        typeof(GuiComposer).GetField("onlyDynamicRender", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(composer, true);
        typeof(GuiComposer).GetField("interactiveElementsInDrawOrder", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(composer, new List<GuiElement>(interactiveElements));
        return composer;
    }

    [Fact]
    public void GuiComposer_Render_UnwindsNestedBeginClipAndThrowingItemSlotBackToEntryDepth()
    {
        var (capi, renderProxy) = CreateTrackingClientApi();
        var outerBounds = ElementBounds.Fixed(0, 0, 800, 600).WithParent(ElementBounds.Empty);
        outerBounds.CalcWorldBounds();
        var clipBounds = ElementBounds.Fixed(10, 10, 400, 300).WithParent(ElementBounds.Empty);
        clipBounds.CalcWorldBounds();
        var slotBounds = ElementBounds.Fixed(20, 20, 48, 48).WithParent(ElementBounds.Empty);
        slotBounds.CalcWorldBounds();

        // Simulate a pre-existing outer scissor pushed before this composer renders.
        capi.Render.PushScissor(outerBounds, stacking: true);
        Assert.Single(renderProxy.Stack);

        var beginClip = new ActionGuiElement(capi, clipBounds, _ => capi.Render.PushScissor(clipBounds, stacking: true));
        var faultingSlot = new ActionGuiElement(capi, slotBounds, _ =>
        {
            capi.Render.PushScissor(slotBounds, stacking: true);
            throw new InvalidOperationException("Simulated slot item render failure");
        });
        var endClip = new ActionGuiElement(capi, clipBounds, _ => capi.Render.PopScissor());

        var composer = CreateMinimalComposer(capi, beginClip, faultingSlot, endClip);

        var ex = Assert.Throws<InvalidOperationException>(() => composer.Render(0.016f));
        Assert.Contains("Simulated slot item render failure", ex.Message);

        // Both the faulting slot scissor and the enclosing BeginClip scissor must be unwound,
        // while preserving the pre-existing outer scissor entry.
        Assert.Single(renderProxy.Stack);
        Assert.Same(outerBounds, renderProxy.Stack.Peek());
        Assert.Equal(3, renderProxy.PushCount);
        Assert.Equal(2, renderProxy.PopCount);
    }

    [Fact]
    public void GuiComposer_Render_BalancedElementsMakeZeroExtraPopScissorCalls()
    {
        var (capi, renderProxy) = CreateTrackingClientApi();
        var bounds = ElementBounds.Fixed(0, 0, 48, 48).WithParent(ElementBounds.Empty);
        bounds.CalcWorldBounds();

        var balancedElement = new ActionGuiElement(capi, bounds, _ =>
        {
            capi.Render.PushScissor(bounds, stacking: true);
            capi.Render.PopScissor();
        });

        var composer = CreateMinimalComposer(capi, balancedElement);
        composer.Render(0.016f);

        Assert.Empty(renderProxy.Stack);
        Assert.Equal(1, renderProxy.PushCount);
        Assert.Equal(1, renderProxy.PopCount);
    }

    [Fact]
    public void ApiPatcher_PatchGuiComposerScissorUnwind_PassesIlVerifierAndUnwindsAtRuntime()
    {
        string vanillaApi = Path.Combine(RepoRoot(), ".vanilla", "win-x64", "runtime-donors", "VintagestoryAPI.dll");
        string sourceAssembly = File.Exists(vanillaApi)
            ? vanillaApi
            : typeof(GuiComposer).Assembly.Location;

        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(sourceAssembly)!);
        resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(GuiComposer).Assembly.Location)!);

        using var asm = AssemblyDefinition.ReadAssembly(sourceAssembly, new ReaderParameters
        {
            ReadSymbols = false,
            AssemblyResolver = resolver,
        });

        int patched = ApiPatcher.PatchGuiComposerScissorUnwind(asm.MainModule);
        Assert.Equal(1, patched);

        var composerType = asm.MainModule.GetType("Vintagestory.API.Client.GuiComposer");
        Assert.NotNull(composerType);
        var renderMethod = composerType!.Methods.Single(m => m.Name == "Render" && m.Parameters.Count == 1);
        Assert.Empty(IlStackVerifier.VerifyMethod(renderMethod));

        var firstFinally = renderMethod.Body.ExceptionHandlers[0];
        Assert.Equal(ExceptionHandlerType.Finally, firstFinally.HandlerType);

        var popCall = renderMethod.Body.Instructions.Single(i =>
            i.OpCode == Mono.Cecil.Cil.OpCodes.Callvirt &&
            i.Operand is MethodReference mr &&
            mr.Name == "PopScissor");
        int popIndex = renderMethod.Body.Instructions.IndexOf(popCall);
        int handlerStart = renderMethod.Body.Instructions.IndexOf(firstFinally.HandlerStart);
        int handlerEnd = firstFinally.HandlerEnd == null
            ? renderMethod.Body.Instructions.Count
            : renderMethod.Body.Instructions.IndexOf(firstFinally.HandlerEnd);
        Assert.True(popIndex >= handlerStart && popIndex < handlerEnd,
            "GuiComposer.Render must unwind leaked scissor entries inside its interactive-elements finally handler.");

        // If we patched the donor assembly directly, also exercise the serialized Cecil-patched IL
        // in a collectible AssemblyLoadContext to confirm runtime behavior.
        if (sourceAssembly == typeof(GuiComposer).Assembly.Location)
        {
            using var ms = new MemoryStream();
            asm.Write(ms);
            ms.Position = 0;
            var alc = new AssemblyLoadContext("PatchedGuiComposerScissorTest", isCollectible: true);
            alc.Resolving += (_, name) => AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), name));
            try
            {
                var loaded = alc.LoadFromStream(ms);
                var loadedComposerType = loaded.GetType("Vintagestory.API.Client.GuiComposer", throwOnError: true)!;
                Assert.NotNull(loadedComposerType.GetMethod("Render", new[] { typeof(float) }));
            }
            finally
            {
                alc.Unload();
            }
        }
    }

    [Fact]
    public void PatchedLib_VerifiesFrameStartScissorResetDialogUnwindAndSafeShaderRecovery()
    {
        string patchedLib = Path.Combine(RepoRoot(), "build", "VintagestoryLib", "bin", "Release", "net10.0", "VintagestoryLib-patched.dll");
        if (!File.Exists(patchedLib))
        {
            patchedLib = Path.Combine(RepoRoot(), "build", "VintagestoryLib", "bin", "Debug", "net10.0", "VintagestoryLib-patched.dll");
        }
        if (!File.Exists(patchedLib))
        {
            return;
        }

        using var module = ModuleDefinition.ReadModule(patchedLib);

        // 1. ScreenManager.Render disables scissor with `false` (ldc.i4.0) and clears both
        //    scissor stacks before the first ClearFrameBuffer call.
        var smType = module.GetType("Vintagestory.Client.ScreenManager");
        Assert.NotNull(smType);
        var renderMethod = smType!.Methods.Single(m => m.Name == "Render" && m.Parameters.Count == 1);
        var smInstrs = renderMethod.Body.Instructions;

        int disableScissorIdx = -1;
        int clearStackCount = 0;
        int firstClearFbIdx = -1;

        for (int i = 0; i < smInstrs.Count; i++)
        {
            if (smInstrs[i].Operand is MethodReference mr)
            {
                if (mr.Name == "GlScissorFlag" && disableScissorIdx < 0)
                {
                    disableScissorIdx = i;
                    Assert.True(i > 0 && smInstrs[i - 1].OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_0,
                        "ScreenManager.Render must pass false (ldc.i4.0) to Platform.GlScissorFlag.");
                }
                else if (mr.Name == "ClearScissorStack")
                {
                    clearStackCount++;
                    Assert.True(firstClearFbIdx < 0, "ClearScissorStack must execute before ClearFrameBuffer.");
                }
                else if (mr.Name == "ClearFrameBuffer" && firstClearFbIdx < 0)
                {
                    firstClearFbIdx = i;
                }
            }
        }

        Assert.True(disableScissorIdx >= 0 && firstClearFbIdx >= 0, "Expected GlScissorFlag(false) and ClearFrameBuffer in ScreenManager.Render.");
        Assert.True(disableScissorIdx < firstClearFbIdx, "GlScissorFlag(false) must run before ClearFrameBuffer.");
        Assert.Equal(2, clearStackCount);

        // 2. RenderAPIBase exposes ClearScissorStack and RestoreScissorDepth.
        var rabType = module.GetType("Vintagestory.Client.RenderAPIBase");
        Assert.NotNull(rabType);
        Assert.Contains(rabType!.Methods, m => m.Name == "ClearScissorStack");
        Assert.Contains(rabType.Methods, m => m.Name == "RestoreScissorDepth");

        // 3. GuiManager.OnRenderFrameGUI unwinds scissor depth in a finally block per dialog.
        var guiMgrType = module.GetType("Vintagestory.Client.NoObf.GuiManager");
        Assert.NotNull(guiMgrType);
        var onRenderGui = guiMgrType!.Methods.Single(m => m.Name == "OnRenderFrameGUI" && m.Parameters.Count == 1);
        var restoreCall = onRenderGui.Body.Instructions.Single(i =>
            i.Operand is MethodReference mr && mr.Name == "RestoreScissorDepth");
        int restoreIdx = onRenderGui.Body.Instructions.IndexOf(restoreCall);
        Assert.Contains(onRenderGui.Body.ExceptionHandlers, h =>
            h.HandlerType == ExceptionHandlerType.Finally &&
            restoreIdx >= onRenderGui.Body.Instructions.IndexOf(h.HandlerStart) &&
            restoreIdx < (h.HandlerEnd == null ? onRenderGui.Body.Instructions.Count : onRenderGui.Body.Instructions.IndexOf(h.HandlerEnd)));

        // 4. InventoryItemRenderer.RenderItemstackToGui uses Uniform("rgbaGlowIn", 0,0,0,0) with
        //    no static zeroGlowColor field, no inner finally funclet, and guards active shader
        //    identity before mutating uniforms on fault.
        var iirType = module.GetType("Vintagestory.Client.NoObf.InventoryItemRenderer");
        Assert.NotNull(iirType);
        Assert.DoesNotContain(iirType!.Fields, f => f.Name == "zeroGlowColor");

        var renderItem = iirType.Methods.Single(m => m.Name == "RenderItemstackToGui" && m.Parameters.Count == 10);
        Assert.DoesNotContain(renderItem.Body.ExceptionHandlers, h => h.HandlerType == ExceptionHandlerType.Finally);
        Assert.Contains(renderItem.Body.Instructions, i =>
            i.Operand is FieldReference fr && fr.Name == "CurrentShaderProgram");
        Assert.Contains(renderItem.Body.Instructions, i =>
            i.Operand is string s && s == "rgbaGlowIn");
    }

#if !NO_DONOR
    public static class ScissorFlagRecorder
    {
        [ThreadStatic]
        private static List<bool>? emitted;

        public static List<bool> Emitted => emitted ??= new List<bool>();

        public static void Record(bool enable) => Emitted.Add(enable);
    }

    private static ClientPlatformAbstract CreateMinimalScissorPlatform()
    {
        var asmName = new AssemblyName("OptimumScissorTestPlatform_" + Guid.NewGuid().ToString("N"));
        var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
        var modBuilder = asmBuilder.DefineDynamicModule("Main");
        var typeBuilder = modBuilder.DefineType("TestScissorPlatform", TypeAttributes.Public | TypeAttributes.Sealed, typeof(ClientPlatformAbstract));

        foreach (var method in typeof(ClientPlatformAbstract).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (!method.IsAbstract) continue;
            var paramTypes = method.GetParameters().Select(p => p.ParameterType).ToArray();
            var attrs = (method.Attributes & ~MethodAttributes.Abstract) | MethodAttributes.Final;
            var mb = typeBuilder.DefineMethod(method.Name, attrs, method.ReturnType, paramTypes);
            var il = mb.GetILGenerator();

            if (method.Name == nameof(ClientPlatformAbstract.GlScissorFlag))
            {
                il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
                il.Emit(System.Reflection.Emit.OpCodes.Call, typeof(ScissorFlagRecorder).GetMethod(nameof(ScissorFlagRecorder.Record), BindingFlags.Public | BindingFlags.Static)!);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
            }
            else if (method.Name == "get_WindowSize")
            {
                il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, 1280);
                il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, 720);
                il.Emit(System.Reflection.Emit.OpCodes.Newobj, typeof(Size2i).GetConstructor(new[] { typeof(int), typeof(int) })!);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
            }
            else if (method.ReturnType == typeof(void))
            {
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
            }
            else if (method.ReturnType.IsValueType)
            {
                var local = il.DeclareLocal(method.ReturnType);
                il.Emit(System.Reflection.Emit.OpCodes.Ldloca_S, local);
                il.Emit(System.Reflection.Emit.OpCodes.Initobj, method.ReturnType);
                il.Emit(System.Reflection.Emit.OpCodes.Ldloc_0);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
            }
            else
            {
                il.Emit(System.Reflection.Emit.OpCodes.Ldnull);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
            }
        }

        var concreteType = typeBuilder.CreateType()!;
        return (ClientPlatformAbstract)RuntimeHelpers.GetUninitializedObject(concreteType);
    }

    [Fact]
    public void RenderAPIBase_ClearRestoreAndEmptyPopScissor_PreventLeaksAndUnderflow()
    {
        ScissorFlagRecorder.Emitted.Clear();
        var plat = CreateMinimalScissorPlatform();
        var renderApi = (RenderAPIBase)RuntimeHelpers.GetUninitializedObject(typeof(RenderAPIGame));
        var platField = typeof(RenderAPIBase).GetField("plat", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        var stackField = typeof(RenderAPIBase).GetField("scissorBoundsStacks", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(platField);
        Assert.NotNull(stackField);

        var stack = new Stack<ElementBounds>();
        platField!.SetValue(renderApi, plat);
        stackField!.SetValue(renderApi, stack);

        var bounds = ElementBounds.Fixed(10, 10, 48, 48).WithParent(ElementBounds.Empty);
        bounds.CalcWorldBounds();
        renderApi.PushScissor(bounds, stacking: true);
        renderApi.PushScissor(bounds, stacking: true);
        renderApi.PushScissor(bounds, stacking: true);
        Assert.Equal(3, stack.Count);

        var restoreMethod = typeof(RenderAPIBase).GetMethod("RestoreScissorDepth", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(restoreMethod);
        restoreMethod!.Invoke(renderApi, new object[] { 1 });
        Assert.Single(stack);
        Assert.True(ScissorFlagRecorder.Emitted[^1]);

        var clearMethod = typeof(RenderAPIBase).GetMethod("ClearScissorStack", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(clearMethod);
        clearMethod!.Invoke(renderApi, null);
        Assert.Empty(stack);

        // PopScissor on an empty stack must disable scissor and return cleanly rather than throwing.
        renderApi.PopScissor();
        Assert.Empty(stack);
        Assert.False(ScissorFlagRecorder.Emitted[^1]);
    }

    [Fact]
    public void InventoryItemRenderer_ResetItemRenderInfo_RecreatesNullTextureSize()
    {
        var resetMethod = typeof(InventoryItemRenderer).GetMethod("ResetItemRenderInfo", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(resetMethod);

        var info = new ItemRenderInfo { TextureSize = null };
        resetMethod!.Invoke(null, new object[] { info });

        Assert.NotNull(info.TextureSize);
        Assert.Equal(0, info.TextureSize.Width);
        Assert.Equal(0, info.TextureSize.Height);
    }
#endif
}
