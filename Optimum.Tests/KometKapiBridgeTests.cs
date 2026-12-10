#nullable enable
using System;
using System.Collections.Generic;
using Komet.Api;
using Komet.Chunks;
using Komet.Interop;
using Komet.Runtime;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

[Collection("OptimumConfig")]
public sealed class KometKapiBridgeTests : IDisposable
{
    private readonly float origRenderScale;
    private readonly bool origDynamicRenderScale;
    private readonly bool origShadowFarReuse;
    private readonly bool origMeshPartPool;
    private readonly bool origSsaoDepthPosition;
    private readonly bool origGodRaysSampleCap;

    public KometKapiBridgeTests()
    {
        origRenderScale = OptimumConfig.RenderScale;
        origDynamicRenderScale = OptimumConfig.DynamicRenderScaleEnabled;
        origShadowFarReuse = OptimumConfig.ShadowFarReuseEnabled;
        origMeshPartPool = OptimumConfig.MeshPartPoolEnabled;
        origSsaoDepthPosition = OptimumConfig.SsaoDepthPositionEnabled;
        origGodRaysSampleCap = OptimumConfig.GodRaysSampleCapEnabled;

        KapiStubControl.Reset();
        OptimumCompatibilityGuard.ResetForTests();
        ModInterop.ResetCacheForTests();
        KometInterop.AnswersFeature = false;
        KometInterop.OverrideState = null;
        InflowBrake.Enabled = false;
        JoinPacer.Enabled = false;

        OptimumConfig.RenderScale = 1.0f;
        OptimumConfig.DynamicRenderScaleEnabled = false;
        OptimumConfig.ShadowFarReuseEnabled = true;
        OptimumConfig.MeshPartPoolEnabled = true;
        OptimumConfig.SsaoDepthPositionEnabled = true;
        OptimumConfig.GodRaysSampleCapEnabled = true;
        OptimumConfig.SetSsaoDepthPositionRuntimeCompatible(true);
    }

    public void Dispose()
    {
        OptimumConfig.RenderScale = origRenderScale;
        OptimumConfig.DynamicRenderScaleEnabled = origDynamicRenderScale;
        OptimumConfig.ShadowFarReuseEnabled = origShadowFarReuse;
        OptimumConfig.MeshPartPoolEnabled = origMeshPartPool;
        OptimumConfig.SsaoDepthPositionEnabled = origSsaoDepthPosition;
        OptimumConfig.GodRaysSampleCapEnabled = origGodRaysSampleCap;

        KapiStubControl.Reset();
        OptimumCompatibilityGuard.ResetForTests();
        ModInterop.ResetCacheForTests();
        KometInterop.AnswersFeature = true;
        KometInterop.OverrideState = null;
        InflowBrake.Enabled = false;
        JoinPacer.Enabled = false;
    }

    [Fact]
    public void WithoutKometDetected_BridgeStaysDormantAndOptimumFeaturesRunNormally()
    {
        KapiStubControl.Enabled = true;
        KapiStubControl.Renderer = KapiRenderer.Vulkan;
        OptimumConfig.KometDetected = false;
        OptimumConfig.RenderScale = 0.75f;
        OptimumConfig.DynamicRenderScaleEnabled = true;

        OptimumCompatibilityGuard.ConnectKometKapi();

        Assert.False(OptimumCompatibilityGuard.IsKometKapiConnected);
        Assert.False(OptimumCompatibilityGuard.IsKometVulkanActive);
        Assert.Empty(KapiStubControl.ConnectedModIds);
        Assert.Empty(KapiStubControl.ActiveHeldIds);
        Assert.Equal(0.75f, OptimumConfig.EffectiveRenderScale);
        Assert.True(OptimumConfig.EffectiveDynamicRenderScale);
        Assert.True(OptimumConfig.EffectiveSsaoDepthPosition);
    }

