#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;

namespace Vintagestory.API.Config;

/// <summary>
/// Late-bound bridge to Komet's versioned KAPI 1.0 (<c>Komet.Api</c> in <c>Komet.Core.dll</c>).
///
/// Uses reflection over the public KAPI 1.0 surface so Optimum has zero compile-time dependency
/// on Komet and stays completely dormant when Komet is not installed. Within KAPI major version 1,
/// minor updates are additive-only, so negotiating <c>"1.0"</c> remains valid across Komet 3.x
/// releases without touching internal Komet types.
/// </summary>
internal static class KometKapiBridge
{
    public const string TargetVersion = "1.0";
    public const string RequesterId = "optimum";

    public const string FeatureJoinPacer = "JoinPacer";
    public const string FeatureSharpUpscale = "SharpUpscale";
    public const string FeatureFarShadowReuse = "FarShadowReuse";
    public const string FeatureMeshRecycle = "MeshRecycle";
    public const string FeatureDeepCulling = "DeepCulling";

    public const string RendererOpenGl = "OpenGL";
    public const string RendererVulkan = "Vulkan";

    public const string StateUnknown = "Unknown";
    public const string StateActive = "Active";

    private const string ReasonRenderScale = "Optimum RenderScale/FSR is active";
    private const string ReasonShadowFarReuse = "Optimum ShadowFarReuse is active";
    private const string ReasonMeshPartPool = "Optimum MeshPartPool is active";
    private const string ReasonChunkTesselator = "Optimum chunk tessellator is active (Komet OccludedChunks cannot install)";

    private static readonly object Gate = new();
    private static readonly Dictionary<string, IDisposable> ActiveHolds = new(StringComparer.Ordinal);
    private static readonly EventHandler RendererChangedCallback = OnRendererChanged;

    private static bool bindingResolved;
    private static KapiBinding? cachedBinding;
    private static IDisposable? connection;
    private static object? featuresHandle;
    private static object? shadersHandle;
    private static Delegate? stateChangedHandler;
    private static Action<string>? sessionLogger;
    private static volatile string? activeRenderer;
    private static volatile bool isConnected;

    private sealed class KapiBinding
    {
        public required MethodInfo SupportsMethod;
        public required MethodInfo ConnectByIdMethod;
        public PropertyInfo? VersionProperty;
        public required MethodInfo StateOfMethod;
        public required PropertyInfo ModIsConnectedProperty;
        public required PropertyInfo ModFeaturesProperty;
        public required PropertyInfo ModShadersProperty;
        public required MethodInfo HoldOffMethod;
        public required PropertyInfo HoldIsHoldingProperty;
        public EventInfo? FeaturesStateChangedEvent;
        public PropertyInfo? ShadersRendererProperty;
        public EventInfo? ShadersRendererChangedEvent;
    }

