using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace Vintagestory.API.Config;

/// <summary>
/// Issue #85: Unified compatibility posture, host detection, and defensive guards
/// for performance mods in the Vintage Story ecosystem:
/// 1. Komet (komet): Third-party client optimization mod (xToast). Optimum coordinates
///    reported runtime features through the generic provider contract and retains conservative
///    MDI/SIMD guards independently; provider coordination is limited to adaptive radius.
/// 2. OptiTime (optitime): Client optimization mod (Zaldaryon). Optimum natively integrates
///    all OptiTime optimizations ahead-of-time in IL and source code.
/// 3. Tungsten (tungsten): Server-side performance optimizations (Zaldaryon). Fully compatible.
/// 4. Synergy (synergy): Coordinated client-server performance, network delta compression,
///    and simulation optimizations (Zaldaryon). Fully compatible.
/// </summary>
public static class OptimumCompatibilityGuard
{
    public const string KometModId = "komet";
    public const string OptiTimeModId = "optitime";
    public const string TungstenModId = "tungsten";
    public const string SynergyModId = "synergy";

    public const string KometAdvisoryWarning =
        "[Optimum] Advisory: Komet was detected. Adaptive-radius coordination does not resolve render-path overlap; " +
        "MDI/SIMD compatibility has not been negotiated.";

    public const string KometPlayerJoinNotification =
        "[Optimum] Advisory: Adaptive-radius coordination does not resolve Komet render-path overlap. MDI/SIMD compatibility is unverified. " +
        "Type '.optimum status' for details.";

    /// <summary>First OptiTime release that checks every patch target against the vanilla body and yields to Optimum.</summary>
    public const string OptiTimeCoexistenceMinimumVersion = "1.5.18";

    public const string OptiTimeAdvisoryWarning =
        "[Optimum] Advisory: OptiTime mod detected. OptiTime versions before " + OptiTimeCoexistenceMinimumVersion + " can replace Optimum code and switch Optimum features off. " +
        "Update OptiTime to " + OptiTimeCoexistenceMinimumVersion + " or remove it.";

    public const string OptiTimeCoexistenceNotice =
        "[Optimum] OptiTime mod detected. OptiTime " + OptiTimeCoexistenceMinimumVersion + " and newer keep only the optimizations Optimum does not provide, " +
        "so both mods can stay installed.";

    public static string? KometDetectedVersion { get; private set; }
    public static string? KometDetectionSource { get; private set; }
    public static string? OptiTimeDetectedVersion { get; private set; }
    public static string? TungstenDetectedVersion { get; private set; }
    public static string? SynergyDetectedVersion { get; private set; }

    public static bool KometAdvisoryLogged { get; private set; }
    public static bool OptiTimeAdvisoryLogged { get; private set; }
    public static bool WorldJoinAdvisorySent { get; private set; }

    private static MemberInfo? _kometJoinPacerEnabledMember;
    private static MemberInfo? _kometLegacyInflowEnabledMember;
    private static bool _kometInflowFieldLookupComplete;

    public static void ResetDetection()
    {
        KometKapiBridge.Disconnect();
        OptimumConfig.KometDetected = false;
        OptimumConfig.OptiTimeDetected = false;
        OptimumConfig.TungstenDetected = false;
        OptimumConfig.SynergyDetected = false;
        KometDetectedVersion = null;
        KometDetectionSource = null;
        OptiTimeDetectedVersion = null;
        TungstenDetectedVersion = null;
        SynergyDetectedVersion = null;
        KometAdvisoryLogged = false;
        OptiTimeAdvisoryLogged = false;
        WorldJoinAdvisorySent = false;
        _kometJoinPacerEnabledMember = null;
        _kometLegacyInflowEnabledMember = null;
        _kometInflowFieldLookupComplete = false;
    }