    [Fact]
    public void OpenGlSession_ConnectsUnderOptimumIdAndHoldsOnlyActiveOverlaps()
    {
        KapiStubControl.Enabled = true;
        KapiStubControl.Renderer = KapiRenderer.OpenGL;
        OptimumConfig.KometDetected = true;
        OptimumConfig.KometGuardEnabled = true;
        OptimumConfig.RenderScale = 1.0f;
        OptimumConfig.DynamicRenderScaleEnabled = false;
        OptimumConfig.ShadowFarReuseEnabled = true;
        OptimumConfig.MeshPartPoolEnabled = true;
        OptimumConfig.GodRaysSampleCapEnabled = true;

        var logs = new List<string>();
        OptimumCompatibilityGuard.ConnectKometKapi(logs.Add);

        Assert.True(OptimumCompatibilityGuard.IsKometKapiConnected);
        Assert.False(OptimumCompatibilityGuard.IsKometVulkanActive);
        Assert.Contains("optimum", KapiStubControl.ConnectedModIds);

        // Proportional holds: FarShadowReuse + MeshRecycle held; SharpUpscale NOT held at scale 1.0.
        Assert.Contains(KometKapiBridge.FeatureFarShadowReuse, KapiStubControl.ActiveHeldIds);
        Assert.Contains(KometKapiBridge.FeatureMeshRecycle, KapiStubControl.ActiveHeldIds);
        Assert.DoesNotContain(KometKapiBridge.FeatureSharpUpscale, KapiStubControl.ActiveHeldIds);
        // DeepCulling cannot cull over Optimum's tessellator, and its sweep would rebuild deep chunks forever.
        Assert.Contains(KometKapiBridge.FeatureDeepCulling, KapiStubControl.ActiveHeldIds);
        // FramePacer and LeanGodRays are intentionally never held.
        Assert.DoesNotContain("FramePacer", KapiStubControl.ActiveHeldIds);
        Assert.DoesNotContain("LeanGodRays", KapiStubControl.ActiveHeldIds);

        // Enabling RenderScale < 1.0 proportionally acquires SharpUpscale hold.
        OptimumConfig.RenderScale = 0.77f;
        OptimumCompatibilityGuard.ReconcileKometKapi(logs.Add);
        Assert.Contains(KometKapiBridge.FeatureSharpUpscale, KapiStubControl.ActiveHeldIds);

        // Returning RenderScale to 1.0 releases SharpUpscale hold cleanly.
        OptimumConfig.RenderScale = 1.0f;
        OptimumCompatibilityGuard.ReconcileKometKapi(logs.Add);
        Assert.DoesNotContain(KometKapiBridge.FeatureSharpUpscale, KapiStubControl.ActiveHeldIds);

        string status = OptimumCompatibilityGuard.GetKometStatusLine();
        Assert.Contains("KAPI 1.0", status);
        Assert.Contains("renderer=OpenGL", status);
        Assert.Contains("FarShadowReuse", status);
    }

    [Fact]
    public void VulkanRenderer_YieldsOpenGlOnlyOptimumPathsAndRecoversOnFallbackToOpenGl()
    {
        KapiStubControl.Enabled = true;
        KapiStubControl.Renderer = KapiRenderer.Vulkan;
        OptimumConfig.KometDetected = true;
        OptimumConfig.KometGuardEnabled = true;
        OptimumConfig.RenderScale = 0.75f;
        OptimumConfig.DynamicRenderScaleEnabled = true;
        OptimumConfig.ShadowFarReuseEnabled = true;
        OptimumConfig.MeshPartPoolEnabled = true;
        OptimumConfig.SsaoDepthPositionEnabled = true;

        OptimumCompatibilityGuard.ConnectKometKapi();

        Assert.True(OptimumCompatibilityGuard.IsKometVulkanActive);
        // OpenGL-only paths yield without mutating saved preferences.
        Assert.Equal(1.0f, OptimumConfig.EffectiveRenderScale);
        Assert.Equal(0.75f, OptimumConfig.RenderScale);
        Assert.False(OptimumConfig.EffectiveDynamicRenderScale);
        Assert.True(OptimumConfig.DynamicRenderScaleEnabled);
        Assert.False(OptimumConfig.EffectiveSsaoDepthPosition);
        Assert.True(OptimumConfig.SsaoDepthPositionEnabled);

        // OpenGL-only Komet holds are not placed under Vulkan, while CPU-side MeshRecycle still is.
        Assert.DoesNotContain(KometKapiBridge.FeatureSharpUpscale, KapiStubControl.ActiveHeldIds);
        Assert.DoesNotContain(KometKapiBridge.FeatureFarShadowReuse, KapiStubControl.ActiveHeldIds);
        Assert.Contains(KometKapiBridge.FeatureMeshRecycle, KapiStubControl.ActiveHeldIds);
        // DeepCulling's sweep runs on the CPU under either renderer, so its hold stays.
        Assert.Contains(KometKapiBridge.FeatureDeepCulling, KapiStubControl.ActiveHeldIds);

        // Dynamic fallback from Vulkan -> OpenGL restores Optimum's OpenGL paths and re-applies holds.
        KapiStubControl.SwitchRenderer(KapiRenderer.OpenGL);

        Assert.False(OptimumCompatibilityGuard.IsKometVulkanActive);
        Assert.Equal(0.75f, OptimumConfig.EffectiveRenderScale);
        Assert.True(OptimumConfig.EffectiveDynamicRenderScale);
        Assert.True(OptimumConfig.EffectiveSsaoDepthPosition);
        Assert.Contains(KometKapiBridge.FeatureSharpUpscale, KapiStubControl.ActiveHeldIds);
        Assert.Contains(KometKapiBridge.FeatureFarShadowReuse, KapiStubControl.ActiveHeldIds);
        Assert.Contains(KometKapiBridge.FeatureDeepCulling, KapiStubControl.ActiveHeldIds);
    }