    public static bool IsAvailable
    {
        get
        {
            KapiBinding? binding = ResolveBinding();
            if (binding == null) return false;
            try
            {
                return binding.SupportsMethod.Invoke(null, new object?[] { TargetVersion }) is true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public static bool IsConnected
    {
        get
        {
            if (!isConnected) return false;
            lock (Gate)
            {
                if (connection == null || cachedBinding == null)
                {
                    isConnected = false;
                    return false;
                }
                try
                {
                    if (cachedBinding.ModIsConnectedProperty.GetValue(connection) is bool live && !live)
                    {
                        ClearConnectionStateLocked();
                        return false;
                    }
                }
                catch (Exception)
                {
                    return false;
                }
                return true;
            }
        }
    }

    public static string? NegotiatedVersion
    {
        get
        {
            KapiBinding? binding = ResolveBinding();
            if (binding?.VersionProperty == null) return null;
            try
            {
                return binding.VersionProperty.GetValue(null) as string;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    public static string? ActiveRenderer => activeRenderer;

    public static bool IsVulkanActive =>
        string.Equals(activeRenderer, RendererVulkan, StringComparison.OrdinalIgnoreCase);

    public static string[] GetHeldFeatureIds()
    {
        lock (Gate)
        {
            if (ActiveHolds.Count == 0) return Array.Empty<string>();
            string[] ids = new string[ActiveHolds.Count];
            ActiveHolds.Keys.CopyTo(ids, 0);
            Array.Sort(ids, StringComparer.Ordinal);
            return ids;
        }
    }

    public static bool TryGetFeatureState(string featureId, out string? stateName)
    {
        stateName = null;
        if (!OptimumConfig.KometDetected || string.IsNullOrEmpty(featureId)) return false;

        KapiBinding? binding = ResolveBinding();
        if (binding == null) return false;

        try
        {
            if (binding.SupportsMethod.Invoke(null, new object?[] { TargetVersion }) is not true)
                return false;

            object? rawState = binding.StateOfMethod.Invoke(null, new object?[] { featureId });
            if (rawState == null) return false;

            string text = rawState.ToString() ?? string.Empty;
            if (text.Length == 0 || string.Equals(text, StateUnknown, StringComparison.Ordinal))
                return false;

            stateName = text;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool TryIsFeatureActive(string featureId, out bool active)
    {
        active = false;
        if (!TryGetFeatureState(featureId, out string? stateName)) return false;
        active = string.Equals(stateName, StateActive, StringComparison.Ordinal);
        return true;
    }

    public static string? RefreshRenderer()
    {
        if (!OptimumConfig.KometDetected)
        {
            activeRenderer = null;
            return null;
        }

        KapiBinding? binding = ResolveBinding();
        if (binding?.ShadersRendererProperty == null)
        {
            activeRenderer = null;
            return null;
        }

        try
        {
            if (binding.SupportsMethod.Invoke(null, new object?[] { TargetVersion }) is not true)
            {
                activeRenderer = null;
                return null;
            }

            string? name = binding.ShadersRendererProperty.GetValue(null)?.ToString();
            activeRenderer = string.IsNullOrEmpty(name) ? null : name;
            return activeRenderer;
        }
        catch (Exception)
        {
            return activeRenderer;
        }
    }

    /// <summary>
    /// Opens a KAPI 1.0 session under mod id <c>"optimum"</c> and reconciles coordinated holds.
    /// No-op when Komet is not detected, KometGuard is disabled, or KAPI 1.0 is absent.
    /// </summary>
    public static bool Connect(Action<string>? logger = null)
    {
        if (!OptimumConfig.KometDetected || !OptimumConfig.KometGuardEnabled)
        {
            Disconnect();
            return false;
        }

        KapiBinding? binding = ResolveBinding();
        if (binding == null) return false;

        try
        {
            if (binding.SupportsMethod.Invoke(null, new object?[] { TargetVersion }) is not true)
                return false;
        }
        catch (Exception)
        {
            return false;
        }

        bool newlyConnected = false;
        lock (Gate)
        {
            sessionLogger = logger ?? sessionLogger;
            if (connection != null && IsConnectedUnlocked(binding))
            {
                // Already connected for this world; just refresh renderer and holds below.
            }
            else
            {
                ClearConnectionStateLocked();
                try
                {
                    object? rawMod = binding.ConnectByIdMethod.Invoke(null, new object?[] { RequesterId, TargetVersion });
                    if (rawMod is not IDisposable modDisposable)
                        return false;

                    object? features = binding.ModFeaturesProperty.GetValue(rawMod);
                    object? shaders = binding.ModShadersProperty.GetValue(rawMod);
                    if (features == null)
                    {
                        modDisposable.Dispose();
                        return false;
                    }

                    connection = modDisposable;
                    featuresHandle = features;
                    shadersHandle = shaders;
                    isConnected = true;
                    newlyConnected = true;

                    SubscribeEventsLocked(binding);
                }
                catch (Exception)
                {
                    ClearConnectionStateLocked();
                    return false;
                }
            }
        }

        RefreshRenderer();
        ReconcileHolds(logger);

        if (newlyConnected && logger != null)
        {
            logger("[Optimum] Connected to Komet " + DescribeSummary());
        }

        return IsConnected;
    }

    /// <summary>
    /// Reconciles Optimum's KAPI feature holds with current OptimumConfig and renderer.
    /// Releases all holds when KometGuard is disabled or Komet is not detected.
    /// </summary>
    public static void ReconcileHolds(Action<string>? logger = null)
    {
        RefreshRenderer();

        if (!OptimumConfig.KometDetected || !OptimumConfig.KometGuardEnabled)
        {
            ReleaseAllHolds(logger);
            return;
        }

        if (!IsConnected) return;

        bool vulkan = IsVulkanActive;

        // Hold Komet features that overlap an active Optimum subsystem on the same path, or that cannot work
        // over Optimum's engine bodies.
        // Komet's FramePacer and LeanGodRays are intentionally left un-held: FramePacer falls back to
        // coarse Thread.Sleep when disabled via prefix, and LeanGodRays composes cleanly with sample caps.
        bool wantSharpUpscaleHold = !vulkan &&
            (OptimumConfig.EffectiveRenderScale < 0.999f || OptimumConfig.EffectiveDynamicRenderScale);
        bool wantFarShadowReuseHold = !vulkan && OptimumConfig.ShadowFarReuseEnabled;
        bool wantMeshRecycleHold = OptimumConfig.MeshPartPoolActive;

        SyncHold(FeatureSharpUpscale, wantSharpUpscaleHold, ReasonRenderScale, logger);
        SyncHold(FeatureFarShadowReuse, wantFarShadowReuseHold, ReasonShadowFarReuse, logger);
        SyncHold(FeatureMeshRecycle, wantMeshRecycleHold, ReasonMeshPartPool, logger);
        // Optimum always ships its own ChunkTesselator bodies, so Komet OccludedChunks never installs and
        // DeepCulling cannot cull. Komet 3.2.0 still runs DeepCulling's sweep in that state and keeps marking
        // deep chunks for full rebuilds; holding the switch off stops the sweep on either renderer.
        SyncHold(FeatureDeepCulling, true, ReasonChunkTesselator, logger);
    }

    public static void Disconnect()
    {
        IDisposable? oldConnection;
        List<IDisposable>? oldHolds;
        object? oldFeatures;
        object? oldShaders;
        Delegate? oldStateHandler;
        KapiBinding? binding;

        lock (Gate)
        {
            oldHolds = ActiveHolds.Count > 0 ? new List<IDisposable>(ActiveHolds.Values) : null;
            ActiveHolds.Clear();
            oldConnection = connection;
            oldFeatures = featuresHandle;
            oldShaders = shadersHandle;
            oldStateHandler = stateChangedHandler;
            binding = cachedBinding;
            ClearConnectionStateLocked();
            activeRenderer = null;
            sessionLogger = null;
        }

        if (binding != null)
        {
            if (oldShaders != null && binding.ShadersRendererChangedEvent != null)
            {
                try { binding.ShadersRendererChangedEvent.RemoveEventHandler(oldShaders, RendererChangedCallback); } catch (Exception) { }
            }
            if (oldFeatures != null && oldStateHandler != null && binding.FeaturesStateChangedEvent != null)
            {
                try { binding.FeaturesStateChangedEvent.RemoveEventHandler(oldFeatures, oldStateHandler); } catch (Exception) { }
            }
        }

        if (oldHolds != null)
        {
            for (int i = 0; i < oldHolds.Count; i++)
            {
                try { oldHolds[i].Dispose(); } catch (Exception) { }
            }
        }

        if (oldConnection != null)
        {
            try { oldConnection.Dispose(); } catch (Exception) { }
        }
    }

    public static string DescribeSummary()
    {
        if (!IsAvailable) return "KAPI unavailable";
        string version = NegotiatedVersion ?? TargetVersion;
        string renderer = activeRenderer ?? RefreshRenderer() ?? "unknown";
        string[] holds = GetHeldFeatureIds();
        string holdsText = holds.Length > 0 ? string.Join(", ", holds) : "none";
        string state = IsConnected ? "connected" : "detected";
        return $"KAPI {version} ({state}; renderer={renderer}; holds={holdsText})";
    }

    internal static void ResetForTests()
    {
        Disconnect();
        lock (Gate)
        {
            bindingResolved = false;
            cachedBinding = null;
        }
    }

    private static void SyncHold(string featureId, bool shouldHold, string reason, Action<string>? logger)
    {
        IDisposable? toDispose = null;
        bool acquired = false;

        lock (Gate)
        {
            bool currentlyHeld = ActiveHolds.ContainsKey(featureId);
            if (shouldHold == currentlyHeld) return;

            if (!shouldHold)
            {
                if (ActiveHolds.Remove(featureId, out IDisposable? existing))
                {
                    toDispose = existing;
                }
            }
            else if (cachedBinding != null && featuresHandle != null && isConnected)
            {
                try
                {
                    object? rawHold = cachedBinding.HoldOffMethod.Invoke(featuresHandle, new object?[] { featureId, reason });
                    if (rawHold is IDisposable holdDisposable &&
                        cachedBinding.HoldIsHoldingProperty.GetValue(rawHold) is true)
                    {
                        ActiveHolds[featureId] = holdDisposable;
                        acquired = true;
                    }
                    else if (rawHold is IDisposable refusedHold)
                    {
                        toDispose = refusedHold;
                    }
                }
                catch (Exception)
                {
                    // KAPI refused or threw; leave feature un-held without destabilizing startup.
                }
            }
        }

        if (toDispose != null)
        {
            try { toDispose.Dispose(); } catch (Exception) { }
            if (!shouldHold && logger != null)
            {
                logger($"[Optimum] Released Komet KAPI hold on {featureId}.");
            }
        }
        else if (acquired && logger != null)
        {
            logger($"[Optimum] Held Komet feature {featureId} via KAPI ({reason}).");
        }
    }

    private static void ReleaseAllHolds(Action<string>? logger)
    {
        List<(string Id, IDisposable Hold)>? released = null;
        lock (Gate)
        {
            if (ActiveHolds.Count == 0) return;
            released = new List<(string, IDisposable)>(ActiveHolds.Count);
            foreach (KeyValuePair<string, IDisposable> entry in ActiveHolds)
            {
                released.Add((entry.Key, entry.Value));
            }
            ActiveHolds.Clear();
        }

        for (int i = 0; i < released.Count; i++)
        {
            try { released[i].Hold.Dispose(); } catch (Exception) { }
            logger?.Invoke($"[Optimum] Released Komet KAPI hold on {released[i].Id}.");
        }
    }

    private static void SubscribeEventsLocked(KapiBinding binding)
    {
        if (shadersHandle != null && binding.ShadersRendererChangedEvent != null)
        {
            try
            {
                binding.ShadersRendererChangedEvent.AddEventHandler(shadersHandle, RendererChangedCallback);
            }
            catch (Exception)
            {
                // Optional event subscription; RefreshRenderer still works on lifecycle hooks.
            }
        }

        if (featuresHandle != null && binding.FeaturesStateChangedEvent?.EventHandlerType != null)
        {
            try
            {
                MethodInfo? handlerMethod = typeof(KometKapiBridge).GetMethod(
                    nameof(OnFeatureStateChanged), BindingFlags.NonPublic | BindingFlags.Static);
                if (handlerMethod != null)
                {
                    Delegate? del = Delegate.CreateDelegate(
                        binding.FeaturesStateChangedEvent.EventHandlerType, handlerMethod, throwOnBindFailure: false);
                    if (del != null)
                    {
                        binding.FeaturesStateChangedEvent.AddEventHandler(featuresHandle, del);
                        stateChangedHandler = del;
                    }
                }
            }
            catch (Exception)
            {
                // Optional event subscription; TryIsFeatureActive still queries live state.
            }
        }
    }

    private static void OnRendererChanged(object? sender, EventArgs args)
    {
        Action<string>? logger;
        lock (Gate)
        {
            logger = sessionLogger;
        }
        ReconcileHolds(logger);
    }

    private static void OnFeatureStateChanged(object? sender, EventArgs args)
    {
        if (!OptimumConfig.KometDetected) return;

        try
        {
            PropertyInfo? idProp = args.GetType().GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            if (idProp?.GetValue(args) is string changedId &&
                string.Equals(changedId, FeatureJoinPacer, StringComparison.Ordinal))
            {
                OptimumConfig.KometAdaptiveChunkInflowEnabled =
                    OptimumCompatibilityGuard.IsKometAdaptiveChunkInflowEnabled();
            }
        }
        catch (Exception)
        {
            // Keep KAPI callbacks non-throwing so Komet never unsubscribes the handler unexpectedly.
        }
    }

    private static bool IsConnectedUnlocked(KapiBinding binding)
    {
        if (connection == null) return false;
        try
        {
            return binding.ModIsConnectedProperty.GetValue(connection) is true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void ClearConnectionStateLocked()
    {
        connection = null;
        featuresHandle = null;
        shadersHandle = null;
        stateChangedHandler = null;
        isConnected = false;
    }

    private static KapiBinding? ResolveBinding()
    {
        lock (Gate)
        {
            if (bindingResolved) return cachedBinding;
        }

        KapiBinding? found = FindBinding();
        lock (Gate)
        {
            cachedBinding = found;
            bindingResolved = true;
        }
        return found;
    }

    private static KapiBinding? FindBinding()
    {
        try
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type? kapiType;
                try
                {
                    kapiType = assembly.GetType("Komet.Api.Kapi", throwOnError: false);
                }
                catch (Exception)
                {
                    continue;
                }
                if (kapiType == null) continue;

                Type? kapiFeaturesType = assembly.GetType("Komet.Api.KapiFeatures", throwOnError: false);
                Type? kapiModType = assembly.GetType("Komet.Api.KapiMod", throwOnError: false);
                Type? kapiHoldType = assembly.GetType("Komet.Api.KapiHold", throwOnError: false);
                Type? kapiShadersType = assembly.GetType("Komet.Api.KapiShaders", throwOnError: false);
                if (kapiFeaturesType == null || kapiModType == null || kapiHoldType == null) continue;

                MethodInfo? supports = kapiType.GetMethod(
                    "Supports", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                MethodInfo? connectById = kapiType.GetMethod(
                    "Connect", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(string) }, null);
                MethodInfo? stateOf = kapiFeaturesType.GetMethod(
                    "StateOf", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                MethodInfo? holdOff = kapiFeaturesType.GetMethod(
                    "HoldOff", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string), typeof(string) }, null);
                PropertyInfo? isConnectedProp = kapiModType.GetProperty("IsConnected", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo? featuresProp = kapiModType.GetProperty("Features", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo? shadersProp = kapiModType.GetProperty("Shaders", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo? isHoldingProp = kapiHoldType.GetProperty("IsHolding", BindingFlags.Public | BindingFlags.Instance);

                if (supports == null || connectById == null || stateOf == null || holdOff == null ||
                    isConnectedProp == null || featuresProp == null || shadersProp == null || isHoldingProp == null)
                {
                    continue;
                }

                return new KapiBinding
                {
                    SupportsMethod = supports,
                    ConnectByIdMethod = connectById,
                    VersionProperty = kapiType.GetProperty("Version", BindingFlags.Public | BindingFlags.Static),
                    StateOfMethod = stateOf,
                    ModIsConnectedProperty = isConnectedProp,
                    ModFeaturesProperty = featuresProp,
                    ModShadersProperty = shadersProp,
                    HoldOffMethod = holdOff,
                    HoldIsHoldingProperty = isHoldingProp,
                    FeaturesStateChangedEvent = kapiFeaturesType.GetEvent("StateChanged", BindingFlags.Public | BindingFlags.Instance),
                    ShadersRendererProperty = kapiShadersType?.GetProperty("Renderer", BindingFlags.Public | BindingFlags.Static),
                    ShadersRendererChangedEvent = kapiShadersType?.GetEvent("RendererChanged", BindingFlags.Public | BindingFlags.Instance),
                };
            }
        }
        catch (Exception)
        {
            // Keep discovery completely non-throwing.
        }

        return null;
    }
}
