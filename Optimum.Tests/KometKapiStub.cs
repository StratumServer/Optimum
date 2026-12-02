#nullable enable
using System;
using System.Collections.Generic;

namespace Komet.Api;

/// <summary>
/// Test-only stand-in for Komet 3.2+'s versioned KAPI 1.0 surface (<c>Komet.Core.dll</c>).
/// Disabled by default so pre-KAPI tests in the same test AppDomain observe KAPI as absent
/// unless they opt in explicitly.
/// </summary>
public static class KapiStubControl
{
    public static bool Enabled { get; set; }
    public static string OfferedVersion { get; set; } = "1.0";
    public static KapiRenderer Renderer { get; set; } = KapiRenderer.OpenGL;
    public static Dictionary<string, KapiFeatureState> FeatureStates { get; } = new(StringComparer.Ordinal);
    public static HashSet<string> ActiveHeldIds { get; } = new(StringComparer.Ordinal);
    public static Dictionary<string, string> HoldReasons { get; } = new(StringComparer.Ordinal);
    public static List<string> ConnectedModIds { get; } = new();
    public static HashSet<string> RefusedHoldIds { get; } = new(StringComparer.Ordinal);

    internal static event EventHandler? RendererChangedInternal;
    internal static event EventHandler<KapiStateChangedEventArgs>? StateChangedInternal;

    public static void Reset()
    {
        Enabled = false;
        OfferedVersion = "1.0";
        Renderer = KapiRenderer.OpenGL;
        FeatureStates.Clear();
        ActiveHeldIds.Clear();
        HoldReasons.Clear();
        ConnectedModIds.Clear();
        RefusedHoldIds.Clear();
        RendererChangedInternal = null;
        StateChangedInternal = null;
    }

    public static void SwitchRenderer(KapiRenderer renderer)
    {
        Renderer = renderer;
        RendererChangedInternal?.Invoke(null, EventArgs.Empty);
    }

    public static void SetFeatureState(string featureId, KapiFeatureState state)
    {
        KapiFeatureState previous = FeatureStates.TryGetValue(featureId, out KapiFeatureState existing)
            ? existing
            : KapiFeatureState.Unknown;
        FeatureStates[featureId] = state;
        if (previous != state)
        {
            StateChangedInternal?.Invoke(null, new KapiStateChangedEventArgs(featureId, previous, state));
        }
    }
}

public enum KapiRenderer
{
    OpenGL,
    Vulkan,
}

public enum KapiFeatureState
{
    Unknown,
    Pending,
    Active,
    Off,
    HeldOff,
    StoodDown,
    EngineChanged,
    NotApplicable,
    Failed,
}

public sealed class KapiStateChangedEventArgs : EventArgs
{
    public string Id { get; }
    public KapiFeatureState Previous { get; }
    public KapiFeatureState State { get; }

    public KapiStateChangedEventArgs(string id, KapiFeatureState previous, KapiFeatureState state)
    {
        Id = id;
        Previous = previous;
        State = state;
    }
}

public static class Kapi
{
    public static string Version => KapiStubControl.OfferedVersion;

    public static bool Supports(string version)
    {
        if (!KapiStubControl.Enabled || string.IsNullOrEmpty(version)) return false;
        string[] req = version.Split('.');
        string[] offered = KapiStubControl.OfferedVersion.Split('.');
        if (req.Length != 2 || offered.Length != 2) return false;
        if (!int.TryParse(req[0], out int reqMaj) || !int.TryParse(req[1], out int reqMin)) return false;
        if (!int.TryParse(offered[0], out int offMaj) || !int.TryParse(offered[1], out int offMin)) return false;
        return reqMaj == offMaj && reqMin <= offMin;
    }

    public static KapiMod? Connect(string? modId, string version)
    {
        if (!Supports(version) || string.IsNullOrWhiteSpace(modId)) return null;
        KapiStubControl.ConnectedModIds.Add(modId);
        return new KapiMod(modId, version);
    }
}

public sealed class KapiMod : IDisposable
{
    private readonly List<Action> cleanups = new();

    public string ModId { get; }
    public string Version { get; }
    public bool IsConnected { get; private set; } = true;
    public KapiFeatures Features { get; }
    public KapiShaders Shaders { get; }

    internal KapiMod(string modId, string version)
    {
        ModId = modId;
        Version = version;
        Features = new KapiFeatures(this);
        Shaders = new KapiShaders(this);
    }

    internal void Track(Action undo) => cleanups.Add(undo);

    public void Dispose()
    {
        if (!IsConnected) return;
        IsConnected = false;
        for (int i = cleanups.Count - 1; i >= 0; i--)
        {
            cleanups[i]();
        }
        cleanups.Clear();
    }
}

public sealed class KapiFeatures
{
    private readonly KapiMod mod;

    internal KapiFeatures(KapiMod mod) => this.mod = mod;

    public event EventHandler<KapiStateChangedEventArgs>? StateChanged
    {
        add
        {
            if (value == null || !mod.IsConnected) return;
            KapiStubControl.StateChangedInternal += value;
            mod.Track(() => KapiStubControl.StateChangedInternal -= value);
        }
        remove
        {
            if (value != null) KapiStubControl.StateChangedInternal -= value;
        }
    }

    public static KapiFeatureState StateOf(string id)
    {
        if (!KapiStubControl.Enabled) return KapiFeatureState.Unknown;
        return KapiStubControl.FeatureStates.TryGetValue(id, out KapiFeatureState state)
            ? state
            : KapiFeatureState.Unknown;
    }

    public KapiHold HoldOff(string id, string reason)
    {
        if (!mod.IsConnected || KapiStubControl.RefusedHoldIds.Contains(id))
        {
            return new KapiHold(id, reason, holding: false);
        }

        KapiStubControl.ActiveHeldIds.Add(id);
        KapiStubControl.HoldReasons[id] = reason;
        var hold = new KapiHold(id, reason, holding: true);
        mod.Track(hold.Dispose);
        return hold;
    }
}

public sealed class KapiHold : IDisposable
{
    public string FeatureId { get; }
    public string Reason { get; }
    public bool IsHolding { get; private set; }

    internal KapiHold(string featureId, string reason, bool holding)
    {
        FeatureId = featureId;
        Reason = reason;
        IsHolding = holding;
    }

    public void Dispose()
    {
        if (!IsHolding) return;
        IsHolding = false;
        KapiStubControl.ActiveHeldIds.Remove(FeatureId);
        KapiStubControl.HoldReasons.Remove(FeatureId);
    }
}

public sealed class KapiShaders
{
    private readonly KapiMod mod;

    internal KapiShaders(KapiMod mod) => this.mod = mod;

    public static KapiRenderer Renderer => KapiStubControl.Renderer;

    public event EventHandler? RendererChanged
    {
        add
        {
            if (value == null || !mod.IsConnected) return;
            KapiStubControl.RendererChangedInternal += value;
            mod.Track(() => KapiStubControl.RendererChangedInternal -= value);
        }
        remove
        {
            if (value != null) KapiStubControl.RendererChangedInternal -= value;
        }
    }
}