    [Fact]
    public void DisablingKometGuard_ReleasesAllKapiHoldsAndVulkanYields()
    {
        KapiStubControl.Enabled = true;
        KapiStubControl.Renderer = KapiRenderer.Vulkan;
        OptimumConfig.KometDetected = true;
        OptimumConfig.KometGuardEnabled = true;
        OptimumConfig.RenderScale = 0.8f;

        OptimumCompatibilityGuard.ConnectKometKapi();
        Assert.True(OptimumCompatibilityGuard.IsKometVulkanActive);
        Assert.NotEmpty(KapiStubControl.ActiveHeldIds);

        OptimumConfig.KometGuardEnabled = false;
        OptimumCompatibilityGuard.ReconcileKometKapi();

        Assert.False(OptimumCompatibilityGuard.IsKometVulkanActive);
        Assert.Equal(0.8f, OptimumConfig.EffectiveRenderScale);
        Assert.Empty(KapiStubControl.ActiveHeldIds);
    }

    [Fact]
    public void KapiFeatureState_DrivesJoinPacerDetectionAndLiveUpdatesOnStateChanged()
    {
        KapiStubControl.Enabled = true;
        KapiStubControl.FeatureStates[KometKapiBridge.FeatureJoinPacer] = KapiFeatureState.Active;
        OptimumConfig.KometDetected = true;
        OptimumConfig.KometGuardEnabled = true;

        OptimumCompatibilityGuard.ConnectKometKapi();

        Assert.True(OptimumCompatibilityGuard.IsKometAdaptiveChunkInflowEnabled());

        // Switching JoinPacer off (or NotApplicable on multiplayer) clears inflow flag cleanly.
        KapiStubControl.SetFeatureState(KometKapiBridge.FeatureJoinPacer, KapiFeatureState.NotApplicable);

        Assert.False(OptimumCompatibilityGuard.IsKometAdaptiveChunkInflowEnabled());
        Assert.False(OptimumConfig.KometAdaptiveChunkInflowEnabled);
    }

    [Fact]
    public void LegacyFallback_ReadsJoinPacerPropertyEvenWithoutKapiOrVsModInterop()
    {
        KapiStubControl.Enabled = false;
        KometInterop.AnswersFeature = false;
        OptimumConfig.KometDetected = true;

        JoinPacer.Enabled = true;
        Assert.True(OptimumCompatibilityGuard.IsKometAdaptiveChunkInflowEnabled());

        JoinPacer.Enabled = false;
        Assert.False(OptimumCompatibilityGuard.IsKometAdaptiveChunkInflowEnabled());
    }

    [Fact]
    public void ResetSession_DisconnectsKapiAndReleasesAllHoldsForWorldReload()
    {
        KapiStubControl.Enabled = true;
        KapiStubControl.Renderer = KapiRenderer.OpenGL;
        OptimumConfig.KometDetected = true;
        OptimumConfig.KometGuardEnabled = true;

        OptimumCompatibilityGuard.ConnectKometKapi();
        Assert.True(OptimumCompatibilityGuard.IsKometKapiConnected);
        Assert.NotEmpty(KapiStubControl.ActiveHeldIds);

        OptimumCompatibilityGuard.ResetSession();

        Assert.False(OptimumCompatibilityGuard.IsKometKapiConnected);
        Assert.False(OptimumCompatibilityGuard.IsKometVulkanActive);
        Assert.Empty(KapiStubControl.ActiveHeldIds);
    }

    [Fact]
    public void IncompatibleKapiMajorVersion_DoesNotConnectAndLeavesFallbacksIntact()
    {
        KapiStubControl.Enabled = true;
        KapiStubControl.OfferedVersion = "2.0";
        OptimumConfig.KometDetected = true;
        OptimumConfig.KometGuardEnabled = true;

        OptimumCompatibilityGuard.ConnectKometKapi();

        Assert.False(OptimumCompatibilityGuard.HasKometKapi);
        Assert.False(OptimumCompatibilityGuard.IsKometKapiConnected);
        Assert.Empty(KapiStubControl.ConnectedModIds);
    }
}