    private static HashSet<string> BuildDisabledModsSet(IEnumerable<string>? disabledMods)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (disabledMods != null)
        {
            foreach (var mod in disabledMods)
            {
                if (!string.IsNullOrWhiteSpace(mod))
                    set.Add(mod.Trim());
            }
        }
        else
        {
            try
            {
                string? dataPath = GamePaths.DataPath;
                if (!string.IsNullOrWhiteSpace(dataPath))
                {
                    string settingsPath = System.IO.Path.Combine(dataPath, "clientsettings.json");
                    if (System.IO.File.Exists(settingsPath))
                    {
                        string json = System.IO.File.ReadAllText(settingsPath);
                        using var doc = System.Text.Json.JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("disabledMods", out var disabledProp) &&
                            disabledProp.ValueKind == System.Text.Json.JsonValueKind.Array)
                        {
                            foreach (var elem in disabledProp.EnumerateArray())
                            {
                                string? s = elem.GetString();
                                if (!string.IsNullOrWhiteSpace(s))
                                    set.Add(s.Trim());
                            }
                        }
                    }
                }
            }
            catch
            {
                // Defensive
            }
        }
        return set;
    }

    private static bool IsModDisabled(string? modId, string? version, string? name, HashSet<string> disabledSet)
    {
        if (disabledSet.Count == 0) return false;

        if (!string.IsNullOrEmpty(modId) && !string.IsNullOrEmpty(version))
        {
            if (disabledSet.Contains($"{modId}@{version}")) return true;
        }

        if (!string.IsNullOrEmpty(modId))
        {
            if (disabledSet.Contains(modId)) return true;
            foreach (string entry in disabledSet)
            {
                int atIdx = entry.IndexOf('@');
                string entryId = atIdx >= 0 ? entry.Substring(0, atIdx) : entry;
                if (string.Equals(entryId, modId, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }

        if (!string.IsNullOrEmpty(name))
        {
            if (disabledSet.Contains(name)) return true;
            if (!string.IsNullOrEmpty(version) && disabledSet.Contains($"{name}@{version}")) return true;
            foreach (string entry in disabledSet)
            {
                int atIdx = entry.IndexOf('@');
                string entryName = atIdx >= 0 ? entry.Substring(0, atIdx) : entry;
                if (string.Equals(entryName, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Detects all 4 performance mods via ModLoader.
    /// </summary>
    public static void DetectFromModLoader(IModLoader? modLoader, Action<string>? logger = null)
        => DetectFromModLoader(modLoader, logger, null);

    public static void DetectFromModLoader(IModLoader? modLoader, Action<string>? logger, IEnumerable<string>? disabledMods)
    {
        if (modLoader == null) return;

        try
        {
            var disabledSet = BuildDisabledModsSet(disabledMods);

            // 1. Komet
            if (modLoader.IsModEnabled(KometModId) && !IsModDisabled(KometModId, null, null, disabledSet))
            {
                OptimumConfig.KometDetected = true;
                KometDetectionSource = "ModLoader";
                var mod = modLoader.GetMod(KometModId);
                KometDetectedVersion = mod?.Info?.Version ?? "unknown";
            }

            // 2. OptiTime
            if (modLoader.IsModEnabled(OptiTimeModId) && !IsModDisabled(OptiTimeModId, null, null, disabledSet))
            {
                OptimumConfig.OptiTimeDetected = true;
                var mod = modLoader.GetMod(OptiTimeModId);
                OptiTimeDetectedVersion = mod?.Info?.Version ?? "unknown";
                LogOptiTimeAdvisoryOnce(logger);
            }

            // 3. Tungsten
            if (modLoader.IsModEnabled(TungstenModId) && !IsModDisabled(TungstenModId, null, null, disabledSet))
            {
                OptimumConfig.TungstenDetected = true;
                var mod = modLoader.GetMod(TungstenModId);
                TungstenDetectedVersion = mod?.Info?.Version ?? "unknown";
            }

            // 4. Synergy
            if (modLoader.IsModEnabled(SynergyModId) && !IsModDisabled(SynergyModId, null, null, disabledSet))
            {
                OptimumConfig.SynergyDetected = true;
                var mod = modLoader.GetMod(SynergyModId);
                SynergyDetectedVersion = mod?.Info?.Version ?? "unknown";
            }

            // Fallback scan across all mods in case of casing differences
            if (modLoader.Mods != null)
            {
                foreach (var mod in modLoader.Mods)
                {
                    if (mod?.Info == null) continue;
                    string modId = mod.Info.ModID ?? "";
                    string name = mod.Info.Name ?? "";
                    string version = mod.Info.Version ?? "";

                    if (IsModDisabled(modId, version, name, disabledSet)) continue;
                    if (!modLoader.IsModEnabled(modId)) continue;

                    if (!OptimumConfig.KometDetected && (string.Equals(modId, KometModId, StringComparison.OrdinalIgnoreCase) ||
                        name.IndexOf("komet", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        OptimumConfig.KometDetected = true;
                        KometDetectionSource = "ModLoader";
                        KometDetectedVersion = mod.Info.Version ?? "unknown";
                    }

                    if (!OptimumConfig.OptiTimeDetected && (string.Equals(modId, OptiTimeModId, StringComparison.OrdinalIgnoreCase) ||
                        name.IndexOf("optitime", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        OptimumConfig.OptiTimeDetected = true;
                        OptiTimeDetectedVersion = mod.Info.Version ?? "unknown";
                        LogOptiTimeAdvisoryOnce(logger);
                    }

                    if (!OptimumConfig.TungstenDetected && (string.Equals(modId, TungstenModId, StringComparison.OrdinalIgnoreCase) ||
                        name.IndexOf("tungsten", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        OptimumConfig.TungstenDetected = true;
                        TungstenDetectedVersion = mod.Info.Version ?? "unknown";
                    }

                    if (!OptimumConfig.SynergyDetected && (string.Equals(modId, SynergyModId, StringComparison.OrdinalIgnoreCase) ||
                        name.IndexOf("synergy", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        OptimumConfig.SynergyDetected = true;
                        SynergyDetectedVersion = mod.Info.Version ?? "unknown";
                    }
                }
            }
        }
        catch (Exception)
        {
            // Defensive: detection must never crash game startup
        }
    }

    /// <summary>
    /// Scans loaded assemblies in the AppDomain as a fallback detector.
    /// </summary>
    public static void DetectFromAssemblies(Action<string>? logger = null)
        => DetectFromAssemblies(logger, null);

    public static void DetectFromAssemblies(Action<string>? logger, IEnumerable<string>? disabledMods)
    {
        try
        {
            var disabledSet = BuildDisabledModsSet(disabledMods);

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string? name = asm.GetName().Name;
                if (name == null) continue;

                if (!OptimumConfig.KometDetected && !IsModDisabled(KometModId, null, name, disabledSet) &&
                    (string.Equals(name, KometModId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, "Komet.Core", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, "Komet.Chunks", StringComparison.OrdinalIgnoreCase) ||
                     asm.GetType("Komet.KometModSystem") != null ||
                     asm.GetType("Komet.Chunks.JoinPacer") != null))
                {
                    OptimumConfig.KometDetected = true;
                    KometDetectionSource = "AppDomain";
                    KometDetectedVersion = asm.GetName().Version?.ToString() ?? "unknown";
                }

                if (!OptimumConfig.OptiTimeDetected && !IsModDisabled(OptiTimeModId, null, name, disabledSet) &&
                    string.Equals(name, OptiTimeModId, StringComparison.OrdinalIgnoreCase))
                {
                    OptimumConfig.OptiTimeDetected = true;
                    OptiTimeDetectedVersion = asm.GetName().Version?.ToString() ?? "unknown";
                    LogOptiTimeAdvisoryOnce(logger);
                }

                if (!OptimumConfig.TungstenDetected && !IsModDisabled(TungstenModId, null, name, disabledSet) &&
                    string.Equals(name, TungstenModId, StringComparison.OrdinalIgnoreCase))
                {
                    OptimumConfig.TungstenDetected = true;
                    TungstenDetectedVersion = asm.GetName().Version?.ToString() ?? "unknown";
                }

                if (!OptimumConfig.SynergyDetected && !IsModDisabled(SynergyModId, null, name, disabledSet) &&
                    string.Equals(name, SynergyModId, StringComparison.OrdinalIgnoreCase))
                {
                    OptimumConfig.SynergyDetected = true;
                    SynergyDetectedVersion = asm.GetName().Version?.ToString() ?? "unknown";
                }
            }
        }
        catch (Exception)
        {
            // Defensive: scan must never crash startup
        }
    }

    /// <summary>
    /// Reads Komet's live inflow-brake switch. Three sources, in this order:
    ///
    /// 1. The <c>vsmod-interop/1</c> protocol, when a Komet provider answers for it.
    /// 2. Komet's versioned KAPI 1.0 (<c>KapiFeatures.StateOf("JoinPacer")</c>), which avoids
    ///    reflecting on internal Komet types across 3.x releases.
    /// 3. Reflective fallback on <c>Komet.Chunks.JoinPacer.Enabled</c> (property or field) and
    ///    legacy <c>Komet.Runtime.InflowBrake.Enabled</c> for pre-KAPI Komet builds.
    ///
    /// If Komet is loaded but none of the sources can be read, return true so Optimum fails closed
    /// and does not apply a second chunk-pressure controller.
    /// </summary>
    public static bool IsKometAdaptiveChunkInflowEnabled()
    {
        if (!OptimumConfig.KometDetected) return false;

        if (ModInterop.TryGetFeatureState(VsModInterop.RequesterKomet, VsModInterop.ReasonKometInflow, out bool viaProtocol))
            return viaProtocol;

        if (KometKapiBridge.TryIsFeatureActive(KometKapiBridge.FeatureJoinPacer, out bool viaKapi))
            return viaKapi;

        if (!_kometInflowFieldLookupComplete)
        {
            FindKometInflowEnabledMembers(out _kometJoinPacerEnabledMember, out _kometLegacyInflowEnabledMember);
            _kometInflowFieldLookupComplete = true;
        }

        bool hasReadableMember = false;

        if (TryReadStaticBoolMember(_kometJoinPacerEnabledMember, out bool joinPacerEnabled, out bool joinPacerError))
        {
            if (joinPacerEnabled) return true;
            hasReadableMember = true;
        }
        else if (joinPacerError)
        {
            return true;
        }

        if (TryReadStaticBoolMember(_kometLegacyInflowEnabledMember, out bool legacyEnabled, out bool legacyError))
        {
            if (legacyEnabled) return true;
            hasReadableMember = true;
        }
        else if (legacyError)
        {
            return true;
        }

        return !hasReadableMember;
    }

    public static bool HasKometInteropProvider => ModInterop.IsProviderAvailable("komet");

    public static bool HasKometKapi => KometKapiBridge.IsAvailable;

    public static bool IsKometKapiConnected => KometKapiBridge.IsConnected;

    /// <summary>
    /// True when Komet is detected, KometGuard is enabled, and KAPI reports Vulkan as active.
    /// OpenGL-only Optimum passes yield cleanly while Vulkan owns presentation and G-buffers.
    /// </summary>
    public static bool IsKometVulkanActive =>
        OptimumConfig.KometDetected && OptimumConfig.KometGuardEnabled && KometKapiBridge.IsVulkanActive;

    public static void ConnectKometKapi(Action<string>? logger = null)
    {
        KometKapiBridge.Connect(logger);
    }

    public static void ReconcileKometKapi(Action<string>? logger = null)
    {
        KometKapiBridge.ReconcileHolds(logger);
    }

    /// <summary>Legacy adaptive-radius fallback applies only when Komet has no protocol provider.</summary>
    public static bool IsLegacyKometFallbackActive =>
        OptimumConfig.KometDetected && OptimumConfig.KometGuardEnabled && !HasKometInteropProvider;

    /// <summary>
    /// Render-path guard remains active for every detected Komet build until those overlaps are
    /// negotiated explicitly. The current provider coordinates adaptive radius only.
    /// </summary>
    public static bool IsKometRenderGuardActive =>
        OptimumConfig.KometDetected && OptimumConfig.KometGuardEnabled;

    public static void LogKometAdvisoryIfUncoordinated(Action<string>? logger = null)
    {
        if (OptimumConfig.KometDetected)
            LogKometAdvisoryOnce(logger);
    }

    private static void FindKometInflowEnabledMembers(out MemberInfo? joinPacerEnabled, out MemberInfo? legacyInflowEnabled)
    {
        joinPacerEnabled = null;
        legacyInflowEnabled = null;
        const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        try
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (joinPacerEnabled == null)
                {
                    Type? joinPacer = assembly.GetType("Komet.Chunks.JoinPacer", throwOnError: false);
                    joinPacerEnabled = FindStaticBoolMember(joinPacer, "Enabled", staticFlags);
                }

                if (legacyInflowEnabled == null)
                {
                    Type? inflowBrake = assembly.GetType("Komet.Runtime.InflowBrake", throwOnError: false);
                    legacyInflowEnabled = FindStaticBoolMember(inflowBrake, "Enabled", staticFlags);
                }

                if (joinPacerEnabled != null && legacyInflowEnabled != null)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
            // Treat an unreadable Komet runtime state as enabled (fail closed).
        }
    }

    private static MemberInfo? FindStaticBoolMember(Type? type, string name, BindingFlags flags)
    {
        if (type == null) return null;
        PropertyInfo? prop = type.GetProperty(name, flags);
        if (prop != null && prop.PropertyType == typeof(bool) && prop.GetGetMethod(nonPublic: true) != null)
            return prop;
        FieldInfo? field = type.GetField(name, flags);
        if (field != null && field.FieldType == typeof(bool))
            return field;
        return null;
    }

    private static bool TryReadStaticBoolMember(MemberInfo? member, out bool value, out bool threw)
    {
        value = false;
        threw = false;
        if (member == null) return false;
        try
        {
            object? raw = member switch
            {
                PropertyInfo prop => prop.GetValue(null),
                FieldInfo field => field.GetValue(null),
                _ => null,
            };
            if (raw is bool flag)
            {
                value = flag;
                return true;
            }
            return false;
        }
        catch (Exception)
        {
            threw = true;
            return false;
        }
    }

    /// <summary>
    /// Runs full detection pipeline against the game API.
    /// </summary>
    public static void RunDetection(ICoreAPI? api)
    {
        Action<string>? logger = api?.Logger != null ? msg => api.Logger.Warning(msg) : null;
        RunDetection(api?.ModLoader, logger);
    }

    public static void RunDetection(IModLoader? modLoader, Action<string>? logger = null, IEnumerable<string>? disabledMods = null)
    {
        DetectFromModLoader(modLoader, logger, disabledMods);
        DetectFromAssemblies(logger, disabledMods);
        RefreshFinalizerPatchGuards(logger);
        LogKometAdvisoryIfUncoordinated(logger);
    }

    private static void RefreshFinalizerPatchGuards(Action<string>? logger)
    {
        Type? vaoType = null;
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            try
            {
                vaoType = assemblies[i].GetType("Vintagestory.Client.NoObf.VAO", throwOnError: false);
            }
            catch (Exception)
            {
                continue;
            }
            if (vaoType != null)
            {
                break;
            }
        }

        OptimumGlReclaimQueue.RefreshExternalFinalizerPatchDetection(typeof(LoadedTexture), vaoType);
        if (logger != null &&
            (OptimumGlReclaimQueue.LoadedTextureFinalizerPatchedByMod || OptimumGlReclaimQueue.VaoFinalizerPatchedByMod))
        {
            logger("[Optimum] External Harmony finalizer patch detected; skipping duplicate GL finalizer reclamation for patched types.");
        }
    }

    /// <summary>
    /// Emits in-game chat advisory when player joins the world.
    /// </summary>
    public static void NotifyPlayerOnJoin(ICoreClientAPI? api)
    {
        if (api == null) return;
        NotifyPlayerOnJoin(api.ShowChatMessage);
    }

    /// <summary>
    /// Emits in-game chat advisory to the provided sink when player joins the world.
    /// </summary>
    public static void NotifyPlayerOnJoin(Action<string>? showChat)
    {
        if (showChat == null) return;
        if (OptimumConfig.KometDetected && !WorldJoinAdvisorySent)
        {
            showChat(KometPlayerJoinNotification);
            WorldJoinAdvisorySent = true;
        }
    }

    public static string GetKometStatusLine()
    {
        if (!OptimumConfig.KometDetected) return "none detected";
        string ver = !string.IsNullOrEmpty(KometDetectedVersion) ? $" v{KometDetectedVersion}" : "";
        string state = OptimumConfig.KometGuardEnabled ? "render paths guarded" : "render guard disabled";
        string coordination = HasKometInteropProvider ? "adaptive-radius interop available" : "no adaptive-radius interop provider";
        string kapiSuffix = HasKometKapi ? "; " + KometKapiBridge.DescribeSummary() : "";
        return $"Komet{ver} ({state}; {coordination}; render-path overlap unresolved{kapiSuffix})";
    }

    /// <summary>
    /// True when the detected OptiTime is 1.5.18 or newer, the first version that yields to Optimum.
    /// An unknown or unparsable version counts as older, so the player gets the update advice.
    /// </summary>
    public static bool OptiTimeCoexists
        => OptimumConfig.OptiTimeDetected
           && Version.TryParse(OptiTimeDetectedVersion, out Version? detected)
           && detected >= Version.Parse(OptiTimeCoexistenceMinimumVersion);

    public static string GetOptiTimeAdvisoryText()
        => OptiTimeCoexists ? OptiTimeCoexistenceNotice : OptiTimeAdvisoryWarning;

    public static string GetOptiTimeStatusLine()
    {
        if (!OptimumConfig.OptiTimeDetected) return "none detected";
        string ver = !string.IsNullOrEmpty(OptiTimeDetectedVersion) ? $" v{OptiTimeDetectedVersion}" : "";
        return OptiTimeCoexists
            ? $"OptiTime{ver} (COMPATIBLE - keeps only what Optimum does not provide)"
            : $"OptiTime{ver} (OUTDATED - update to {OptiTimeCoexistenceMinimumVersion} or remove it)";
    }

    public static string GetTungstenStatusLine()
    {
        if (!OptimumConfig.TungstenDetected) return "none detected";
        string ver = !string.IsNullOrEmpty(TungstenDetectedVersion) ? $" v{TungstenDetectedVersion}" : "";
        return $"Tungsten{ver} (COMPATIBLE - server-side optimizations active)";
    }

    public static string GetSynergyStatusLine()
    {
        if (!OptimumConfig.SynergyDetected) return "none detected";
        string ver = !string.IsNullOrEmpty(SynergyDetectedVersion) ? $" v{SynergyDetectedVersion}" : "";
        return $"Synergy{ver} (COMPATIBLE - client-server synchronization active)";
    }

    /// <summary>
    /// Multi-line report for .optimum status command.
    /// </summary>
    public static string GetPerformanceModsReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine("  ecosystem performance mods:");
        sb.AppendLine($"    Komet:    {GetKometStatusLine()}");
        sb.AppendLine($"    OptiTime: {GetOptiTimeStatusLine()}");
        sb.AppendLine($"    Tungsten: {GetTungstenStatusLine()}");
        sb.Append($"    Synergy:  {GetSynergyStatusLine()}");
        return sb.ToString();
    }

    /// <summary>
    /// Single-line summary for diagnostics.
    /// </summary>
    public static string GetPerformanceModsSummary()
    {
        var active = new List<string>();
        if (OptimumConfig.KometDetected) active.Add(GetKometStatusLine());
        if (OptimumConfig.OptiTimeDetected) active.Add(GetOptiTimeStatusLine());
        if (OptimumConfig.TungstenDetected) active.Add(GetTungstenStatusLine());
        if (OptimumConfig.SynergyDetected) active.Add(GetSynergyStatusLine());

        if (active.Count == 0) return "Optimum performance mods: none detected";
        return "Optimum performance mods: " + string.Join("; ", active);
    }

    public static void ResetSession()
    {
        WorldJoinAdvisorySent = false;
        KometKapiBridge.Disconnect();
    }

    public static void ResetForTests()
    {
        ResetDetection();
        KometKapiBridge.ResetForTests();
        OptimumConfig.KometGuardEnabled = true;
        OptimumConfig.KometAdaptiveChunkInflowEnabled = false;
        OptimumConfig.GlFinalizerReclaimEnabled = true;
        OptimumGlReclaimQueue.SetExternalFinalizerPatchOverridesForTest(false, false);
    }

    private static void LogKometAdvisoryOnce(Action<string>? logger)
    {
        if (logger != null && !KometAdvisoryLogged)
        {
            logger(KometAdvisoryWarning);
            KometAdvisoryLogged = true;
        }
    }

    private static void LogOptiTimeAdvisoryOnce(Action<string>? logger)
    {
        // Only an OptiTime that can still replace Optimum code is worth a warning.
        if (logger != null && !OptiTimeAdvisoryLogged && !OptiTimeCoexists)
        {
            logger(OptiTimeAdvisoryWarning);
            OptiTimeAdvisoryLogged = true;
        }
    }
}
